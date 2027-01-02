using PX86;
using MicroUpperAsm = global::PX86.MicroUpperAsm;
using MicroLowerAsm = global::PX86.MicroLowerAsm;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using L = global::PX86.MicroLowerAsm.OpIndexes;
using U = global::PX86.MicroUpperAsm.OpIndexes;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        // smartV2 Q result due (PendingQValid set, the countdown run out): what SmartAge's
        // CommitQ does -- Q, its D/I STATUS bits into STATUS and the four STATUS pipe
        // entries, PendingQValid cleared. Two scratch registers, XMM0 and XMM1.
        private static void EmitInlineCommitQ(X64Emitter x, X64Reg bits, X64Reg tmp)
        {
            x.Mov32(tmp, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, tmp);
            x.Mov32(bits, Reg.State, St.PendingQStatus);
            x.And32Imm(bits, 0xC30);
            x.Mov32(tmp, Reg.Vu, Vu.STATUS);
            x.And32Imm(tmp, 0xFCF);
            x.Or32RegReg(tmp, bits);
            x.MovMem32(Reg.Vu, Vu.STATUS, tmp);
            x.MovdXmmFromReg32(0, bits);
            x.Pshufd(0, 0, 0);
            x.MovdquLoad(1, Reg.Vu, Vu.StatusPipe);
            x.PandMem(1, Reg.Routines, SmartV2NearStatusKeep);
            x.PorXmm(1, 0);
            x.MovdquStore(Reg.Vu, Vu.StatusPipe, 1);
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 0);
        }

        public static int SmartCompiledPrograms { get; private set; }
        public static int SmartCompiledPairs { get; private set; }

        // Compile-time diagnostics only. These never execute from a native VU hot path.
        // Generic program dumps contain the exact microcode words/disassembly and emitted
        // x64 image. Requested dumps contain the emitted exact-budget image plus metadata.
        // Compile-time diagnostic: record every taken branch edge in RuntimeState's
        // 64-entry ring. Off: it cost every taken branch an extra load/add/and/store pair.
        // In-image JR/JALR landing and dead MAC-flag elision, switchable so the offline
        // VU1 tool can compare each against the original codegen on real microcode.
        public static bool SmartJrDirectEnabled = true;
        // smartV2: compile a Q/P interlock pair for the FMAC pipe its predicted wait leaves
        // (X86SmartV2Builder fWait). Off only to compare in tools.
        public static bool SmartV2PredictDrain = true;
        // Read when the chain is built: the drain's mid-packet fast path (offline A/B only).
        public static bool XgkickAdmissionCache = true;
        // The live copy's FMAC RAW scan as one SSE pass (EmitSmartFmacInterlock). Off only
        // to compare in tools.
        public static bool SmartVectorInterlock = true;
        // smartV2: charge a straight line as one budget block (X86SmartV2Builder), or each
        // pair by itself. Off only to compare in tools.
        public static bool SmartMacElisionEnabled = true;
        // Register-direct peepholes (FTOI/SQ/VI0 integer forms); switchable for the diff tool.
        public static bool SmartPeepholeEnabled = true;
        private static int SmartProgramDumpSequence;
        // Generic-program FMAC fixups exist only while emitting one program. They
        // are never published to the native cache and can be recycled on this
        // compilation thread rather than allocating thousands of Lists per image.
        [ThreadStatic] private static List<int>[] _smartFmacPatchScratch;
        [ThreadStatic] private static List<int> _smartParkedFmacScratch;


        internal const int SmartRequestedMaxBudget = 3095;
        internal const int SmartRequestedSlotCount = SmartRequestedMaxBudget + 1; // 0..3095

        // Exact-budget smartVU plans are attached to the micro-memory image table rather
        // than to the live VU. The VIF catalog swaps that table when micro memory changes,
        // so a requested-cycle specialization can never survive into the wrong image.
        private sealed class SmartBudgetPlan
        {
            internal required VU1.VU_ICacheEntry[] D;
            internal required bool[] InProgram;
            internal required bool[] Root;
            internal required bool[] IsBranch;
            internal required bool[] IsUnconditional;
            internal required int[] StaticTarget;
            internal required bool[] Supported;
            internal required int[] Stall;
            internal required bool[] NeedsMacStatus;
            internal required bool[] StopCheck;
            internal required uint[] ClampIn;
            internal required bool[] BranchReadsVi;
            internal required int[] ViBackupReg;
            internal required int[] UpperLatch;
            internal required int[] LowerLatch;
            internal required int[] FlagReadSource;
            internal required bool[] StickyOnly;
            internal required bool[] MacRing;
            internal required bool[] ClipRing;
            internal required int[] VfCache;
            internal required int[] CachedVf;
            internal required int ViCache;
            internal required long CacheMapAddress;
            internal required int[] GenericEntryOffset;
            internal IntPtr Image;
        }

        // Exact-request CFG traversal is temporary and never escapes into the
        // published image. Reuse its maps/lists on the compilation thread.
        // A requested specialization may seed smaller budgets recursively, but
        // only AFTER the parent emitted/published its code and consumed these
        // collections. Each nested compile resets the same scratch storage.
        private sealed class RequestedCompileScratch
        {
            internal readonly List<(int Pair, int Remaining, int DelaySource, bool EndPending)> States = new(65536);
            internal readonly Dictionary<(int Pair, int Remaining, int DelaySource, bool EndPending), int> StateIds = new(65536);
            internal readonly List<int> StatePos = new(65536);
            internal readonly List<(int Patch, int State)> JumpPatch = new(262144);
            internal readonly List<(int Pair, int Remaining, int Offset, int MaxOffset)> SuffixPrefill = new(65536);
            internal readonly HashSet<(int Pair, int Remaining)> SeenSuffix = new(65536);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal void Reset()
            {
                States.Clear();
                StateIds.Clear();
                StatePos.Clear();
                JumpPatch.Clear();
                SuffixPrefill.Clear();
                SeenSuffix.Clear();
            }
        }

        [ThreadStatic] private static RequestedCompileScratch _requestedScratch;

        // These are analysis-only arrays. None is stored in SmartBudgetPlan or
        // published to a native code region. The owned plan arrays are deliberately
        // excluded from the reusable pool.
        private sealed class SmartArrayScratch
        {
            internal bool[][] Bools = new bool[64][];
            internal int[][] Ints = new int[64][];
            internal uint[][] Uints = new uint[64][];
            internal byte[][] Bytes = new byte[64][];
        }

        [ThreadStatic] private static SmartArrayScratch _smartGenericArrays;

        // Mutable lists/maps for one generic codegen pass. No list is kept by
        // a published SmartBudgetPlan or stored in a native region.
        private sealed class SmartGenericCollections
        {
            internal readonly List<int> Roots = new(2048);
            internal readonly List<int> CachedVf = new(16);
            internal readonly List<int> JumpPos = new(8192);
            internal readonly List<int> JumpPair = new(8192);
            internal readonly List<int> JumpKind = new(8192);
            internal readonly List<int> ImmPos = new(8192);
            internal readonly List<int> ImmPair = new(8192);
            internal readonly List<int> ImmKind = new(8192);
            internal readonly List<int> JrTableImm = new(4096);
            internal readonly Dictionary<int, int> ReloadStub = new(8192);

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
            internal void Reset()
            {
                Roots.Clear();
                CachedVf.Clear();
                JumpPos.Clear(); JumpPair.Clear(); JumpKind.Clear();
                ImmPos.Clear(); ImmPair.Clear(); ImmKind.Clear();
                JrTableImm.Clear(); ReloadStub.Clear();
            }
        }

        [ThreadStatic] private static SmartGenericCollections _smartGenericCollections;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static T[] ReuseSmartScratch<T>(ref T[][] pool, int slot, int length)
        {
            T[] values = pool[slot];
            if (values == null || values.Length < length)
                pool[slot] = values = new T[length];
            else
            {
                Array.Clear(values);
            }
            return values;
        }

        private static readonly Dictionary<nint, SmartBudgetPlan?[]> _smartBudgetPlans = new();

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void ForgetSmartBudgetPlans(nint table)
        {
            _smartBudgetPlans.Remove(table);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static SmartBudgetPlan? GetSmartBudgetPlan(VU1.SmartVU_CacheEntry* table, int pair)
        {
            if (table == null) return null;
            if (_smartBudgetPlans.TryGetValue((nint)table, out SmartBudgetPlan?[]? plans))
                return plans[pair & PairIndexMask];
            return null;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static IntPtr* EnsureRequestedSlots(VU1.SmartVU_CacheEntry* table, int pair)
        {
            // Every VU1 SmartVU image preallocates one dense 2048 x 3096 pointer slab.
            // Requested is therefore a stable row pointer; there is no per-pair allocation
            // or page/row resolver on the requested dispatch path.
            return (IntPtr*)table[pair & PairIndexMask].Requested;
        }

        // Compile-time switches the shared instruction emitters read while smartVU is
        // compiling. They change what gets EMITTED, never what runs: with them off (the
        // CD recompiler) every emitter produces exactly what it always has.
        //   _smartEmit        ACC lives in its register mirror, partial stores blend,
        //                     CLIP is vectorized, operand clamps can be skipped.
        //   _smartClampedVf   bit r set: VF r is known at this pair to hold a value an
        //                     earlier op already clamped, so clamping it again is a no-op.
        private static bool _smartEmit;
        // smartV2 (mode 3) only: exact shorter forms of the same operations. Never set
        // while smartVU or the CD recompiler compile, so their code is unchanged.
        private static bool _smartV2Emit;
        // False while a generic program's FAST copy is emitted: the compiler carries the
        // FMAC pipe, so EmitSmartPair shifts nothing into the run-time pipe.
        private static bool _smartPipeLive = true;
        // The pair being emitted issues at SmartEventLimit - R10 + this, the same "now"
        // SmartAge is handed; the inline VI backup code measures from it.
        private static int _smartPairStall;
        // Cycles the earlier pairs of the current straight line have retired that R10 has
        // not been charged yet: the budget is charged once per line, so "now" inside it is
        // SmartEventLimit - R10 + this.
        private static int _smartCycleBias;
        // The VI backup a pair would write can only be read by the very next pair to
        // execute; when the compiler can see that none of those is a branch reading VI,
        // the backup is not emitted at all.
        private static bool _smartSkipViBackup;
        // For a branch pair: the VI the pair before it backs up (-1 none), or -2 when the
        // branch can be entered from somewhere else and the backup must be checked live.
        private static int _smartBranchBackupReg = -2;
        // Compile-time flag reads: the latch slot the upper / lower half of the pair being
        // emitted stores its CLIP or MAC word to (-1 none), and the slot the pair's flag
        // read loads from (-1: scan the pipe at run time).
        // smartV2: the MAC bits this pair's latch-only producer must build (0xFFFF = all).
        private static int _smartMacDemand = 0xFFFF;
        private static int _smartUpperLatch = -1;
        // The static target (pair) of the branch landing while this pair's own branch is
        // parked in its delay slot, or -1 when it is computed (JR/JALR spill ScratchTarget).
        private static int _smartParkedOuterTarget = -1;
        private static int _smartLowerLatch = -1;
        private static int _smartFlagReadSlot = -1;
        // The pair's flags are observed only through latches: compute and latch them, but
        // leave the run-time flag pipe (and its clock) alone.
        private static bool _smartSkipFlagRing;
        private static bool _smartStoreChecked;
        private static bool _smartSkipClipRing;
        // smartV2: only the end of the program, or a computed jump whose delay pair queues the
        // flags itself (_smartPublishSettled), sees this pair's flags. The stop refills the
        // flag pipe from MAC and STATUS, so those two are all the pair has to store.
        private static bool _smartFlagsAtStopOnly;
        // A conditional branch's own pair and its delay pair: which way out can still see their MAC
        // and STATUS. The branch pair knows the way only after its lower half: until then the
        // DEST mask of its result waits in _smartLateFlags (-1 none).
        private static int _smartFlagWays;
        private static bool _smartFlagsAfterLower;
        private static int _smartLateFlags = -1;
        private const int FlagWaysBoth = 0, FlagWaysTaken = 1, FlagWaysNotTaken = 2, FlagWaysNone = 3;
        private static bool _smartPublishSettled;
        // smartV2: this pair reads the MAC/STATUS (CLIP) pipe itself. Only then can all four
        // slots still be in flight, so only then does the slot its own upper half evicts matter.
        private static bool _smartFoldFlags = true;
        private static bool _smartFoldClip = true;
        // smartV2: nothing in this pair but its own publish needs the flag clock; the publish
        // computes it (cycle offset _smartFlagNow) instead of going through FlagCycle.
        private static bool _smartFlagClockInline;
        // smartV2: every way into the pair being emitted is past the last divide's latency, so
        // a result still parked is due.
        private static bool _smartQDue;
        private static bool _smartQDone;
        private static bool _smartPDue;
        private static int _smartFlagNow;
        // A sticky STATUS read makes every arithmetic producer relevant, but most of
        // those producers still do not need a MAC/STATUS pipe entry. For such a pair
        // smartVU emits only the cheap sticky accumulation and skips the four-deep
        // runtime flag-ring publication completely.
        private static bool _smartStickyOnly;
        private static uint _smartClampedVf;
        // Opt-in "Fast VU Math" (vu_fast_math): smartV2 arithmetic skips the exact FMAC adder
        // alignment and the operand clamps. Inexact; off by default.
        public static bool VuFastMath;

        // smartV2: the same per lane, bit 4 * reg + lane (x = 0 .. w = 3).
        private static UInt128 _smartClampedLanes;
        // DEST bits (x = 8, y = 4, z = 2, w = 1) as lane bits (x = 1, y = 2, z = 4, w = 8).
        internal static uint VuLaneBits(int dest) =>
            (uint)(((dest >> 3) & 1) | (((dest >> 2) & 1) << 1) | (((dest >> 1) & 1) << 2) | ((dest & 1) << 3));
        private static bool LanesInRange(int reg, uint lanes) =>
            ((uint)(_smartClampedLanes >> (4 * reg)) & lanes) == lanes;
        // smartV2 only: the ACC lanes (U_DEST bit order, x = 8 ... w = 1) known at this
        // pair to hold an in-range value.
        private static int _smartAccLanes;

        // VF register -> the host XMM register a program keeps it in, or -1. SmartVU1
        // uses XMM7-XMM15 for the hot VF working set; XMM7/XMM8 used to be dedicated Q/I
        // mirrors, but Q/I are scalar and far colder than VF traffic, so smart mode loads
        // them from their architectural slots when needed and spends those two registers
        // on VF residency instead.
        internal const int SmartCacheFirstXmm = 7;
        internal const int SmartCacheXmmCount = 9;
        private static readonly int[] _smartVfCache = CreateEmptyVfCache();
        // SmartVU1 does not use RDI as the CD-cache base once it has entered a compiled
        // program. Reuse that otherwise-dead nonvolatile GPR as one hot VI mirror. VI
        // writes remain write-through, so external state is always current; this only
        // removes repeated sign-extending loads from the hottest loop counter/address VI.
        // smartV2 keeps up to three, RDI, R14 and R15, and stores them only on the way out.
        private static int _smartViCache = -1;
        private static readonly int[] _smartViHost = CreateEmptyVfCache();
        private static readonly X64Reg[] SmartViHosts = { X64Reg.RDI, X64Reg.R14, X64Reg.R15 };

        // smartV2: R13 points into the VF file, so that sixteen registers from this one are a
        // short displacement away; RBX reaches VF21 up that way. -1: not used.
        private static int _smartVfWindow = -1;
        private const int VfWindowMiddle = 128;
        // Its slot in the cache map, after the kept registers.
        private const int SmartCacheMapWindow = SmartCacheXmmCount + 3;
        private static bool InVfWindow(int reg) =>
            _smartVfWindow >= 0 && reg >= _smartVfWindow && reg < _smartVfWindow + 16;
        private static X64Reg VfBase(int reg) => InVfWindow(reg) ? Reg.Cycles : Reg.Vu;
        private static int VfDisp(int reg) =>
            InVfWindow(reg) ? (reg - _smartVfWindow) * 16 - VfWindowMiddle : Vu.VF + reg * 16;

        private static void SetViCache(int reg)
        {
            _smartViCache = reg;
            Array.Fill(_smartViHost, -1);
            if (reg >= 0)
                _smartViHost[reg] = (int)SmartViHosts[0];
        }
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int[] CreateEmptyVfCache()
        {
            int[] map = new int[32];
            for (int r = 0; r < 32; r++) map[r] = -1;
            return map;
        }

        // Offset of the CLIP interleave table in the smart routine table.
        internal const int SmartClipTable = Routine.ConstBlock + 112;

        // VU dest mask (x = 8 ... w = 1) to a BLENDPS immediate (lane 0 = x = bit 0).
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static byte BlendMask(int mask) =>
            (byte)(((mask >> 3) & 1) | ((mask >> 1) & 2) | ((mask << 1) & 4) | ((mask << 3) & 8));

        // ====================================================================
        //  smartVU: one native image for everything reachable from a program
        //  entry, compiled under the micro-memory image VU1 is in right now.
        //
        //  The compiler carries the pipeline, so the code does not:
        //
        //    FMAC   each VF lane's "readable in N cycles", solved over the
        //           program's control flow (max at every join), so every FMAC
        //           stall is a constant folded into the pair's cycle cost. Nothing
        //           shifts a pipe and nothing scans one.
        //    clock  a pair's cycles are one ADD of a constant to R10 and one JLE.
        //    branch the branch pair stores its outcome; its delay pair tests it and
        //           jumps straight to the target's code. No latch, no select.
        //    E/T/D  known per pair; tested only where they can happen.
        //
        //  Q, P and the VI backup keep their exact runtime countdowns, aged only at
        //  a pair that reads one (SmartAge / SmartWaitQ / SmartWaitP). flagCycle is
        //  written only before a pair that stamps or reads a flag. The FMAC model is
        //  timing only -- a VU result is written the moment it issues -- so where
        //  it has to guess (an entry from dispatch) it errs toward stalling longer.
        // ====================================================================
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static void CompileSmartProgram(VU1.SmartVU_CacheEntry* table, int startPair)
        {
            SmartArrayScratch arrayScratch = _smartGenericArrays;
            if (arrayScratch == null)
                _smartGenericArrays = arrayScratch = new SmartArrayScratch();

            SmartGenericCollections collections = _smartGenericCollections;
            if (collections == null)
                _smartGenericCollections = collections = new SmartGenericCollections();
            else
                collections.Reset();

            if (!Initialized || table == null)
                return;
            long compileStarted = System.Diagnostics.Stopwatch.GetTimestamp();

            const int PairCount = PairIndexMask + 1;

            // ---- decode the whole image once ----------------------------------
            VU1.VU_ICacheEntry[] d = new VU1.VU_ICacheEntry[PairCount];
            bool[] isBranch = new bool[PairCount];
            bool[] isLinkBranch = ReuseSmartScratch(ref arrayScratch.Bools, 0, PairCount);
            bool[] isUnconditional = new bool[PairCount];
            int[] staticTarget = new int[PairCount];
            bool[] flagReader = ReuseSmartScratch(ref arrayScratch.Bools, 1, PairCount);
            bool[] flagProducer = ReuseSmartScratch(ref arrayScratch.Bools, 2, PairCount);
            bool stickyReader = false;
            for (int i = 0; i < PairCount; i++)
            {
                d[i] = _vu.DecodeCyclePair(i);
                staticTarget[i] = -1;

                int up = d[i].UpperIndex;
                flagProducer[i] = SupportsUpper(up) &&
                    !(up == U.ASM_UPPER_NOP || up == U.ASM_UPPER_ABS || up == U.ASM_UPPER_CLIP ||
                      (up >= U.ASM_UPPER_FTOI0 && up <= U.ASM_UPPER_ITOF4) ||
                      (up >= U.ASM_UPPER_MAX && up <= U.ASM_UPPER_MINIz));

                if (d[i].I_BIT)
                    continue;

                int op = d[i].LowerIndex;
                isBranch[i] = op is
                    L.ASM_LOWER_B or L.ASM_LOWER_BAL or L.ASM_LOWER_JR or L.ASM_LOWER_JALR or
                    L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                    L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ;
                isLinkBranch[i] = op is L.ASM_LOWER_BAL or L.ASM_LOWER_JALR;
                isUnconditional[i] = op is
                    L.ASM_LOWER_B or L.ASM_LOWER_BAL or L.ASM_LOWER_JR or L.ASM_LOWER_JALR;
                if (isBranch[i] && op is not (L.ASM_LOWER_JR or L.ASM_LOWER_JALR))
                    staticTarget[i] = (i + 1 + d[i].L_IMM11) & PairIndexMask;
                // FSSET counts: it keeps the live STATUS low nibble.
                if (op >= L.ASM_LOWER_FMAND && op <= L.ASM_LOWER_FSSET)
                    flagReader[i] = true;
                // A STATUS test whose mask reaches the sticky bits depends on every
                // producer since they were last cleared, not just the newest one.
                if ((op is L.ASM_LOWER_FSAND or L.ASM_LOWER_FSEQ or L.ASM_LOWER_FSOR) &&
                    (d[i].L_IMM12 & 0xFC0) != 0)
                    stickyReader = true;
            }

            // ---- discover the program ----------------------------------------
            // From the entry: fallthrough, every static branch target, every link point
            // a JR comes back to. The E-bit pair's delay pair and an unconditional
            // branch's delay pair end a straight line. A pair already compiled under
            // this image ends the walk -- it is reached through the table.
            bool[] inProgram = new bool[PairCount];
            bool[] root = new bool[PairCount];
            bool[] worstRoot = ReuseSmartScratch(ref arrayScratch.Bools, 3, PairCount);
            List<int> roots = collections.Roots;
            roots.Add(startPair);
            root[startPair] = true;
            int pairTotal = 0;
            for (int r = 0; r < roots.Count; r++)
            {
                int p = roots[r];
                bool last = false;
                // A delay pair always belongs to the program of the pair in front of it:
                // the branch outcome and the E-bit stop are handed over inside the run, so
                // a copy compiled somewhere else would never see them. It is compiled here
                // again even when another program already holds it.
                bool delayFollows = false;
                for (int guard = 0; guard < PairCount; guard++)
                {
                    if (inProgram[p] || (table[p].Entry != IntPtr.Zero && !delayFollows))
                        break;
                    inProgram[p] = true;
                    pairTotal++;
                    if (last)
                        break;
                    delayFollows = isBranch[p] || d[p].E_BIT;

                    if (d[p].E_BIT)
                        last = true;
                    else if (isBranch[p])
                    {
                        int t = staticTarget[p];
                        if (t >= 0 && !root[t])
                        {
                            root[t] = true;
                            roots.Add(t);
                        }
                        if (isLinkBranch[p])
                        {
                            // A JR brings the program back here from wherever it went,
                            // with a pipeline the compiler cannot see.
                            int link = (p + 2) & PairIndexMask;
                            worstRoot[link] = true;
                            if (!root[link])
                            {
                                root[link] = true;
                                roots.Add(link);
                            }
                        }
                        if (isUnconditional[p])
                            last = true;
                    }
                    p = (p + 1) & PairIndexMask;
                }
            }

            // ---- MAC/STATUS liveness ----------------------------------------------
            // A producer's flags are observable until a later producer that DOES publish is
            // four pairs behind whoever looks (pair distance never exceeds cycle distance, so
            // four pairs is always at least the pipe's four cycles). A producer is dropped only
            // when every path out of it -- fallthrough, the delay pair, then the static target
            // and/or the pair after it -- reaches such a superseder before any flag read, any
            // exit (E/T/D: the next program sees the last flags), a computed JR/JALR target or
            // anything outside this program. A sticky STATUS test anywhere keeps every one.
            //
            // Computed once per pass as a backward fixpoint over states (pair, kind, age):
            // kind 0 = ordinary pair, 1 = the delay pair of the branch before it, 2 = the last
            // pair before a stop; age = pairs since a publishing superseder ran, 0..3, or -1
            // for none yet (index age + 1). obs[state] = the flags current when entering it
            // can still be observed. Linear in the program, one lookup per producer.
            //
            // Supersession may only count producers that really publish: three passes (all
            // publish, then each pass's survivors), and every superseder the last pass used
            // is kept publishing, so a kill never relies on a producer that was dropped.
            // First solve ordinary visibility WITHOUT the sticky half of STATUS forcing
            // every producer live. This is the expensive distinction the old analysis lost:
            // an FSAND/FSEQ/FSOR that touches sticky bits needs every producer to contribute
            // to the sticky accumulator, but superseded producers do NOT need full MAC +
            // STATUS ring slots. The newest producer required by a real flag read/exit still
            // publishes normally; older producers become sticky-only.
            bool[] visibleMacStatus = ReuseSmartScratch(ref arrayScratch.Bools, 4, PairCount);
            {
                bool[] superseders = ReuseSmartScratch(ref arrayScratch.Bools, 5, PairCount);
                bool[] passResult = ReuseSmartScratch(ref arrayScratch.Bools, 6, PairCount);
                bool[] obs = ReuseSmartScratch(ref arrayScratch.Bools, 7, PairCount * 15);
                for (int i = 0; i < PairCount; i++)
                    superseders[i] = inProgram[i] && flagProducer[i];

                for (int pass = 0; pass < 3; pass++)
                {
                    System.Array.Clear(obs);
                    bool changed = true;
                    while (changed)
                    {
                        changed = false;
                        for (int j = PairCount - 1; j >= 0; j--)
                        {
                            if (!inProgram[j])
                                continue;
                            for (int kind = 0; kind < 3; kind++)
                            {
                                for (int a = -1; a < 4; a++)
                                {
                                    int idx = (j * 3 + kind) * 5 + (a + 1);
                                    if (obs[idx])
                                        continue;

                                    bool value;
                                    int age = superseders[j] && a < 0 ? 0 : a;
                                    int next = age < 0 ? -1 : age + 1;
                                    if (flagReader[j])
                                        value = true;
                                    else if (kind == 2)
                                        value = age < 0;
                                    else if (next >= 4)
                                        value = false;
                                    else if (kind == 1)
                                    {
                                        int b = (j - 1) & PairIndexMask;
                                        int op = d[b].LowerIndex;
                                        int t = staticTarget[b];
                                        if (op is L.ASM_LOWER_JR or L.ASM_LOWER_JALR || t < 0 || isBranch[j] ||
                                            d[j].E_BIT || d[j].T_BIT || d[j].D_BIT)
                                            value = true;
                                        else
                                        {
                                            value = !inProgram[t] || obs[(t * 3) * 5 + (next + 1)];
                                            if (!value && !isUnconditional[b])
                                            {
                                                int f = (b + 2) & PairIndexMask;
                                                value = !inProgram[f] || obs[(f * 3) * 5 + (next + 1)];
                                            }
                                        }
                                    }
                                    else
                                    {
                                        int n = (j + 1) & PairIndexMask;
                                        int nKind = d[j].E_BIT || d[j].T_BIT || d[j].D_BIT ? 2 : isBranch[j] ? 1 : 0;
                                        value = !inProgram[n] || obs[(n * 3 + nKind) * 5 + (next + 1)];
                                    }

                                    if (value)
                                    {
                                        obs[idx] = true;
                                        changed = true;
                                    }
                                }
                            }
                        }
                    }

                    for (int i = 0; i < PairCount; i++)
                    {
                        passResult[i] = false;
                        if (!inProgram[i] || !flagProducer[i])
                            continue;
                        int n = (i + 1) & PairIndexMask;
                        int nKind = d[i].E_BIT || d[i].T_BIT || d[i].D_BIT ? 2 : isBranch[i] ? 1 : 0;
                        passResult[i] = !inProgram[n] || obs[(n * 3 + nKind) * 5];
                    }

                    if (pass < 2)
                        for (int i = 0; i < PairCount; i++)
                            superseders[i] = passResult[i];
                }

                for (int i = 0; i < PairCount; i++)
                    visibleMacStatus[i] = passResult[i] ||
                        (superseders[i] && inProgram[i] && flagProducer[i]);
            }

            bool[] stickyOnly = new bool[PairCount];
            bool[] needsMacStatus = new bool[PairCount];
            for (int i = 0; i < PairCount; i++)
            {
                stickyOnly[i] = stickyReader && inProgram[i] && flagProducer[i] && !visibleMacStatus[i];
                needsMacStatus[i] = visibleMacStatus[i] || stickyOnly[i];
            }

            // ---- per-pair shape ------------------------------------------------------
            bool[] supported = new bool[PairCount];
            uint[] producerWord = ReuseSmartScratch(ref arrayScratch.Uints, 0, PairCount);
            bool[] lowerApplies = ReuseSmartScratch(ref arrayScratch.Bools, 8, PairCount);
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                VU1.VU_ICacheEntry p = d[i];
                // Missing native emitters are treated as a NOP for that half of the VU pair.
                // Do not eject the whole smartVU program just because one decoded half has no
                // emitter.  The valid half (if any) still executes and the pair still retires
                // normally for one VU issue cycle.  Log the raw pair so the missing decode can
                // be fixed later without turning it into a runtime crash.
                bool upperEmitter = SupportsUpper(p.UpperIndex);
                bool lowerEmitter = p.I_BIT || SupportsLower(p.LowerIndex);
                supported[i] = true;
                if (!upperEmitter || !lowerEmitter)
                    ConsoleOutput.PrintLine(ConsoleColor.Red,
                        $"[smartVU1] NOP missing-emitter PC=0x{i * 8:X4} Data=0x{p.u64:X16}");
                int upperWrite = upperEmitter ? UpperTarget(in p) : 0;
                int lowerWrite = p.I_BIT || !lowerEmitter ? 0 : LowerTarget(in p);
                // Exactly EmitSmartPair's producer: the compile-time FMAC pipe below must
                // match what the live copy shifts in.
                bool suppressLower = lowerEmitter && upperWrite != 0 && upperWrite == lowerWrite;
                bool discardLower = lowerEmitter && !p.I_BIT &&
                    ((suppressLower && !LowerHasNonVectorSideEffect(p.LowerIndex)) ||
                     (upperEmitter && p.UpperIndex == U.ASM_UPPER_CLIP && LowerWritesClip(p.LowerIndex)));
                producerWord[i] = p.FmacUpperWrite |
                    ((!p.I_BIT && !discardLower && !suppressLower ? p.FmacLowerWrite : 0u) << 16);
                lowerApplies[i] = !p.I_BIT && !discardLower && !suppressLower;
            }

            // ---- FMAC: "readable in N cycles" per VF lane, over the control flow -----
            // In at a pair: the max over every way in. The program's entry starts clear
            // (a stop flushes every pipe, and a launch starts from one); a link point is
            // entered by a JR from code the compiler cannot see, so it assumes every
            // lane was just written.
            const int LanesPerPair = 32 * 4;
            byte[] stateIn = ReuseSmartScratch(ref arrayScratch.Bytes, 0, PairCount * LanesPerPair);
            // In-range VF registers, bit per register, AND at every join. Nothing is
            // known on the way in from outside except VF00.
            uint[] clampIn = new uint[PairCount];
            bool[] reached = ReuseSmartScratch(ref arrayScratch.Bools, 9, PairCount);
            int[] stall = new int[PairCount];
            byte[] outState = ReuseSmartScratch(ref arrayScratch.Bytes, 1, LanesPerPair);
            Queue<int> work = new Queue<int>(64);
            for (int r = 0; r < roots.Count; r++)
            {
                int p = roots[r];
                if (!inProgram[p])
                    continue;
                if (worstRoot[p])
                    for (int k = 0; k < LanesPerPair; k++)
                        stateIn[p * LanesPerPair + k] = 3;
                clampIn[p] = 1u;
                if (!reached[p])
                {
                    reached[p] = true;
                    work.Enqueue(p);
                }
            }
            for (int i = 0; i < PairCount; i++)
            {
                // Anything with nothing laid out before it is entered from outside.
                if (inProgram[i] && !reached[i] && (i == 0 || !inProgram[i - 1]))
                {
                    for (int k = 0; k < LanesPerPair; k++)
                        stateIn[i * LanesPerPair + k] = 3;
                    clampIn[i] = 1u;
                    reached[i] = true;
                    work.Enqueue(i);
                }
            }

            while (work.Count != 0)
            {
                int p = work.Dequeue();
                int baseIn = p * LanesPerPair;
                VU1.VU_ICacheEntry pd = d[p];

                // The stall this pair owes on the way in.
                int s = 0;
                for (int r = 0; r < 4; r++)
                {
                    uint desc = r == 0 ? pd.FmacRead0 : r == 1 ? pd.FmacRead1 : r == 2 ? pd.FmacRead2 : pd.FmacRead3;
                    if ((desc & 0x200u) == 0)
                        continue;
                    int reg = (int)(desc & 0x1Fu);
                    for (int lane = 0; lane < 4; lane++)
                        if ((desc & (0x20u << lane)) != 0 && stateIn[baseIn + reg * 4 + lane] > s)
                            s = stateIn[baseIn + reg * 4 + lane];
                }

                // Out: the stall and this pair's own cycle age every lane; then what it
                // writes is three cycles from readable.
                int age = s + 1;
                for (int k = 0; k < LanesPerPair; k++)
                {
                    int v = stateIn[baseIn + k] - age;
                    outState[k] = (byte)(v > 0 ? v : 0);
                }
                for (int half = 0; half < 2; half++)
                {
                    uint desc = half == 0 ? producerWord[p] & 0xFFFFu : producerWord[p] >> 16;
                    if ((desc & 0x200u) == 0)
                        continue;
                    int reg = (int)(desc & 0x1Fu);
                    for (int lane = 0; lane < 4; lane++)
                        if ((desc & (0x20u << lane)) != 0)
                            outState[reg * 4 + lane] = 3;
                }

                // In range after this pair. A result is in range when the op that made it
                // clamps (arithmetic), cannot leave the range (ITOF, RGET/RNEXT), or only
                // moves values that already were (ABS, MAX/MINI, MOVE/MR32). A partial
                // write keeps the old lanes, so it is in range only if both are.
                uint clampEntry = clampIn[p];
                uint clampOut = clampEntry;
                int upperTarget = UpperTarget(in pd);
                if (upperTarget != 0 && pd.U_DEST != 0)
                {
                    int uo = pd.UpperIndex;
                    bool inRange;

                    if (flagProducer[p])
                        inRange = false;
                    else if (uo == U.ASM_UPPER_ABS)
                        inRange = ((clampEntry >> pd.U_FS) & 1) != 0;
                    else if (uo >= U.ASM_UPPER_MAX && uo <= U.ASM_UPPER_MINIz)
                    {
                        int mmVariant = uo - (uo >= U.ASM_UPPER_MINI ? U.ASM_UPPER_MINI : U.ASM_UPPER_MAX);
                        inRange = ((clampEntry >> pd.U_FS) & 1) != 0 &&
                                  mmVariant != 1 && ((clampEntry >> pd.U_FT) & 1) != 0;
                    }
                    else if (uo >= U.ASM_UPPER_ITOF0 && uo <= U.ASM_UPPER_ITOF4)
                        inRange = true;
                    else
                        inRange = false;
                    int written = uo == U.ASM_UPPER_OPMSUB ? pd.U_DEST & 14 : pd.U_DEST;
                    bool keep = inRange && (written == 15 || ((clampOut >> upperTarget) & 1) != 0);
                    clampOut = keep ? clampOut | (1u << upperTarget) : clampOut & ~(1u << upperTarget);
                }
                if (lowerApplies[p])
                {
                    int lowerTarget = LowerTarget(in pd);
                    if (lowerTarget != 0 && pd.L_DEST != 0)
                    {
                        int lo = pd.LowerIndex;
                        bool inRange = lo is L.ASM_LOWER_RGET or L.ASM_LOWER_RNEXT ||
                            (lo is L.ASM_LOWER_MOVE or L.ASM_LOWER_MR32 && ((clampEntry >> pd.L_FS) & 1) != 0);
                        bool keep = inRange && (pd.L_DEST == 15 || ((clampOut >> lowerTarget) & 1) != 0);
                        clampOut = keep ? clampOut | (1u << lowerTarget) : clampOut & ~(1u << lowerTarget);
                    }
                }
                clampOut |= 1u;

                // Successors: the pair after it, and the target when it is a delay pair.
                for (int edge = 0; edge < 2; edge++)
                {
                    int succ;
                    if (edge == 0)
                        succ = p + 1 < PairCount && inProgram[p + 1] ? p + 1 : -1;
                    else
                        succ = p > 0 && isBranch[p - 1] && inProgram[p - 1] && staticTarget[p - 1] >= 0 &&
                               inProgram[staticTarget[p - 1]] ? staticTarget[p - 1] : -1;
                    if (succ < 0)
                        continue;

                    int baseSucc = succ * LanesPerPair;
                    bool changed = !reached[succ];
                    if (!reached[succ])
                        clampIn[succ] = clampOut;
                    else if ((clampIn[succ] & clampOut) != clampIn[succ])
                    {
                        clampIn[succ] &= clampOut;
                        changed = true;
                    }
                    for (int k = 0; k < LanesPerPair; k++)
                    {
                        if (outState[k] > stateIn[baseSucc + k])
                        {
                            stateIn[baseSucc + k] = outState[k];
                            changed = true;
                        }
                    }
                    if (changed)
                    {
                        reached[succ] = true;
                        work.Enqueue(succ);
                    }
                }
            }

            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                VU1.VU_ICacheEntry pd = d[i];
                int s = 0;
                int baseIn = i * LanesPerPair;
                for (int r = 0; r < 4; r++)
                {
                    uint desc = r == 0 ? pd.FmacRead0 : r == 1 ? pd.FmacRead1 : r == 2 ? pd.FmacRead2 : pd.FmacRead3;
                    if ((desc & 0x200u) == 0)
                        continue;
                    int reg = (int)(desc & 0x1Fu);
                    for (int lane = 0; lane < 4; lane++)
                        if ((desc & (0x20u << lane)) != 0 && stateIn[baseIn + reg * 4 + lane] > s)
                            s = stateIn[baseIn + reg * 4 + lane];
                }
                stall[i] = s;
            }

            // ---- where an E-bit stop can land ----------------------------------------
            // The pair right after an E-bit pair is the program's last -- and so is the
            // target of a branch whose delay pair carries the E bit, since that target
            // is what runs after it.
            bool[] stopCheck = new bool[PairCount];
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                if (i > 0 && inProgram[i - 1] && d[i - 1].E_BIT)
                    stopCheck[i] = true;
                if (isBranch[i] && i + 1 < PairCount && inProgram[i + 1] && d[i + 1].E_BIT)
                {
                    int t = staticTarget[i];
                    if (t >= 0 && inProgram[t])
                        stopCheck[t] = true;
                }
            }

            // ---- VF register cache ------------------------------------------------
            // Rank by ESTIMATED RUNTIME work removed, not static program text. Static
            // occurrence counts badly mis-rank VU1 programs because a VF touched twice in
            // setup can beat one touched once inside a backward loop that executes hundreds
            // of times. Backward static branches are the dominant shape of hot transform
            // kernels, so weight every pair in their loop body heavily. Nested loops stack
            // naturally but are capped to keep the score stable.
            int[] pairHotWeight = ReuseSmartScratch(ref arrayScratch.Ints, 0, PairCount);
            for (int i = 0; i < PairCount; i++)
                pairHotWeight[i] = inProgram[i] ? 1 : 0;
            for (int b = 0; b < PairCount; b++)
            {
                int t = staticTarget[b];
                if (!inProgram[b] || !isBranch[b] || t < 0 || t > b || !inProgram[t])
                    continue;

                // The delay pair belongs to the loop iteration too. 32x is intentionally
                // aggressive: these loops are where VU1 spends almost all of its runtime,
                // and cache selection has zero guest-visible semantics.
                int end = b + 1 < PairCount && inProgram[b + 1] ? b + 1 : b;
                for (int i = t; i <= end; i++)
                    if (inProgram[i])
                        pairHotWeight[i] = System.Math.Min(128, pairHotWeight[i] + 31);
            }

            // Score host work removed. A cached read removes a 16-byte register-file load;
            // a full write removes a 16-byte store; a partial write is worth more because
            // the uncached form is load + blend + store.
            int[] vfScore = ReuseSmartScratch(ref arrayScratch.Ints, 1, 32);
            int[] vfUses = ReuseSmartScratch(ref arrayScratch.Ints, 2, 32);
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;

                int weight = pairHotWeight[i];
                VU1.VU_ICacheEntry cp = d[i];
                for (int r = 0; r < 4; r++)
                {
                    uint desc = r == 0 ? cp.FmacRead0 : r == 1 ? cp.FmacRead1 : r == 2 ? cp.FmacRead2 : cp.FmacRead3;
                    if ((desc & 0x200u) == 0)
                        continue;
                    int reg = (int)(desc & 0x1Fu);
                    vfScore[reg] += 3 * weight;
                    vfUses[reg] += weight;
                }

                int upperWrite = UpperTarget(in cp);
                if (upperWrite != 0 && cp.U_DEST != 0)
                {
                    vfScore[upperWrite] += (cp.U_DEST == 15 ? 3 : 7) * weight;
                    vfUses[upperWrite] += weight;
                }

                if (!cp.I_BIT)
                {
                    int lowerWrite = LowerTarget(in cp);
                    bool suppressLower = upperWrite != 0 && upperWrite == lowerWrite;
                    bool discardLower =
                        (suppressLower && !LowerHasNonVectorSideEffect(cp.LowerIndex)) ||
                        (cp.UpperIndex == U.ASM_UPPER_CLIP && LowerWritesClip(cp.LowerIndex));
                    if (!discardLower && !suppressLower && lowerWrite != 0 && cp.L_DEST != 0)
                    {
                        vfScore[lowerWrite] += (cp.L_DEST == 15 ? 3 : 7) * weight;
                        vfUses[lowerWrite] += weight;
                    }
                }
            }
            // ---- one hot VI in RDI ------------------------------------------------
            // SmartVU never dereferences Reg.Cache/RDI. Keep the most frequently READ VI
            // there for this program. This is intentionally write-through: a write still
            // updates architectural VI memory and also refreshes RDI when it is the cached
            // register, so no materialization protocol is added.
            int[] viScore = ReuseSmartScratch(ref arrayScratch.Ints, 3, 16);
            void ScoreVi(int reg, int weight)
            {
                if (reg > 0 && reg < 16)
                    viScore[reg] += weight;
            }
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i] || d[i].I_BIT)
                    continue;
                VU1.VU_ICacheEntry cp = d[i];
                int w = pairHotWeight[i];
                int op = cp.LowerIndex;

                if (op is L.ASM_LOWER_IADDI or L.ASM_LOWER_IADDIU or L.ASM_LOWER_ISUBIU)
                    ScoreVi(cp.L_IS, w);
                else if (op is L.ASM_LOWER_IADD or L.ASM_LOWER_ISUB or L.ASM_LOWER_IAND or L.ASM_LOWER_IOR)
                {
                    ScoreVi(cp.L_IS, w); ScoreVi(cp.L_IT, w);
                }
                else if (op == L.ASM_LOWER_MFIR || op == L.ASM_LOWER_XGKICK ||
                         op is L.ASM_LOWER_JR or L.ASM_LOWER_JALR ||
                         op is L.ASM_LOWER_IBGEZ or L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ)
                    ScoreVi(cp.L_IS, w);
                else if (op is L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE)
                {
                    ScoreVi(cp.L_IS, w); ScoreVi(cp.L_IT, w);
                }
                else if (op is L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR or
                               L.ASM_LOWER_LQ or L.ASM_LOWER_LQD or L.ASM_LOWER_LQI)
                    ScoreVi(cp.L_IS, w);
                else if (op is L.ASM_LOWER_ISW or L.ASM_LOWER_ISWR)
                {
                    ScoreVi(cp.L_IS, w); ScoreVi(cp.L_IT, w);
                }
                else if (op is L.ASM_LOWER_SQ or L.ASM_LOWER_SQD or L.ASM_LOWER_SQI)
                    ScoreVi(cp.L_IT, w);
                else if (op is >= L.ASM_LOWER_FMAND and <= L.ASM_LOWER_FMOR)
                    ScoreVi(cp.L_IS, w);
            }
            _smartViCache = -1;
            for (int r = 1; r < 16; r++)
                if (viScore[r] != 0 && (_smartViCache < 0 || viScore[r] > viScore[_smartViCache]))
                    _smartViCache = r;
            SetViCache(_smartViCache);

            for (int r = 0; r < 32; r++)
                _smartVfCache[r] = -1;
            List<int> cachedVf = collections.CachedVf;
            for (int k = 0; k < SmartCacheXmmCount; k++)
            {
                int best = -1;
                for (int r = 0; r < 32; r++)
                    if (_smartVfCache[r] < 0 && vfUses[r] >= 2 && vfScore[r] != 0 &&
                        (best < 0 || vfScore[r] > vfScore[best]))
                        best = r;
                if (best < 0)
                    break;
                _smartVfCache[best] = SmartCacheFirstXmm + k;
                cachedVf.Add(best);
            }

            // The cached registers' home slots, in XMM order, for every flush. Unused
            // registers flush into a dummy. Allocated once per compiled program.
            long cacheMapAddress = 0;
            if (cachedVf.Count != 0)
            {
                ulong* cacheMap = (ulong*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(SmartCacheXmmCount * 8));
                for (int k = 0; k < SmartCacheXmmCount; k++)
                    cacheMap[k] = (ulong)&_vu.runState->SmartCacheDummy;
                for (int k = 0; k < cachedVf.Count; k++)
                    cacheMap[_smartVfCache[cachedVf[k]] - SmartCacheFirstXmm] =
                        (ulong)((byte*)_vu.v1registers + Vu.Base + Vu.VF + cachedVf[k] * 16);
                cacheMapAddress = (long)cacheMap;
            }

            // ---- FMAC pipe: carried by the compiler, gated at run time ---------------
            // Every pair is emitted twice. The FAST copy is compiled under one exact FMAC
            // pipe (stages 0..2 -- stage 3 is readable and never stalls anything): its stall
            // is a constant folded into its cycle cost, and it never loads, scans or shifts
            // the run-time pipe. The LIVE copy is the gate: it scans and shifts the run-time
            // pipe, and before each live pair the run-time pipe is compared with that pair's
            // fast pipe -- equal, and execution drops straight into the fast copy.
            //
            // Into the live copy: every generic entry (dispatch, resumes), a fast edge whose
            // out-pipe is not the target's fast pipe, a Q/P wait that really waited, and a
            // static stall that would reach SmartEvent (the live copy takes it cycle by
            // cycle). Fast code writes the run-time pipe only on its way out.
            //
            // The pipe a fast copy assumes is the out-pipe of its hottest way in (a loop's
            // back edge beats its preamble), iterated to a fixed point. Every choice is
            // correct; a poor one only sends that edge through the live copy.
            uint[] fIn0 = ReuseSmartScratch(ref arrayScratch.Uints, 1, PairCount), fIn1 = ReuseSmartScratch(ref arrayScratch.Uints, 2, PairCount), fIn2 = ReuseSmartScratch(ref arrayScratch.Uints, 3, PairCount);
            uint[] fMid0 = ReuseSmartScratch(ref arrayScratch.Uints, 4, PairCount), fMid1 = ReuseSmartScratch(ref arrayScratch.Uints, 5, PairCount), fMid2 = ReuseSmartScratch(ref arrayScratch.Uints, 6, PairCount);
            uint[] fOut0 = ReuseSmartScratch(ref arrayScratch.Uints, 7, PairCount), fOut1 = ReuseSmartScratch(ref arrayScratch.Uints, 8, PairCount), fOut2 = ReuseSmartScratch(ref arrayScratch.Uints, 9, PairCount);
            int[] fStall = ReuseSmartScratch(ref arrayScratch.Ints, 4, PairCount);
            bool[] fHas = ReuseSmartScratch(ref arrayScratch.Bools, 10, PairCount);
            int[] landHead = ReuseSmartScratch(ref arrayScratch.Ints, 5, PairCount);       // delay pairs whose branch lands here (linked)
            int[] landNext = ReuseSmartScratch(ref arrayScratch.Ints, 6, PairCount);
            for (int i = 0; i < PairCount; i++) { landHead[i] = -1; landNext[i] = -1; }
            for (int b = 0; b < PairCount; b++)
            {
                int t = staticTarget[b];
                int dp = b + 1;
                if (!inProgram[b] || !isBranch[b] || t < 0 || dp >= PairCount || !inProgram[dp] || !inProgram[t])
                    continue;
                landNext[dp] = landHead[t];
                landHead[t] = dp;
            }
            for (int round = 0; round < 8; round++)
            {
                bool fChanged = false;
                for (int j = 0; j < PairCount; j++)
                {
                    if (!inProgram[j])
                        continue;

                    // The hottest way in that already has an out-pipe. Fallthrough from a
                    // delay pair of an unconditional branch or from the pair after an E-bit
                    // pair never happens.
                    int best = -1;
                    if (j > 0 && inProgram[j - 1] && fHas[j - 1] &&
                        !(j > 1 && inProgram[j - 2] && ((isBranch[j - 2] && isUnconditional[j - 2]) || d[j - 2].E_BIT)))
                        best = j - 1;
                    for (int k = landHead[j]; k >= 0; k = landNext[k])
                        if (fHas[k] && (best < 0 || pairHotWeight[k] > pairHotWeight[best] ||
                                        (pairHotWeight[k] == pairHotWeight[best] && k > best)))
                            best = k;
                    uint a0 = best >= 0 ? fOut0[best] : 0u;
                    uint a1 = best >= 0 ? fOut1[best] : 0u;
                    uint a2 = best >= 0 ? fOut2[best] : 0u;
                    if (fHas[j] && a0 == fIn0[j] && a1 == fIn1[j] && a2 == fIn2[j])
                        continue;

                    // The stall, exactly as the live scan finds it: the youngest stage
                    // holding a producer of any lane this pair reads.
                    VU1.VU_ICacheEntry pj = d[j];
                    int s = 0;
                    for (int stage = 0; stage < 3 && s == 0; stage++)
                    {
                        uint w = stage == 0 ? a0 : stage == 1 ? a1 : a2;
                        for (int half = 0; half < 2 && s == 0; half++)
                        {
                            uint pd = (half == 0 ? w : w >> 16) & 0x3FFu;
                            if ((pd & 0x200u) == 0)
                                continue;
                            for (int r = 0; r < 4; r++)
                            {
                                uint rd = r == 0 ? pj.FmacRead0 : r == 1 ? pj.FmacRead1 : r == 2 ? pj.FmacRead2 : pj.FmacRead3;
                                if ((rd & 0x200u) != 0 && (rd & 0x1Fu) == (pd & 0x1Fu) && (rd & pd & 0x1E0u) != 0)
                                {
                                    s = 3 - stage;
                                    break;
                                }
                            }
                        }
                    }
                    uint m0 = a0, m1 = a1, m2 = a2;
                    for (int c = 0; c < s; c++) { m2 = m1; m1 = m0; m0 = 0; }

                    fIn0[j] = a0; fIn1[j] = a1; fIn2[j] = a2;
                    fMid0[j] = m0; fMid1[j] = m1; fMid2[j] = m2;
                    // A Q/P wait is taken as zero here; one that waited goes live.
                    fOut0[j] = producerWord[j]; fOut1[j] = m0; fOut2[j] = m1;
                    fStall[j] = s;
                    fHas[j] = true;
                    fChanged = true;
                }
                if (!fChanged)
                    break;
            }

            // ---- compile-time flag reads -------------------------------------------
            // A CLIP or MAC read sees the newest producer whose result is at least four
            // cycles old. Walking back from the reader through straight-line code -- no pair
            // on the way that anything else jumps into, no variable-length stall (DIV/SQRT/
            // RSQRT/EFU/WAITQ/WAITP), no FSSET, no stop -- and proving no FMAC interlocks
            // on that path gives every producer's exact age. That producer stores its
            // word to a latch slot (slot = pair & 7) and the read becomes one load. Anything
            // else keeps the run-time scan.
            int[] flagReadSource = new int[PairCount];
            int[] flagReadProducer = ReuseSmartScratch(ref arrayScratch.Ints, 7, PairCount);
            int[] upperLatch = new int[PairCount];
            int[] lowerLatch = new int[PairCount];
            for (int i = 0; i < PairCount; i++) { flagReadSource[i] = -1; upperLatch[i] = -1; lowerLatch[i] = -1; }
            for (int r = 0; r < PairCount; r++)
            {
                if (!inProgram[r] || d[r].I_BIT)
                    continue;
                int rop = d[r].LowerIndex;
                bool readsClip = rop is L.ASM_LOWER_FCAND or L.ASM_LOWER_FCEQ or L.ASM_LOWER_FCGET or L.ASM_LOWER_FCOR;
                bool readsMac = rop is L.ASM_LOWER_FMAND or L.ASM_LOWER_FMEQ or L.ASM_LOWER_FMOR;
                if (!readsClip && !readsMac)
                    continue;

                int age = 0;              // cycles from the pair at k to the reader's issue
                int k = r;
                int found = -1;
                bool upperFound = true;
                for (int steps = 0; steps < 32; steps++)
                {
                    // Step from k to the pair before it.
                    if (root[k] || k == 0)
                        break;
                    int prev = k - 1;
                    if (!inProgram[prev])
                        break;
                    // Fast-body stalls are not a proof: a live entry/resume can carry
                    // another pipeline history. Only bind a latch when the preceding
                    // three issued pairs rule out any FMAC stall at this step.
                    ref VU1.VU_ICacheEntry reader = ref d[k];
                    bool stallFree = true;
                    if ((reader.FmacRead0 | reader.FmacRead1 | reader.FmacRead2 | reader.FmacRead3) != 0)
                    {
                        int cursor = k;
                        for (int back = 0; back < 3; back++)
                        {
                            if (cursor == 0 || root[cursor] || !inProgram[cursor - 1])
                            {
                                stallFree = false;
                                break;
                            }
                            uint writes = producerWord[--cursor];
                            if (DescriptorConflicts(writes & 0xFFFFu, in reader) ||
                                DescriptorConflicts(writes >> 16, in reader))
                            {
                                stallFree = false;
                                break;
                            }
                        }
                    }
                    if (!stallFree)
                        break;
                    age++;
                    k = prev;
                    VU1.VU_ICacheEntry pk = d[k];
                    if (!pk.I_BIT)
                    {
                        int kop = pk.LowerIndex;
                        if (LowerWritesQ(kop) || LowerWritesP(kop) ||
                            kop == L.ASM_LOWER_WAITQ || kop == L.ASM_LOWER_WAITP || kop == L.ASM_LOWER_FSSET)
                            break;
                    }
                    if (pk.E_BIT || pk.T_BIT || pk.D_BIT)
                        break;

                    bool upperProduces = readsClip
                        ? pk.UpperIndex == U.ASM_UPPER_CLIP
                        : flagProducer[k] && visibleMacStatus[k];
                    bool lowerProduces = readsClip && !pk.I_BIT && pk.LowerIndex == L.ASM_LOWER_FCSET &&
                        pk.UpperIndex != U.ASM_UPPER_CLIP;
                    if (!upperProduces && !lowerProduces)
                        continue;
                    if (age < 4)
                        continue;          // still in flight when the reader looks
                    found = k;
                    upperFound = upperProduces;
                    break;
                }
                if (found < 0)
                    continue;

                // The latch must not be rewritten between producer and reader by another
                // latching producer on the same slot.
                bool clash = false;
                for (int q = found + 1; q < r && !clash; q++)
                    if ((q & 7) == (found & 7) && (upperLatch[q] >= 0 || lowerLatch[q] >= 0))
                        clash = true;
                if (clash)
                    continue;

                if (upperFound) upperLatch[found] = found & 7;
                else lowerLatch[found] = found & 7;
                flagReadSource[r] = found & 7;
                flagReadProducer[r] = found;
            }
            // A producer made latching by a later reader can land between an earlier
            // reader and its producer on the same slot: re-check against the final set.
            for (int r = 0; r < PairCount; r++)
            {
                if (flagReadSource[r] < 0)
                    continue;
                int src = flagReadProducer[r];
                for (int q = src + 1; q < r; q++)
                    if ((q & 7) == (src & 7) && (upperLatch[q] >= 0 || lowerLatch[q] >= 0))
                    {
                        flagReadSource[r] = -1;
                        break;
                    }
            }

            // ---- which producers the run-time flag pipe still needs ------------------
            // A producer whose only observers are reads resolved to its latch never has to
            // reach the four-deep pipe. The pipe is still what unresolved reads, FSSET, an
            // exit (the next program) and unknown control flow see, so the same backward
            // fixpoint as the MAC/STATUS liveness runs again with only those as observers:
            // kind 0 MAC/STATUS, kind 1 CLIP. Superseders are the producers that still
            // publish, from the same three-pass scheme, and all of them are kept publishing.
            bool[] macRing = new bool[PairCount];
            bool[] clipRing = new bool[PairCount];
            {
                bool[] ringReader = ReuseSmartScratch(ref arrayScratch.Bools, 11, PairCount);
                bool[] ringCandidate = ReuseSmartScratch(ref arrayScratch.Bools, 12, PairCount);
                bool[] ringSuperseders = ReuseSmartScratch(ref arrayScratch.Bools, 13, PairCount);
                bool[] ringPass = ReuseSmartScratch(ref arrayScratch.Bools, 14, PairCount);
                bool[] ringObs = ReuseSmartScratch(ref arrayScratch.Bools, 15, PairCount * 15);
                for (int ringKind = 0; ringKind < 2; ringKind++)
                {
                    bool[] ringResult = ringKind == 0 ? macRing : clipRing;
                    for (int i = 0; i < PairCount; i++)
                    {
                        bool unresolved = flagReadSource[i] < 0;
                        if (ringKind == 0)
                        {
                            ringCandidate[i] = inProgram[i] && visibleMacStatus[i];
                            // MAC reads may be resolved; STATUS reads and FSSET never are.
                            bool macRead = !d[i].I_BIT && d[i].LowerIndex is
                                L.ASM_LOWER_FMAND or L.ASM_LOWER_FMEQ or L.ASM_LOWER_FMOR;
                            ringReader[i] = flagReader[i] && (!macRead || unresolved);
                        }
                        else
                        {
                            ringCandidate[i] = inProgram[i] && (d[i].UpperIndex == U.ASM_UPPER_CLIP ||
                                (!d[i].I_BIT && d[i].LowerIndex == L.ASM_LOWER_FCSET));
                            ringReader[i] = !d[i].I_BIT && unresolved && d[i].LowerIndex is
                                L.ASM_LOWER_FCAND or L.ASM_LOWER_FCEQ or L.ASM_LOWER_FCGET or L.ASM_LOWER_FCOR;
                        }
                        ringSuperseders[i] = ringCandidate[i];
                    }
                    for (int pass = 0; pass < 3; pass++)
                    {
                        System.Array.Clear(ringObs);
                        bool changed = true;
                        while (changed)
                        {
                            changed = false;
                            for (int j = PairCount - 1; j >= 0; j--)
                            {
                                if (!inProgram[j])
                                    continue;
                                for (int kind = 0; kind < 3; kind++)
                                {
                                    for (int a = -1; a < 4; a++)
                                    {
                                        int idx = (j * 3 + kind) * 5 + (a + 1);
                                        if (ringObs[idx])
                                            continue;
                                        bool value;
                                        int age = ringSuperseders[j] && a < 0 ? 0 : a;
                                        int next = age < 0 ? -1 : age + 1;
                                        if (ringReader[j])
                                            value = true;
                                        else if (kind == 2)
                                            value = age < 0;
                                        else if (next >= 4)
                                            value = false;
                                        else if (kind == 1)
                                        {
                                            int b = (j - 1) & PairIndexMask;
                                            int op = d[b].LowerIndex;
                                            int t = staticTarget[b];
                                            if (op is L.ASM_LOWER_JR or L.ASM_LOWER_JALR || t < 0 || isBranch[j] ||
                                                d[j].E_BIT || d[j].T_BIT || d[j].D_BIT)
                                                value = true;
                                            else
                                            {
                                                value = !inProgram[t] || ringObs[(t * 3) * 5 + (next + 1)];
                                                if (!value && !isUnconditional[b])
                                                {
                                                    int f = (b + 2) & PairIndexMask;
                                                    value = !inProgram[f] || ringObs[(f * 3) * 5 + (next + 1)];
                                                }
                                            }
                                        }
                                        else
                                        {
                                            int n = (j + 1) & PairIndexMask;
                                            int nKind = d[j].E_BIT || d[j].T_BIT || d[j].D_BIT ? 2 : isBranch[j] ? 1 : 0;
                                            value = !inProgram[n] || ringObs[(n * 3 + nKind) * 5 + (next + 1)];
                                        }
                                        if (value)
                                        {
                                            ringObs[idx] = true;
                                            changed = true;
                                        }
                                    }
                                }
                            }
                        }

                        for (int i = 0; i < PairCount; i++)
                        {
                            ringPass[i] = false;
                            if (!ringCandidate[i])
                                continue;
                            int n = (i + 1) & PairIndexMask;
                            int nKind = d[i].E_BIT || d[i].T_BIT || d[i].D_BIT ? 2 : isBranch[i] ? 1 : 0;
                            ringPass[i] = !inProgram[n] || ringObs[(n * 3 + nKind) * 5];
                        }
                        if (pass < 2)
                            for (int i = 0; i < PairCount; i++)
                                ringSuperseders[i] = ringPass[i];
                    }
                    for (int i = 0; i < PairCount; i++)
                        ringResult[i] = ringPass[i] || (ringSuperseders[i] && ringCandidate[i]);
                }
            }

            // ---- hot pass: every pair in address order -------------------------
            // Pairs whose lower op reads a VI as a branch operand -- the only readers of
            // the VI backup.
            bool[] branchReadsVi = new bool[PairCount];
            for (int i = 0; i < PairCount; i++)
                branchReadsVi[i] = !d[i].I_BIT && d[i].LowerIndex is
                    L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                    L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ or
                    L.ASM_LOWER_JR or L.ASM_LOWER_JALR;
            // The VI each pair backs up (the register its integer / LQD / LQI / SQD / SQI /
            // MTIR write goes to), -1 when it backs none up.
            int[] viBackupReg = new int[PairCount];
            for (int i = 0; i < PairCount; i++)
            {
                viBackupReg[i] = -1;
                if (d[i].I_BIT)
                    continue;
                int reg = d[i].LowerIndex switch
                {
                    L.ASM_LOWER_IADD or L.ASM_LOWER_ISUB or L.ASM_LOWER_IAND or L.ASM_LOWER_IOR => d[i].L_ID,
                    L.ASM_LOWER_IADDI or L.ASM_LOWER_IADDIU or L.ASM_LOWER_ISUBIU or L.ASM_LOWER_MTIR => d[i].L_IT,
                    L.ASM_LOWER_LQI or L.ASM_LOWER_LQD => d[i].L_IS,
                    L.ASM_LOWER_SQI or L.ASM_LOWER_SQD => d[i].L_IT,
                    _ => 0,
                };
                if (reg != 0)
                    viBackupReg[i] = reg;
            }
            // Where a straight line has to start fresh (budget charged, bias zero): program
            // entries and static branch targets. Anything else jumping into the middle of a
            // line goes through a stub that credits back the part it skipped (biasAt).
            bool[] lineStart = ReuseSmartScratch(ref arrayScratch.Bools, 16, PairCount);
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                if (root[i])
                    lineStart[i] = true;
                if (isBranch[i] && staticTarget[i] >= 0)
                    lineStart[staticTarget[i]] = true;
            }
            int[] biasAt = ReuseSmartScratch(ref arrayScratch.Ints, 8, PairCount);
            int lineBias = 0;
            _smartCycleBias = 0;

            _smartEmit = true;
            X64Emitter x = AcquireCompileEmitter();
            // Code positions: codePos[pair] is the fast copy, codePos[PairCount + pair] the
            // live copy through its gate, codePos[2 * PairCount + pair] the live copy past
            // its gate. Per-copy patch arrays are [mode * PairCount + pair], 0 fast, 1 live.
            int[] postKick = ReuseSmartScratch(ref arrayScratch.Ints, 9, 2 * PairCount);
            int[] codePos = ReuseSmartScratch(ref arrayScratch.Ints, 10, 3 * PairCount);
            int[] takenPatch = ReuseSmartScratch(ref arrayScratch.Ints, 11, 2 * PairCount);
            int[] xgkickPatch = ReuseSmartScratch(ref arrayScratch.Ints, 12, 2 * PairCount);
            int[] interruptPatch = ReuseSmartScratch(ref arrayScratch.Ints, 13, 2 * PairCount);
            int[] stopPatch = ReuseSmartScratch(ref arrayScratch.Ints, 14, 2 * PairCount);
            int[] exitPatch = ReuseSmartScratch(ref arrayScratch.Ints, 15, 2 * PairCount);
            // A generic pair is allowed to under-run an invocation, but it must never
            // issue when its complete pre-issue stall + issue cycle cannot fit before
            // SmartLimit.  These two cold edges leave at the current pair without
            // touching architectural state; the next scheduler call retries it with the
            // accumulated EE->VU debt.
            int[] preIssueBudgetPatch = ReuseSmartScratch(ref arrayScratch.Ints, 16, 2 * PairCount);
            int[] preIssueInterlockPatch = ReuseSmartScratch(ref arrayScratch.Ints, 17, 2 * PairCount);
            List<int>[] fmacEventPatch = _smartFmacPatchScratch;
            if (fmacEventPatch == null)
                _smartFmacPatchScratch = fmacEventPatch = new List<int>[2 * PairCount];
            // Fast copy only: its static stall would reach SmartEvent, or its Q/P wait
            // really waited. Both continue in the live copy (livePostWait: past the wait).
            int[] stallLivePatch = ReuseSmartScratch(ref arrayScratch.Ints, 18, PairCount);
            int[] waitedPatch = ReuseSmartScratch(ref arrayScratch.Ints, 19, PairCount);
            int[] livePostWait = ReuseSmartScratch(ref arrayScratch.Ints, 20, PairCount);
            List<int> jumpPos = collections.JumpPos;     // rel32 to a pair's code, resolved at the end
            List<int> jumpPair = collections.JumpPair;    // a codePos index for kinds 0/1, a pair for 2
            List<int> jumpKind = collections.JumpKind;    // 0 = code, 1 = "no branch in flight" entry, 2 = generic entry
            List<int> immPos = collections.ImmPos;      // imm64 resume addresses, resolved after allocation
            List<int> immPair = collections.ImmPair;     // a codePos index for kinds 0/1/5, a pair for 2/3
            List<int> immKind = collections.ImmKind;     // 0 = code, 1 = no-branch entry, 2 = generic entry, 3 = to-dispatch stub
            int unsupported = 0;

            for (int v = 0; v < 3 * PairCount; v++)
                codePos[v] = -1;
            for (int v = 0; v < 2 * PairCount; v++)
            {
                takenPatch[v] = -1;
                xgkickPatch[v] = -1;
                interruptPatch[v] = -1;
                stopPatch[v] = -1;
                exitPatch[v] = -1;
                preIssueBudgetPatch[v] = -1;
                preIssueInterlockPatch[v] = -1;
                if (fmacEventPatch[v] == null)
                    fmacEventPatch[v] = new List<int>(16);
                else
                    fmacEventPatch[v].Clear();
            }
            for (int i = 0; i < PairCount; i++)
            {
                stallLivePatch[i] = -1;
                waitedPatch[i] = -1;
                livePostWait[i] = -1;
            }

            for (int mode = 0; mode < 2; mode++)
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;

                bool live = mode == 1;
                int v = mode * PairCount + i;
                VU1.VU_ICacheEntry p = d[i];
                if (live)
                {
                    // The gate: the run-time pipe is the one the fast copy was compiled
                    // under, so carry on in fast code.
                    codePos[PairCount + i] = x.Position;
                    x.MovReg64Imm64(RAX, unchecked((long)(((ulong)fIn1[i] << 32) | fIn0[i])));
                    x.Cmp64(RAX, Reg.Vu, Vu.FmacPipe);
                    int gateMiss = x.JnzRel32Placeholder();
                    x.MovReg32Imm32(RAX, unchecked((int)fIn2[i]));
                    x.Cmp32(RAX, Reg.Vu, Vu.FmacPipe + 8);
                    x.PatchRel32(x.JzRel32Placeholder(), codePos[i]);
                    x.PatchRel32(gateMiss, x.Position);
                }
                codePos[(live ? 2 * PairCount : 0) + i] = x.Position;
                _smartPipeLive = live;
                biasAt[i] = lineBias;
                _smartCycleBias = lineBias;
                bool delayPair = i > 0 && inProgram[i - 1] && isBranch[i - 1];
                bool nextLaidOut = i + 1 < PairCount && inProgram[i + 1];

                // Per-half missing emitters are handled inside EmitSmartPair as native NOPs.
                // This fallback should therefore be unreachable; never terminate the VU program
                // merely because an emitter is absent.

                _smartClampedVf = clampIn[i];
                // The pair(s) executing next: after a delay pair, the branch's target and,
                // when it is conditional, the pair after the delay pair; otherwise i + 1.
                if (i > 0 && isBranch[i - 1])
                {
                    int backupBranch = i - 1;
                    int backupTarget = staticTarget[backupBranch];
                    _smartSkipViBackup = backupTarget >= 0 && !branchReadsVi[backupTarget] &&
                        (isUnconditional[backupBranch] || !branchReadsVi[(backupBranch + 2) & PairIndexMask]);
                }
                else
                {
                    _smartSkipViBackup = !branchReadsVi[(i + 1) & PairIndexMask];
                }
                // A branch nothing jumps into is only ever reached from the pair before it.
                _smartBranchBackupReg = root[i] || i == 0 || !inProgram[i - 1] ? -2 : viBackupReg[i - 1];
                _smartUpperLatch = upperLatch[i];
                _smartLowerLatch = lowerLatch[i];
                _smartFlagReadSlot = flagReadSource[i];
                _smartStickyOnly = stickyOnly[i];
                _smartSkipFlagRing = needsMacStatus[i] && !macRing[i];
                _smartSkipClipRing = (d[i].UpperIndex == U.ASM_UPPER_CLIP ||
                    (!d[i].I_BIT && d[i].LowerIndex == L.ASM_LOWER_FCSET)) && !clipRing[i];

                int lowerOp = p.I_BIT ? -1 : p.LowerIndex;
                bool qInterlock = !p.I_BIT && (LowerWritesQ(lowerOp) || lowerOp == L.ASM_LOWER_WAITQ);
                bool pInterlock = !p.I_BIT && (LowerWritesP(lowerOp) || lowerOp == L.ASM_LOWER_WAITP);
                bool dynamicInterlock = qInterlock || pInterlock;

                // The live copy scans the run-time pipe. The fast copy's stall is the
                // constant its compile-time pipe gives; if the whole stall would reach
                // SmartEvent, the live copy takes it cycle by cycle instead.
                if (live)
                    EmitSmartFmacInterlock(x, in p, fmacEventPatch[v]);
                else if (fStall[i] != 0)
                {
                    x.Cmp64Imm(R10, fStall[i]);
                    stallLivePatch[i] = x.JleRel32Placeholder();
                }
                int staticStall = live ? 0 : fStall[i];

                // Q/P waits are runtime-variable, so the FMAC stall is charged first and
                // only this pair's single issue cycle is reserved here.
                if (dynamicInterlock)
                {
                    if (staticStall != 0)
                        x.Add64Imm(R10, -staticStall);
                    staticStall = 0;

                    // Both pipes idle -- the usual case, the previous DIV/EFU result long
                    // published: there is no wait and nothing to age, only the age clock
                    // moves to now (this pair arms its countdown relative to it). No routine
                    // call, no budget probe: R10 > 0 already means the issue cycle fits.
                    x.Mov32(RAX, Reg.State, St.QBusy);
                    x.Or32(RAX, Reg.State, St.PBusy);
                    int pipesBusy = x.JnzRel32Placeholder();
                    x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                    x.Sub64RegReg(RAX, R10);
                    x.MovMem64(Reg.State, St.SmartAgeCycle, RAX);
                    int pipesIdleDone = x.JmpRel32Placeholder();
                    x.PatchRel32(pipesBusy, x.Position);

                    x.Mov64(RDX, Reg.State, St.SmartLimit);
                    x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                    x.Sub64RegReg(RAX, R10);
                    x.Sub64RegReg(RDX, RAX);
                    x.Cmp64Imm(RDX, 1);
                    preIssueBudgetPatch[v] = x.JbRel32Placeholder();
                    x.Add64Imm(RDX, -1);
                    x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                    x.Sub64RegReg(RCX, R10);
                    EmitCallRoutine(x, qInterlock ? SmartWaitQSlot : SmartWaitPSlot);
                    x.Cmp64Imm(RAX, -1);
                    preIssueInterlockPatch[v] = x.JeRel32Placeholder();

                    if (live)
                    {
                        // SmartWaitQ/P ages Q/P by RAX cycles in one helper call. Those are
                        // real VU cycles too: age the run-time FMAC pipe by the same amount.
                        EmitSmartAgeFmacByWaitInRax(x);
                        x.Sub64RegReg(R10, RAX);
                        livePostWait[i] = x.Position;
                    }
                    else
                    {
                        // No wait: the compile-time pipe still holds. A wait goes live.
                        x.Test64RegReg(RAX, RAX);
                        waitedPatch[i] = x.JnzRel32Placeholder();
                    }
                    x.PatchRel32(pipesIdleDone, x.Position);
                }

                // A BAL/JALR parked in this delay pair links to the landing branch's
                // target + 1: known here for a static landing branch, which never spills it.
                _smartParkedOuterTarget = delayPair && isBranch[i] ? staticTarget[i - 1] : -1;
                int cost = EmitSmartPair(x, in p, i, staticStall, needsMacStatus[i],
                    delayPair && isBranch[i], dynamicInterlock);
                if (cost < 0)
                {
                    if (lineBias != 0)
                        x.Add64Imm(R10, -lineBias);
                    lineBias = 0;
                    unsupported++;
                    ConsoleOutput.PrintLine(ConsoleColor.Red,
                        $"[smartVU1] pair 0x{i * 8:X4} emitter refused: upper={p.UpperIndex} lower={p.LowerIndex}");
                    x.MovMem32Imm32(Reg.Vu, Vu.Position, i * 2);
                    EmitSmartNow(x);
                    EmitCallRoutine(x, SmartMaterializeSlot);
                    EmitJumpToRoutine(x, Routine.FinishProgram);
                    continue;
                }

                // ---- retire --------------------------------------------------------
                // R10 is an architectural synchronization/event budget.  Do not batch
                // multiple issued pairs behind one debt test: doing so allowed a generic
                // cyclic body to retire the rest of its straight-line chunk after the
                // requested SyncToEE budget had already been consumed (for example
                // Sync(481)->Ran=488 and Sync(27)->Ran=42).
                //
                // Charge and test through the existing normal retire path after EVERY
                // issued pair.  This does not add a new exit/resume ABI: branch-delay,
                // XGKICK, E/T/D and cached-register continuation all keep using the same
                // already-established event path below.
                lineBias += cost;
                bool isKick = !p.I_BIT && p.LowerIndex == L.ASM_LOWER_XGKICK;
                bool lineEnds = true;
                x.Add64Imm(R10, -lineBias);
                lineBias = 0;
                bool flagsLost = false;
                if (delayPair)
                {
                    // A single-entry unconditional delay pair always takes its branch.
                    // A root can also be entered without executing that branch; its
                    // entry stub clears ScratchBranch, which retirement must honor.
                    if (isUnconditional[i - 1] && !root[i])
                        takenPatch[v] = x.JmpRel32Placeholder();
                    else
                    {
                        x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                        takenPatch[v] = x.JnzRel32Placeholder();
                        flagsLost = true;
                    }
                }
                // A branch issued in a delay pair whose branch did not land is an
                // ordinary branch for the pair after it.
                if (delayPair && isBranch[i])
                {
                    x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchParked);
                    x.MovMem32(X64Reg.RSP, Reg.ScratchBranch, RAX);
                    x.Mov32(RAX, X64Reg.RSP, Reg.ScratchParkedTarget);
                    x.MovMem32(X64Reg.RSP, Reg.ScratchTarget, RAX);
                }
                if (!p.I_BIT && p.LowerIndex == L.ASM_LOWER_XGKICK)
                {
                    x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                    xgkickPatch[v] = x.JnzRel32Placeholder();
                    flagsLost = true;
                    // The hand-off comes back here: the rest of this pair's retire --
                    // T/D, the E-bit stop, the budget -- still has to run.
                    postKick[v] = x.Position;
                }
                if (p.T_BIT || p.D_BIT)
                {
                    x.Mov32(RAX, Reg.Vu, Vu.FBRST);
                    x.Test32Imm(RAX, p.T_BIT ? 0x800 : 0x400);
                    interruptPatch[v] = x.JnzRel32Placeholder();
                    flagsLost = true;
                }
                if (stopCheck[i])
                {
                    x.CmpMem32Imm8(Reg.State, St.EndsAfterPair, 0);
                    stopPatch[v] = x.JnzRel32Placeholder();
                    flagsLost = true;
                }
                if (flagsLost)
                    x.Test64RegReg(R10, R10);
                exitPatch[v] = x.JleRel32Placeholder();

                if (!nextLaidOut)
                {
                    if (!live)
                    {
                        EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                    }
                    x.MovMem32Imm32(Reg.Vu, Vu.Position, ((i + 1) & PairIndexMask) * 2);
                    EmitJumpToRoutine(x, SmartToDispatchSlot);
                }
                else if (!live && (fOut0[i] != fIn0[i + 1] || fOut1[i] != fIn1[i + 1] || fOut2[i] != fIn2[i + 1]))
                {
                    // This pipe is not the one the next fast copy assumes: hand it to the
                    // run-time pipe and carry on in the next pair's live copy.
                    EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                    jumpPos.Add(x.JmpRel32Placeholder()); jumpPair.Add(2 * PairCount + i + 1); jumpKind.Add(0);
                }
            }
            _smartPipeLive = true;

            // ---- cold pass --------------------------------------------------------
            // Pairs emitted from here on (parked-branch variants) keep every VI backup and
            // check it live.
            _smartSkipViBackup = false;
            _smartBranchBackupReg = -2;
            _smartFlagReadSlot = -1;
            _smartSkipFlagRing = false;
            _smartSkipClipRing = false;
            _smartStickyOnly = false;
            _smartCycleBias = 0;
            int[] noBranchEntry = ReuseSmartScratch(ref arrayScratch.Ints, 21, 3 * PairCount);   // indexed like codePos
            int[] genericEntry = ReuseSmartScratch(ref arrayScratch.Ints, 22, PairCount);
            int[] toDispatchStub = ReuseSmartScratch(ref arrayScratch.Ints, 23, PairCount);
            // In-image JR/JALR landing: per published entry pair, a stub that enters the
            // pair with the program's registers already live; jrTableImm are the imm64s
            // that receive the address of the image's pair -> stub table.
            int[] jrLanding = ReuseSmartScratch(ref arrayScratch.Ints, 24, PairCount);
            List<int> jrTableImm = collections.JrTableImm;
            int parkedWarnings = 0;
            for (int v = 0; v < 3 * PairCount; v++)
                noBranchEntry[v] = -1;
            for (int i = 0; i < PairCount; i++)
            {
                genericEntry[i] = -1;
                toDispatchStub[i] = -1;
                jrLanding[i] = -1;
            }
            for (int mode = 0; mode < 2; mode++)
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;

                bool live = mode == 1;
                int v = mode * PairCount + i;
                VU1.VU_ICacheEntry p = d[i];
                bool delayPair = i > 0 && inProgram[i - 1] && isBranch[i - 1];
                int next = (i + 1) & PairIndexMask;
                bool nextLaidOut = i + 1 < PairCount && inProgram[i + 1];

                if (!live)
                {
                    // Generic entry: what the table holds. Fills the program's cached VF
                    // registers, takes whatever branch the state says is in flight into the
                    // frame and runs the pair -- through the live copy's gate, since only the
                    // run-time pipe knows what reached this PC.
                    genericEntry[i] = x.Position;
                    for (int k = 0; k < cachedVf.Count; k++)
                        x.MovdquLoad((byte)_smartVfCache[cachedVf[k]], Reg.Vu, Vu.VF + cachedVf[k] * 16);
                    if (_smartViCache >= 0)
                        x.Movsx32FromMem16(Reg.Cache, Reg.Vu, Vu.VI + _smartViCache * 2);
                    x.MovReg64Imm64(RAX, cacheMapAddress);
                    x.MovMem64(Reg.State, St.SmartCacheMap, RAX);
                    x.Mov32(RAX, Reg.State, St.BranchPending);
                    x.MovMem32(X64Reg.RSP, Reg.ScratchBranch, RAX);
                    x.Mov32(RAX, Reg.State, St.BranchTarget);
                    x.MovMem32(X64Reg.RSP, Reg.ScratchTarget, RAX);
                    x.MovMem32Imm32(Reg.State, St.BranchPending, 0);
                    if (biasAt[i] != 0)
                        x.Add64Imm(R10, biasAt[i]);
                    x.PatchRel32(x.JmpRel32Placeholder(), codePos[PairCount + i]);

                    // JR/JALR landing from inside this image: exactly the generic entry for
                    // the pairs the table publishes, minus what is already true in-run -- the
                    // cached VF/VI registers, ACC and this image's cache map are live, and no
                    // branch is in flight (the JR's own delay pair just retired).
                    if (root[i] || i == 0 || !inProgram[i - 1])
                    {
                        jrLanding[i] = x.Position;
                        x.MovMem32Imm32(X64Reg.RSP, Reg.ScratchBranch, 0);
                        if (biasAt[i] != 0)
                            x.Add64Imm(R10, biasAt[i]);
                        x.PatchRel32(x.JmpRel32Placeholder(), codePos[PairCount + i]);
                    }

                    // Entry with no branch in flight: how a delay pair is entered when it is
                    // itself somebody's target. One per copy entry (fast, gate, past gate).
                    if (delayPair)
                    {
                        for (int sel = 0; sel < 3; sel++)
                        {
                            noBranchEntry[sel * PairCount + i] = x.Position;
                            x.MovMem32Imm32(X64Reg.RSP, Reg.ScratchBranch, 0);
                            if (biasAt[i] != 0)
                                x.Add64Imm(R10, biasAt[i]);
                            x.PatchRel32(x.JmpRel32Placeholder(), codePos[sel * PairCount + i]);
                        }
                    }

                    // Continuing somewhere only dispatch can resolve: a pair outside this
                    // image, or a computed branch target. Position is already set.
                    toDispatchStub[i] = x.Position;
                    EmitJumpToRoutine(x, SmartToDispatchSlot);

                    // The fast copy's static stall would reach SmartEvent: hand its pipe to
                    // the run-time pipe and take the stall cycle by cycle in the live copy.
                    if (stallLivePatch[i] >= 0)
                    {
                        x.PatchRel32(stallLivePatch[i], x.Position);
                        EmitStoreFmacPipe(x, fIn0[i], fIn1[i], fIn2[i]);
                        x.PatchRel32(x.JmpRel32Placeholder(), codePos[2 * PairCount + i]);
                    }

                    // The fast copy's Q/P wait really waited (RAX cycles): the pipe after its
                    // static stall, aged by the wait, continues in the live copy past its wait.
                    if (waitedPatch[i] >= 0)
                    {
                        x.PatchRel32(waitedPatch[i], x.Position);
                        EmitStoreFmacPipe(x, fMid0[i], fMid1[i], fMid2[i]);
                        EmitSmartAgeFmacByWaitInRax(x);
                        x.Sub64RegReg(R10, RAX);
                        x.PatchRel32(x.JmpRel32Placeholder(), livePostWait[i]);
                    }
                }

                // Pre-issue budget/interlock refusal.  No part of this pair has run, so
                // leave Position on the same pair and resume through its generic entry on
                // the next invocation.  A branch outcome already latched for this physical
                // delay-pair address must be put back into runtime state because genericEntry
                // consumed it into the frame on the way in.  For an address entered through
                // noBranchEntry ScratchBranch is zero, which correctly preserves "no branch
                // in flight" for a conditional predecessor.
                if (preIssueBudgetPatch[v] >= 0 || preIssueInterlockPatch[v] >= 0)
                {
                    int preIssueLeave = x.Position;
                    if (preIssueBudgetPatch[v] >= 0)
                        x.PatchRel32(preIssueBudgetPatch[v], preIssueLeave);
                    if (preIssueInterlockPatch[v] >= 0)
                        x.PatchRel32(preIssueInterlockPatch[v], preIssueLeave);
                    if (!live)
                    {
                        // The fast copy's static stall is already charged.
                        EmitStoreFmacPipe(x, fMid0[i], fMid1[i], fMid2[i]);
                    }

                    if (delayPair)
                    {
                        // Conditional branch state is exactly the byte latched in the
                        // frame.  For an unconditional physical predecessor, noBranchEntry
                        // can still enter this address as an ordinary target, so do NOT
                        // force BranchPending=1 here; use the frame value for both cases.
                        // The target is the predecessor's own: a static branch never spills
                        // it (ScratchTarget still holds the last JR's), only JR/JALR do.
                        x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchBranch);
                        x.MovMem32(Reg.State, St.BranchPending, RAX);
                        if (staticTarget[i - 1] >= 0)
                            x.MovMem32Imm32(Reg.State, St.BranchTarget, (staticTarget[i - 1] << 3) & 0x3FFF);
                        else
                        {
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                            x.MovMem32(Reg.State, St.BranchTarget, RAX);
                        }
                    }

                    x.MovMem32Imm32(Reg.Vu, Vu.Position, i * 2);
                    x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                    x.MovReg64Imm64(RAX, 0);
                    immPos.Add(x.Position - 8); immPair.Add(i); immKind.Add(2);
                    x.MovMem64(Reg.State, St.SmartResume, RAX);
                    EmitSmartNow(x);
                    EmitCallRoutine(x, SmartMaterializeSlot);
                    x.JmpReg(Reg.Exit);
                }

                // A live FMAC stall reached SmartEvent before this pair issued.  The
                // pipe has already advanced through the consumed stall cycles; leave the
                // pair unissued and resume this same address through its generic entry.
                if (fmacEventPatch[v].Count != 0)
                {
                    int fmacEvent = x.Position;
                    for (int k = 0; k < fmacEventPatch[v].Count; k++)
                        x.PatchRel32(fmacEventPatch[v][k], fmacEvent);

                    if (delayPair)
                    {
                        x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchBranch);
                        x.MovMem32(Reg.State, St.BranchPending, RAX);
                        if (staticTarget[i - 1] >= 0)
                            x.MovMem32Imm32(Reg.State, St.BranchTarget, (staticTarget[i - 1] << 3) & 0x3FFF);
                        else
                        {
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                            x.MovMem32(Reg.State, St.BranchTarget, RAX);
                        }
                    }

                    x.MovMem32Imm32(Reg.Vu, Vu.Position, i * 2);
                    x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                    x.MovReg64Imm64(RAX, 0);
                    immPos.Add(x.Position - 8); immPair.Add(i); immKind.Add(2);
                    x.Xor32RegReg(RDX, RDX);
                    EmitJumpToRoutine(x, SmartEventSlot);
                }

                if (!supported[i] || exitPatch[v] < 0)
                    continue;

                // Where the straight line resumes after this pair.
                int ftKind;
                int ftPair = next;
                if (!nextLaidOut) { ftKind = 3; ftPair = i; }
                else if (isBranch[i]) ftKind = 2;          // the next pair is our delay pair
                else ftKind = 0;
                // The copy carrying on: the live copy goes through the next gate; the fast
                // copy stays fast only when its out-pipe is the next fast copy's pipe. The
                // pipe here is known when compiled, so a resume -- carried on in-run or in a
                // fresh invocation -- jumps straight to that code, never through a gate.
                bool ftFast = !live && nextLaidOut &&
                    fOut0[i] == fIn0[next] && fOut1[i] == fIn1[next] && fOut2[i] == fIn2[next];
                int ftCode = live ? PairCount + next : ftFast ? next : 2 * PairCount + next;

                // A branch pair leaving before its delay pair ran hands the outcome to
                // the state, which the delay pair's generic entry takes back.
                bool saveBranch = isBranch[i];

                // ---- budget / event --------------------------------------------------
                x.PatchRel32(exitPatch[v], x.Position);
                if (!live)
                {
                    EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                }
                if (saveBranch)
                {
                    if (isUnconditional[i])
                        x.MovMem32Imm32(Reg.State, St.BranchPending, 1);
                    else
                    {
                        x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchBranch);
                        x.MovMem32(Reg.State, St.BranchPending, RAX);
                    }

                    int savedTarget = staticTarget[i];
                    if (savedTarget >= 0)
                        x.MovMem32Imm32(Reg.State, St.BranchTarget, (savedTarget << 3) & 0x3FFF);
                    else
                    {
                        x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                        x.MovMem32(Reg.State, St.BranchTarget, RAX);
                    }
                }
                x.MovMem32Imm32(Reg.Vu, Vu.Position, next * 2);
                x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                x.MovReg64Imm64(RAX, 0);
                immPos.Add(x.Position - 8); immPair.Add(ftKind == 0 ? ftCode : ftPair); immKind.Add(ftKind);
                // Carrying on inside the run: straight to the code, cached registers intact.
                // A branch pair's outcome is still in the frame; its stub only drops the
                // copy handed to the state for a leave.
                x.MovReg64Imm64(RDX, 0);
                int carryImm = immPos.Count;
                immPos.Add(x.Position - 8);
                immPair.Add(ftKind == 3 ? ftPair : ftCode);
                immKind.Add(ftKind == 3 ? 3 : ftKind == 2 ? 7 : 5);
                EmitJumpToRoutine(x, SmartEventSlot);
                if (ftKind == 2)
                {
                    immPair[carryImm] = x.Position;
                    x.MovMem32Imm32(Reg.State, St.BranchPending, 0);
                    x.PatchRel32(x.JmpRel32Placeholder(), codePos[ftCode]);
                }

                // ---- XGKICK ---------------------------------------------------------
                if (xgkickPatch[v] >= 0)
                {
                    x.PatchRel32(xgkickPatch[v], x.Position);
                    if (!live)
                    {
                        EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                    }
                    x.MovMem32Imm32(Reg.Vu, Vu.Position, next * 2);
                    x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                    x.MovReg64Imm64(RAX, 0);
                    immPos.Add(x.Position - 8); immPair.Add(postKick[v]); immKind.Add(4);
                    x.MovReg64Imm64(RDX, 0);
                    immPos.Add(x.Position - 8); immPair.Add(postKick[v]); immKind.Add(7);
                    EmitJumpToRoutine(x, SmartXgkickSlot);
                }

                // ---- T / D ----------------------------------------------------------
                if (interruptPatch[v] >= 0)
                {
                    x.PatchRel32(interruptPatch[v], x.Position);
                    if (!live)
                    {
                        EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                    }
                    x.MovMem32Imm32(Reg.State, p.T_BIT ? St.TBitPending : St.DBitPending, 1);
                    x.MovMem32Imm32(Reg.Vu, Vu.Position, next * 2);
                    x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                    EmitSmartNow(x);
                    EmitCallRoutine(x, SmartMaterializeSlot);
                    EmitJumpToRoutine(x, Routine.Interrupt);
                }

                // ---- E-bit stop -------------------------------------------------------
                if (stopPatch[v] >= 0)
                {
                    x.PatchRel32(stopPatch[v], x.Position);
                    if (!live)
                    {
                        EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                    }
                    x.MovMem32Imm32(Reg.Vu, Vu.Position, next * 2);
                    x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                    EmitSmartNow(x);
                    EmitCallRoutine(x, SmartMaterializeSlot);
                    EmitJumpToRoutine(x, Routine.FinishProgram);
                }

                // ---- taken branch: this delay pair's branch lands now -------------------
                if (takenPatch[v] >= 0)
                {
                    x.PatchRel32(takenPatch[v], x.Position);
                    int b = i - 1;
                    int target = staticTarget[b];
                    bool staticIn = target >= 0 && inProgram[target];

                    // A branch in this delay pair is parked behind the one landing: the
                    // landing target runs as the parked branch's delay pair, and then the
                    // parked branch lands (if it was taken). The target is emitted once
                    // more right here in that role. The pipeline the compiler has for it
                    // is a guess on this path, so it assumes the worst.
                    if (isBranch[i])
                    {
                        x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchParked, 0);
                        int notParked = x.JzRel32Placeholder();
                        parkedWarnings++;
                        if (!live)
                        {
                            EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                        }

                        int t1 = target;
                        VU1.VU_ICacheEntry pt = t1 >= 0 ? d[t1] : default;
                        bool variantOk = t1 >= 0 &&
                            SupportsUpper(pt.UpperIndex) && (pt.I_BIT || SupportsLower(pt.LowerIndex));
                        if (variantOk)
                        {
                            x.MovMem32Imm32(Reg.Vu, Vu.Position, t1 * 2);
                            x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                            _smartClampedVf = 1u;
                            // The copy latches whatever the original latches.  Its incoming
                            // FMAC history is runtime state, not the copy's normal predecessor.
                            _smartUpperLatch = upperLatch[t1];
                            _smartLowerLatch = lowerLatch[t1];
                            _smartFlagReadSlot = -1;

                            List<int> parkedFmacEvents = _smartParkedFmacScratch;
                            if (parkedFmacEvents == null)
                                _smartParkedFmacScratch = parkedFmacEvents = new List<int>(16);
                            else
                                parkedFmacEvents.Clear();
                            int skipParkedFmacEvent = x.JmpRel32Placeholder();
                            int parkedFmacEvent = x.Position;
                            x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchParked);
                            x.MovMem32(Reg.State, St.BranchPending, RAX);
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchParkedTarget);
                            x.MovMem32(Reg.State, St.BranchTarget, RAX);
                            x.MovMem32Imm32(Reg.Vu, Vu.Position, t1 * 2);
                            x.MovMem32Imm32(Reg.Vu, Vu.TPC, t1);
                            x.MovReg64Imm64(RAX, 0);
                            immPos.Add(x.Position - 8); immPair.Add(t1); immKind.Add(2);
                            x.Xor32RegReg(RDX, RDX);
                            EmitJumpToRoutine(x, SmartEventSlot);
                            x.PatchRel32(skipParkedFmacEvent, x.Position);

                            EmitSmartFmacInterlock(x, in pt, parkedFmacEvents);
                            for (int k = 0; k < parkedFmacEvents.Count; k++)
                                x.PatchRel32(parkedFmacEvents[k], parkedFmacEvent);

                            int vCost = EmitSmartPair(x, in pt, t1, 0, true, false);
                            if (vCost < 0)
                                vCost = 1;
                            x.Add64Imm(R10, -vCost);

                            int t2 = staticTarget[i];
                            int after = (t1 + 1) & PairIndexMask;

                            // Leaving mid-way: the parked outcome goes to the state and the
                            // resume point takes it back before deciding.
                            int resumeDecision;
                            int decide;
                            if (!pt.I_BIT && pt.LowerIndex == L.ASM_LOWER_XGKICK)
                            {
                                x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                                int noKick = x.JzRel32Placeholder();
                                x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchParked);
                                x.MovMem32(Reg.State, St.BranchPending, RAX);
                                x.Mov32(RAX, X64Reg.RSP, Reg.ScratchParkedTarget);
                                x.MovMem32(Reg.State, St.BranchTarget, RAX);
                                x.MovMem32Imm32(Reg.Vu, Vu.Position, after * 2);
                                x.MovReg64Imm64(RAX, 0);
                                int kickImm = x.Position - 8;
                                x.Xor32RegReg(RDX, RDX);
                                EmitJumpToRoutine(x, SmartXgkickSlot);
                                x.PatchRel32(noKick, x.Position);
                                immPos.Add(kickImm); immKind.Add(4); immPair.Add(-1);
                            }
                            x.Test64RegReg(R10, R10);
                            int varBudget = x.JgRel32Placeholder();
                            x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchParked);
                            x.MovMem32(Reg.State, St.BranchPending, RAX);
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchParkedTarget);
                            x.MovMem32(Reg.State, St.BranchTarget, RAX);
                            x.MovMem32Imm32(Reg.Vu, Vu.Position, after * 2);
                            x.MovReg64Imm64(RAX, 0);
                            int eventImm = x.Position - 8;
                            x.Xor32RegReg(RDX, RDX);
                            EmitJumpToRoutine(x, SmartEventSlot);

                            resumeDecision = x.Position;
                            x.Mov32(RAX, Reg.State, St.BranchPending);
                            x.MovMem32(X64Reg.RSP, Reg.ScratchParked, RAX);
                            x.Mov32(RAX, Reg.State, St.BranchTarget);
                            x.MovMem32(X64Reg.RSP, Reg.ScratchParkedTarget, RAX);
                            x.MovMem32Imm32(Reg.State, St.BranchPending, 0);
                            decide = x.Position;
                            x.PatchRel32(varBudget, decide);
                            immPos.Add(eventImm); immKind.Add(4); immPair.Add(resumeDecision);
                            for (int k = 0; k < immPos.Count; k++)
                                if (immKind[k] == 4 && immPair[k] == -1)
                                    immPair[k] = resumeDecision;

                            // The parked branch lands, or the line carries on after the
                            // target -- entered with no branch in flight either way.
                            x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchParked, 0);
                            int parkedNotTaken = x.JzRel32Placeholder();
                            if (t2 >= 0)
                            {
                                x.MovMem32Imm32(Reg.Vu, Vu.Position, t2 * 2);
                                if (inProgram[t2])
                                {
                                    bool t2Delay = t2 > 0 && inProgram[t2 - 1] && isBranch[t2 - 1];
                                    jumpPos.Add(x.JmpRel32Placeholder()); jumpPair.Add(PairCount + t2); jumpKind.Add(t2Delay ? 1 : 0);
                                }
                                else
                                    EmitJumpToRoutine(x, SmartToDispatchSlot);
                            }
                            else
                            {
                                x.Mov32(RAX, X64Reg.RSP, Reg.ScratchParkedTarget);   // byte address
                                x.Shr32Imm(RAX, 2);
                                x.MovMem32(Reg.Vu, Vu.Position, RAX);
                                EmitJumpToRoutine(x, SmartToDispatchSlot);
                            }
                            x.PatchRel32(parkedNotTaken, x.Position);
                            x.MovMem32Imm32(Reg.Vu, Vu.Position, after * 2);
                            if (inProgram[after] && after != 0)
                            {
                                bool afterDelay = inProgram[after - 1] && isBranch[after - 1];
                                jumpPos.Add(x.JmpRel32Placeholder()); jumpPair.Add(PairCount + after); jumpKind.Add(afterDelay ? 1 : 0);
                            }
                            else
                                EmitJumpToRoutine(x, SmartToDispatchSlot);
                        }
                        else
                        {
                            // A computed landing target cannot be emitted ahead of time: the
                            // state carries the parked branch and dispatch takes it from there.
                            x.MovMem32Imm32(Reg.State, St.BranchPending, 1);
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchParkedTarget);
                            x.MovMem32(Reg.State, St.BranchTarget, RAX);
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                            x.Shr32Imm(RAX, 2);
                            x.MovMem32(Reg.Vu, Vu.Position, RAX);
                            x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                            EmitJumpToRoutine(x, SmartToDispatchSlot);
                        }
                        x.PatchRel32(notParked, x.Position);
                    }

                    // Position/TPC are architectural state for code OUTSIDE this smart
                    // image. Do not publish them on the hot internal branch path: a static
                    // loop can execute thousands of times without anything external being
                    // able to observe either field. Materialize them only on a slow handoff
                    // (XGKICK, interrupt, stop, budget event, or dispatch outside the image).
                    void EmitLandingState()
                    {
                        if (target >= 0)
                            x.MovMem32Imm32(Reg.Vu, Vu.Position, target * 2);
                        else
                        {
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);     // byte address
                            x.Shr32Imm(RAX, 2);
                            x.MovMem32(Reg.Vu, Vu.Position, RAX);
                        }
                        x.MovMem32Imm32(Reg.Vu, Vu.TPC, i);
                    }

                    // Where the program continues at the target, entered with no branch
                    // in flight.
                    int tkKind;
                    int tkPair;
                    if (staticIn)
                    {
                        tkPair = target;
                        tkKind = target > 0 && inProgram[target - 1] && isBranch[target - 1] ? 1 : 0;
                    }
                    else
                    {
                        tkPair = i;
                        tkKind = 3;
                    }

                    if (!p.I_BIT && p.LowerIndex == L.ASM_LOWER_XGKICK)
                    {
                        x.CmpMem32Imm8(Reg.State, St.XgkickRequestPending, 0);
                        int noKick = x.JzRel32Placeholder();
                        if (!live)
                        {
                            EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                        }
                        EmitLandingState();
                        x.MovReg64Imm64(RAX, 0);
                        int kickResumeImm = x.Position - 8;
                        x.Xor32RegReg(RDX, RDX);
                        EmitJumpToRoutine(x, SmartXgkickSlot);
                        // The hand-off comes back here, to the rest of this retire.
                        immPos.Add(kickResumeImm); immPair.Add(x.Position); immKind.Add(4);
                        if (target < 0)
                        {
                            // The hand-off can return to the host. Its old frame is then
                            // gone; Position already holds the resolved JR/JALR landing.
                            x.Mov32(RAX, Reg.Vu, Vu.Position);
                            x.Shl32Imm(RAX, 2);
                            x.MovMem32(X64Reg.RSP, Reg.ScratchTarget, RAX);
                        }
                        x.PatchRel32(noKick, x.Position);
                    }
                    if (p.T_BIT || p.D_BIT)
                    {
                        x.Mov32(RAX, Reg.Vu, Vu.FBRST);
                        x.Test32Imm(RAX, p.T_BIT ? 0x800 : 0x400);
                        int notArmed = x.JzRel32Placeholder();
                        x.MovMem32Imm32(Reg.State, p.T_BIT ? St.TBitPending : St.DBitPending, 1);
                        if (!live)
                        {
                            EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                        }
                        EmitLandingState();
                        EmitSmartNow(x);
                        EmitCallRoutine(x, SmartMaterializeSlot);
                        EmitJumpToRoutine(x, Routine.Interrupt);
                        x.PatchRel32(notArmed, x.Position);
                    }
                    if (d[b].E_BIT)
                    {
                        x.CmpMem32Imm8(Reg.State, St.EndsAfterPair, 0);
                        int noStop = x.JzRel32Placeholder();
                        if (!live)
                        {
                            EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                        }
                        EmitLandingState();
                        EmitSmartNow(x);
                        EmitCallRoutine(x, SmartMaterializeSlot);
                        EmitJumpToRoutine(x, Routine.FinishProgram);
                        x.PatchRel32(noStop, x.Position);
                    }

                    // Diagnostic-only: keep the last 64 taken branch edges entirely
                    // in native state. This records hot internal loops which deliberately
                    // do not publish Position/TPC on every landing.


                    x.Test64RegReg(R10, R10);
                    int hasBudget = x.JgRel32Placeholder();
                    if (!live)
                    {
                        EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                    }
                    EmitLandingState();
                    x.MovReg64Imm64(RAX, 0);
                    // Resume straight at the target's code for the pipe this landing knows.
                    int tkResume = tkKind == 3 ? tkPair
                        : live ? PairCount + tkPair
                        : fOut0[i] == fIn0[tkPair] && fOut1[i] == fIn1[tkPair] && fOut2[i] == fIn2[tkPair]
                            ? tkPair : 2 * PairCount + tkPair;
                    immPos.Add(x.Position - 8); immPair.Add(tkResume); immKind.Add(tkKind);
                    x.Xor32RegReg(RDX, RDX);
                    EmitJumpToRoutine(x, SmartEventSlot);
                    x.PatchRel32(hasBudget, x.Position);

                    if (staticIn)
                    {
                        // Live: through the target's gate. Fast: straight into the target's
                        // fast copy when this pipe is the one it assumes (a loop's back edge),
                        // otherwise the pipe goes to the run-time pipe and the target's live copy.
                        int tkCode = PairCount + target;
                        if (!live)
                        {
                            if (fOut0[i] == fIn0[target] && fOut1[i] == fIn1[target] && fOut2[i] == fIn2[target])
                                tkCode = target;
                            else
                            {
                                EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                                tkCode = 2 * PairCount + target;
                            }
                        }
                        jumpPos.Add(x.JmpRel32Placeholder());
                        jumpPair.Add(tkCode);
                        jumpKind.Add(tkKind);
                    }
                    else
                    {
                        if (!live)
                        {
                            EmitStoreFmacPipe(x, fOut0[i], fOut1[i], fOut2[i]);
                        }
                        // A computed target this image publishes (a JR back to a link
                        // point, the common subroutine return): land on it directly, the
                        // pipe in memory and its gate choosing fast or live code. Anything
                        // else -- another program's pair, an uncompiled one -- goes through
                        // dispatch as before. The budget was tested just above.
                        // Computed targets only (target < 0): this path is also every
                        // STATIC branch whose target another program compiled, and a static
                        // branch never writes ScratchTarget -- it still holds the last JR's.
                        if (SmartJrDirectEnabled && target < 0)
                        {
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);   // byte address
                            x.Shr32Imm(RAX, 3);
                            x.And32Imm(RAX, PairIndexMask);
                            x.Shl64Imm(RAX, 3);
                            x.MovReg64Imm64(RCX, 0);
                            jrTableImm.Add(x.Position - 8);
                            x.Add64RegReg(RCX, RAX);
                            x.Mov64(RCX, RCX, 0);
                            x.Test64RegReg(RCX, RCX);
                            int jrNotInImage = x.JzRel32Placeholder();
                            x.JmpReg(RCX);
                            x.PatchRel32(jrNotInImage, x.Position);
                        }
                        EmitLandingState();
                        EmitJumpToRoutine(x, SmartToDispatchSlot);
                    }
                }
            }

            for (int k = 0; k < jumpPos.Count; k++)
            {
                int pair = jumpPair[k];
                int dest = jumpKind[k] == 1 ? noBranchEntry[pair] : jumpKind[k] == 2 ? genericEntry[pair] : codePos[pair];
                if (jumpKind[k] == 0 && biasAt[pair & PairIndexMask] != 0)
                {
                    int credit = x.Position;
                    x.Add64Imm(R10, biasAt[pair & PairIndexMask]);
                    x.PatchRel32(x.JmpRel32Placeholder(), dest);
                    dest = credit;
                }
                x.PatchRel32(jumpPos[k], dest);
            }

            // Resume points. A run continues here either straight on from an event or in
            // a fresh invocation, so each goes through a stub that fills the cached VF
            // registers first. (The generic entry fills them itself; the dispatch stub
            // leads to one.)
            int[] immDest = ReuseSmartScratch(ref arrayScratch.Ints, 25, Math.Max(262144, immPos.Count));

            Dictionary<int, int> reloadStub = collections.ReloadStub;
            for (int k = 0; k < immPos.Count; k++)
            {
                int pair = immPair[k];
                int dest = immKind[k] switch
                {
                    1 => noBranchEntry[pair],
                    2 => genericEntry[pair],
                    3 => toDispatchStub[pair],
                    4 => pair,                 // a raw position in this image
                    5 => codePos[pair],        // the pair's code, no reload (in-run carry-on)
                    7 => pair,                 // a raw position, no reload (in-run carry-on)
                    _ => codePos[pair],
                };
                if (immKind[k] is 0 or 5 && biasAt[pair & PairIndexMask] != 0)
                {
                    int credit = x.Position;
                    x.Add64Imm(R10, biasAt[pair & PairIndexMask]);
                    x.PatchRel32(x.JmpRel32Placeholder(), dest);
                    dest = credit;
                }
                if ((cachedVf.Count != 0 || _smartViCache >= 0) && immKind[k] is 0 or 1 or 4)
                {
                    int stub = reloadStub.GetValueOrDefault(dest, -1);
                    if (stub < 0)
                    {
                        stub = x.Position;
                        for (int c = 0; c < cachedVf.Count; c++)
                            x.MovdquLoad((byte)_smartVfCache[cachedVf[c]], Reg.Vu, Vu.VF + cachedVf[c] * 16);
                        if (_smartViCache >= 0)
                            x.Movsx32FromMem16(Reg.Cache, Reg.Vu, Vu.VI + _smartViCache * 2);
                        x.MovReg64Imm64(RAX, cacheMapAddress);
                        x.MovMem64(Reg.State, St.SmartCacheMap, RAX);
                        x.PatchRel32(x.JmpRel32Placeholder(), dest);
                        reloadStub[dest] = stub;
                    }
                    dest = stub;
                }
                immDest[k] = dest;
            }

            // Keep the compile-time facts needed by the exact-budget compiler. The
            // requested graph reuses the same pair emitters/cache assignment, but bakes
            // the remaining cycle count into control flow instead of testing R10 while it
            // runs. One plan is shared by every pair reached by this compiled program.
            int[] budgetVfCache = (int[])_smartVfCache.Clone();
            SmartBudgetPlan budgetPlan = new SmartBudgetPlan
            {
                D = d, InProgram = inProgram, Root = root, IsBranch = isBranch,
                IsUnconditional = isUnconditional, StaticTarget = staticTarget,
                Supported = supported, Stall = stall, NeedsMacStatus = needsMacStatus,
                StopCheck = stopCheck, ClampIn = clampIn, BranchReadsVi = branchReadsVi,
                ViBackupReg = viBackupReg, UpperLatch = upperLatch, LowerLatch = lowerLatch,
                FlagReadSource = flagReadSource, StickyOnly = stickyOnly, MacRing = macRing,
                ClipRing = clipRing, VfCache = budgetVfCache, CachedVf = cachedVf.ToArray(),
                ViCache = _smartViCache, CacheMapAddress = cacheMapAddress,
                GenericEntryOffset = (int[])genericEntry.Clone(), Image = IntPtr.Zero
            };
            if (!_smartBudgetPlans.TryGetValue((nint)table, out SmartBudgetPlan?[]? budgetPlans))
            {
                budgetPlans = new SmartBudgetPlan?[PairCount];
                _smartBudgetPlans[(nint)table] = budgetPlans;
            }
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                bool externalEntry = root[i] || i == 0 || !inProgram[(i - 1) & PairIndexMask];
                if (externalEntry || budgetPlans[i] == null)
                    budgetPlans[i] = budgetPlan;
            }

            // Requested[N] bodies bake the compile-time FMAC predecessor graph into
            // their native body.  While FMAC is authoritative runtime state, those bodies
            // are not safe unless their cache key also contains the incoming pipe.  Keep
            // mode 2 entirely native through the generic Smart body for now.
            int genericRequestedPairs = 0;
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                table[i].RequestedMode = 1;
                genericRequestedPairs++;
            }

            _smartEmit = false;
            _smartClampedVf = 0;
            SetViCache(-1);
            for (int r = 0; r < 32; r++)
                _smartVfCache[r] = -1;

            // The image's pair -> JR landing table, after the code.
            while ((x.Position & 7) != 0) x.Code.Add(0xCC);
            int jrTableOffset = x.Position;
            for (int i = 0; i < PairCount; i++) x.Code.AddI64(0);

            IntPtr image = JITx86ExecutableMemory.AllocateRaw(x.Code, x.Position, JITx86ExecutableMemory.PoolGroupVu);
            budgetPlan.Image = image;
            {
                long jrTable = (long)(image + jrTableOffset);
                for (int k = 0; k < jrTableImm.Count; k++)
                    *(long*)(image + jrTableImm[k]) = jrTable;
                for (int i = 0; i < PairCount; i++)
                    if (jrLanding[i] >= 0)
                        *(long*)(jrTable + (long)i * 8) = (long)(image + jrLanding[i]);
            }
            JITx86ExecutableMemory.NameRegion(image, $"smartVU1 program @0x{startPair * 8:X4}", codePos.AsSpan(0, PairCount).ToArray());
            for (int k = 0; k < immPos.Count; k++)
                *(long*)(image + immPos[k]) = (long)(image + immDest[k]);


            // Publish last: the table is what the chain reads. Only the pairs this image
            // was compiled to be ENTERED at -- the roots, which assume nothing about the
            // registers or the pipeline -- are published. Every other pair's code relies
            // on what the program's own path put there (which registers already hold a
            // clamped value, what the pipeline holds), so an entry from outside at one of
            // them compiles its own program from that pair instead.
            for (int i = 0; i < PairCount; i++)
                if (inProgram[i] && (root[i] || i == 0 || !inProgram[i - 1]))
                    table[i].Entry = image + genericEntry[i];

            int producers = 0;
            int publishing = 0;
            int stalledPairs = 0;
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                if (stall[i] != 0)
                    stalledPairs++;
                if (!flagProducer[i])
                    continue;
                producers++;
                if (needsMacStatus[i])
                    publishing++;
            }
            int ringPublishing = 0, stickyOnlyPublishing = 0, staticReads = 0, clipProducers = 0, clipRingPublishing = 0;
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                if (macRing[i]) ringPublishing++;
                if (stickyOnly[i]) stickyOnlyPublishing++;
                if (flagReadSource[i] >= 0) staticReads++;
                bool clipProducer = d[i].UpperIndex == U.ASM_UPPER_CLIP || (!d[i].I_BIT && d[i].LowerIndex == L.ASM_LOWER_FCSET);
                if (clipProducer) { clipProducers++; if (clipRing[i]) clipRingPublishing++; }
            }

            SmartCompiledPrograms++;
            SmartCompiledPairs += pairTotal;
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[smartVU1] compiled program @0x{startPair * 8:X4}: {pairTotal} pairs, {roots.Count} entries, " +
                $"flags {publishing}/{producers}{(stickyReader ? " (sticky reader)" : "")} ring {ringPublishing}, sticky-only {stickyOnlyPublishing}, clip ring {clipRingPublishing}/{clipProducers}, {staticReads} static flag reads, " +
                $"{stalledPairs} static stalls, {cachedVf.Count} VF in XMM, {x.Position} bytes ({(pairTotal != 0 ? x.Position / pairTotal : 0)}/pair)" +
                $"{(unsupported != 0 ? $", {unsupported} UNSUPPORTED" : "")}" +
                $"{(parkedWarnings != 0 ? $", {parkedWarnings} branch-in-delay-slot" : "")} -- " +
                $"programs={SmartCompiledPrograms} pairs={SmartCompiledPairs}, generic-request={genericRequestedPairs} " +
                $"({System.Diagnostics.Stopwatch.GetElapsedTime(compileStarted).TotalMilliseconds:F1} ms on the emulation thread)");
        }

        // ====================================================================
        // Exact requested-cycle specialization.
        //
        // A requested entry is compiled for one (micro-memory image, start pair,
        // requested cycle count), with exact budgets 1..3095. The remaining budget is
        // a compile-time property of every node in the emitted graph, so hot pair-to-pair
        // and loop-back edges do not SUB/TEST/Jcc a debt counter at runtime.
        //
        // The generic smart program is retained for genuinely dynamic boundaries
        // (FDIV/EFU interlocks, XGKICK, T/D/E hand-offs, computed branches and the rare
        // case where a requested budget cuts through the middle of a static FMAC stall).
        // Those paths are cold relative to the transform loops this cache exists for.
        // ====================================================================
        // If the first touch of a PC can be proven to follow one deterministic finite
        // path to an E-bit termination, prime that PC all the way to E immediately.
        // The scheduler's first requested budget is then only the slot we return; it is
        // not the compile horizon.  This is the requested-cache equivalent of the original
        // smartVU whole-program image: touch a PC once for this micro-memory image and make
        // every exact budget below E plus the saturated >=E entry hot.
        // Prove a finite terminal horizon for the canonical entry state at startPair.
        // Unlike the old deterministic-only walker, this follows BOTH sides of a static
        // conditional branch.  A PC can therefore acquire MaxCycle/MaxPtr as long as every
        // reachable path is finite and reaches E (or an already-saturated downstream PC).
        // Cycles/loops, dynamic branch targets, T/D/XGKICK and Q/P interlocks remain
        // deliberately unprovable here.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static bool TryGetFiniteTerminalBudget(VU1.SmartVU_CacheEntry* table, SmartBudgetPlan plan, int startPair, out int terminalBudget)
        {
            var memo = new Dictionary<(int Pair, int DelaySource, bool EndPending), int>(256);
            var visiting = new HashSet<(int Pair, int DelaySource, bool EndPending)>();

            int Solve(int pair, int delaySource, bool endPending)
            {
                pair &= PairIndexMask;
                var key = (pair, delaySource, endPending);
                if (memo.TryGetValue(key, out int known))
                    return known;

                // A canonical downstream PC which already has a proven saturation point is
                // itself a finite terminal suffix.  Reuse it rather than rescanning its CFG.
                if (delaySource < 0 && !endPending && table != null)
                {
                    VU1.SmartVU_CacheEntry* hot = &table[pair];
                    if (hot->MaxPtr != IntPtr.Zero && hot->MaxCycle > 0)
                    {
                        memo[key] = hot->MaxCycle;
                        return hot->MaxCycle;
                    }
                }

                if (!visiting.Add(key))
                    return -1; // cycle => no statically finite maximum
                try
                {
                    if (!plan.InProgram[pair] || !plan.Supported[pair])
                        return -1;

                    VU1.VU_ICacheEntry p = plan.D[pair];
                    int op = p.I_BIT ? -1 : p.LowerIndex;
                    bool branch = plan.IsBranch[pair];
                    bool inDelay = delaySource >= 0;
                    bool dynamicInterlock = !p.I_BIT &&
                        (LowerWritesQ(op) || LowerWritesP(op) ||
                         op == L.ASM_LOWER_WAITQ || op == L.ASM_LOWER_WAITP);
                    bool xgkick = !p.I_BIT && op == L.ASM_LOWER_XGKICK;
                    bool dynamicBranch = branch && plan.StaticTarget[pair] < 0;
                    bool branchInsideDelay = inDelay && branch;

                    if (dynamicInterlock || xgkick || p.T_BIT || p.D_BIT ||
                        dynamicBranch || branchInsideDelay)
                        return -1;

                    int cost = plan.Stall[pair] + 1;
                    if (cost <= 0 || cost > SmartRequestedMaxBudget)
                        return -1;

                    // E on the previous branch terminates after this delay pair.
                    if (endPending)
                    {
                        memo[key] = cost;
                        return cost;
                    }

                    int tail;
                    if (inDelay)
                    {
                        int b = delaySource & PairIndexMask;
                        int target = plan.StaticTarget[b];
                        if (target < 0)
                            return -1;

                        bool nextEnd = p.E_BIT;
                        if (plan.IsUnconditional[b])
                        {
                            tail = Solve(target, -1, nextEnd);
                        }
                        else
                        {
                            int fallthrough = (b + 2) & PairIndexMask;
                            int taken = Solve(target, -1, nextEnd);
                            if (taken < 0)
                                return -1;
                            int notTaken = Solve(fallthrough, -1, nextEnd);
                            if (notTaken < 0)
                                return -1;
                            tail = Math.Max(taken, notTaken);
                        }
                    }
                    else if (branch)
                    {
                        if (plan.StaticTarget[pair] < 0)
                            return -1;
                        tail = Solve((pair + 1) & PairIndexMask, pair, p.E_BIT);
                    }
                    else
                    {
                        tail = Solve((pair + 1) & PairIndexMask, -1, p.E_BIT);
                    }

                    if (tail < 0 || cost + tail > SmartRequestedMaxBudget)
                        return -1;
                    int total = cost + tail;
                    memo[key] = total;
                    return total;
                }
                finally
                {
                    visiting.Remove(key);
                }
            }

            terminalBudget = Solve(startPair & PairIndexMask, -1, false);
            return terminalBudget > 0 && terminalBudget <= SmartRequestedMaxBudget;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static IntPtr CompileSmartRequested(VU1.SmartVU_CacheEntry* table, int startPair, int requested)
        {
            if (table == null || requested <= 0 || requested > SmartRequestedMaxBudget)
                return IntPtr.Zero;

            startPair &= PairIndexMask;
            VU1.SmartVU_CacheEntry* cacheEntry = &table[startPair];

            // Generic-mode classification is image-local and permanent.  Check it before
            // touching the 24-KiB requested row or running terminal analysis: cyclic/dynamic
            // PCs should be a single pointer return on every managed cold-entry path.
            if (cacheEntry->RequestedMode != 0)
            {
                if (cacheEntry->Entry == IntPtr.Zero)
                    CompileSmartProgram(table, startPair);
                return table[startPair].Entry;
            }

            if (cacheEntry->MaxPtr != IntPtr.Zero && requested >= cacheEntry->MaxCycle)
                return cacheEntry->MaxPtr;

            IntPtr* slots = EnsureRequestedSlots(table, startPair);
            if (slots != null && slots[requested] != IntPtr.Zero)
                return slots[requested];

            SmartBudgetPlan? plan = GetSmartBudgetPlan(table, startPair);
            if (plan == null)
            {
                if (table[startPair].Entry == IntPtr.Zero)
                    CompileSmartProgram(table, startPair);
                plan = GetSmartBudgetPlan(table, startPair);
            }

            // Prime the complete finite PC->E CFG on the first touch.
            // Compile the E-reaching budget once, then that compile seeds Requested[1..E-1]
            // and the internal suffix rows.  Afterwards return the slot that actually caused
            // this miss (or MaxPtr when the request was already beyond E).
            int terminalBudget = cacheEntry->MaxCycle;
            bool finiteTerminal = terminalBudget > 0;
            if (!finiteTerminal && plan != null)
                finiteTerminal = TryGetFiniteTerminalBudget(table, plan, startPair, out terminalBudget);

            if (plan != null && finiteTerminal)
            {
                IntPtr terminalEntry = CompileSmartRequestedCore(
                    table, startPair, terminalBudget, 0, -1, true, true, true);

                cacheEntry = &table[startPair];
                // TryGetFiniteTerminalBudget may have proven the terminal horizon
                // by reaching an already-saturated downstream PC. In that case this root
                // delegate can end by tail-chaining into the existing MaxPtr, so the root
                // itself is now a valid saturation entry even though its local graph did
                // not physically contain the E-bit. Publish that fact immediately.
                if (terminalEntry != IntPtr.Zero && cacheEntry->MaxPtr == IntPtr.Zero)
                {
                    cacheEntry->MaxCycle = terminalBudget;
                    cacheEntry->MaxPtr = terminalEntry;
                }

                if (cacheEntry->MaxPtr != IntPtr.Zero && requested >= cacheEntry->MaxCycle)
                    return cacheEntry->MaxPtr;

                slots = EnsureRequestedSlots(table, startPair);
                if (slots != null && slots[requested] != IntPtr.Zero)
                    return slots[requested];

                // The finite analysis proved this PC can terminate, so retain the exact
                // specialization path even if this particular slot was not seeded by the
                // terminal compile. This remains a bounded/finite requested graph.
                return CompileSmartRequestedCore(table, startPair, requested, 0, -1, true, true, false);
            }

            // No finite terminal horizon exists for this PC under the current micro-memory
            // image (normally a real VU loop or another runtime-dependent CFG). Compiling
            // {PC,requestedCycles} forever is pure churn: every scheduler debt is a new
            // number even though the generic smart program already represents this whole
            // CFG and consumes R10 at runtime. Permanently select that existing generic
            // entry for requested dispatch at this PC. RequestedMode is stored in the old
            // padding word of SmartVU_CacheEntry, so it is retained with this SmartVU image
            // and disappears naturally when the micro-memory image/cache is replaced.
            cacheEntry = &table[startPair];
            if (cacheEntry->Entry == IntPtr.Zero)
                CompileSmartProgram(table, startPair);
            cacheEntry = &table[startPair];
            if (cacheEntry->Entry == IntPtr.Zero)
                return IntPtr.Zero;

            cacheEntry->RequestedMode = 1;
            return cacheEntry->Entry;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static IntPtr CompileSmartRequestedCarry(VU1.SmartVU_CacheEntry* table, int startPair, int requested,
            int remainingCost, int delaySource)
            => CompileSmartRequestedCore(table, startPair, requested, remainingCost, delaySource, false, false, false);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static IntPtr CompileSmartRequestedCore(VU1.SmartVU_CacheEntry* table, int startPair, int requested,
            int firstCostOverride, int firstDelaySource, bool publish, bool seedRootPrefixes, bool primeTerminalColumn)
        {
            if (!Initialized || table == null || requested <= 0 ||
                requested > SmartRequestedMaxBudget)
                return IntPtr.Zero;

            startPair &= PairIndexMask;
            IntPtr* slots = publish ? EnsureRequestedSlots(table, startPair) : null;
            if (publish && slots[requested] != IntPtr.Zero)
                return slots[requested];

            SmartBudgetPlan? plan = GetSmartBudgetPlan(table, startPair);
            if (plan == null)
            {
                if (table[startPair].Entry == IntPtr.Zero)
                    CompileSmartProgram(table, startPair);
                plan = GetSmartBudgetPlan(table, startPair);
                if (plan == null)
                    return IntPtr.Zero;
            }

            // A cold exact request also seeds all smaller budgets that end inside the
            // same deterministic straight-line root region.  Example: compiling
            // PC50/request10 will also publish PC50/request1..9.  Do not carry this
            // vertical precompile across branches, E/T/D/XGKICK, dynamic Q/P waits or an
            // unsupported/out-of-program pair: those are separate exact regions and are
            // handled by the normal tail-cache machinery.
            int rootPrefixSeedMax = 0;
            if (publish && seedRootPrefixes && firstCostOverride <= 0 && firstDelaySource < 0)
            {
                // A proven prime-to-E compile owns the whole exact column below its
                // terminal distance, regardless of the scheduler request that first
                // touched this PC.  Non-terminal compiles retain the conservative
                // straight-line prefix seeding used before.
                if (primeTerminalColumn)
                {
                    rootPrefixSeedMax = requested - 1;
                }
                else
                {
                    int seedPc = startPair;
                    int seedCycles = 0;
                    while (seedCycles < requested - 1)
                    {
                        seedPc &= PairIndexMask;
                        if (!plan.InProgram[seedPc] || !plan.Supported[seedPc])
                            break;

                        VU1.VU_ICacheEntry sp = plan.D[seedPc];
                        int sop = sp.I_BIT ? -1 : sp.LowerIndex;
                        bool sdynamicInterlock = !sp.I_BIT &&
                            (LowerWritesQ(sop) || LowerWritesP(sop) ||
                             sop == L.ASM_LOWER_WAITQ || sop == L.ASM_LOWER_WAITP);
                        bool sxgkick = !sp.I_BIT && sop == L.ASM_LOWER_XGKICK;
                        bool sbranch = plan.IsBranch[seedPc];
                        bool sdynamicBranch = sbranch && plan.StaticTarget[seedPc] < 0;

                        if (sdynamicInterlock || sxgkick || sp.T_BIT || sp.D_BIT ||
                            sdynamicBranch || sbranch || sp.E_BIT)
                            break;

                        int scost = plan.Stall[seedPc] + 1;
                        if (scost <= 0)
                            break;

                        seedCycles += scost;
                        if (seedCycles >= requested)
                            break;

                        rootPrefixSeedMax = seedCycles;
                        seedPc = (seedPc + 1) & PairIndexMask;
                    }
                }
            }

            // Every specialized node uses the exact same register/cache assignment as
            // the generic whole-program image. Therefore a direct edge between nodes can
            // keep XMM/VI residency intact with no flush/reload.
            for (int r = 0; r < 32; r++)
                _smartVfCache[r] = plan.VfCache[r];
            SetViCache(plan.ViCache);
            _smartEmit = true;

            X64Emitter x = AcquireCompileEmitter();

            // Every externally addressable exact-budget entry must establish the same
            // canonical smartVU register ABI before entering an instruction-pair body.
            // Internal suffix entries emitted later reuse this exact reload prefix and then
            // jump into the already-emitted body at that state's injection point.
            void EmitRequestedReloadPrefix(bool restorePendingBranch)
            {
                for (int k = 0; k < plan.CachedVf.Length; k++)
                {
                    int vf = plan.CachedVf[k];
                    int xmm = _smartVfCache[vf];
                    if (xmm >= 0)
                        x.MovdquLoad((byte)xmm, Reg.Vu, Vu.VF + vf * 16);
                }
                if (_smartViCache >= 0)
                    x.Movsx32FromMem16(Reg.Cache, Reg.Vu, Vu.VI + _smartViCache * 2);
                x.MovReg64Imm64(RAX, plan.CacheMapAddress);
                x.MovMem64(Reg.State, St.SmartCacheMap, RAX);

                if (restorePendingBranch)
                {
                    x.Mov32(RAX, Reg.State, St.BranchPending);
                    x.MovMem32(X64Reg.RSP, Reg.ScratchBranch, RAX);
                    x.Mov32(RAX, Reg.State, St.BranchTarget);
                    x.MovMem32(X64Reg.RSP, Reg.ScratchTarget, RAX);
                    x.MovMem32Imm32(Reg.State, St.BranchPending, 0);
                }
            }

            int reloadEntry = x.Position;
            EmitRequestedReloadPrefix(firstDelaySource >= 0);

            RequestedCompileScratch scratch = _requestedScratch;
            if (scratch == null)
                _requestedScratch = scratch = new RequestedCompileScratch();
            else
                scratch.Reset();

            var states = scratch.States;
            var stateIds = scratch.StateIds;
            var statePos = scratch.StatePos;
            var jumpPatch = scratch.JumpPatch;
            int[] firstPairPos = new int[PairIndexMask + 1];
            Array.Fill(firstPairPos, -1);

            // Compile-result classification. Local helpers capture these so we can alias
            // every oversized request directly to the shortest proven terminal delegate.
            bool sawBudgetExit = false;
            bool sawGenericExit = false;
            int maxTerminalConsumed = 0;

            int GetState(int pair, int remaining, int delaySource, bool endPending = false)
            {
                pair &= PairIndexMask;
                var key = (pair, remaining, delaySource, endPending);
                if (stateIds.TryGetValue(key, out int existing))
                    return existing;
                int id = states.Count;
                states.Add(key);
                stateIds.Add(key, id);
                statePos.Add(-1);
                return id;
            }

            void JumpState(int pair, int remaining, int delaySource, bool endPending = false)
            {
                int id = GetState(pair, remaining, delaySource, endPending);
                jumpPatch.Add((x.JmpRel32Placeholder(), id));
            }

            bool HasHotRequestedContinuation(int pair, int remaining)
            {
                if (remaining <= 0 || remaining > SmartRequestedMaxBudget)
                    return false;
                pair &= PairIndexMask;

                VU1.SmartVU_CacheEntry* e = &table[pair];
                if (e->MaxPtr != IntPtr.Zero && remaining >= e->MaxCycle)
                    return true;

                IntPtr* row = EnsureRequestedSlots(table, pair);
                return row != null && row[remaining] != IntPtr.Zero;
            }

            bool HasHotMaxContinuation(int pair, int remaining)
            {
                if (remaining <= 0 || remaining > SmartRequestedMaxBudget)
                    return false;
                pair &= PairIndexMask;
                VU1.SmartVU_CacheEntry* e = &table[pair];
                return e->MaxPtr != IntPtr.Zero && e->MaxCycle > 0 && remaining >= e->MaxCycle;
            }

            // End the current specialization at a resolved control-flow edge and tail-chain
            // to the exact {target PC, remaining budget} cache slot. This is the critical
            // difference from the old requested compiler: a backwards/loop branch must not
            // recursively add every {PC,remaining} state to this same native image. Each
            // basic region owns only its straight-line body (+ branch delay pair); the next
            // exact-budget region is a separate cached delegate.
            void TailRequested(int pair, int remaining)
            {
                pair &= PairIndexMask;
                if (remaining <= 0)
                {
                    sawBudgetExit = true;
                    ExitAt(pair, pair, 0);
                    return;
                }
                if (remaining > SmartRequestedMaxBudget || !plan.InProgram[pair])
                {
                    GenericAt(pair, remaining);
                    return;
                }

                // The generic program compiler pre-classifies cyclic/dynamic PCs for this
                // retained micro-memory image.  Do not emit Requested[N] lookup/compiler
                // machinery for an edge that is already known to require the generic body.
                // This is compile-time, so hot exact delegates pay zero runtime mode test.
                if (table[pair].RequestedMode != 0)
                {
                    GenericAt(pair, remaining);
                    return;
                }

                // Publish the architectural boundary before a possible managed cold compile.
                // The target requested delegate always starts with its reload prefix, so all
                // cached VF/VI state is materialized here and can safely cross that call.
                SetNowConsumed(requested - remaining);
                x.MovMem32Imm32(Reg.Vu, Vu.Position, pair * 2);
                x.MovMem32Imm32(Reg.Vu, Vu.TPC, pair);
                EmitCallRoutine(x, SmartMaterializeSlot);

                // A deterministic terminal row can saturate at MaxCycle. Check that
                // first so large remaining budgets jump straight to MaxPtr without touching
                // an empty Requested[N] slot or entering the managed cold compiler.
                long targetEntryAddress = (long)(&table[pair]);
                x.MovReg64Imm64(RAX, targetEntryAddress);
                x.Mov64(R11, RAX, 16); // MaxPtr
                x.Test64RegReg(R11, R11);
                int noMax = x.JzRel32Placeholder();
                x.Mov32(R9, RAX, 24);  // MaxCycle
                x.MovReg32Imm32(RCX, remaining);
                x.Cmp32RegReg(RCX, R9);
                int belowMax = x.JbRel32Placeholder();
                x.MovReg64Imm64(R10, remaining);
                x.JmpReg(R11);

                int exactLookup = x.Position;
                x.PatchRel32(noMax, exactLookup);
                x.PatchRel32(belowMax, exactLookup);

                IntPtr* targetSlots = EnsureRequestedSlots(table, pair);
                long slotAddress = (long)(targetSlots + remaining);
                x.MovReg64Imm64(RAX, slotAddress);
                x.Mov64(RAX, RAX, 0);
                x.Test64RegReg(RAX, RAX);
                int cold = x.JzRel32Placeholder();

                // Cache hit: enter the exact target specialization directly. Its notion of
                // invocation start is SmartEventLimit - R10, so R10 becomes this edge's
                // exact remaining budget. No debt test or dispatcher is involved.
                x.MovReg64Imm64(R10, remaining);
                x.JmpReg(RAX);

                x.PatchRel32(cold, x.Position);
                x.MovReg32Imm32(RCX, pair);
                x.MovReg32Imm32(RDX, remaining);
                x.MovReg64Imm64(R11,
                    (long)(delegate* unmanaged[Cdecl]<int, int, long>)&NativeSmartCompileRequested);
                x.CallReg(R11);
                x.Test64RegReg(RAX, RAX);
                int unavailable = x.JzRel32Placeholder();
                x.MovReg64Imm64(R10, remaining);
                x.JmpReg(RAX);

                // If this exact specialization cannot be produced, return through the normal
                // smart dispatcher with the same architectural boundary and exact remainder.
                x.PatchRel32(unavailable, x.Position);
                x.MovReg64Imm64(R10, remaining);
                EmitJumpToRoutine(x, SmartToDispatchSlot);
            }

            void SetNowConsumed(int consumed)
            {
                // R10 is the invocation-start event debt and is deliberately never
                // decremented by requested-specialized code. The requested budget is
                // encoded in this delegate's graph; add only this graph's consumed time.
                x.Mov64(Reg.Cycles, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(Reg.Cycles, R10);
                if (consumed != 0)
                    x.Add64Imm(Reg.Cycles, consumed);
            }

            void ExitAt(int positionPair, int tpcPair, int remaining)
            {
                SetNowConsumed(requested - remaining);
                x.MovMem32Imm32(Reg.Vu, Vu.Position, (positionPair & PairIndexMask) * 2);
                x.MovMem32Imm32(Reg.Vu, Vu.TPC, tpcPair & PairIndexMask);
                EmitCallRoutine(x, SmartMaterializeSlot);
                x.JmpReg(Reg.Exit);
            }

            void FinishAt(int positionPair, int tpcPair, int consumed)
            {
                if (consumed > maxTerminalConsumed)
                    maxTerminalConsumed = consumed;
                SetNowConsumed(consumed);
                x.MovMem32Imm32(Reg.Vu, Vu.Position, (positionPair & PairIndexMask) * 2);
                x.MovMem32Imm32(Reg.Vu, Vu.TPC, tpcPair & PairIndexMask);
                EmitCallRoutine(x, SmartMaterializeSlot);
                EmitJumpToRoutine(x, Routine.FinishProgram);
            }

            void GenericAt(int pair, int remaining, int delaySource = -1)
            {
                sawGenericExit = true;
                if (delaySource >= 0)
                {
                    int b = delaySource & PairIndexMask;
                    if (plan.IsUnconditional[b])
                        x.MovMem32Imm32(Reg.State, St.BranchPending, 1);
                    else
                    {
                        x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchBranch);
                        x.MovMem32(Reg.State, St.BranchPending, RAX);
                    }
                    int t = plan.StaticTarget[b];
                    if (t >= 0)
                        x.MovMem32Imm32(Reg.State, St.BranchTarget, (t << 3) & 0x3FFF);
                    else
                    {
                        x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                        x.MovMem32(Reg.State, St.BranchTarget, RAX);
                    }
                }

                if (remaining <= 0)
                {
                    ExitAt(pair, pair, 0);
                    return;
                }

                SetNowConsumed(requested - remaining);
                x.MovMem32Imm32(Reg.Vu, Vu.Position, (pair & PairIndexMask) * 2);
                x.MovMem32Imm32(Reg.Vu, Vu.TPC, pair & PairIndexMask);
                EmitCallRoutine(x, SmartMaterializeSlot);
                // Exact requested specializations are never shared across different
                // non-terminal budgets. Generic smartVU therefore receives precisely
                // the compile-time remainder represented by this edge.
                x.MovReg64Imm64(R10, remaining);

                int off = plan.GenericEntryOffset[pair & PairIndexMask];
                if (off >= 0 && plan.Image != IntPtr.Zero)
                {
                    x.MovReg64Imm64(RAX, (long)(plan.Image + off));
                    x.JmpReg(RAX);
                }
                else
                {
                    // Outside this compiled program: normal dispatch resolves the image/
                    // program. R10 already carries the exact remaining event budget.
                    EmitJumpToRoutine(x, SmartToDispatchSlot);
                }
            }

            int rootState = GetState(startPair, requested, firstDelaySource, false);
            // Reload prefix falls directly into the root state.

            for (int sid = 0; sid < states.Count; sid++)
            {
                var st = states[sid];
                int i = st.Pair;
                int remaining = st.Remaining;
                int delaySource = st.DelaySource;
                bool endPending = st.EndPending;
                statePos[sid] = x.Position;
                if (firstPairPos[i] < 0)
                    firstPairPos[i] = x.Position;

                if (remaining <= 0)
                {
                    ExitAt(i, i, 0);
                    continue;
                }
                if (!plan.InProgram[i] || !plan.Supported[i])
                {
                    GenericAt(i, remaining, delaySource);
                    continue;
                }

                VU1.VU_ICacheEntry p = plan.D[i];
                int op = p.I_BIT ? -1 : p.LowerIndex;
                bool branch = plan.IsBranch[i];
                bool inDelay = delaySource >= 0;

                // Dynamic pair-length interlocks make the successor budget data-dependent.
                // Keep those on the generic smart path; ordinary arithmetic, memory ops,
                // static FMAC stalls and static branches stay fully specialized.
                bool dynamicInterlock = !p.I_BIT &&
                    (LowerWritesQ(op) || LowerWritesP(op) || op == L.ASM_LOWER_WAITQ || op == L.ASM_LOWER_WAITP);
                bool xgkick = !p.I_BIT && op == L.ASM_LOWER_XGKICK;
                bool dynamicBranch = branch && plan.StaticTarget[i] < 0;
                bool branchInsideDelay = inDelay && branch;
                if (dynamicInterlock || xgkick || p.T_BIT || p.D_BIT ||
                    dynamicBranch || branchInsideDelay)
                {
                    GenericAt(i, remaining, delaySource);
                    continue;
                }

                int staticCost = (sid == rootState && firstCostOverride > 0)
                    ? firstCostOverride
                    : plan.Stall[i] + 1;
                if (remaining < staticCost)
                {
                    // Spend exactly the requested cycles as stall time without issuing
                    // the pair. The next invocation resumes this same pair with only the
                    // unpaid static cost left, so sync(N) can end in the middle of an
                    // FMAC stall without either over-running or charging those cycles twice.
                    if (inDelay)
                    {
                        int b = delaySource & PairIndexMask;
                        if (plan.IsUnconditional[b])
                            x.MovMem32Imm32(Reg.State, St.BranchPending, 1);
                        else
                        {
                            x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchBranch);
                            x.MovMem32(Reg.State, St.BranchPending, RAX);
                        }
                        x.MovMem32Imm32(Reg.State, St.BranchTarget,
                            (plan.StaticTarget[b] << 3) & 0x3FFF);
                    }
                    x.MovMem32Imm32(Reg.State, St.SmartRequestedStallLeft, staticCost - remaining);
                    sawBudgetExit = true;
                    ExitAt(i, i, 0);
                    continue;
                }

                _smartClampedVf = plan.ClampIn[i];
                if (i > 0 && plan.IsBranch[i - 1])
                {
                    int b = i - 1;
                    int t = plan.StaticTarget[b];
                    _smartSkipViBackup = t >= 0 && !plan.BranchReadsVi[t] &&
                        (plan.IsUnconditional[b] || !plan.BranchReadsVi[(b + 2) & PairIndexMask]);
                }
                else
                {
                    _smartSkipViBackup = !plan.BranchReadsVi[(i + 1) & PairIndexMask];
                }
                _smartBranchBackupReg = plan.Root[i] || i == 0 || !plan.InProgram[(i - 1) & PairIndexMask]
                    ? -2 : plan.ViBackupReg[(i - 1) & PairIndexMask];
                _smartUpperLatch = plan.UpperLatch[i];
                _smartLowerLatch = plan.LowerLatch[i];
                _smartFlagReadSlot = plan.FlagReadSource[i];
                _smartStickyOnly = plan.StickyOnly[i];
                _smartSkipFlagRing = plan.NeedsMacStatus[i] && !plan.MacRing[i];
                _smartSkipClipRing = (p.UpperIndex == U.ASM_UPPER_CLIP ||
                    (!p.I_BIT && p.LowerIndex == L.ASM_LOWER_FCSET)) && !plan.ClipRing[i];

                // R10 is deliberately NOT decremented in this graph. It remains the root
                // request so SmartEventLimit - R10 is the invocation's start cycle; the
                // compile-time consumed amount is supplied as _smartCycleBias.
                _smartCycleBias = requested - remaining;
                int emitStall = (sid == rootState && firstCostOverride > 0)
                    ? firstCostOverride - 1
                    : plan.Stall[i];
                if (sid == rootState && firstCostOverride > 0)
                    x.MovMem32Imm32(Reg.State, St.SmartRequestedStallLeft, 0);
                int cost = EmitSmartPair(x, in p, i, emitStall, plan.NeedsMacStatus[i], false);
                if (cost < 0 || cost != staticCost)
                {
                    GenericAt(i, remaining, delaySource);
                    continue;
                }

                int consumedAfterPair = requested - remaining + cost;
                if (endPending)
                {
                    // E on a branch pair terminates after its delay pair. At that point
                    // architectural Position is the branch landing, not delayPair+1.
                    if (inDelay)
                    {
                        int eb = delaySource & PairIndexMask;
                        int et = plan.StaticTarget[eb];
                        int ef = (eb + 2) & PairIndexMask;
                        if (plan.IsUnconditional[eb])
                        {
                            FinishAt(et, i, consumedAfterPair);
                        }
                        else
                        {
                            x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                            int notTaken = x.JzRel32Placeholder();
                            FinishAt(et, i, consumedAfterPair);
                            x.PatchRel32(notTaken, x.Position);
                            FinishAt(ef, i, consumedAfterPair);
                        }
                    }
                    else
                    {
                        FinishAt((i + 1) & PairIndexMask, i, consumedAfterPair);
                    }
                    continue;
                }

                int nextRemaining = remaining - cost;
                int next = (i + 1) & PairIndexMask;

                // A branch has issued but its delay pair has not. If this invocation ends
                // here, publish the branch latch exactly as the generic budget exit does.
                if (branch && nextRemaining == 0)
                {
                    if (plan.IsUnconditional[i])
                        x.MovMem32Imm32(Reg.State, St.BranchPending, 1);
                    else
                    {
                        x.Movzx32FromMem8(RAX, X64Reg.RSP, Reg.ScratchBranch);
                        x.MovMem32(Reg.State, St.BranchPending, RAX);
                    }
                    x.MovMem32Imm32(Reg.State, St.BranchTarget,
                        (plan.StaticTarget[i] << 3) & 0x3FFF);
                    // The budget ended between a branch and its delay pair. Preserve
                    // BranchPending and let the normal entry choose the carry path.
                    sawBudgetExit = true;
                    ExitAt(next, i, 0);
                    continue;
                }

                if (inDelay)
                {
                    int b = delaySource & PairIndexMask;
                    int target = plan.StaticTarget[b];
                    int fallthrough = (b + 2) & PairIndexMask;

                    if (nextRemaining == 0)
                    {
                        sawBudgetExit = true;
                        if (plan.IsUnconditional[b])
                        {
                            if (p.E_BIT) ExitAt(target, i, 0);
                            else ExitAt(target, i, 0);
                        }
                        else
                        {
                            x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                            int notTaken = x.JzRel32Placeholder();
                            if (p.E_BIT) ExitAt(target, i, 0);
                            else ExitAt(target, i, 0);
                            x.PatchRel32(notTaken, x.Position);
                            if (p.E_BIT) ExitAt(fallthrough, i, 0);
                            else ExitAt(fallthrough, i, 0);
                        }
                        continue;
                    }

                    if (plan.IsUnconditional[b])
                    {
                        if (target >= 0 && plan.InProgram[target])
                        {
                            // Prime-to-E compilation must actually reach E in this one
                            // image so MaxCycle/MaxPtr can be proven and published.  The
                            // deterministic scanner already rejected loops/dynamic branches,
                            // so following this edge cannot recreate the old graph explosion.
                            if (primeTerminalColumn)
                            {
                                // During finite terminal priming, an exact-budget slot is
                                // NOT enough to prove saturation: it may stop before E. Only
                                // an already-proven MaxPtr may terminate this CFG walk early.
                                if (HasHotMaxContinuation(target, nextRemaining))
                                    TailRequested(target, nextRemaining);
                                else
                                    JumpState(target, nextRemaining, -1, p.E_BIT);
                            }
                            else
                                TailRequested(target, nextRemaining);
                        }
                        else
                            GenericAt(target, nextRemaining);
                    }
                    else
                    {
                        x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                        int notTaken = x.JzRel32Placeholder();
                        if (target >= 0 && plan.InProgram[target])
                        {
                            if (primeTerminalColumn && !HasHotMaxContinuation(target, nextRemaining))
                                JumpState(target, nextRemaining, -1, p.E_BIT);
                            else
                                TailRequested(target, nextRemaining);
                        }
                        else
                            GenericAt(target, nextRemaining);
                        x.PatchRel32(notTaken, x.Position);
                        if (plan.InProgram[fallthrough])
                        {
                            if (primeTerminalColumn && !HasHotMaxContinuation(fallthrough, nextRemaining))
                                JumpState(fallthrough, nextRemaining, -1, p.E_BIT);
                            else
                                TailRequested(fallthrough, nextRemaining);
                        }
                        else
                            GenericAt(fallthrough, nextRemaining);
                    }
                    continue;
                }

                if (nextRemaining == 0)
                {
                    sawBudgetExit = true;
                    // E-bit state must survive across this exact boundary so the next
                    // pair executes with EndsAfterPair set. Let normal entry observe it.
                    if (p.E_BIT) ExitAt(next, i, 0);
                    else ExitAt(next, i, 0);
                    continue;
                }

                if (branch)
                {
                    // The next state is the architectural delay pair. Its state key keeps
                    // the issuing branch so the landing edge can be emitted directly.
                    JumpState(next, nextRemaining, i, p.E_BIT);
                    continue;
                }

                if (plan.InProgram[next])
                {
                    // Do not duplicate a suffix which this SmartVU image already owns.
                    // A hot exact slot or MaxPtr is already a canonical ABI entry for
                    // {next PC, remaining}; tail-chain to it instead of re-emitting the
                    // same straight-line body inside this new requested allocation.
                    bool hotContinuation = primeTerminalColumn
                        ? HasHotMaxContinuation(next, nextRemaining)
                        : HasHotRequestedContinuation(next, nextRemaining);
                    if (!p.E_BIT && hotContinuation)
                        TailRequested(next, nextRemaining);
                    else
                        JumpState(next, nextRemaining, -1, p.E_BIT);
                }
                else
                    GenericAt(next, nextRemaining);
            }

            for (int j = 0; j < jumpPatch.Count; j++)
                x.PatchRel32(jumpPatch[j].Patch, statePos[jumpPatch[j].State]);

            // A single requested compile already contains useful suffix bodies. Example:
            // compiling PC50/request10 emits the state reached at PC51/request9, then
            // PC52/request8, etc. Publish tiny canonical-ABI entry shims for those states
            // instead of recompiling the same suffix when it is requested independently.
            //
            // The body was emitted with cycle bias relative to the ROOT request. Therefore
            // a suffix shim intentionally restores R10 to the root requested value, not the
            // suffix remainder. SmartEventLimit-R10 + bakedBias then equals the exact cycle
            // at which the injected pair starts. This preserves all existing timing math.
            var suffixPrefill = scratch.SuffixPrefill;
            if (publish)
            {
                var seenSuffix = scratch.SeenSuffix;
                for (int sid = 0; sid < states.Count; sid++)
                {
                    var s = states[sid];
                    if (sid == rootState || s.DelaySource >= 0 || s.EndPending ||
                        s.Remaining <= 0 || s.Remaining > SmartRequestedMaxBudget ||
                        statePos[sid] < 0)
                        continue;

                    (int Pair, int Remaining) key = (s.Pair & PairIndexMask, s.Remaining);
                    if (!seenSuffix.Add(key))
                        continue;

                    VU1.SmartVU_CacheEntry* suffixCache = &table[key.Pair];
                    if (suffixCache->MaxPtr != IntPtr.Zero && key.Remaining >= suffixCache->MaxCycle)
                        continue;

                    IntPtr* row = EnsureRequestedSlots(table, key.Pair);
                    if (row == null || row[key.Remaining] != IntPtr.Zero)
                        continue;

                    int shimOffset = x.Position;
                    EmitRequestedReloadPrefix(false);
                    x.MovReg64Imm64(R10, requested);
                    int toBody = x.JmpRel32Placeholder();
                    x.PatchRel32(toBody, statePos[sid]);

                    // For a proven terminal prime, also emit a saturation shim for this
                    // injection PC.  Exact suffix entries set R10 to the root budget so
                    // the root-relative baked cycle bias is correct.  A MaxPtr must accept
                    // ANY incoming request >= Remaining, so preserve that runtime request
                    // and add the already-consumed root prefix before entering the same body.
                    int maxShimOffset = -1;
                    if (primeTerminalColumn)
                    {
                        int consumed = requested - key.Remaining;
                        maxShimOffset = x.Position;
                        EmitRequestedReloadPrefix(false);
                        if (consumed != 0)
                            x.Add64Imm(R10, consumed);
                        int maxToBody = x.JmpRel32Placeholder();
                        x.PatchRel32(maxToBody, statePos[sid]);
                    }

                    suffixPrefill.Add((key.Item1, key.Remaining, shimOffset, maxShimOffset));
                }
            }

            _smartEmit = false;
            _smartClampedVf = 0;
            SetViCache(-1);
            _smartCycleBias = 0;
            _smartStickyOnly = false;
            _smartSkipFlagRing = false;
            _smartSkipClipRing = false;
            for (int r = 0; r < 32; r++)
                _smartVfCache[r] = -1;

            IntPtr image = JITx86ExecutableMemory.AllocateRaw(x.Code, x.Position, JITx86ExecutableMemory.PoolGroupVu);
            JITx86ExecutableMemory.NameRegion(image,
                $"smartVU1 requested @0x{startPair * 8:X4}/{requested}", firstPairPos);

            IntPtr entry = image + reloadEntry;
            int suffixPublished = 0;
            if (publish)
            {
                slots[requested] = entry;   // publish only after the image is complete

                // Publish all canonical suffix injection shims after the image is executable.
                // Never replace an already-published exact specialization.
                for (int i = 0; i < suffixPrefill.Count; i++)
                {
                    var s = suffixPrefill[i];
                    IntPtr* row = EnsureRequestedSlots(table, s.Pair);
                    if (row != null && row[s.Remaining] == IntPtr.Zero)
                    {
                        row[s.Remaining] = image + s.Offset;
                        suffixPublished++;
                    }

                    if (primeTerminalColumn && s.MaxOffset >= 0)
                    {
                        VU1.SmartVU_CacheEntry* suffixCache = &table[s.Pair];
                        if (suffixCache->MaxPtr == IntPtr.Zero || s.Remaining < suffixCache->MaxCycle)
                        {
                            suffixCache->MaxCycle = s.Remaining;
                            suffixCache->MaxPtr = image + s.MaxOffset;
                        }
                    }
                }

                if (!sawBudgetExit && !sawGenericExit && maxTerminalConsumed > 0)
                {
                    // Every reachable path terminates by maxTerminalConsumed. Publish one
                    // saturation pointer instead of writing Requested[max..3095]. Native
                    // dispatch checks requested >= MaxCycle and jumps directly to MaxPtr.
                    // Publish MaxCycle first; MaxPtr is the validity/publish word.
                    VU1.SmartVU_CacheEntry* cacheEntry = &table[startPair];
                    if (cacheEntry->MaxPtr == IntPtr.Zero || maxTerminalConsumed < cacheEntry->MaxCycle)
                    {
                        cacheEntry->MaxCycle = maxTerminalConsumed;
                        cacheEntry->MaxPtr = entry;
                    }
                }

            }

            // Recursing into smaller requested budgets reuses this thread's emitter.
            // Any diagnostic output must be written before that reuse, not after.
            int compiledNativeBytes = x.Position;
            int compiledStates = states.Count;

            int rootPrefixPublished = 0;
            if (publish && seedRootPrefixes && rootPrefixSeedMax > 0)
            {
                // Build the vertical exact-budget column for this start PC in the same
                // cold compile operation.  Each child compile is deliberately told not
                // to recursively seed its own root column, but it may still publish the
                // free diagonal suffix injection entries from the body it emits.
                //
                // Compile from the smallest budget upward.  That mirrors the conceptual
                // 1-pair, 2-pair, ... N-pair construction and means later cold requests
                // for any smaller budget hit an already-published Requested[] slot.
                IntPtr* rootRow = EnsureRequestedSlots(table, startPair);
                for (int budget = 1; budget <= rootPrefixSeedMax; budget++)
                {
                    VU1.SmartVU_CacheEntry* rootCache = &table[startPair];
                    if (rootCache->MaxPtr != IntPtr.Zero && budget >= rootCache->MaxCycle)
                        continue;
                    if (rootRow != null && rootRow[budget] != IntPtr.Zero)
                        continue;

                    IntPtr seeded = CompileSmartRequestedCore(
                        table, startPair, budget, 0, -1, true, false, false);
                    if (seeded != IntPtr.Zero)
                    {
                        rootPrefixPublished++;
                        rootRow = EnsureRequestedSlots(table, startPair);
                    }
                }
            }

            // Diagnostic only for a newly published Requested[N] specialization.
            // Cache hits return above before emission, and transient carry/resume bodies
            // (publish == false) must stay silent -- printing those on every sync was
            // flooding the console and measurably hurting emulation performance.
            if (publish && seedRootPrefixes)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                    $"[smartVU1] new-request pc=0x{startPair * 8:X4} cycles={requested} states={compiledStates} bytes={compiledNativeBytes}" +
                    (suffixPublished != 0 ? $" suffix={suffixPublished}" : "") +
                    (rootPrefixPublished != 0 ? $" prefix={rootPrefixPublished}" : "") +
                    (primeTerminalColumn ? " prime-to-E" : "") +
                    (maxTerminalConsumed > 0 && !sawBudgetExit && !sawGenericExit ? $" terminal<={maxTerminalConsumed}" : ""));
            }
            return entry;
        }

        // Advance the architectural FMAC pipe by one VU cycle.  Smart generic
        // dispatch is keyed by PC/image only, so this live pipe is the state which must
        // survive arbitrary dispatch/re-entry boundaries.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSmartAdvanceFmacPipe(X64Emitter x, int producerImmediate)
        {
            // One 16-byte store: the next shift's 16-byte load forwards from it, where a
            // 16-byte store followed by a 4-byte store into it cannot forward at all.
            // A zero producer (stall/wait ageing) leaves RAX alone.
            x.MovdquLoad(0, Reg.Vu, Vu.FmacPipe);
            x.Pslldq(0, 4);
            if (producerImmediate != 0)
            {
                x.MovReg32Imm32(RAX, producerImmediate);
                x.Pinsrd(0, RAX, 0);
            }
            x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);
        }

        // A compile-time pipe handed to the run-time one (stage 3 is empty). Two 8-byte
        // stores: the fast copies' entry gates read it back as 8 + 4 bytes, each forwarded
        // from one store, and most hand-overs are exits into such a gate.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitStoreFmacPipe(X64Emitter x, uint stage0, uint stage1, uint stage2)
        {
            x.MovReg64Imm64(RCX, unchecked((long)(((ulong)stage1 << 32) | stage0)));
            x.MovMem64(Reg.Vu, Vu.FmacPipe, RCX);
            x.MovReg64Imm64(RCX, stage2);
            x.MovMem64(Reg.Vu, Vu.FmacPipe + 8, RCX);
        }

        // SmartWaitQ/P returns the number of VU cycles it consumed in RAX.  Age the
        // FMAC pipe by the same count without destroying RAX (the caller still charges
        // that exact count to R10).  Four or more empty cycles fully drain the 4-stage pipe.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSmartAgeFmacByWaitInRax(X64Emitter x)
        {
            x.Cmp64Imm(RAX, 0);
            int none = x.JleRel32Placeholder();
            x.Cmp64Imm(RAX, 4);
            int drain = x.JaeRel32Placeholder();
            x.Cmp64Imm(RAX, 1);
            int one = x.JeRel32Placeholder();
            x.Cmp64Imm(RAX, 2);
            int two = x.JeRel32Placeholder();

            // n empty cycles are one shift by 4n bytes; four or more leave the pipe empty.
            // Each path is a single 16-byte store, which the next 16-byte load forwards from.
            // wait == 3
            x.MovdquLoad(0, Reg.Vu, Vu.FmacPipe);
            x.Pslldq(0, 12);
            x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);
            int done3 = x.JmpRel32Placeholder();

            x.PatchRel32(two, x.Position);
            x.MovdquLoad(0, Reg.Vu, Vu.FmacPipe);
            x.Pslldq(0, 8);
            x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);
            int done2 = x.JmpRel32Placeholder();

            x.PatchRel32(one, x.Position);
            EmitSmartAdvanceFmacPipe(x, 0);
            int done1 = x.JmpRel32Placeholder();

            x.PatchRel32(drain, x.Position);
            x.PxorXmm(0, 0);
            x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);

            int done = x.Position;
            x.PatchRel32(done3, done);
            x.PatchRel32(done2, done);
            x.PatchRel32(done1, done);
            x.PatchRel32(none, done);
        }

        // Consume the exact live 3/2/1-cycle FMAC RAW interlock before this pair issues.
        // If a stall cycle reaches SmartEvent, the caller services that event and resumes
        // this same unissued pair; the already-aged live pipe is then rescanned.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static void EmitSmartFmacInterlock(X64Emitter x, in VU1.VU_ICacheEntry p,
            List<int> eventPatches)
        {
            if (p.FmacRead0 == 0 && p.FmacRead1 == 0 && p.FmacRead2 == 0 && p.FmacRead3 == 0)
                return;

            // At most four grouped readers per producer half, two halves per
            // stage. These compile-time fixups never need managed Lists/arrays.
            Span<int> stagePatches = stackalloc int[3 * 8];
            Span<int> stageCounts = stackalloc int[3];
            stageCounts.Clear();
            Span<int> groupRegister = stackalloc int[4];
            Span<int> groupFields = stackalloc int[4];
            int groupCount = 0;
            for (int reader = 0; reader < 4; reader++)
            {
                uint rd = reader == 0 ? p.FmacRead0 : reader == 1 ? p.FmacRead1
                        : reader == 2 ? p.FmacRead2 : p.FmacRead3;
                if ((rd & 0x200u) == 0)
                    continue;

                int register = (int)(rd & 0x1Fu);
                int fields = (int)(rd & 0x1E0u);
                int existing = -1;
                for (int g = 0; g < groupCount; g++)
                    if (groupRegister[g] == register) { existing = g; break; }

                if (existing >= 0)
                    groupFields[existing] |= fields;
                else
                {
                    groupRegister[groupCount] = register;
                    groupFields[groupCount] = fields;
                    groupCount++;
                }
            }

            x.Mov32(RAX, Reg.Vu, Vu.FmacPipe + 0);
            x.Or32(RAX, Reg.Vu, Vu.FmacPipe + 4);
            x.Or32(RAX, Reg.Vu, Vu.FmacPipe + 8);
            x.Test32Imm(RAX, 0x02000200);
            int pipeEmpty = x.JzRel32Placeholder();

            if (!SmartVectorInterlock)
            {
                for (int stage = 0; stage < 3; stage++)
                {
                    x.Mov32(R8, Reg.Vu, Vu.FmacPipe + stage * 4);
                    x.Test32Imm(R8, 0x02000200);
                    int stageEmpty = x.JzRel32Placeholder();

                    for (int half = 0; half < 2; half++)
                    {
                        x.MovReg32Reg32(RAX, R8);
                        if (half == 1) x.Shr32Imm(RAX, 16);
                        x.Test32Imm(RAX, 0x200);
                        int noProducer = x.JzRel32Placeholder();

                        x.MovReg32Reg32(R9, RAX);
                        x.And32Imm(R9, 0x1F);
                        for (int g = 0; g < groupCount; g++)
                        {
                            x.Cmp32Imm(R9, groupRegister[g]);
                            int otherRegister = x.JnzRel32Placeholder();
                            x.Test32Imm(RAX, groupFields[g]);
                            stagePatches[stage * 8 + stageCounts[stage]++] = x.JnzRel32Placeholder();
                            x.PatchRel32(otherRegister, x.Position);
                        }
                        x.PatchRel32(noProducer, x.Position);
                    }
                    x.PatchRel32(stageEmpty, x.Position);
                }
            }
            else
            {
                // The six producer halves of stages 0-2 at once: a half is a hazard when it
                // is valid (0x200), names the register and shares a field with the read.
                // pmovmskb gives four mask bits per stage; the newest stage hit stalls most.
                x.MovdquLoad(0, Reg.Vu, Vu.FmacPipe);
                x.PxorXmm(3, 3);
                x.PxorXmm(4, 4);
                x.MovReg32Imm32(RAX, 0x021F021F);
                x.MovdXmmFromReg32(5, RAX);
                x.Pshufd(5, 5, 0x00);
                for (int g = 0; g < groupCount; g++)
                {
                    x.Pshufd(1, 0, 0xE4);
                    x.PandXmm(1, 5);
                    x.MovReg32Imm32(RAX, (0x200 | groupRegister[g]) * 0x10001);
                    x.MovdXmmFromReg32(2, RAX);
                    x.Pshufd(2, 2, 0x00);
                    x.Pcmpeqw(1, 2);
                    x.MovReg32Imm32(RAX, groupFields[g] * 0x10001);
                    x.MovdXmmFromReg32(2, RAX);
                    x.Pshufd(2, 2, 0x00);
                    x.PandXmm(2, 0);
                    x.Pcmpeqw(2, 3);
                    x.PandnXmm(2, 1);
                    x.PorXmm(4, 2);
                }
                x.Pmovmskb(RAX, 4);
                x.Test32Imm(RAX, 0x00F);
                stagePatches[stageCounts[0]++] = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0x0F0);
                stagePatches[8 + stageCounts[1]++] = x.JnzRel32Placeholder();
                x.Test32Imm(RAX, 0xF00);
                stagePatches[16 + stageCounts[2]++] = x.JnzRel32Placeholder();
            }

            int noStall = x.JmpRel32Placeholder();
            Span<int> stalled = stackalloc int[3];
            int stalledCount = 0;
            for (int stage = 0; stage < 3; stage++)
            {
                if (stageCounts[stage] == 0)
                    continue;
                int entry = x.Position;
                for (int i = 0; i < stageCounts[stage]; i++)
                    x.PatchRel32(stagePatches[stage * 8 + i], entry);

                for (int cycle = 3 - stage; cycle > 0; cycle--)
                {
                    EmitSmartAdvanceFmacPipe(x, 0);
                    x.Add64Imm(R10, -1);
                    x.Test64RegReg(R10, R10);
                    eventPatches.Add(x.JleRel32Placeholder());
                }
                stalled[stalledCount++] = x.JmpRel32Placeholder();
            }

            x.PatchRel32(noStall, x.Position);
            for (int i = 0; i < stalledCount; i++)
                x.PatchRel32(stalled[i], x.Position);
            x.PatchRel32(pipeEmpty, x.Position);
        }

        private static bool UpperReadsQ(int up)
        {
            if (!SupportsUpper(up) || up == U.ASM_UPPER_OPMULA || up == U.ASM_UPPER_OPMSUB ||
                up == U.ASM_UPPER_NOP || up == U.ASM_UPPER_ABS || up == U.ASM_UPPER_CLIP ||
                (up >= U.ASM_UPPER_FTOI0 && up <= U.ASM_UPPER_ITOF4) ||
                (up >= U.ASM_UPPER_MAX && up <= U.ASM_UPPER_MINIz))
                return false;
            int variant = ArithmeticVariant(up, out _);
            return (variant >= 8 ? variant - 6 : variant) == 3;
        }

        // One pair's work, entered with R10 = SmartEventLimit - (the cycle this pair
        // starts at). Returns the pair's static cycle cost -- its FMAC stall plus the
        // cycle it issues in -- which the caller takes off R10, or -1 if an emitter
        // refused it.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private static int EmitSmartPair(X64Emitter x, in VU1.VU_ICacheEntry p, int index,
            int stallCycles, bool needsMacStatus, bool parkedBranch, bool interlockAlreadyServiced = false)
        {
            int op = p.I_BIT ? -1 : p.LowerIndex;
            int up = p.UpperIndex;

            bool qInterlock = !p.I_BIT && (LowerWritesQ(op) || op == L.ASM_LOWER_WAITQ);
            bool pInterlock = !p.I_BIT && (LowerWritesP(op) || op == L.ASM_LOWER_WAITP);

            // An upper op whose right-hand operand is Q.
            bool upperReadsQ = UpperReadsQ(up);

            // A lower op that reads the P countdown. The VI backup the integer, LQ/SQ
            // increment and branch ops touch is an absolute cycle (SmartViExpire) they
            // test and set inline, so those pairs no longer call SmartAge at all.
            bool lowerAges = !p.I_BIT && op == L.ASM_LOWER_MFP;
            int nowOffset = stallCycles + _smartCycleBias;
            _smartPairStall = nowOffset;
            bool publishesFlags = needsMacStatus && !_smartSkipFlagRing;
            // SmartAge only advances Q/P. Flag publication/read timing is handled by
            // SmartFlagDelta/FlagCycle and has no dependency on Q or P, so do not pay
            // the QBusy/PBusy loads + branch on every flag-producing arithmetic pair.
            bool flagPipeOp = !p.I_BIT && op >= L.ASM_LOWER_FCAND && op <= L.ASM_LOWER_FSSET;
            _smartFoldFlags = flagPipeOp && op >= L.ASM_LOWER_FMAND || !_smartV2Emit;
            _smartFoldClip = flagPipeOp && op < L.ASM_LOWER_FMAND || !_smartV2Emit;
            _smartFlagClockInline = _smartV2Emit && publishesFlags && !flagPipeOp;
            _smartFlagNow = nowOffset;
            bool needsFlagClock = (publishesFlags && !_smartFlagClockInline && !_smartFlagsAtStopOnly) || (up == U.ASM_UPPER_CLIP && !_smartSkipClipRing) ||
                (!p.I_BIT && op >= L.ASM_LOWER_FCAND && op <= L.ASM_LOWER_FSSET &&
                 (op == L.ASM_LOWER_FSSET ? true : op == L.ASM_LOWER_FCSET ? !_smartSkipClipRing : _smartFlagReadSlot < 0));

            // ---- the runtime pipes, brought up to the cycle this pair issues in -----
            bool ageQ = upperReadsQ, ageP = lowerAges;
            if (!(qInterlock || pInterlock))
            {
                if (ageQ && _smartQDue)
                {
                    // No clock to read: a parked result is due, and publishing it is all ageing would
                    // do that anything can see.
                    if (!_smartQDone)
                    {
                        x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
                        int published = x.JzRel32Placeholder();
                        x.MovMem32Imm32(Reg.State, St.QBusy, 0);
                        EmitInlineCommitQ(x, RAX, RDX);
                        x.PatchRel32(published, x.Position);
                    }
                    ageQ = false;
                }
                if (ageP && _smartPDue)
                {
                    x.MovMem32Imm32(Reg.State, St.PBusy, 0);
                    ageP = false;
                }
            }
            if ((qInterlock || pInterlock) && !interlockAlreadyServiced)
            {
                x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RCX, R10);
                if (nowOffset != 0) x.Add64Imm(RCX, nowOffset);
                // -1 means "no invocation-limit probe" for legacy/internal callers.
                // The hot generic path probes and services the interlock before entering
                // EmitSmartPair, then passes interlockAlreadyServiced=true.
                x.MovReg64Imm64(RDX, -1);
                EmitCallRoutine(x, qInterlock ? SmartWaitQSlot : SmartWaitPSlot);
                x.Sub64RegReg(R10, RAX);
            }
            else if (!(qInterlock || pInterlock) && (ageQ || ageP))
            {
                // SmartAge only has work while a Q or P result is in flight. Every Q/P
                // producer ages to now before arming its countdown, so skipping it while
                // both are idle leaves nothing behind: three instructions instead of a call.
                // Only the pipe this pair reads: ageing is lazy and additive (the countdowns
                // saturate at zero), so a busy pipe it does not read is aged as exactly by
                // the next call that does.
                if (ageQ && ageP)
                {
                    x.Mov32(RAX, Reg.State, St.QBusy);
                    x.Or32(RAX, Reg.State, St.PBusy);
                }
                else
                    x.CmpMem32Imm8(Reg.State, ageQ ? St.QBusy : St.PBusy, 0);
                int pipesIdle = x.JzRel32Placeholder();
                x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RCX, R10);
                if (nowOffset != 0) x.Add64Imm(RCX, nowOffset);
                if (_smartV2Emit)
                {
                    // SmartAge inline while nothing commits (Q or P still counting down past
                    // now): the routine's own steps -- the gap since SmartAgeCycle off both
                    // countdowns, saturating -- with no call. A gap past 2^31, or before
                    // SmartAgeCycle, calls the routine; nothing has been written by then.
                    x.MovReg64Reg64(RAX, RCX);
                    x.Sub64(RAX, Reg.State, St.SmartAgeCycle);
                    x.Cmp64Imm(RAX, 0x7FFFFFFF);
                    int longGap = x.JaRel32Placeholder();
                    x.MovMem64(Reg.State, St.SmartAgeCycle, RCX);
                    x.CmpMem32Imm8(Reg.State, St.PBusy, 0);
                    int pBusy = x.JgRel32Placeholder();
                    int pAged = x.Position;
                    int qIdle = -1;
                    if (!ageQ || ageP)       // otherwise Q was just seen busy
                    {
                        x.CmpMem32Imm8(Reg.State, St.QBusy, 0);
                        qIdle = x.JleRel32Placeholder();
                    }
                    x.Sub32MemReg(Reg.State, St.QBusy, RAX);
                    int qStill = x.JgRel32Placeholder();
                    // Q runs out: zero it and publish a result that is due.
                    x.MovMem32Imm32(Reg.State, St.QBusy, 0);
                    x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
                    int noResult = x.JzRel32Placeholder();
                    EmitInlineCommitQ(x, RAX, RDX);
                    int aged = x.Position;
                    x.PatchRel32(noResult, aged);
                    x.PatchRel32(qStill, aged);
                    if (qIdle >= 0) x.PatchRel32(qIdle, aged);
                    x.AddColdPath(longGap, c =>
                    {
                        EmitCallRoutine(c, SmartAgeSlot);
                        c.PatchRel32(c.JmpRel32Placeholder(), aged);
                    });
                    x.AddColdPath(pBusy, c =>
                    {
                        c.Sub32MemReg(Reg.State, St.PBusy, RAX);
                        c.PatchRel32(c.JgRel32Placeholder(), pAged);
                        c.MovMem32Imm32(Reg.State, St.PBusy, 0);
                        c.PatchRel32(c.JmpRel32Placeholder(), pAged);
                    });
                }
                else
                    EmitCallRoutine(x, SmartAgeSlot);
                x.PatchRel32(pipesIdle, x.Position);
            }
            EmitXgkickBeforeStore(x, in p, smart: true, nowOffset);
            if (needsFlagClock)
            {
                x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                x.Sub64RegReg(RAX, R10);
                x.Add64(RAX, Reg.State, St.SmartFlagDelta);
                if (nowOffset != 0) x.Add64Imm(RAX, nowOffset);
                x.MovMem64(Reg.Vu, Vu.FlagCycle, RAX);
            }

            // MAC flags are built into R8 for exactly three consumers: sticky-only STATUS,
            // the flag ring publish, and this pair's static flag latch. A producer the
            // visibility pass keeps but none of them takes (an ACC chain step whose flags
            // the next producer supersedes before any reader) built ~18 instructions of
            // MAC word into a register nothing read.
            bool macConsumed = needsMacStatus &&
                (!SmartMacElisionEnabled || !_smartEmit || _smartStickyOnly || !_smartSkipFlagRing || _smartUpperLatch >= 0);

            // ---- the two halves ----------------------------------------------------
            // A decoded half with no native emitter is a native NOP for that half.  Do
            // not feed an unsupported index into the dependency/side-effect helpers.
            bool upperEmitter = SupportsUpper(p.UpperIndex);
            bool lowerEmitter = p.I_BIT || SupportsLower(p.LowerIndex);
            int upperWrite = upperEmitter ? UpperTarget(in p) : 0;
            int lowerWrite = p.I_BIT || !lowerEmitter ? 0 : LowerTarget(in p);
            bool suppressLower = lowerEmitter && upperWrite != 0 && upperWrite == lowerWrite;
            bool discardLower = lowerEmitter && !p.I_BIT &&
                ((suppressLower && !LowerHasNonVectorSideEffect(p.LowerIndex)) ||
                 (upperEmitter && p.UpperIndex == U.ASM_UPPER_CLIP && LowerWritesClip(p.LowerIndex)));
            _smartLateFlags = -1;
            bool lowerReadsFs = lowerEmitter && !p.I_BIT && !discardLower && LowerReadsFsSource(p.LowerIndex);
            bool lowerReadsFt = lowerEmitter && !p.I_BIT && !discardLower && LowerReadsFt(p.LowerIndex);
            bool snapshotFs = lowerReadsFs && upperWrite != 0 && upperWrite == p.L_FS;
            bool snapshotFt = lowerReadsFt && upperWrite != 0 && upperWrite == p.L_FT;
            bool lowerReadsClip = lowerEmitter && upperEmitter && !p.I_BIT && !discardLower &&
                p.UpperIndex == U.ASM_UPPER_CLIP && LowerReadsClip(p.LowerIndex);
            bool branch = lowerEmitter && !p.I_BIT && op is
                L.ASM_LOWER_B or L.ASM_LOWER_BAL or L.ASM_LOWER_JR or L.ASM_LOWER_JALR or
                L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ;

            if (snapshotFs)
            {
                LoadVf(x, 0, p.L_FS);
                x.MovdquStore(X64Reg.RSP, Reg.ScratchVf, 0);
            }
            if (snapshotFt)
            {
                if (_smartVfCache[p.L_FT] >= 0)
                    x.Pextrd(RAX, (byte)_smartVfCache[p.L_FT], (byte)p.L_FTF);
                else
                    x.Mov32(RAX, VfBase(p.L_FT), VfDisp(p.L_FT) + p.L_FTF * 4);
                x.MovMem32(X64Reg.RSP, Reg.ScratchFt, RAX);
            }

            if (lowerReadsClip)
            {
                if (lowerEmitter && !EmitLower(x, in p, index, suppressLower, snapshotFs, snapshotFt))
                    lowerEmitter = false;
                if (upperEmitter && !EmitUpper(x, in p, macConsumed))
                    upperEmitter = false;
                if (upperEmitter && _smartUpperLatch >= 0)
                {
                    x.MovMem32(Reg.State, St.FlagLatch + _smartUpperLatch * 4, R8);
                }
            }
            else
            {
                if (upperEmitter && !EmitUpper(x, in p, macConsumed))
                    upperEmitter = false;
                // R8 only contains a newly-published upper flag word when an upper emitter ran.
                if (upperEmitter && _smartUpperLatch >= 0)
                {
                    x.MovMem32(Reg.State, St.FlagLatch + _smartUpperLatch * 4, R8);
                }

                if (p.I_BIT)
                {
                    // Smart mode spends XMM8 on an additional hot VF cache slot. I-bit
                    // values are much less frequent than VF operands, so publish I directly
                    // here and let the few I-consuming upper ops load it from memory.
                    x.MovReg32Imm32(RAX, unchecked((int)p.LowerRaw));
                    x.MovMem32(Reg.Vu, Vu.I, RAX);
                    x.MovMem32(Reg.Vu, Vu.IRaw, RAX);
                }
                else if (branch)
                {
                    // ---- branch: store the outcome and the target; the delay pair
                    // acts on it. A branch sitting in a delay pair parks its outcome
                    // instead, so the one landing is not disturbed.
                    int condSlot = parkedBranch ? Reg.ScratchParked : Reg.ScratchBranch;
                    int targetSlot = parkedBranch ? Reg.ScratchParkedTarget : Reg.ScratchTarget;

                    // smartV2: a compare against zero (IBxx on one VI, or IBEQ/IBNE with VI00)
                    // whose operand is the register file itself is one 16-bit compare in
                    // memory -- the signed 16-bit order is the order of the sign-extended VI.
                    int zeroTest = -1;
                    if (_smartV2Emit)
                    {
                        if (op is L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE)
                        {
                            if ((p.L_IS == 0) != (p.L_IT == 0))
                                zeroTest = p.L_IS == 0 ? p.L_IT : p.L_IS;
                        }
                        else if (op is L.ASM_LOWER_IBGEZ or L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ &&
                            p.L_IS != 0)
                            zeroTest = p.L_IS;
                    }
                    if (zeroTest > 0)
                    {
                        bool noBackup = _smartBranchBackupReg != -2 && _smartBranchBackupReg != zeroTest;
                        bool held = ViHost(zeroTest, out X64Reg tested);
                        if (noBackup && held)
                            x.Test32RegReg(tested, tested);
                        else if (noBackup)
                            x.CmpMem16Imm8(Reg.Vu, Vu.VI + zeroTest * 2, 0);
                        else
                        {
                            ReadBranchVI(x, RAX, zeroTest);
                            x.Cmp32Imm(RAX, 0);
                        }
                        x.SetccMem8(op switch
                        {
                            L.ASM_LOWER_IBEQ => (byte)0x94,
                            L.ASM_LOWER_IBNE => (byte)0x95,
                            L.ASM_LOWER_IBGEZ => (byte)0x9D,
                            L.ASM_LOWER_IBGTZ => (byte)0x9F,
                            L.ASM_LOWER_IBLEZ => (byte)0x9E,
                            _ => (byte)0x9C,
                        }, X64Reg.RSP, condSlot);
                    }
                    else if (_smartV2Emit && op is L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE &&
                        (_smartBranchBackupReg != -2 && _smartBranchBackupReg != p.L_IS && _smartBranchBackupReg != p.L_IT))
                    {
                        // smartV2: both operands straight from the register file -- one load
                        // and a 16-bit compare against the other (equality of the 16 bits is
                        // equality of the sign-extended values).
                        bool leftHeld = ViHost(p.L_IS, out X64Reg left), rightHeld = ViHost(p.L_IT, out X64Reg right);
                        if (leftHeld && rightHeld)
                            x.Cmp32RegReg(left, right);
                        else if (leftHeld || rightHeld)
                            x.Alu16RegMem(0x3B, leftHeld ? left : right, Reg.Vu, Vu.VI + (leftHeld ? p.L_IT : p.L_IS) * 2);
                        else
                        {
                            x.Movzx32FromMem16(RAX, Reg.Vu, Vu.VI + p.L_IS * 2);
                            x.Alu16RegMem(0x3B, RAX, Reg.Vu, Vu.VI + p.L_IT * 2);
                        }
                        x.SetccMem8(op == L.ASM_LOWER_IBEQ ? (byte)0x94 : (byte)0x95, X64Reg.RSP, condSlot);
                    }
                    else switch (op)
                    {
                        case L.ASM_LOWER_IBEQ: case L.ASM_LOWER_IBNE:
                            ReadBranchVI(x, RAX, p.L_IS);
                            ReadBranchVI(x, RCX, p.L_IT);
                            x.Cmp32RegReg(RAX, RCX);
                            x.SetccMem8(op == L.ASM_LOWER_IBEQ ? (byte)0x94 : (byte)0x95, X64Reg.RSP, condSlot);
                            break;
                        case L.ASM_LOWER_IBGEZ: case L.ASM_LOWER_IBGTZ:
                        case L.ASM_LOWER_IBLEZ: case L.ASM_LOWER_IBLTZ:
                            ReadBranchVI(x, RAX, p.L_IS);
                            x.Cmp32Imm(RAX, 0);
                            x.SetccMem8(op switch
                            {
                                L.ASM_LOWER_IBGEZ => (byte)0x9D,
                                L.ASM_LOWER_IBGTZ => (byte)0x9F,
                                L.ASM_LOWER_IBLEZ => (byte)0x9E,
                                _ => (byte)0x9C,
                            }, X64Reg.RSP, condSlot);
                            break;
                        default:
                            // B/BAL/JR/JALR are unconditional, but still latch an explicit
                            // outcome.  noBranchEntry clears this byte when the physical
                            // delay-slot address is reached as an ordinary branch target, so
                            // retire can distinguish that entry from a real delay pair.
                            x.MovMem32Imm32(X64Reg.RSP, condSlot, 1);
                            break;
                    }

                    if (op is L.ASM_LOWER_JR or L.ASM_LOWER_JALR)
                    {
                        // JR/JALR target calculation is live-VI semantics.  Keep
                        // ReadBranchVI only for the conditional IBxx comparisons above.
                        ReadVI(x, R8, p.L_IS);
                        x.Shl32Imm(R8, 3);
                        x.And32Imm(R8, 0x3FFF);
                        x.MovMem32(X64Reg.RSP, targetSlot, R8);
                    }
                    else if (parkedBranch)
                    {
                        // Ordinary static branches do not need a runtime target spill: the
                        // compiled landing path and the cold budget-exit path both know it.
                        // Parked branches are different because their outcome survives while
                        // the outer branch lands.
                        EmitStoreCodeAddress(x, X64Reg.RSP, targetSlot, ((index + 1 + p.L_IMM11) << 3) & 0x3FFF, 8);
                    }

                    if ((op is L.ASM_LOWER_BAL or L.ASM_LOWER_JALR) && p.L_IT != 0)
                    {
                        // The link register holds the pair after the delay pair -- which,
                        // for a branch sitting in another branch's delay pair, is that
                        // branch's own target when it lands.
                        EmitCodeAddress(x, RAX, (index + 2) & PairIndexMask, 1);
                        if (parkedBranch)
                        {
                            // Taken landing branch: its target + 1. A static landing branch
                            // never writes ScratchTarget (it holds the last JR's), so its
                            // target is the constant the compiler knows.
                            x.CmpMem8Imm8(X64Reg.RSP, Reg.ScratchBranch, 0);
                            int normalLink = x.JzRel32Placeholder();
                            if (_smartParkedOuterTarget >= 0)
                            {
                                EmitCodeAddress(x, RAX, (_smartParkedOuterTarget + 1) & PairIndexMask, 1);
                            }
                            else
                            {
                                x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                                x.Add32Imm(RAX, 8);
                                x.Shr32Imm(RAX, 3);
                            }
                            x.PatchRel32(normalLink, x.Position);
                        }
                        WriteVI(x, p.L_IT, RAX);
                    }
                    if (_smartLateFlags >= 0)
                        EmitFlagsByWay(x, _smartLateFlags);
                }
                else if (lowerEmitter && !discardLower)
                {
                    if (!EmitLower(x, in p, index, suppressLower, snapshotFs, snapshotFt))
                        lowerEmitter = false;
                    // FCSET: R8 holds the CLIP word it published only when the lower emitter ran.
                    if (lowerEmitter && _smartLowerLatch >= 0)
                    {
                        x.MovMem32(Reg.State, St.FlagLatch + _smartLowerLatch * 4, R8);
                    }
                }
            }

            if (_smartPublishSettled)
                PublishSettledFlags(x, nowOffset);

            if (p.E_BIT)
                x.MovMem32Imm32(Reg.State, St.EndsAfterPair, 1);

            if (_smartPipeLive)
            {
                uint producer = p.FmacUpperWrite |
                    ((!p.I_BIT && !discardLower && !suppressLower ? p.FmacLowerWrite : 0u) << 16);
                EmitSmartAdvanceFmacPipe(x, unchecked((int)producer));
            }

            return stallCycles + 1;
        }
    }
}
