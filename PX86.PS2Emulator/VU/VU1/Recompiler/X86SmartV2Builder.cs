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
        // smartV2 alternative fast copies (see the builder): how many one image may hold,
        // and how many pairs deep a chain of them follows an edge before going live.
        private const int SmartV2AltMax = 512;
        // ... and one careful copy per pair of a budget block (below), in the same tables.
        private const int SmartV2CopyMax = SmartV2AltMax + 2048;
        private const int SmartV2AltDepth = 3;
        // How many of a pair's alternative copies its gate tests the run-time pipe against.
        private const int SmartV2AltGateTests = 4;



        // Whether run-time stage 2 `rt2` leaves this pair exactly as the compiled pipe (f0, f1,
        // f2) does, stages 0-1 being equal: always when the pair reads no VF or stage 0/1
        // already stalls it; otherwise when both stage 2s stall it, or neither does.
        private static bool Stage2Equivalent(uint rt2, uint f0, uint f1, uint f2, in VU1.VU_ICacheEntry p)
        {
            if (((p.FmacRead0 | p.FmacRead1 | p.FmacRead2 | p.FmacRead3) & 0x200u) == 0)
                return true;
            if (StageHazard(f0, in p) || StageHazard(f1, in p))
                return true;
            return StageHazard(rt2, in p) == StageHazard(f2, in p);
        }

        // Whether a pipe stage word holds a producer of a field this pair reads (the live
        // interlock's and the fixed-point solver's test).
        private static bool StageHazard(uint word, in VU1.VU_ICacheEntry p)
        {
            for (int half = 0; half < 2; half++)
            {
                uint pd = (half == 0 ? word : word >> 16) & 0x3FFu;
                if ((pd & 0x200u) == 0)
                    continue;
                for (int r = 0; r < 4; r++)
                {
                    uint rd = r == 0 ? p.FmacRead0 : r == 1 ? p.FmacRead1 : r == 2 ? p.FmacRead2 : p.FmacRead3;
                    if ((rd & 0x200u) != 0 && (rd & 0x1Fu) == (pd & 0x1Fu) && (rd & pd & 0x1E0u) != 0)
                        return true;
                }
            }
            return false;
        }

        // ====================================================================
        //  smartV2 (VU1 mode 3) program compiler.
        //
        //  A program never extends past the upload region its root is in (regionOf:
        //  the pairs one upload batch wrote). Code in another region -- an overlay slot,
        //  the rest of an image an overlay was cut into -- is reached through dispatch,
        //  so what one region holds never decides whether another region's code is
        //  still valid.
        //
        //  FULL program (stopAt == null): the region's code, from every pair the region
        //  can be entered at without a computed jump the compiler cannot see -- the
        //  requested root, the region's first pair, the pair after every E-bit pair's
        //  delay pair (where MSCNT continues), every static branch target, every link
        //  point, and every pair a VI loaded with an address from VI00 can carry a
        //  JR/JALR to. One compile gives the whole region its entries.
        //
        //  ENTRY STUB (stopAt != null): a pair nothing published can be entered at. It
        //  holds the code from that pair up to the first pair that already has an entry
        //  (stopAt), and continues there through dispatch -- a few pairs, never a second
        //  copy of a program that is already compiled.
        //
        //  The VIF cache keeps both by the words of the pairs they hold and publishes
        //  them again by pointer whenever those words are in micro memory again.
        //
        //  The per-pair code is smartVU's emitter (EmitSmartPair with the _smart*
        //  switches); the compile-time analyses are carried here in full.
        // ====================================================================
        public static int SmartV2CompiledPrograms { get; private set; }
        public static int SmartV2CompiledPairs { get; private set; }

        // smartV2's compiled code lives in a range of its own, apart from the EE/IOP
        // slabs: when it fills, the cache drops every smartV2 program at once and starts
        // the range over (VifMicroProgramCache.SmartV2EnsureEntry), instead of the process
        // running out of executable memory.
        internal static readonly JITx86ExecutableMemory.ResettableArena SmartV2Arena =
            new JITx86ExecutableMemory.ResettableArena(512L * 1024 * 1024);
        // Room one compile can need: a whole-image program plus its tables.
        internal const long SmartV2CompileReserve = 24L * 1024 * 1024;
        // Why the cache asked for this compile, for the compile line (set by the cache).
        internal static string SmartV2CompileReason = "";

        internal sealed class SmartV2Compiled
        {
            internal IntPtr Image;
            internal int ImageBytes;
            // Pairs this image holds code for: everything reachable from its root.
            internal bool[] InProgram;
            // Per pair: offset of the entry the chain may enter this pair at from outside
            // the image (roots only), or -1.
            internal int[] EntryOffset;
            internal int PairCount;
            internal int RootCount;
        }

        // A discovered program: what CompileSmartV2Program would compile, before any code is
        // emitted. Its key (SmartV2PlanKey) says when a program already compiled at another
        // base is the same program. The arrays come from the compile scratch: a plan is
        // emitted (or dropped) before the next one is discovered.
        internal sealed class SmartV2Plan
        {
            internal long CompileStarted;
            internal VU1.VU_ICacheEntry[] D = null!;
            internal bool[] IsBranch = null!, IsLinkBranch = null!, IsUnconditional = null!;
            internal int[] StaticTarget = null!;
            internal bool[] FlagReader = null!, FlagProducer = null!;
            internal bool StickyReader;
            internal int RootPair, Region, PairTotal;
            internal bool Full;
            internal bool[] InProgram = null!, Root = null!, WorstRoot = null!;
        }

        // reg = a VU1 code address of the program being emitted: a pair index (scale 1), a
        // Position (2) or a byte address (8). A smartV2 image runs at every address its
        // program is loaded at, so there the placement's distance is added (SmartImageDelta).
        // Clobbers the flags.
        private static void EmitCodeAddress(X64Emitter x, X64Reg reg, int value, int scale)
        {
            if (!_smartV2Emit)
            {
                x.MovReg32Imm32(reg, value);
                return;
            }
            x.Mov32(reg, Reg.State, St.SmartImageDelta);
            if (scale != 1)
                x.Shl32Imm(reg, scale == 2 ? (byte)1 : (byte)3);
            x.Add32Imm(reg, value);
        }

        // [baseReg + disp] = that address. smartV2 clobbers RAX and the flags.
        private static void EmitStoreCodeAddress(X64Emitter x, X64Reg baseReg, int disp, int value, int scale)
        {
            if (!_smartV2Emit)
            {
                x.MovMem32Imm32(baseReg, disp, value);
                return;
            }
            EmitCodeAddress(x, RAX, value, scale);
            x.MovMem32(baseReg, disp, RAX);
        }

        private static void EmitStoreWrittenVf(X64Emitter x, List<int> cachedVf, uint writtenVf)
        {
            for (int k = 0; k < cachedVf.Count; k++)
                if (((writtenVf >> cachedVf[k]) & 1) != 0)
                    x.MovdquStore(Reg.Vu, Vu.VF + cachedVf[k] * 16, (byte)_smartVfCache[cachedVf[k]]);
            for (int r = 1; r < 16; r++)
                if (_smartViHost[r] >= 0 && ((_smartViWritten >> r) & 1) != 0)
                    x.MovMem16FromReg16(Reg.Vu, Vu.VI + r * 2, (X64Reg)_smartViHost[r]);
        }

        // The VI the pair writes, 0 for none.
        private static int ViTarget(in VU1.VU_ICacheEntry p) => p.I_BIT ? 0 : p.LowerIndex switch
        {
            L.ASM_LOWER_IADD or L.ASM_LOWER_ISUB or L.ASM_LOWER_IAND or L.ASM_LOWER_IOR => p.L_ID,
            L.ASM_LOWER_IADDI or L.ASM_LOWER_IADDIU or L.ASM_LOWER_ISUBIU or L.ASM_LOWER_MTIR or
            L.ASM_LOWER_ILW or L.ASM_LOWER_ILWR or L.ASM_LOWER_SQI or L.ASM_LOWER_SQD or
            L.ASM_LOWER_FMAND or L.ASM_LOWER_FMEQ or L.ASM_LOWER_FMOR or
            L.ASM_LOWER_FSAND or L.ASM_LOWER_FSEQ or L.ASM_LOWER_FSOR or L.ASM_LOWER_FCGET or
            L.ASM_LOWER_BAL or L.ASM_LOWER_JALR or L.ASM_LOWER_XTOP or L.ASM_LOWER_XITOP => p.L_IT,
            L.ASM_LOWER_LQI or L.ASM_LOWER_LQD => p.L_IS,
            L.ASM_LOWER_FCAND or L.ASM_LOWER_FCEQ or L.ASM_LOWER_FCOR => 1,
            _ => 0,
        };

        // The kept VIs some pair of the program writes.
        private static uint _smartViWritten;

        private static void EmitLoadKeptVi(X64Emitter x)
        {
            for (int r = 1; r < 16; r++)
                if (_smartViHost[r] >= 0)
                    x.Movsx32FromMem16((X64Reg)_smartViHost[r], Reg.Vu, Vu.VI + r * 2);
        }

        private static void EmitSetVfWindow(X64Emitter x)
        {
            if (_smartVfWindow < 0)
                return;
            x.Lea64(Reg.Cycles, Reg.Vu, Vu.VF + _smartVfWindow * 16 + VfWindowMiddle);
        }

        // The program ends, Position set: R13 = now and the cached registers in their slots.
        // The rest of what leaving takes is the stop's own (stopBlock).
        private static void EmitStopJump(X64Emitter x, List<int> cachedVf, uint writtenVf)
        {
            EmitSmartNow(x);
            EmitStoreWrittenVf(x, cachedVf, writtenVf);
            EmitJumpToRoutine(x, Routine.FinishProgram);
        }

        // On into another program, R10 > 0 just tested, RAX = Position and stored: the written
        // cached registers back to their slots (the target's entry loads its own), then what
        // dispatch does with a filled row. An empty row goes to dispatch, which compiles it.
        private static void EmitCrossProgramJump(X64Emitter x, List<int> cachedVf, uint writtenVf)
        {
            EmitStoreWrittenVf(x, cachedVf, writtenVf);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovReg32Reg32(RCX, RAX);
            x.Shl64Imm(RCX, 5);                             // 32-byte rows, Entry at +0
            x.MovReg64Imm64(R11, (long)_smartV2Rows);
            x.Mov64BaseIndex(R11, R11, RCX);
            x.Test64RegReg(R11, R11);
            int empty = x.JzRel32Placeholder();
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);
            x.JmpReg(R11);
            x.PatchRel32(empty, x.Position);
            EmitJumpToRoutine(x, SmartToDispatchSlot);
        }

        internal static SmartV2Compiled CompileSmartV2Program(int rootPair, int[] regionOf, bool[]? stopAt)
        {
            SmartV2Plan? plan = DiscoverSmartV2Program(rootPair, regionOf, stopAt);
            return plan == null ? null! : EmitSmartV2Program(plan);
        }

        // The program's identity apart from where it sits: its pairs relative to the lowest
        // one (base), their words, its roots in discovery order, the worst-case roots, the
        // words at every static branch target, and the one whole-image input (a sticky STATUS
        // reader anywhere). Two plans with equal keys compile to the same code. plain: nothing in it depends on where it sits -- no pair 0, nothing
        // within two pairs of the end of micro memory, every static target inside it without
        // wrapping -- so one image serves it at every plain base.
        internal static int[] SmartV2PlanKey(SmartV2Plan plan, out int basePair, out bool plain)
        {
            const int PairCount = PairIndexMask + 1;
            bool[] inProgram = plan.InProgram;
            VU1.VU_ICacheEntry[] d = plan.D;
            uint[] code = _vu.CodeMem;
            basePair = -1;
            int last = -1;
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                if (basePair < 0)
                    basePair = i;
                last = i;
            }
            plain = basePair > 0 && last + 2 < PairCount;
            var key = new List<int>(8 + plan.PairTotal * 4);
            key.Add(plan.Full ? 1 : 0);
            key.Add(plan.StickyReader ? 1 : 0);
            key.Add(plan.PairTotal);
            for (int i = basePair; i >= 0 && i <= last; i++)
            {
                if (!inProgram[i])
                    continue;
                key.Add(i - basePair);
                key.Add((int)code[i * 2]);
                key.Add((int)code[i * 2 + 1]);
                key.Add((plan.Root[i] ? 1 : 0) | (plan.WorstRoot[i] ? 2 : 0));
                if (plan.IsBranch[i] && !d[i].I_BIT && d[i].LowerIndex is not (L.ASM_LOWER_JR or L.ASM_LOWER_JALR))
                {
                    int target = i + 1 + d[i].L_IMM11;
                    if (target < 0 || target >= PairCount)
                        plain = false;
                    int t = target & PairIndexMask;
                    key.Add(target - basePair);
                    key.Add((int)code[t * 2]);
                    key.Add((int)code[t * 2 + 1]);
                }
            }
            // What emission reads just outside the program: the pair before each run (a
            // branch whose delay pair the run starts with -- its kind, target, and whether the
            // pairs it hands to read a VI) and whether the pair after each run reads a VI.
            for (int i = basePair; i >= 0 && i <= last; i++)
            {
                if (!inProgram[i])
                    continue;
                if (i == 0 || !inProgram[i - 1])
                {
                    int b = (i - 1) & PairIndexMask;
                    key.Add(-2);
                    key.Add(i - basePair);
                    if (i > 0 && plan.IsBranch[b])
                    {
                        int t = plan.StaticTarget[b];
                        key.Add(t < 0 ? int.MinValue : t - basePair);
                        key.Add((plan.IsUnconditional[b] ? 1 : 0) |
                            (t >= 0 && BranchReadsVi(d[t]) ? 2 : 0) |
                            (BranchReadsVi(d[(b + 2) & PairIndexMask]) ? 4 : 0));
                    }
                    else
                        key.Add(int.MaxValue);
                }
                if (!inProgram[(i + 1) & PairIndexMask])
                {
                    key.Add(-3);
                    key.Add(i - basePair);
                    key.Add(BranchReadsVi(d[(i + 1) & PairIndexMask]) ? 1 : 0);
                }
            }
            List<int> roots = _smartGenericCollections.Roots;
            key.Add(-1);
            for (int r = 0; r < roots.Count; r++)
                key.Add(roots[r] - basePair);
            return key.ToArray();
        }

        private static bool BranchReadsVi(in VU1.VU_ICacheEntry p) =>
            !p.I_BIT && p.LowerIndex is L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ;

        // A compiled program sitting delta pairs past where it was compiled: the same image,
        // entered through this placement's own stubs, which say where it sits. Only plain
        // programs are placed anywhere but their own base.
        internal static SmartV2Compiled PlaceSmartV2Program(SmartV2Compiled master, int delta)
        {
            const int PairCount = PairIndexMask + 1;
            var placed = new SmartV2Compiled
            {
                InProgram = new bool[PairCount],
                EntryOffset = new int[PairCount],
                PairCount = master.PairCount,
                RootCount = master.RootCount,
            };
            System.Array.Fill(placed.EntryOffset, -1);
            var x = new X64Emitter();
            var jumps = new List<(int Site, int Target)>();
            for (int i = 0; i < PairCount; i++)
            {
                int to = i + delta;
                if (!master.InProgram[i] || (uint)to >= PairCount)
                    continue;
                placed.InProgram[to] = true;
                if (master.EntryOffset[i] < 0)
                    continue;
                placed.EntryOffset[to] = x.Position;
                x.MovMem32Imm32(Reg.State, St.SmartImageDelta, delta);
                jumps.Add((x.JmpRel32Placeholder(), master.EntryOffset[i]));
            }
            byte* stubs = (byte*)SmartV2Arena.Take(x.Position);
            x.Code.CopyTo((IntPtr)stubs);
            // Both sit in the smartV2 range, far smaller than a rel32's reach.
            foreach ((int site, int target) in jumps)
                *(int*)(stubs + site) = checked((int)((byte*)master.Image + target - (stubs + site + 4)));
            placed.Image = (IntPtr)stubs;
            placed.ImageBytes = x.Position;
            JITx86ExecutableMemory.NameArenaRegion(placed.Image, placed.ImageBytes, "smartV2 entry stubs", System.Array.Empty<int>());
            return placed;
        }

        internal static SmartV2Plan? DiscoverSmartV2Program(int rootPair, int[] regionOf, bool[]? stopAt)
        {
            SmartArrayScratch arrayScratch = _smartGenericArrays;
            if (arrayScratch == null)
                _smartGenericArrays = arrayScratch = new SmartArrayScratch();

            SmartGenericCollections collections = _smartGenericCollections;
            if (collections == null)
                _smartGenericCollections = collections = new SmartGenericCollections();
            else
                collections.Reset();

            if (!Initialized)
                return null;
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
            // From each root: fall-through, every static branch target, every link point a
            // JR comes back to, the delay pair of every branch. The E-bit pair's delay pair
            // and an unconditional branch's delay pair end a straight line. A computed jump
            // (JR/JALR) is not followed: where it lands is found at run time.
            //
            // Nothing outside the root's region is taken in, nor (for an entry stub) any
            // pair that already has an entry: the line ends there and continues through
            // dispatch. The one exception is a branch's delay pair, which always issues
            // with its branch.
            rootPair &= PairIndexMask;
            int region = regionOf[rootPair];
            bool[] inProgram = new bool[PairCount];
            bool[] root = new bool[PairCount];
            bool[] worstRoot = ReuseSmartScratch(ref arrayScratch.Bools, 3, PairCount);
            List<int> roots = collections.Roots;
            roots.Add(rootPair);
            root[rootPair] = true;
            if (stopAt == null)
            {
                // Every way into the region a launch or a continue takes: its first pair,
                // and the pair after each E-bit pair's delay pair.
                int first = rootPair;
                while (first > 0 && regionOf[first - 1] == region)
                    first--;
                if (!root[first])
                {
                    root[first] = true;
                    roots.Add(first);
                }
                // VIs that a JR/JALR jumps through, and every address VI00 + imm puts in
                // one of them: those pairs are entered by a computed jump.
                int jumpVis = 0;
                for (int p = first; p < PairCount && regionOf[p] == region; p++)
                    if (!d[p].I_BIT && d[p].LowerIndex is L.ASM_LOWER_JR or L.ASM_LOWER_JALR)
                        jumpVis |= 1 << (d[p].L_IS & 15);
                for (int p = first; p < PairCount && regionOf[p] == region; p++)
                {
                    // The pair after an E-bit pair's or an unconditional B/JR's delay pair
                    // is never fallen into: only a launch or a jump reaches it, so making it
                    // an entry costs nothing, and the region compiles every routine it holds
                    // at once instead of one stub per routine later.
                    int entered = -1;
                    if ((d[p].E_BIT || (!d[p].I_BIT && d[p].LowerIndex is L.ASM_LOWER_B or L.ASM_LOWER_JR)) &&
                        p + 2 < PairCount)
                        entered = p + 2;
                    else if (!d[p].I_BIT && d[p].LowerIndex == L.ASM_LOWER_IADDIU && d[p].L_IS == 0 &&
                             ((jumpVis >> (d[p].L_IT & 15)) & 1) != 0)
                        entered = (int)(d[p].L_IMM15 & PairIndexMask);
                    if (entered >= 0 && regionOf[entered] == region && !root[entered])
                    {
                        root[entered] = true;
                        roots.Add(entered);
                    }
                }
            }
            int pairTotal = 0;
            for (int r = 0; r < roots.Count; r++)
            {
                int p = roots[r];
                bool last = false;
                bool delay = false;
                for (int guard = 0; guard < PairCount; guard++)
                {
                    if (inProgram[p])
                        break;
                    bool foreign = regionOf[p] != region || (stopAt != null && stopAt[p] && p != roots[r]);
                    if (foreign && !delay)
                        break;
                    inProgram[p] = true;
                    pairTotal++;
                    if (last || foreign)
                        break;

                    delay = false;
                    if (d[p].E_BIT)
                        last = true;
                    else if (isBranch[p])
                    {
                        delay = true;
                        int t = staticTarget[p];
                        if (t >= 0 && !root[t] && regionOf[t] == region && (stopAt == null || !stopAt[t]))
                        {
                            root[t] = true;
                            roots.Add(t);
                        }
                        if (isLinkBranch[p])
                        {
                            // A JR brings the program back here from wherever it went,
                            // with a pipeline the compiler cannot see.
                            int link = (p + 2) & PairIndexMask;
                            if (regionOf[link] == region && (stopAt == null || !stopAt[link]))
                            {
                                worstRoot[link] = true;
                                if (!root[link])
                                {
                                    root[link] = true;
                                    roots.Add(link);
                                }
                            }
                        }
                        if (isUnconditional[p])
                            last = true;
                    }
                    if (p + 1 >= PairCount)
                        break;
                    p++;
                }
            }

            return new SmartV2Plan
            {
                CompileStarted = compileStarted,
                D = d,
                IsBranch = isBranch,
                IsLinkBranch = isLinkBranch,
                IsUnconditional = isUnconditional,
                StaticTarget = staticTarget,
                FlagReader = flagReader,
                FlagProducer = flagProducer,
                StickyReader = stickyReader,
                RootPair = rootPair,
                Region = region,
                PairTotal = pairTotal,
                Full = stopAt == null,
                InProgram = inProgram,
                Root = root,
                WorstRoot = worstRoot,
            };
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        internal static SmartV2Compiled EmitSmartV2Program(SmartV2Plan plan)
        {
            const int PairCount = PairIndexMask + 1;
            // The scratch the plan was discovered in (a plan is emitted before the next one
            // is discovered).
            SmartArrayScratch arrayScratch = _smartGenericArrays;
            SmartGenericCollections collections = _smartGenericCollections;
            long compileStarted = plan.CompileStarted;
            VU1.VU_ICacheEntry[] d = plan.D;
            bool[] isBranch = plan.IsBranch;
            bool[] isLinkBranch = plan.IsLinkBranch;
            bool[] isUnconditional = plan.IsUnconditional;
            int[] staticTarget = plan.StaticTarget;
            bool[] flagReader = plan.FlagReader;
            bool[] flagProducer = plan.FlagProducer;
            bool stickyReader = plan.StickyReader;
            int region = plan.Region;
            bool full = plan.Full;
            bool[] inProgram = plan.InProgram;
            bool[] root = plan.Root;
            bool[] worstRoot = plan.WorstRoot;
            List<int> roots = collections.Roots;
            int pairTotal = plan.PairTotal;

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
            byte[] flagWays = new byte[PairCount];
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
                                        // A T/D pair can stop the program right after itself: what is newest
                                        // there is observable. Only the E bit makes the NEXT pair the last one.
                                        bool stopsHere = d[j].T_BIT || d[j].D_BIT;
                                        int nKind = d[j].E_BIT ? 2 : isBranch[j] ? 1 : 0;
                                        value = (stopsHere && age < 0) || !inProgram[n] || obs[(n * 3 + nKind) * 5 + (next + 1)];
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
                        // Its own flags are what an exit right after it sees: a T/D pair, or the
                        // last pair of an E-bit stop (the pair after the E-bit pair).
                        bool lastHere = d[i].T_BIT || d[i].D_BIT || (i > 0 && inProgram[i - 1] && d[i - 1].E_BIT);
                        int nKind = d[i].E_BIT ? 2 : isBranch[i] ? 1 : 0;
                        passResult[i] = lastHere || !inProgram[n] || obs[(n * 3 + nKind) * 5];
                        // A delay pair hands over to its branch's target (and, for a conditional branch,
                        // the pair after it) -- not simply to the next pair. A computed target or a branch
                        // in the delay pair is unknown ground: its flags stay.
                        if (!lastHere && i > 0 && inProgram[i - 1] && isBranch[i - 1])
                        {
                            int b = i - 1;
                            int t = staticTarget[b];
                            if (d[b].LowerIndex is L.ASM_LOWER_JR or L.ASM_LOWER_JALR || t < 0 || isBranch[i] || d[i].E_BIT)
                                passResult[i] = true;
                            else
                            {
                                passResult[i] = passResult[i] || !inProgram[t] || obs[(t * 3) * 5];
                                if (!passResult[i] && !isUnconditional[b])
                                {
                                    int f = (b + 2) & PairIndexMask;
                                    passResult[i] = !inProgram[f] || obs[(f * 3) * 5];
                                }
                            }
                        }
                    }

                    if (pass < 2)
                        for (int i = 0; i < PairCount; i++)
                            superseders[i] = passResult[i];
                }

                for (int i = 0; i < PairCount; i++)
                    visibleMacStatus[i] = passResult[i] ||
                        (superseders[i] && inProgram[i] && flagProducer[i]);

                // The flags of a conditional branch's own pair and of its delay pair are often seen
                // on one way out only (a loop's exit). The newest producer four pairs behind an
                // observer is seen from its own way out, so on the other way nothing misses them.
                for (int b = 0; b < PairCount - 1; b++)
                {
                    int slot = b + 1;
                    int t = staticTarget[b];
                    if (!inProgram[b] || !isBranch[b] || isUnconditional[b] || t < 0 || isBranch[slot] ||
                        (b > 0 && inProgram[b - 1] && (isBranch[b - 1] || d[b - 1].E_BIT)) ||
                        d[b].E_BIT || d[b].T_BIT || d[b].D_BIT || d[slot].E_BIT || d[slot].T_BIT || d[slot].D_BIT)
                        continue;
                    int f = (b + 2) & PairIndexMask;
                    byte Ways(int age)
                    {
                        bool taken = !inProgram[t] || obs[(t * 3) * 5 + (age + 1)];
                        bool notTaken = !inProgram[f] || obs[(f * 3) * 5 + (age + 1)];
                        return (byte)(taken ? notTaken ? FlagWaysBoth : FlagWaysTaken : notTaken ? FlagWaysNotTaken : FlagWaysNone);
                    }
                    if (visibleMacStatus[slot])
                        flagWays[slot] = Ways(-1);
                    if (visibleMacStatus[b] && !flagReader[slot])
                        flagWays[b] = Ways(superseders[slot] ? 1 : -1);
                }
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
            int missingEmitters = 0;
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
                    missingEmitters++;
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
            // The same per lane (bit 4 * reg + lane, lane 0 = x .. 3 = w): an op reads only
            // its DEST lanes (or one broadcast lane), so a register a partial write left
            // "unknown" still needs no clamp where those lanes are known (VuLaneBits).
            UInt128[] laneIn = new UInt128[PairCount];
            // ACC lanes in range on the way in (AND at every join): every op that writes
            // ACC leaves the lanes it writes in range; the others keep what they held.
            byte[] accIn = new byte[PairCount];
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
                laneIn[p] = 0xF;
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
                    laneIn[i] = 0xF;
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
                UInt128 laneOut = laneIn[p];
                int upperTarget = UpperTarget(in pd);
                if (upperTarget != 0 && pd.U_DEST != 0)
                {
                    int uo = pd.UpperIndex;
                    bool inRange;
                    // An arithmetic result is in range by construction (EmitArithmetic).
                    if (flagProducer[p])
                        inRange = true;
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
                    bool keep = inRange && (pd.U_DEST == 15 || ((clampOut >> upperTarget) & 1) != 0);
                    clampOut = keep ? clampOut | (1u << upperTarget) : clampOut & ~(1u << upperTarget);
                    int written = uo == U.ASM_UPPER_OPMSUB ? pd.U_DEST & 14 : pd.U_DEST;
                    UInt128 lanes = (UInt128)VuLaneBits(written) << (4 * upperTarget);
                    laneOut = inRange ? laneOut | lanes : laneOut & ~lanes;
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
                        UInt128 lanes = (UInt128)VuLaneBits(pd.L_DEST) << (4 * lowerTarget);
                        laneOut = inRange ? laneOut | lanes : laneOut & ~lanes;
                    }
                }
                clampOut |= 1u;
                laneOut |= 0xF;
                // A register whose four lanes are known is known.
                for (int r = 1; r < 32; r++)
                    if (((laneOut >> (4 * r)) & 0xF) == 0xF)
                        clampOut |= 1u << r;
                // ACC: written (clamped) by the accumulator forms; a partial write keeps the
                // old lanes, so it is in range only if they were.
                byte accOut = accIn[p];
                if (flagProducer[p] && pd.U_DEST != 0)
                {
                    int uo = pd.UpperIndex;
                    bool cross = uo is U.ASM_UPPER_OPMULA or U.ASM_UPPER_OPMSUB;
                    int accVariant = ArithmeticVariant(uo, out _);
                    bool writesAcc = cross ? uo == U.ASM_UPPER_OPMULA : accVariant >= 1 && accVariant <= 7;
                    if (writesAcc)
                        accOut |= (byte)(cross ? 14 : pd.U_DEST);
                }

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
                    {
                        clampIn[succ] = clampOut;
                        laneIn[succ] = laneOut;
                        accIn[succ] = accOut;
                    }
                    else
                    {
                        if ((clampIn[succ] & clampOut) != clampIn[succ])
                        {
                            clampIn[succ] &= clampOut;
                            changed = true;
                        }
                        if ((laneIn[succ] & laneOut) != laneIn[succ])
                        {
                            laneIn[succ] &= laneOut;
                            changed = true;
                        }
                        if ((accIn[succ] & accOut) != accIn[succ])
                        {
                            accIn[succ] &= accOut;
                            changed = true;
                        }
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
            // How many loops hold each pair, uncapped: the weight saturates at 128 under a
            // few nested loops, and a pair one loop deeper must still count as hotter.
            int[] loopDepth = new int[PairCount];
            // The loop head each loop's back edge (its branch's delay pair) returns to, or -1.
            int[] backEdgeHead = new int[PairCount];
            for (int i = 0; i < PairCount; i++)
                backEdgeHead[i] = -1;
            for (int i = 0; i < PairCount; i++)
                pairHotWeight[i] = inProgram[i] ? 1 : 0;
            for (int b = 0; b < PairCount; b++)
            {
                int t = staticTarget[b];
                if (!inProgram[b] || !isBranch[b] || t < 0 || t > b || !inProgram[t])
                    continue;

                // A backward branch from past a loop's back edge into that loop's middle is a
                // rejoin, not a loop: out-of-line code (a side case the loop branched out to)
                // coming back. Loops nest or stand apart; a range that starts inside another
                // loop and ends beyond it covers that loop's tail and everything after it, and
                // weighting it made the rarely run side path as hot as the loop it returns to.
                bool rejoin = false;
                for (int a = 0; a < PairCount && !rejoin; a++)
                {
                    int ta = staticTarget[a];
                    rejoin = a != b && inProgram[a] && isBranch[a] && ta >= 0 && ta <= a &&
                        ta < t && t < a && a < b;
                }
                if (rejoin)
                    continue;

                // The delay pair belongs to the loop iteration too. 32x is intentionally
                // aggressive: these loops are where VU1 spends almost all of its runtime,
                // and cache selection has zero guest-visible semantics.
                int end = b + 1 < PairCount && inProgram[b + 1] ? b + 1 : b;
                for (int i = t; i <= end; i++)
                    if (inProgram[i])
                    {
                        pairHotWeight[i] = System.Math.Min(128, pairHotWeight[i] + 31);
                        loopDepth[i]++;
                    }
                if (end > b)
                    backEdgeHead[end] = t;
            }

            // A BAL subroutine runs once per call: a routine called from more than one site
            // is a per-element kernel -- as hot as a loop body per site (32x, capped) --
            // which no backward branch shows, since it is left through JR.
            // The body is what flows from the BAL target up to the JR returning from it:
            // fallthrough, static branches, the return after a nested call (whose own body
            // is its own), ending after a JR's delay pair or at a stop.
            {
                int[] callWeight = new int[PairCount];
                for (int b = 0; b < PairCount; b++)
                {
                    int t = staticTarget[b];
                    if (inProgram[b] && !d[b].I_BIT && d[b].LowerIndex == L.ASM_LOWER_BAL && t >= 0 && inProgram[t])
                        callWeight[t] = System.Math.Min(128, callWeight[t] + 32 * pairHotWeight[b]);
                }
                int[] bodyMark = new int[PairCount];
                int[] bodyStack = new int[PairCount];
                for (int t = 0; t < PairCount; t++)
                {
                    if (callWeight[t] < 64)
                        continue;
                    int top = 0;
                    bodyStack[top++] = t;
                    bodyMark[t] = t + 1;
                    int visited = 0;
                    while (top > 0 && visited < 512)
                    {
                        int i = bodyStack[--top];
                        visited++;
                        pairHotWeight[i] = System.Math.Min(128, System.Math.Max(pairHotWeight[i],
                            System.Math.Min(128, pairHotWeight[i] * callWeight[t])));
                        // Where this pair hands over: after a delay pair, the branch's
                        // target (not a call's) and, unless it was a JR or a B, the pair
                        // after; after a stop's pair, nowhere; otherwise the next pair.
                        int n0 = -1, n1 = -1;
                        int before = i - 1;
                        if (before >= 0 && inProgram[before] && isBranch[before] && i != t)
                        {
                            int bop = d[before].LowerIndex;
                            if (bop is not (L.ASM_LOWER_BAL or L.ASM_LOWER_JALR))
                                n0 = staticTarget[before];
                            if (bop is not (L.ASM_LOWER_JR or L.ASM_LOWER_B))
                                n1 = i + 1;
                        }
                        else if (!(before >= 0 && inProgram[before] && d[before].E_BIT && i != t))
                            n1 = i + 1;
                        if (n0 >= 0 && n0 < PairCount && inProgram[n0] && bodyMark[n0] != t + 1)
                        {
                            bodyMark[n0] = t + 1;
                            bodyStack[top++] = n0;
                        }
                        if (n1 >= 0 && n1 < PairCount && inProgram[n1] && bodyMark[n1] != t + 1)
                        {
                            bodyMark[n1] = t + 1;
                            bodyStack[top++] = n1;
                        }
                    }
                }
            }

            // A BAL's return site (the pair after its delay pair) has no static way in: the JR
            // that returns there is a computed jump. Its ways in are the delay pairs of the JRs
            // that end the called routine's body (walked as above: nested calls skipped, no
            // branch followed past a JR), so its fast copy can assume the pipe they leave
            // instead of an empty one. Speed only -- any assumed pipe is correct.
            List<int>[] retWays = new List<int>[PairCount];
            var bodyReturns = new Dictionary<int, List<int>>();
            int[] retMark = new int[PairCount];
            int[] retStack = new int[PairCount];
            for (int b = 0; b + 2 < PairCount; b++)
            {
                int t = staticTarget[b];
                int r = b + 2;
                if (!inProgram[b] || d[b].I_BIT || d[b].LowerIndex != L.ASM_LOWER_BAL || t < 0 ||
                    !inProgram[t] || !inProgram[b + 1] || !inProgram[r])
                    continue;
                if (!bodyReturns.TryGetValue(t, out List<int> returns))
                {
                    returns = new List<int>();
                    int top = 0;
                    retStack[top++] = t;
                    retMark[t] = t + 1;
                    int visited = 0;
                    while (top > 0 && visited < 512)
                    {
                        int i = retStack[--top];
                        visited++;
                        int n0 = -1, n1 = -1;
                        int before = i - 1;
                        if (before >= 0 && inProgram[before] && isBranch[before] && i != t)
                        {
                            int bop = d[before].LowerIndex;
                            if (bop == L.ASM_LOWER_JR)
                            {
                                returns.Add(i);                  // the delay pair the return leaves from
                                continue;
                            }
                            if (bop is not (L.ASM_LOWER_BAL or L.ASM_LOWER_JALR))
                                n0 = staticTarget[before];
                            if (bop != L.ASM_LOWER_B)
                                n1 = i + 1;
                        }
                        else if (!(before >= 0 && inProgram[before] && d[before].E_BIT && i != t))
                            n1 = i + 1;
                        if (n0 >= 0 && n0 < PairCount && inProgram[n0] && retMark[n0] != t + 1)
                        {
                            retMark[n0] = t + 1;
                            retStack[top++] = n0;
                        }
                        if (n1 >= 0 && n1 < PairCount && inProgram[n1] && retMark[n1] != t + 1)
                        {
                            retMark[n1] = t + 1;
                            retStack[top++] = n1;
                        }
                    }
                    bodyReturns[t] = returns;
                }
                if (returns.Count == 0)
                    continue;
                retWays[r] ??= new List<int>();
                retWays[r].AddRange(returns);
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
            // Every VF some pair of the program names as a destination. The others still hold
            // what their slots do, so a jump to another program has nothing to put back.
            uint writtenVf = 0;
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                VU1.VU_ICacheEntry cp = d[i];
                writtenVf |= 1u << UpperTarget(in cp);
                if (!cp.I_BIT)
                    writtenVf |= 1u << LowerTarget(in cp);
            }
            // the hot VIs in RDI, R14 and R15
            // Kept as the cached VFs are: loaded where the program is entered, stored where
            // it is left.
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
            _smartViWritten = 0;
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i])
                    continue;
                int target = ViTarget(in d[i]);
                ScoreVi(target, pairHotWeight[i]);
                _smartViWritten |= 1u << target;
            }
            Array.Fill(_smartViHost, -1);
            int keptVi = 0;
            for (; keptVi < SmartViHosts.Length; keptVi++)
            {
                int best = 0;
                for (int r = 1; r < 16; r++)
                    if (_smartViHost[r] < 0 && viScore[r] > (best == 0 ? 1 : viScore[best]))
                        best = r;
                if (best == 0)
                    break;
                _smartViHost[best] = (int)SmartViHosts[keptVi];
            }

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

            // The sixteen registers with the most uses left in memory, of those RBX needs a
            // long displacement for.
            _smartVfWindow = -1;
            int reach = (-128 - Vu.VF) / 16, windowScore = 0;
            for (int first = 0; first + 16 <= reach; first++)
            {
                int score = 0;
                for (int r = first; r < first + 16; r++)
                    if (_smartVfCache[r] < 0)
                        score += vfUses[r];
                if (score > windowScore)
                {
                    windowScore = score;
                    _smartVfWindow = first;
                }
            }

            // The cached registers' home slots, in XMM order, for every flush. Unused
            // registers flush into a dummy. Allocated once per compiled program, in the
            // smartV2 range, so it goes when the program's code does.
            long cacheMapAddress = 0;
            if (cachedVf.Count != 0 || keptVi != 0 || _smartVfWindow >= 0)
            {
                ulong* cacheMap = (ulong*)SmartV2Arena.Take((SmartCacheMapWindow + 1) * 8);
                cacheMap[SmartCacheMapWindow] = (ulong)((byte*)_vu.v1registers + Vu.Base + Vu.VF +
                    _smartVfWindow * 16 + VfWindowMiddle);
                for (int k = 0; k < SmartCacheXmmCount + SmartViHosts.Length; k++)
                    cacheMap[k] = (ulong)&_vu.runState->SmartCacheDummy;
                for (int k = 0; k < cachedVf.Count; k++)
                    cacheMap[_smartVfCache[cachedVf[k]] - SmartCacheFirstXmm] =
                        (ulong)((byte*)_vu.v1registers + Vu.Base + Vu.VF + cachedVf[k] * 16);
                for (int r = 1; r < 16; r++)
                    if (_smartViHost[r] >= 0)
                        cacheMap[SmartCacheXmmCount + Array.IndexOf(SmartViHosts, (X64Reg)_smartViHost[r])] =
                            (ulong)((byte*)_vu.v1registers + Vu.Base + Vu.VI + r * 2);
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
            uint[] fIn0 = ReuseSmartScratch(ref arrayScratch.Uints, 1, PairCount + SmartV2CopyMax), fIn1 = ReuseSmartScratch(ref arrayScratch.Uints, 2, PairCount + SmartV2CopyMax), fIn2 = ReuseSmartScratch(ref arrayScratch.Uints, 3, PairCount + SmartV2CopyMax);
            uint[] fMid0 = ReuseSmartScratch(ref arrayScratch.Uints, 4, PairCount + SmartV2CopyMax), fMid1 = ReuseSmartScratch(ref arrayScratch.Uints, 5, PairCount + SmartV2CopyMax), fMid2 = ReuseSmartScratch(ref arrayScratch.Uints, 6, PairCount + SmartV2CopyMax);
            uint[] fOut0 = ReuseSmartScratch(ref arrayScratch.Uints, 7, PairCount + SmartV2CopyMax), fOut1 = ReuseSmartScratch(ref arrayScratch.Uints, 8, PairCount + SmartV2CopyMax), fOut2 = ReuseSmartScratch(ref arrayScratch.Uints, 9, PairCount + SmartV2CopyMax);
            int[] fStall = ReuseSmartScratch(ref arrayScratch.Ints, 4, PairCount + SmartV2CopyMax);
            bool[] fHas = ReuseSmartScratch(ref arrayScratch.Bools, 10, PairCount + SmartV2CopyMax);
            int[] landHead = ReuseSmartScratch(ref arrayScratch.Ints, 5, PairCount);       // delay pairs whose branch lands here (linked)
            int[] landNext = ReuseSmartScratch(ref arrayScratch.Ints, 6, PairCount);
            // Q/P prediction, for speed only: the cycles still left on Q and P as each pair
            // issues, along the same hottest way in. A Q/P interlock pair is compiled to
            // leave the FMAC pipe aged by the wait the model sees there (fWait, 0..3; 3 means
            // 3 or more, which retires every stage). The fast copy carries on when the
            // run-time wait gives exactly that pipe and goes live otherwise, as any wait did
            // before. Every fast stall after the pair follows from the pipe it leaves, so a
            // wrong prediction only costs the live stretch.
            int[] qIn = ReuseSmartScratch(ref arrayScratch.Ints, 40, PairCount + SmartV2CopyMax), pIn = ReuseSmartScratch(ref arrayScratch.Ints, 41, PairCount + SmartV2CopyMax);
            int[] qOut = ReuseSmartScratch(ref arrayScratch.Ints, 42, PairCount + SmartV2CopyMax), pOut = ReuseSmartScratch(ref arrayScratch.Ints, 43, PairCount + SmartV2CopyMax);
            int[] fWait = ReuseSmartScratch(ref arrayScratch.Ints, 45, PairCount + SmartV2CopyMax);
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
            // Pair j entered with pipe a0-a2 and Q/P countdowns qa/pa: its stall, the pipe
            // after it and after the predicted wait, and what it leaves -- stored at copy ci
            // (the pair's fast copy, or one of its alternative fast copies).
            void PipeAt(int j, int ci, uint a0, uint a1, uint a2, int qa, int pa)
            {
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

                // The predicted Q/P wait at this pair, after its FMAC stall.
                int jop = pj.I_BIT ? -1 : pj.LowerIndex;
                bool qLock = jop >= 0 && (LowerWritesQ(jop) || jop == L.ASM_LOWER_WAITQ);
                bool pLock = jop >= 0 && (LowerWritesP(jop) || jop == L.ASM_LOWER_WAITP);
                int qr = Math.Max(0, qa - s), pr = Math.Max(0, pa - s);
                int wait = qLock ? qr : pLock ? pr : 0;
                int aged = SmartV2PredictDrain ? Math.Min(wait, 3) : 0;
                qr = qLock ? 0 : Math.Max(0, qr - wait);
                pr = pLock ? 0 : Math.Max(0, pr - wait);
                if (jop >= 0 && LowerWritesQ(jop))
                    qr = jop == L.ASM_LOWER_RSQRT ? 13 : 7;
                if (jop >= 0 && LowerWritesP(jop))
                    pr = jop switch
                    {
                        L.ASM_LOWER_ESADD => 11,
                        L.ASM_LOWER_ERLENG => 24,
                        L.ASM_LOWER_ELENG or L.ASM_LOWER_ERSADD or L.ASM_LOWER_ERSQRT => 18,
                        _ => 12,
                    };
                qIn[ci] = qa; pIn[ci] = pa;
                qOut[ci] = Math.Max(0, qr - 1); pOut[ci] = Math.Max(0, pr - 1);
                fWait[ci] = aged;

                fIn0[ci] = a0; fIn1[ci] = a1; fIn2[ci] = a2;
                fMid0[ci] = m0; fMid1[ci] = m1; fMid2[ci] = m2;
                // The pipe after the predicted wait; another wait goes live.
                uint w0 = m0, w1 = m1;
                for (int c = 0; c < aged; c++) { w1 = w0; w0 = 0; }
                fOut0[ci] = producerWord[j]; fOut1[ci] = w0; fOut2[ci] = w1;
                fStall[ci] = s;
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
                    {
                        // A loop's own back edge decides its head (the loop's steady state);
                        // then the deeper way in, the hotter, the later.
                        bool kBack = backEdgeHead[k] == j, bestBack = best >= 0 && backEdgeHead[best] == j;
                        if (fHas[k] && (best < 0 || (kBack && !bestBack) ||
                                        (kBack == bestBack &&
                                         (loopDepth[k] > loopDepth[best] ||
                                          (loopDepth[k] == loopDepth[best] &&
                                           (pairHotWeight[k] > pairHotWeight[best] ||
                                            (pairHotWeight[k] == pairHotWeight[best] && k > best)))))))
                            best = k;
                    }
                    // No static way in: a BAL return site takes its routine's hottest return.
                    if (best < 0 && retWays[j] != null)
                        foreach (int k in retWays[j])
                            if (fHas[k] && (best < 0 || pairHotWeight[k] > pairHotWeight[best]))
                                best = k;
                    uint a0 = best >= 0 ? fOut0[best] : 0u;
                    uint a1 = best >= 0 ? fOut1[best] : 0u;
                    uint a2 = best >= 0 ? fOut2[best] : 0u;
                    int qa = best >= 0 ? qOut[best] : 0, pa = best >= 0 ? pOut[best] : 0;
                    if (fHas[j] && a0 == fIn0[j] && a1 == fIn1[j] && a2 == fIn2[j] && qa == qIn[j] && pa == pIn[j])
                        continue;

                    PipeAt(j, j, a0, a1, a2, qa, pa);
                    fHas[j] = true;
                    fChanged = true;
                }
                if (!fChanged)
                    break;
            }

            // ---- compile-time flag reads -------------------------------------------
            // A CLIP or MAC read sees the newest producer whose result is at least four
            // cycles old. Walking back from the reader through straight-line code -- no pair
            // on the way that anything else jumps into, no FSSET, no stop -- the number of
            // pairs is a producer's least age, and its exact age while nothing on that path
            // stalls (an FMAC interlock, DIV/SQRT/RSQRT/EFU/WAITQ/WAITP). Four pairs or more
            // are always enough; a closer producer needs its exact age. The one found stores
            // its word to a latch slot (slot = pair & 7) and the read becomes one load.
            // Anything else keeps the run-time scan.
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

                int age = 0;              // cycles from the pair at k to the reader's issue, at least
                bool exactAge = true;     // ... and at most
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
                    if (exactAge && (reader.FmacRead0 | reader.FmacRead1 | reader.FmacRead2 | reader.FmacRead3) != 0)
                    {
                        int cursor = k;
                        for (int back = 0; back < 3; back++)
                        {
                            if (cursor == 0 || root[cursor] || !inProgram[cursor - 1])
                            {
                                exactAge = false;
                                break;
                            }
                            uint writes = producerWord[--cursor];
                            if (DescriptorConflicts(writes & 0xFFFFu, in reader) ||
                                DescriptorConflicts(writes >> 16, in reader))
                            {
                                exactAge = false;
                                break;
                            }
                        }
                    }
                    age++;
                    k = prev;
                    VU1.VU_ICacheEntry pk = d[k];
                    int kop = pk.I_BIT ? -1 : pk.LowerIndex;
                    if (kop == L.ASM_LOWER_FSSET || pk.E_BIT || pk.T_BIT || pk.D_BIT)
                        break;
                    // It waits before it issues: only the pairs before it get older.
                    bool pairExact = exactAge;
                    if (LowerWritesQ(kop) || LowerWritesP(kop) || kop == L.ASM_LOWER_WAITQ || kop == L.ASM_LOWER_WAITP)
                        exactAge = false;

                    bool upperProduces = readsClip
                        ? pk.UpperIndex == U.ASM_UPPER_CLIP
                        : flagProducer[k] && visibleMacStatus[k];
                    bool lowerProduces = readsClip && !pk.I_BIT && pk.LowerIndex == L.ASM_LOWER_FCSET &&
                        pk.UpperIndex != U.ASM_UPPER_CLIP;
                    if (age < 4)
                    {
                        // In flight when the reader looks, if its age is known.
                        if (!pairExact && (readsClip ? upperProduces || lowerProduces : flagProducer[k]))
                            break;
                        continue;
                    }
                    if (!upperProduces && !lowerProduces)
                        continue;
                    found = k;
                    upperFound = upperProduces;
                    break;
                }
                if (found < 0)
                    continue;

                // The latch must not be rewritten between producer and reader by another
                // latching producer on the same slot, the reader's own pair and the other
                // half of the producer's included.
                bool clash = (upperFound ? lowerLatch[found] : upperLatch[found]) >= 0;
                for (int q = found + 1; q <= r && !clash; q++)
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
                for (int q = src + 1; q <= r; q++)
                    if ((q & 7) == (src & 7) && (upperLatch[q] >= 0 || lowerLatch[q] >= 0))
                    {
                        flagReadSource[r] = -1;
                        break;
                    }
            }

            // ---- the MAC bits a latched producer has to build ------------------------
            // FMAND VIt = VIs & MAC keeps only the bits VIs has set. When VIs was just set
            // to a constant -- IADDIU/IADDI/ISUBIU from VI00 on the straight line into the
            // read, nothing jumping in between -- the reader needs only those bits. A
            // producer whose MAC word reaches nothing but latched readers builds the union
            // of what they need; any other reader (FMOR, FMEQ, an unknown VIs) needs all 16.
            int[] macDemand = new int[PairCount];
            for (int r = 0; r < PairCount; r++)
            {
                if (flagReadSource[r] < 0 || d[r].I_BIT ||
                    d[r].LowerIndex is not (L.ASM_LOWER_FMAND or L.ASM_LOWER_FMEQ or L.ASM_LOWER_FMOR))
                    continue;
                int need = 0xFFFF;
                if (d[r].LowerIndex == L.ASM_LOWER_FMAND)
                {
                    int reg = d[r].L_IS;
                    if (reg == 0)
                        need = 0;
                    int k = r;
                    for (int steps = 0; reg != 0 && steps < 64; steps++)
                    {
                        if (root[k] || k == 0 || !inProgram[k - 1])
                            break;
                        k--;
                        VU1.VU_ICacheEntry pk = d[k];
                        if (pk.I_BIT)
                            continue;
                        int kop = pk.LowerIndex;
                        // Every VI a lower op can write (the full VU list).
                        int written = ViTarget(in pk);
                        if (written != reg)
                            continue;
                        if (pk.L_IS == 0 && kop is L.ASM_LOWER_IADDIU or L.ASM_LOWER_IADDI or L.ASM_LOWER_ISUBIU)
                        {
                            int imm = kop == L.ASM_LOWER_IADDI ? pk.L_IMM5 : pk.L_IMM15;
                            need = (kop == L.ASM_LOWER_ISUBIU ? -imm : imm) & 0xFFFF;
                        }
                        break;
                    }
                }
                macDemand[flagReadProducer[r]] |= need;
            }

            // ---- which producers the run-time flag pipe still needs ------------------
            // A producer whose only observers are reads resolved to its latch never has to
            // reach the four-deep pipe. The pipe is still what unresolved reads, FSSET, an
            // exit (the next program) and unknown control flow see, so the same backward
            // fixpoint as the MAC/STATUS liveness runs again with only those as observers:
            // kind 0 MAC/STATUS, kind 1 CLIP. Superseders are the producers that still
            // publish, from the same three-pass scheme, and all of them are kept publishing.
            // The end of the program (the E bit) sees neither: the stop fills both pipes again
            // from MAC, STATUS and CLIP. Kind 2 is MAC/STATUS with that stop as an observer,
            // the producers that still have to leave those two words behind.
            bool[] macRing = new bool[PairCount];
            bool[] clipRing = new bool[PairCount];
            bool[] macStore = new bool[PairCount];
            // Cycles since this image's last MAC/STATUS write, at least (4 = none still in flight),
            // going into each pair over every way through the image. A JR/JALR whose landing is
            // four or more cycles past it leaves exactly MAC and STATUS as the newest flags, so
            // its delay pair queues them once (jrPublish) and the producers before it, usually a
            // whole loop of them, only store the two words. Code outside the image queues its
            // own flags before it jumps in, and those may be in flight still: what the delay
            // pair queues is never ready before the newest entry there.
            bool[] jrSettled = new bool[PairCount];
            bool[] jrPublish = new bool[PairCount];
            {
                int[] since = new int[PairCount];
                System.Array.Fill(since, 4);
                bool branchInDelay = false;
                for (int i = 1; i < PairCount; i++)
                    branchInDelay |= inProgram[i] && isBranch[i] && inProgram[i - 1] && isBranch[i - 1];
                for (bool changed = !branchInDelay; changed;)
                {
                    changed = false;
                    for (int i = 0; i < PairCount; i++)
                    {
                        if (!inProgram[i])
                            continue;
                        bool writes = flagProducer[i] || (!d[i].I_BIT && d[i].LowerIndex == L.ASM_LOWER_FSSET);
                        int after = writes ? 1 : System.Math.Min(4, since[i] + 1);
                        bool delay = i > 0 && inProgram[i - 1] && isBranch[i - 1];
                        int n = (i + 1) & PairIndexMask;
                        if ((!delay || !isUnconditional[i - 1]) && after < since[n])
                        {
                            since[n] = after;
                            changed = true;
                        }
                        int target = delay ? staticTarget[i - 1] : -1;
                        if (target >= 0 && after < since[target])
                        {
                            since[target] = after;
                            changed = true;
                        }
                    }
                }
                for (int i = 1; i < PairCount && !branchInDelay; i++)
                {
                    int b = i - 1;
                    jrSettled[i] = inProgram[i] && inProgram[b] && !d[b].I_BIT &&
                        (d[b].LowerIndex == L.ASM_LOWER_JR || d[b].LowerIndex == L.ASM_LOWER_JALR) &&
                        !flagProducer[i] && (d[i].I_BIT || d[i].LowerIndex != L.ASM_LOWER_FSSET) && since[i] >= 3 &&
                        !d[b].E_BIT && !d[b].T_BIT && !d[b].D_BIT &&
                        !d[i].E_BIT && !d[i].T_BIT && !d[i].D_BIT;
                }
            }
            // The most cycles a divide (Q) or an elementary function (P) can still have to run when
            // each pair issues, over every way the compiled copies come to it: a pair takes at least
            // one cycle. Everything else comes in through the pair's gate, which tests for it
            // (qNeed, pNeed) and otherwise runs the live copy, where nothing is assumed.
            const int QLongest = 13, PLongest = 54;
            int[] qLeft = ReuseSmartScratch(ref arrayScratch.Ints, 32, PairCount);
            int[] pLeft = ReuseSmartScratch(ref arrayScratch.Ints, 50, PairCount);
            // Pairs from each to the nearest read that takes the result as done.
            int[] qNeed = ReuseSmartScratch(ref arrayScratch.Ints, 33, PairCount);
            int[] pNeed = ReuseSmartScratch(ref arrayScratch.Ints, 51, PairCount);
            // Pairs every way into which published the last divide, and those that rely on it.
            bool[] qDone = ReuseSmartScratch(ref arrayScratch.Bools, 20, PairCount);
            bool[] qDoneNeed = ReuseSmartScratch(ref arrayScratch.Bools, 21, PairCount);
            int LandsAt(int i) => i > 0 && inProgram[i - 1] && isBranch[i - 1] && staticTarget[i - 1] is >= 0 and int t &&
                inProgram[t] ? t : -1;
            // A Q/P pair with nothing left to wait for in the compiled copies: what it would wait
            // for is done on every way in, and so is what its own result starts the clock over.
            bool Settled(int i)
            {
                if (d[i].I_BIT) return false;
                int op = d[i].LowerIndex;
                return op == L.ASM_LOWER_WAITQ ? qDone[i] : op == L.ASM_LOWER_WAITP ? pLeft[i] == 0 :
                    (LowerWritesQ(op) || LowerWritesP(op)) && qDone[i] && pLeft[i] == 0;
            }
            // ... or with both results run out and at most a Q left to publish.
            bool Due(int i)
            {
                if (d[i].I_BIT || Settled(i) || qLeft[i] != 0 || pLeft[i] != 0) return false;
                int op = d[i].LowerIndex;
                return op == L.ASM_LOWER_WAITQ || LowerWritesQ(op) || LowerWritesP(op);
            }
            int FallsTo(int i) => i + 1 < PairCount && inProgram[i + 1] ? i + 1 : -1;
            {
                void Longest(int[] leftAt, bool q)
                {
                    for (bool changed = true; changed;)
                    {
                        changed = false;
                        for (int i = 0; i < PairCount; i++)
                        {
                            if (!inProgram[i])
                                continue;
                            int op = d[i].I_BIT ? -1 : d[i].LowerIndex;
                            int left = Math.Max(0, leftAt[i] - 1);
                            if (q && LowerWritesQ(op))
                                left = op is L.ASM_LOWER_DIV or L.ASM_LOWER_SQRT ? 6 : QLongest - 1;
                            else if (!q && LowerWritesP(op))
                                left = (op is L.ASM_LOWER_ESADD or L.ASM_LOWER_ERSADD or L.ASM_LOWER_ELENG or
                                    L.ASM_LOWER_ERLENG or L.ASM_LOWER_ESUM or L.ASM_LOWER_ERCPR or
                                    L.ASM_LOWER_ESQRT or L.ASM_LOWER_ERSQRT ? ShortEfuLatency(op) : PLongest) - 1;
                            for (int e = 0; e < 2; e++)
                            {
                                int to = e == 0 ? FallsTo(i) : LandsAt(i);
                                if (to >= 0 && left > leftAt[to])
                                {
                                    leftAt[to] = left;
                                    changed = true;
                                }
                            }
                        }
                    }
                }
                Longest(qLeft, true);
                Longest(pLeft, false);

                for (int i = 0; i < PairCount; i++)
                    if (inProgram[i])
                    {
                        if (FallsTo(i) is >= 0 and int f) qDone[f] = true;
                        if (LandsAt(i) is >= 0 and int t) qDone[t] = true;
                    }
                for (bool changed = true; changed;)
                {
                    changed = false;
                    for (int i = 0; i < PairCount; i++)
                    {
                        if (!inProgram[i])
                            continue;
                        int op = d[i].I_BIT ? -1 : d[i].LowerIndex;
                        if (!LowerWritesQ(op) &&
                            (qDone[i] || op == L.ASM_LOWER_WAITQ || qLeft[i] == 0 && UpperReadsQ(d[i].UpperIndex)))
                            continue;
                        for (int e = 0; e < 2; e++)
                        {
                            int to = e == 0 ? FallsTo(i) : LandsAt(i);
                            if (to >= 0 && qDone[to])
                            {
                                qDone[to] = false;
                                changed = true;
                            }
                        }
                    }
                }

                System.Array.Fill(qNeed, QLongest);
                System.Array.Fill(pNeed, PLongest);
                for (bool changed = true; changed;)
                {
                    changed = false;
                    for (int i = PairCount - 1; i >= 0; i--)
                    {
                        if (!inProgram[i])
                            continue;
                        int op = d[i].I_BIT ? -1 : d[i].LowerIndex;
                        bool readsQ = qLeft[i] == 0 && UpperReadsQ(d[i].UpperIndex);
                        bool stopsQ = LowerWritesQ(op) || op == L.ASM_LOWER_WAITQ;
                        bool due = Due(i);
                        int needQ = readsQ || due ? 0 : QLongest;
                        bool settled = Settled(i);
                        bool needDone = (readsQ || settled && op != L.ASM_LOWER_WAITP) && qDone[i];
                        int needP = due || pLeft[i] == 0 && (op == L.ASM_LOWER_MFP || settled && op != L.ASM_LOWER_WAITQ) ? 0 : PLongest;
                        for (int e = 0; e < 2; e++)
                        {
                            int to = e == 0 ? FallsTo(i) : LandsAt(i);
                            if (to < 0)
                                continue;
                            if (!stopsQ) needQ = Math.Min(needQ, qNeed[to] + 1);
                            if (!stopsQ && (!readsQ || qDone[i])) needDone |= qDoneNeed[to];
                            if (!LowerWritesP(op) && op != L.ASM_LOWER_WAITP) needP = Math.Min(needP, pNeed[to] + 1);
                        }
                        if (needQ < qNeed[i] || needP < pNeed[i] || needDone && !qDoneNeed[i])
                        {
                            qNeed[i] = needQ;
                            pNeed[i] = needP;
                            qDoneNeed[i] = needDone;
                            changed = true;
                        }
                    }
                }
            }
            {
                bool[] ringReader = ReuseSmartScratch(ref arrayScratch.Bools, 11, PairCount);
                bool[] ringCandidate = ReuseSmartScratch(ref arrayScratch.Bools, 12, PairCount);
                bool[] ringSuperseders = ReuseSmartScratch(ref arrayScratch.Bools, 13, PairCount);
                bool[] ringPass = ReuseSmartScratch(ref arrayScratch.Bools, 14, PairCount);
                bool[] ringObs = ReuseSmartScratch(ref arrayScratch.Bools, 15, PairCount * 15);
                for (int ringKind = 0; ringKind < 3; ringKind++)
                {
                    bool[] ringResult = ringKind == 0 ? macRing : ringKind == 1 ? clipRing : macStore;
                    bool stopObserves = ringKind == 2;
                    for (int i = 0; i < PairCount; i++)
                    {
                        bool unresolved = flagReadSource[i] < 0;
                        if (ringKind != 1)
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
                                            value = age < 0 && (stopObserves || d[j].T_BIT || d[j].D_BIT);
                                        else if (next >= 4)
                                            value = false;
                                        else if (kind == 1)
                                        {
                                            int b = (j - 1) & PairIndexMask;
                                            int op = d[b].LowerIndex;
                                            int t = staticTarget[b];
                                            if (jrSettled[j] && ringKind != 1)
                                                value = stopObserves && age < 0;
                                            else if (op is L.ASM_LOWER_JR or L.ASM_LOWER_JALR || t < 0 || isBranch[j] ||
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
                                            // A T/D pair can stop the program right after itself: what is newest
                                            // there is observable. Only the E bit makes the NEXT pair the last one.
                                            bool stopsHere = d[j].T_BIT || d[j].D_BIT;
                                            int nKind = d[j].E_BIT ? 2 : isBranch[j] ? 1 : 0;
                                            value = (stopsHere && age < 0) || !inProgram[n] || ringObs[(n * 3 + nKind) * 5 + (next + 1)];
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
                            // Its own flags are what an exit right after it sees: a T/D pair, or the
                            // last pair of an E-bit stop (the pair after the E-bit pair).
                            bool tdStop = d[i].T_BIT || d[i].D_BIT;
                            bool lastPair = i > 0 && inProgram[i - 1] && d[i - 1].E_BIT;
                            bool lastHere = tdStop || (lastPair && stopObserves);
                            int nKind = d[i].E_BIT ? 2 : isBranch[i] ? 1 : 0;
                            // Reached only as the last pair: nothing runs after it.
                            if (lastPair && !root[i])
                            {
                                ringPass[i] = lastHere;
                                continue;
                            }
                            ringPass[i] = lastHere || !inProgram[n] || ringObs[(n * 3 + nKind) * 5];
                            // A delay pair hands over to its branch's target (and, for a conditional branch,
                            // the pair after it) -- not simply to the next pair. A computed target or a branch
                            // in the delay pair is unknown ground: its flags stay.
                            if (!lastHere && i > 0 && inProgram[i - 1] && isBranch[i - 1])
                            {
                                int b = i - 1;
                                int t = staticTarget[b];
                                if (d[b].LowerIndex is L.ASM_LOWER_JR or L.ASM_LOWER_JALR || t < 0 || isBranch[i] || d[i].E_BIT)
                                    ringPass[i] = true;
                                else
                                {
                                    ringPass[i] = ringPass[i] || !inProgram[t] || ringObs[(t * 3) * 5];
                                    if (!ringPass[i] && !isUnconditional[b])
                                    {
                                        int f = (b + 2) & PairIndexMask;
                                        ringPass[i] = !inProgram[f] || ringObs[(f * 3) * 5];
                                    }
                                }
                            }
                        }
                        if (pass < 2)
                            for (int i = 0; i < PairCount; i++)
                                ringSuperseders[i] = ringPass[i];
                    }
                    for (int i = 0; i < PairCount; i++)
                        ringResult[i] = ringPass[i] || (ringSuperseders[i] && ringCandidate[i]);
                }
                bool storesOnly = false;
                for (int i = 0; i < PairCount; i++)
                {
                    macStore[i] |= macRing[i];
                    storesOnly |= macStore[i] && !macRing[i];
                }
                for (int i = 0; i < PairCount; i++)
                    jrPublish[i] = jrSettled[i] && storesOnly;
            }

            // ---- hot pass: every pair in address order -------------------------
            // Pairs whose lower op reads a VI as a branch operand -- the only readers of
            // the VI backup. JR/JALR are not among them: a computed jump reads the live
            // register (as the interpreter does), so a write before one backs up nothing.
            bool[] branchReadsVi = new bool[PairCount];
            for (int i = 0; i < PairCount; i++)
                branchReadsVi[i] = !d[i].I_BIT && d[i].LowerIndex is
                    L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE or L.ASM_LOWER_IBGEZ or
                    L.ASM_LOWER_IBGTZ or L.ASM_LOWER_IBLEZ or L.ASM_LOWER_IBLTZ;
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


            // Whether the pipe pair `from` leaves (fOut) may enter `to`'s fast copy: stages 0-1
            // equal, and stage 2 -- shifted out as `to` issues, never in its out-pipe -- giving
            // `to` the stall its compiled stage 2 gives (see the live gate).
            bool Fits(int from, int to)
            {
                if (fOut0[from] != fIn0[to] || fOut1[from] != fIn1[to])
                    return false;
                if (fOut2[from] == fIn2[to])
                    return true;
                return Stage2Equivalent(fOut2[from], fIn0[to], fIn1[to], fIn2[to], in d[to]);
            }

            // ---- alternative fast copies -------------------------------------------
            // A fast copy is compiled for one pipe: its hottest way in. Any other way in that
            // leaves another pipe -- a second back edge, a forward branch over the pair before
            // -- used to hand its pipe to the live copy, which scans and shifts the run-time
            // pipe at every pair until a gate matches again. Each such edge out of fast code
            // now continues in an alternative fast copy of its target, compiled for exactly
            // the pipe that edge leaves (pipe arrays at PairCount + a, code at codePos
            // 3 * PairCount + a, patches at 2 * PairCount + a). Its own edges go on into the
            // fast copies they fit, into further alternative copies (at most SmartV2AltDepth
            // deep: the pipe is three stages, so it agrees again within a few pairs), or live.
            // Alternative copies are entered only from fast code: never from a gate, an entry
            // stub or a resume. One of a delay pair has its own no-branch entry, for a branch
            // landing on it.
            int altCount = 0;
            int[] altPair = ReuseSmartScratch(ref arrayScratch.Ints, 46, SmartV2CopyMax);
            int[] altNext = ReuseSmartScratch(ref arrayScratch.Ints, 47, SmartV2CopyMax);
            int[] altDepth = ReuseSmartScratch(ref arrayScratch.Ints, 48, SmartV2CopyMax);
            int[] altHead = ReuseSmartScratch(ref arrayScratch.Ints, 49, PairCount);
            for (int i = 0; i < PairCount; i++)
                altHead[i] = -1;
            // The alternative copy of `to` compiled for the pipe copy `from` leaves, or -1.
            int AltFor(int from, int to)
            {
                for (int a = altHead[to]; a >= 0; a = altNext[a])
                {
                    int ca = PairCount + a;
                    if (fIn0[ca] == fOut0[from] && fIn1[ca] == fOut1[from] && fIn2[ca] == fOut2[from])
                        return a;
                }
                return -1;
            }
            // Where fast code leaving copy `from` continues in pair `to`: its fast copy (a
            // codePos index), an alternative copy, or -1 for the live copy.
            int FastEdge(int from, int to)
            {
                if (Fits(from, to) || RelevantFits(from, to))
                    return to;
                int a = AltFor(from, to);
                return a >= 0 ? 3 * PairCount + a : -1;
            }
            // The pair a codePos index runs.
            int CodePair(int index) => index >= 3 * PairCount ? altPair[index - 3 * PairCount] : index & PairIndexMask;
            void AltEdge(int from, int depth, int to)
            {
                if (altCount == SmartV2AltMax || !inProgram[to] || !supported[to] ||
                    Fits(from, to) || RelevantFits(from, to) || AltFor(from, to) >= 0)
                    return;
                int a = altCount++;
                altPair[a] = to;
                altDepth[a] = depth;
                altNext[a] = altHead[to];
                altHead[to] = a;
                PipeAt(to, PairCount + a, fOut0[from], fOut1[from], fOut2[from], qOut[from], pOut[from]);
            }
            // The edges fast code at pair i takes to another pair of this image: the straight
            // line (not from the delay pair of an unconditional branch, nor from the pair an
            // E bit ends on) and, from a delay pair, its static branch target.
            void AltEdges(int from, int i, int depth)
            {
                bool delay = i > 0 && inProgram[i - 1] && isBranch[i - 1];
                if (i + 1 < PairCount && !(delay && isUnconditional[i - 1]) && !(i > 0 && inProgram[i - 1] && d[i - 1].E_BIT))
                    AltEdge(from, depth, i + 1);
                if (delay)
                {
                    int t = staticTarget[i - 1];
                    if (t >= 0 && inProgram[t])
                        AltEdge(from, depth, t);
                }
            }

            _smartEmit = true;
            _smartV2Emit = true;
            X64Emitter x = AcquireCompileEmitter();
            // Code positions: codePos[pair] is the fast copy, codePos[PairCount + pair] the
            // live copy through its gate, codePos[2 * PairCount + pair] the live copy past
            // its gate. Per-copy patch arrays are [mode * PairCount + pair], 0 fast, 1 live.
            int[] postKick = ReuseSmartScratch(ref arrayScratch.Ints, 9, 2 * PairCount + SmartV2CopyMax);
            int[] codePos = ReuseSmartScratch(ref arrayScratch.Ints, 10, 3 * PairCount + SmartV2CopyMax);
            int[] takenPatch = ReuseSmartScratch(ref arrayScratch.Ints, 11, 2 * PairCount + SmartV2CopyMax);
            int[] xgkickPatch = ReuseSmartScratch(ref arrayScratch.Ints, 12, 2 * PairCount + SmartV2CopyMax);
            int[] interruptPatch = ReuseSmartScratch(ref arrayScratch.Ints, 13, 2 * PairCount + SmartV2CopyMax);
            int[] stopPatch = ReuseSmartScratch(ref arrayScratch.Ints, 14, 2 * PairCount + SmartV2CopyMax);
            int[] exitPatch = ReuseSmartScratch(ref arrayScratch.Ints, 15, 2 * PairCount + SmartV2CopyMax);
            // A generic pair is allowed to under-run an invocation, but it must never
            // issue when its complete pre-issue stall + issue cycle cannot fit before
            // SmartLimit.  These two cold edges leave at the current pair without
            // touching architectural state; the next scheduler call retries it with the
            // accumulated EE->VU debt.
            int[] preIssueBudgetPatch = ReuseSmartScratch(ref arrayScratch.Ints, 16, 2 * PairCount + SmartV2CopyMax);
            int[] preIssueInterlockPatch = ReuseSmartScratch(ref arrayScratch.Ints, 17, 2 * PairCount + SmartV2CopyMax);
            List<int>[] fmacEventPatch = _smartFmacPatchScratch;
            if (fmacEventPatch == null || fmacEventPatch.Length < 2 * PairCount + SmartV2CopyMax)
                _smartFmacPatchScratch = fmacEventPatch = new List<int>[2 * PairCount + SmartV2CopyMax];
            // Fast copy only: its static stall would reach SmartEvent, or its Q/P wait
            // really waited. Both continue in the live copy (livePostWait: past the wait).
            int[] stallLivePatch = ReuseSmartScratch(ref arrayScratch.Ints, 18, PairCount + SmartV2CopyMax);
            int[] waitedPatch = ReuseSmartScratch(ref arrayScratch.Ints, 19, PairCount + SmartV2CopyMax);
            // A pair compiled for a wait whose pipes were idle (no wait at all): it goes live too.
            int[] waitedIdlePatch = ReuseSmartScratch(ref arrayScratch.Ints, 44, PairCount + SmartV2CopyMax);
            int[] livePostWait = ReuseSmartScratch(ref arrayScratch.Ints, 20, PairCount);
            List<int> jumpPos = collections.JumpPos;     // rel32 to a pair's code, resolved at the end
            List<int> jumpPair = collections.JumpPair;    // a codePos index for kinds 0/1, a pair for 2
            List<int> jumpKind = collections.JumpKind;    // 0 = code, 1 = "no branch in flight" entry, 2 = generic entry
            List<int> immPos = collections.ImmPos;      // imm64 resume addresses, resolved after allocation
            List<int> immPair = collections.ImmPair;     // a codePos index for kinds 0/1/5, a pair for 2/3
            List<int> immKind = collections.ImmKind;     // 0 = code, 1 = no-branch entry, 2 = generic entry, 3 = to-dispatch stub
            int unsupported = 0;

            for (int v = 0; v < 3 * PairCount + SmartV2CopyMax; v++)
                codePos[v] = -1;
            for (int v = 0; v < 2 * PairCount + SmartV2CopyMax; v++)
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
            for (int i = 0; i < PairCount + SmartV2CopyMax; i++)
            {
                stallLivePatch[i] = -1;
                waitedPatch[i] = -1;
                waitedIdlePatch[i] = -1;
            }
            for (int i = 0; i < PairCount; i++)
                livePostWait[i] = -1;

            // The pairs a JR can land on inside this image (the entries the cold pass gives a
            // landing stub): the in-image landing table spans only these.
            int jrLo = PairCount, jrHi = -1;
            for (int i = 0; i < PairCount; i++)
            {
                if (!inProgram[i] || !(root[i] || i == 0 || !inProgram[i - 1]))
                    continue;
                if (i < jrLo) jrLo = i;
                jrHi = i;
            }

            // ---- the relevant-pipe gate -------------------------------------------
            // A producer in stage k can stall only the pairs issued while it is still in the
            // pipe: pair i and, along every way on, at most 2 - k more. One that none of those
            // reads (register and a lane) changes no stall and no cycle count, and since a
            // pair that leaves the image (exit, event, budget) resumes on the same way on, its
            // absence from the fast copy's out-pipe is never seen either. So when the exact
            // gate misses, the fast copy is still exact if every producer that matters agrees:
            // a compiled one any of those pairs reads is in the run-time pipe at its place,
            // and no run-time producer in a place where the compiled pipe holds nothing that
            // matters is read by them. Ways on not known here (a computed jump, a pair outside
            // the image) keep the live copy.
            var gateReads = new List<uint>[3] { new List<uint>(16), new List<uint>(16), new List<uint>(16) };
            var gateFrontier = new List<int>(8);
            var gateNext = new List<int>(8);
            var relevantMiss = new List<int>(16);
            bool ReadsWithin(int start, int depth, List<uint> reads)
            {
                reads.Clear();
                gateFrontier.Clear();
                gateFrontier.Add(start);
                for (int step = 0; step < depth; step++)
                {
                    gateNext.Clear();
                    foreach (int j in gateFrontier)
                    {
                        if (!inProgram[j])
                            return false;
                        ref VU1.VU_ICacheEntry pj = ref d[j];
                        if ((pj.FmacRead0 & 0x200u) != 0) reads.Add(pj.FmacRead0);
                        if ((pj.FmacRead1 & 0x200u) != 0) reads.Add(pj.FmacRead1);
                        if ((pj.FmacRead2 & 0x200u) != 0) reads.Add(pj.FmacRead2);
                        if ((pj.FmacRead3 & 0x200u) != 0) reads.Add(pj.FmacRead3);
                        if (step == depth - 1)
                            continue;
                        // The next pair always (a delay pair can be entered without its branch
                        // having run), and the branch target when this is a delay pair.
                        gateNext.Add((j + 1) & PairIndexMask);
                        if (j > 0 && isBranch[j - 1])
                        {
                            int t = staticTarget[j - 1];
                            if (t < 0)
                                return false;
                            gateNext.Add(t);
                        }
                    }
                    gateFrontier.Clear();
                    gateFrontier.AddRange(gateNext);
                }
                return true;
            }
            static bool ReadHazard(uint pd, List<uint> reads)
            {
                foreach (uint rd in reads)
                    if ((rd & 0x1Fu) == (pd & 0x1Fu) && (rd & pd & 0x1E0u) != 0)
                        return true;
                return false;
            }
            void EmitRelevantPipeGate(X64Emitter x, int i)
            {
                // gateReads[k]: the reads of the pairs a stage-k producer can still stall.
                if (!ReadsWithin(i, 3, gateReads[0]) || !ReadsWithin(i, 2, gateReads[1]) || !ReadsWithin(i, 1, gateReads[2]))
                    return;
                relevantMiss.Clear();
                for (int k = 0; k < 3; k++)
                {
                    uint compiledStage = k == 0 ? fIn0[i] : k == 1 ? fIn1[i] : fIn2[i];
                    List<uint> reads = gateReads[k];
                    for (int h = 0; h < 2; h++)
                    {
                        uint c = (compiledStage >> (16 * h)) & 0xFFFFu;
                        bool matters = (c & 0x200u) != 0 && ReadHazard(c, reads);
                        if (!matters && reads.Count == 0)
                            continue;
                        x.Movzx32FromMem16(RAX, Reg.Vu, Vu.FmacPipe + k * 4 + h * 2);
                        if (matters)
                        {
                            x.Cmp32Imm(RAX, (int)c);
                            relevantMiss.Add(x.JnzRel32Placeholder());
                            continue;
                        }
                        x.Test32Imm(RAX, 0x200);
                        int noProducer = x.JzRel32Placeholder();
                        x.MovReg32Reg32(R8, RAX);
                        x.And32Imm(R8, 0x1F);
                        for (int a = 0; a < reads.Count; a++)
                        {
                            uint reg = reads[a] & 0x1Fu;
                            bool seen = false;
                            for (int b = 0; b < a && !seen; b++)
                                seen = (reads[b] & 0x1Fu) == reg;
                            if (seen)
                                continue;
                            uint lanes = 0;
                            for (int b = a; b < reads.Count; b++)
                                if ((reads[b] & 0x1Fu) == reg)
                                    lanes |= reads[b] & 0x1E0u;
                            x.Cmp32Imm(R8, (int)reg);
                            int other = x.JnzRel32Placeholder();
                            x.Test32Imm(RAX, (int)lanes);
                            relevantMiss.Add(x.JnzRel32Placeholder());
                            x.PatchRel32(other, x.Position);
                        }
                        x.PatchRel32(noProducer, x.Position);
                    }
                }
                jumpPos.Add(x.JmpRel32Placeholder()); jumpPair.Add(i); jumpKind.Add(0);
                foreach (int m in relevantMiss) x.PatchRel32(m, x.Position);
            }

            // The relevant-pipe gate decided when compiled: whether the gate of `to` lets the
            // pipe copy `from` leaves into the fast copy of `to` (exactly what its run-time
            // test would find with that pipe in memory).
            bool RelevantFits(int from, int to)
            {
                if (!ReadsWithin(to, 3, gateReads[0]) || !ReadsWithin(to, 2, gateReads[1]) || !ReadsWithin(to, 1, gateReads[2]))
                    return false;
                for (int k = 0; k < 3; k++)
                {
                    uint compiledStage = k == 0 ? fIn0[to] : k == 1 ? fIn1[to] : fIn2[to];
                    uint runStage = k == 0 ? fOut0[from] : k == 1 ? fOut1[from] : fOut2[from];
                    List<uint> reads = gateReads[k];
                    for (int h = 0; h < 2; h++)
                    {
                        uint c = (compiledStage >> (16 * h)) & 0xFFFFu;
                        uint r = (runStage >> (16 * h)) & 0xFFFFu;
                        if ((c & 0x200u) != 0 && ReadHazard(c, reads))
                        {
                            if (r != c)
                                return false;
                            continue;
                        }
                        if ((r & 0x200u) != 0 && ReadHazard(r, reads))
                            return false;
                    }
                }
                return true;
            }
            for (int i = 0; i < PairCount; i++)
                if (inProgram[i] && supported[i])
                    AltEdges(i, i, 1);
            // A return: a JR lands on a call's link pair (a published entry) through its gate,
            // with the pipe the JR's delay pair left in memory. Each JR of this image gets an
            // alternative copy of each link pair for its pipe; the gate looks those up.
            for (int b = 0; b + 2 < PairCount; b++)
            {
                if (!inProgram[b] || d[b].I_BIT || d[b].LowerIndex is not (L.ASM_LOWER_BAL or L.ASM_LOWER_JALR) ||
                    !inProgram[b + 2] || !root[b + 2])
                    continue;
                for (int k = 1; k < PairCount; k++)
                    if (inProgram[k] && supported[k] && inProgram[k - 1] && !d[k - 1].I_BIT &&
                        d[k - 1].LowerIndex == L.ASM_LOWER_JR)
                        AltEdge(k, 1, b + 2);
            }
            for (int a = 0; a < altCount; a++)
                if (altDepth[a] < SmartV2AltDepth)
                    AltEdges(PairCount + a, altPair[a], altDepth[a] + 1);

            // Stores of a fast block with known distances between them are tested against the transfer
            // in flight together, at the first (EmitXgkickRunCheck); the careful copies test each.
            bool[] storeInRun = ReuseSmartScratch(ref arrayScratch.Bools, 19, PairCount);
            int[] storeRunEnd = ReuseSmartScratch(ref arrayScratch.Ints, 52, PairCount);     // of the pair starting one
            int[] storeRunOf = ReuseSmartScratch(ref arrayScratch.Ints, 53, PairCount);      // -1 = in none
            var runInside = new List<int>(8);
            var insidePatch = new List<(int At, int Pair)>();
            // budget blocks (fast copy)
            // The fast copy charges the budget once per block: `add r10, -cost; jle` at the
            // block's first pair, before any of it issues. Past that test R10 stays above zero
            // to the block's end, so none of its pairs could have left the run and none tests.
            // When the block does not fit, its careful copy runs: an alternative copy of each
            // pair for the same pipe, which charges and tests after every pair and so leaves
            // at exactly the pair the budget ends at.
            //
            // A block is a run of pairs whose cost the compiler knows (FMAC stall + issue) and
            // that cannot hand the run to a routine: a Q/P interlock pair costs what the
            // run-time pipe says, an XGKICK comes back with another budget, a T/D pair can
            // leave. Each of those is a pair of its own with the per-pair charge.
            //
            // Inside a block R10 is the budget left after the WHOLE block, so the pair at i
            // starts at SmartEventLimit - R10 - (blockCost - blockPrefix[i]): its cycle bias is
            // blockPrefix[i] - blockCost. Whatever enters a block part-way goes through a stub
            // that charges what remains of it (FastMidEntry).
            bool[] blocked = ReuseSmartScratch(ref arrayScratch.Bools, 17, PairCount);
            bool[] blockStart = ReuseSmartScratch(ref arrayScratch.Bools, 18, PairCount);
            int[] blockOf = ReuseSmartScratch(ref arrayScratch.Ints, 26, PairCount);
            int[] blockCost = ReuseSmartScratch(ref arrayScratch.Ints, 27, PairCount);
            int[] blockPrefix = ReuseSmartScratch(ref arrayScratch.Ints, 28, PairCount);
            int[] midEntry = ReuseSmartScratch(ref arrayScratch.Ints, 29, PairCount);
            int[] toCarefulPatch = ReuseSmartScratch(ref arrayScratch.Ints, 30, PairCount);
            int[] carefulOf = ReuseSmartScratch(ref arrayScratch.Ints, 31, PairCount);
            int carefulFrom = altCount;                 // the careful copies follow the others, in pair order
            {
                bool Alone(int k)
                {
                    if (!supported[k] || d[k].T_BIT || d[k].D_BIT)
                        return true;
                    if (d[k].I_BIT)
                        return false;
                    if (fWait[k] == 0 && (Settled(k) || Due(k)))
                        return false;
                    int o = d[k].LowerIndex;
                    return LowerWritesQ(o) || o == L.ASM_LOWER_WAITQ || LowerWritesP(o) || o == L.ASM_LOWER_WAITP ||
                        o == L.ASM_LOWER_XGKICK;
                }
                // While a transfer is in flight the budget ends every few dozen cycles; the
                // length bounds what runs in the careful copies up to there.
                const int BlockPairCap = 16;
                int open = -1, openPairs = 0;
                for (int i = 0; i < PairCount; i++)
                {
                    blockOf[i] = -1;
                    midEntry[i] = -1;
                    toCarefulPatch[i] = -1;
                    if (!inProgram[i] || Alone(i))
                    {
                        open = -1;
                        continue;
                    }
                    if (open < 0 || lineStart[i])
                    {
                        open = i;
                        openPairs = 0;
                        blockStart[i] = true;
                    }
                    blocked[i] = true;
                    blockOf[i] = open;
                    blockPrefix[i] = blockCost[open];
                    blockCost[open] += fStall[i] + 1;
                    int copy = altCount++;
                    carefulOf[i] = copy;
                    altPair[copy] = i;
                    PipeAt(i, PairCount + copy, fIn0[i], fIn1[i], fIn2[i], qIn[i], pIn[i]);
                    openPairs++;
                    bool delayPair = i > 0 && inProgram[i - 1] && isBranch[i - 1];
                    if (delayPair || stopCheck[i] || (openPairs >= BlockPairCap && !isBranch[i]) ||
                        i + 1 < PairCount && inProgram[i + 1] && !Fits(i, i + 1) && !RelevantFits(i, i + 1))
                        open = -1;
                }
            }

            void StoreRunCheck(int from, int end)
            {
                Span<int> stores = stackalloc int[32];
                int count = XgkickStoreAddresses(d, from, end, stores, out int last);
                if (count != 0)
                    EmitXgkickRunCheck(x, stores[..count],
                        blockPrefix[last] - blockCost[blockOf[from]] + fStall[last], runInside);
            }

            System.Array.Fill(storeRunOf, -1);
            if (XgkickExtentEntry != 0)
            {
                Span<int> stores = stackalloc int[32];
                for (int i = 0; i < PairCount; i++)
                {
                    if (!blocked[i] || !IsXgkickCheckedStore(in d[i]))
                        continue;
                    int blockEnd = i;
                    while (blockEnd + 1 < PairCount && blocked[blockEnd + 1] && blockOf[blockEnd + 1] == blockOf[i])
                        blockEnd++;
                    int count = XgkickStoreAddresses(d, i, blockEnd, stores, out int last);
                    if (count > 1)
                    {
                        storeRunEnd[i] = last;
                        for (int k = i; k <= last; k++)
                        {
                            storeRunOf[k] = i;
                            storeInRun[k] = IsXgkickCheckedStore(in d[k]);
                        }
                    }
                    i = last;
                }
            }

            var liveOnly = new List<int>(2);           // a gate's ways into its live copy
            for (int mode = 0; mode < 3; mode++)
            for (int iter = 0; iter < (mode == 2 ? altCount : PairCount); iter++)
            {
                // Mode 0 the fast copies, 1 the live copies, 2 the alternative fast copies.
                int i = mode == 2 ? altPair[iter] : iter;
                if (!inProgram[i])
                    continue;

                bool live = mode == 1;
                bool alt = mode == 2;
                int fc = alt ? PairCount + iter : i;                 // the copy's pipe arrays
                int v = alt ? 2 * PairCount + iter : mode * PairCount + i;
                VU1.VU_ICacheEntry p = d[i];
                liveOnly.Clear();
                if (live)
                {
                    // The gate: the run-time pipe is the one the fast copy was compiled
                    // under, so carry on in fast code.
                    codePos[PairCount + i] = x.Position;
                    if (qDoneNeed[i])
                    {
                        // A result still parked but due is published here: nothing in the live copy
                        // has to, and every later gate would refuse the program for it.
                        x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
                        int parked = x.JnzRel32Placeholder(), published = x.Position, liveAt = 2 * PairCount + i;
                        x.AddColdPath(parked, c =>
                        {
                            c.Mov64(RAX, Reg.State, St.SmartEventLimit);
                            c.Sub64RegReg(RAX, R10);
                            c.Sub64(RAX, Reg.State, St.SmartAgeCycle);
                            c.Mov32(RCX, Reg.State, St.QBusy);
                            c.Cmp64RegReg(RCX, RAX);
                            c.PatchRel32(c.JgRel32Placeholder(), codePos[liveAt]);
                            c.MovMem32Imm32(Reg.State, St.QBusy, 0);
                            EmitInlineCommitQ(c, RAX, RDX);
                            c.PatchRel32(c.JmpRel32Placeholder(), published);
                        });
                    }
                    else if (qNeed[i] < QLongest)
                        StillRuns(St.PendingQValid, St.QBusy, qLeft[i]);
                    if (pNeed[i] < PLongest)
                        StillRuns(St.PBusy, St.PBusy, pLeft[i]);
                    void StillRuns(int running, int busy, int left)
                    {
                        x.CmpMem32Imm8(Reg.State, running, 0);
                        int none = x.JzRel32Placeholder();
                        x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                        x.Sub64RegReg(RAX, R10);
                        x.Sub64(RAX, Reg.State, St.SmartAgeCycle);
                        x.Add64Imm(RAX, left);
                        x.Mov32(RCX, Reg.State, busy);
                        x.Cmp64RegReg(RCX, RAX);
                        liveOnly.Add(x.JgRel32Placeholder());
                        x.PatchRel32(none, x.Position);
                    }
                    x.MovReg64Imm64(RAX, unchecked((long)(((ulong)fIn1[i] << 32) | fIn0[i])));
                    x.Cmp64(RAX, Reg.Vu, Vu.FmacPipe);
                    int gateMiss = x.JnzRel32Placeholder();
                    // Stage 2 (the oldest) only decides whether this pair stalls one cycle: the
                    // pair shifts it out as it issues and the fast copy's out-pipe never holds it.
                    // So past equal stages 0-1 the fast copy is exact whenever stage 2 gives this
                    // pair the stall the compiled one gives -- always, when stage 0 or 1 already
                    // stalls it or it reads no VF.
                    var gateMisses = new List<int> { gateMiss };
                    var gateHits = new List<int>();
                    uint reads0 = p.FmacRead0, reads1 = p.FmacRead1, reads2 = p.FmacRead2, reads3 = p.FmacRead3;
                    bool anyRead = ((reads0 | reads1 | reads2 | reads3) & 0x200u) != 0;
                    bool hazard01 = StageHazard(fIn0[i], in p) || StageHazard(fIn1[i], in p);
                    if (anyRead && !hazard01)
                    {
                        bool hazard2 = StageHazard(fIn2[i], in p);
                        // EAX = run-time stage 2; any of its two producers this pair reads a field of.
                        x.Mov32(RAX, Reg.Vu, Vu.FmacPipe + 8);
                        var found = new List<int>();
                        for (int half = 0; half < 2; half++)
                        {
                            x.MovReg32Reg32(R8, RAX);
                            if (half == 1) x.Shr32Imm(R8, 16);
                            x.Test32Imm(R8, 0x200);
                            int noProducer = x.JzRel32Placeholder();
                            x.MovReg32Reg32(R9, R8);
                            x.And32Imm(R9, 0x1F);
                            foreach (uint rd in new[] { reads0, reads1, reads2, reads3 })
                            {
                                if ((rd & 0x200u) == 0)
                                    continue;
                                x.Cmp32Imm(R9, (int)(rd & 0x1Fu));
                                int other = x.JnzRel32Placeholder();
                                x.Test32Imm(R8, (int)(rd & 0x1E0u));
                                found.Add(x.JnzRel32Placeholder());
                                x.PatchRel32(other, x.Position);
                            }
                            x.PatchRel32(noProducer, x.Position);
                        }
                        // No hazard in stage 2: fast when the compiled stage 2 has none either.
                        (hazard2 ? gateMisses : gateHits).Add(x.JmpRel32Placeholder());
                        foreach (int f in found) x.PatchRel32(f, x.Position);
                        if (!hazard2)
                            gateMisses.Add(x.JmpRel32Placeholder());
                    }
                    foreach (int h in gateHits) x.PatchRel32(h, x.Position);
                    jumpPos.Add(x.JmpRel32Placeholder()); jumpPair.Add(i); jumpKind.Add(0);
                    foreach (int m in gateMisses) x.PatchRel32(m, x.Position);
                    EmitRelevantPipeGate(x, i);
                    // The run-time pipe is one an alternative copy of this pair was compiled
                    // for (a JR's return, a resume): carry on there.
                    int altTests = 0;
                    for (int a = altHead[i]; a >= 0 && altTests < SmartV2AltGateTests; a = altNext[a], altTests++)
                    {
                        int ca = PairCount + a;
                        x.MovReg64Imm64(RAX, unchecked((long)(((ulong)fIn1[ca] << 32) | fIn0[ca])));
                        x.Cmp64(RAX, Reg.Vu, Vu.FmacPipe);
                        int otherPipe = x.JnzRel32Placeholder();
                        x.Mov32(RAX, Reg.Vu, Vu.FmacPipe + 8);
                        x.Cmp32Imm(RAX, unchecked((int)fIn2[ca]));
                        int otherStage2 = x.JnzRel32Placeholder();
                        jumpPos.Add(x.JmpRel32Placeholder()); jumpPair.Add(3 * PairCount + a); jumpKind.Add(0);
                        x.PatchRel32(otherPipe, x.Position);
                        x.PatchRel32(otherStage2, x.Position);
                    }
                }
                foreach (int j in liveOnly) x.PatchRel32(j, x.Position);
                codePos[alt ? 3 * PairCount + iter : (live ? 2 * PairCount : 0) + i] = x.Position;
                _smartPipeLive = live;
                if (!alt)
                    biasAt[i] = lineBias;
                _smartCycleBias = lineBias;
                bool fastBlock = mode == 0 && blocked[i];
                if (fastBlock)
                {
                    int whole = blockCost[blockOf[i]];
                    if (blockStart[i])
                    {
                        x.Add64Imm(R10, -whole);
                        toCarefulPatch[i] = x.JleRel32Placeholder();
                    }
                    if (storeRunOf[i] == i)
                    {
                        runInside.Clear();
                        StoreRunCheck(i, storeRunEnd[i]);
                        foreach (int j in runInside) insidePatch.Add((j, i));
                    }
                    _smartCycleBias = blockPrefix[i] - whole;
                }
                bool delayPair = i > 0 && inProgram[i - 1] && isBranch[i - 1];
                bool nextLaidOut = i + 1 < PairCount && inProgram[i + 1];

                // Per-half missing emitters are handled inside EmitSmartPair as native NOPs.
                // This fallback should therefore be unreachable; never terminate the VU program
                // merely because an emitter is absent.

                _smartClampedVf = clampIn[i];
                _smartClampedLanes = laneIn[i];
                _smartAccLanes = accIn[i];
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
                    // The branch after it is reached from here only and reads other VIs:
                    // nothing reads this pair's backup in its window.
                    int b = i + 1;
                    if (!_smartSkipViBackup && b < PairCount && inProgram[b] && !root[b] && !lineStart[b] &&
                        viBackupReg[i] > 0 && d[b].L_IS != viBackupReg[i] &&
                        !(d[b].LowerIndex is L.ASM_LOWER_IBEQ or L.ASM_LOWER_IBNE && d[b].L_IT == viBackupReg[i]))
                        _smartSkipViBackup = true;
                }
                // A branch nothing jumps into is only ever reached from the pair before it.
                _smartBranchBackupReg = root[i] || i == 0 || !inProgram[i - 1] ? -2 : viBackupReg[i - 1];
                _smartUpperLatch = upperLatch[i];
                _smartLowerLatch = lowerLatch[i];
                _smartFlagReadSlot = flagReadSource[i];
                _smartStickyOnly = stickyOnly[i];
                _smartQDue = !live && qLeft[i] == 0;
                _smartQDone = !live && qDone[i];
                _smartPDue = !live && pLeft[i] == 0;
                _smartSkipFlagRing = needsMacStatus[i] && !macStore[i];
                _smartFlagsAtStopOnly = macStore[i] && !macRing[i];
                _smartFlagsAfterLower = isBranch[i];
                _smartFlagWays = macStore[i] && upperLatch[i] < 0 ? flagWays[i] : FlagWaysBoth;
                _smartPublishSettled = jrPublish[i];
                _smartSkipClipRing = (d[i].UpperIndex == U.ASM_UPPER_CLIP ||
                    (!d[i].I_BIT && d[i].LowerIndex == L.ASM_LOWER_FCSET)) && !clipRing[i];
                _smartMacDemand = upperLatch[i] >= 0 ? macDemand[i] : 0xFFFF;

                int lowerOp = p.I_BIT ? -1 : p.LowerIndex;
                bool qInterlock = !p.I_BIT && (LowerWritesQ(lowerOp) || lowerOp == L.ASM_LOWER_WAITQ);
                bool pInterlock = !p.I_BIT && (LowerWritesP(lowerOp) || lowerOp == L.ASM_LOWER_WAITP);
                bool dynamicInterlock = qInterlock || pInterlock;
                bool settledPair = dynamicInterlock && !live && fWait[fc] == 0 && Settled(i);
                bool duePair = dynamicInterlock && !live && fWait[fc] == 0 && Due(i);

                // The live copy scans the run-time pipe. The fast copy's stall is the
                // constant its compile-time pipe gives; if the whole stall would reach
                // SmartEvent, the live copy takes it cycle by cycle instead.
                if (live)
                    EmitSmartFmacInterlock(x, in p, fmacEventPatch[v]);
                else if (fStall[fc] != 0 && !fastBlock)
                {
                    x.Cmp64Imm(R10, fStall[fc]);
                    stallLivePatch[fc] = x.JleRel32Placeholder();
                }
                int staticStall = live ? 0 : fStall[fc];

                // Q/P waits are runtime-variable, so the FMAC stall is charged first and
                // only this pair's single issue cycle is reserved here.
                if (duePair)
                {
                    // Both results have run out by here: only a parked Q is left to publish.
                    x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
                    int parked = x.JnzRel32Placeholder();
                    int published = x.Position;
                    x.AddColdPath(parked, _ =>
                    {
                        EmitInlineCommitQ(x, RAX, RDX);
                        x.PatchRel32(x.JmpRel32Placeholder(), published);
                    });
                    x.MovMem32Imm32(Reg.State, St.QBusy, 0);
                    x.MovMem32Imm32(Reg.State, St.PBusy, 0);
                    if (LowerWritesQ(lowerOp) || LowerWritesP(lowerOp))
                    {
                        x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                        x.Sub64RegReg(RAX, R10);
                        if (staticStall + _smartCycleBias != 0) x.Add64Imm(RAX, staticStall + _smartCycleBias);
                        x.MovMem64(Reg.State, St.SmartAgeCycle, RAX);
                    }
                }
                else if (settledPair)
                {
                    // Nothing to wait for: the clock of the result it starts is all there is.
                    if (!LowerWritesP(lowerOp) && lowerOp != L.ASM_LOWER_WAITQ)
                        x.MovMem32Imm32(Reg.State, St.PBusy, 0);
                    if (LowerWritesQ(lowerOp) || LowerWritesP(lowerOp))
                    {
                        x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                        x.Sub64RegReg(RAX, R10);
                        if (staticStall + _smartCycleBias != 0) x.Add64Imm(RAX, staticStall + _smartCycleBias);
                        x.MovMem64(Reg.State, St.SmartAgeCycle, RAX);
                    }
                }
                else if (dynamicInterlock)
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
                    // A wait arms nothing and leaves that clock be.
                    if (LowerWritesQ(lowerOp) || LowerWritesP(lowerOp))
                    {
                        x.Mov64(RAX, Reg.State, St.SmartEventLimit);
                        x.Sub64RegReg(RAX, R10);
                        x.MovMem64(Reg.State, St.SmartAgeCycle, RAX);
                    }
                    int pipesIdleTail = x.Position;
                    bool predictedWait = !live && fWait[fc] != 0;
                    System.Collections.Generic.List<int> waitJumps = null;
                    if (predictedWait)
                        x.Xor32RegReg(RAX, RAX);          // waited 0 cycles: the live stub below
                    // In a compiled copy the busy case is out of line, and the idle case runs on.
                    int pipesIdleDone = live || predictedWait ? x.JmpRel32Placeholder() : -1;
                    if (live)
                    {
                        x.PatchRel32(pipesBusy, x.Position);
                        Busy();
                    }

                    // Ageing is lazy: a countdown stays above zero until something ages it, so
                    // a pipe that finished long ago still reads busy here. When this pair's own
                    // pipe has run out by now (no wait) and ageing the other publishes nothing
                    // (no Q result due), the routine would only zero / shorten the countdowns
                    // and return a wait of 0: done here, ending as the idle path ends. A real
                    // wait, a Q result to publish or a gap past 2^31 calls the routine.
                    void Busy()
                    {
                        var slow = new System.Collections.Generic.List<int>(6);
                        x.Mov64(RCX, Reg.State, St.SmartEventLimit);
                        x.Sub64RegReg(RCX, R10);
                        x.MovReg64Reg64(RAX, RCX);
                        x.Sub64(RAX, Reg.State, St.SmartAgeCycle);
                        slow.Add(x.JbeRel32Placeholder());
                        x.Cmp64Imm(RAX, 0x7FFFFFFF);
                        slow.Add(x.JaRel32Placeholder());
                        // Only a P long finished, or one this pair does not wait for.
                        x.CmpMem32Imm8(Reg.State, St.QBusy, 0);
                        int qRuns = x.JgRel32Placeholder();
                        x.Sub32MemReg(Reg.State, St.PBusy, RAX);
                        int pRuns = x.JgRel32Placeholder();
                        x.MovMem32Imm32(Reg.State, St.PBusy, 0);
                        if (qInterlock) x.PatchRel32(pRuns, x.Position);
                        x.MovMem64(Reg.State, St.SmartAgeCycle, RCX);
                        x.PatchRel32(x.JmpRel32Placeholder(), pipesIdleTail);
                        if (!qInterlock)
                        {
                            x.PatchRel32(pRuns, x.Position);
                            x.Add32MemReg(Reg.State, St.PBusy, RAX);
                            slow.Add(x.JmpRel32Placeholder());
                        }
                        x.PatchRel32(qRuns, x.Position);
                        // EDX = Q's countdown at now, R8D = P's, both saturating at 0; nothing is
                        // written until every case that needs the routine has been ruled out.
                        x.Mov32(RDX, Reg.State, St.QBusy);
                        x.Cmp32Imm(RDX, 0);
                        int qIdle = x.JleRel32Placeholder();
                        x.Sub32RegReg(RDX, RAX);
                        int qStill = x.JgRel32Placeholder();
                        x.Mov32(R9, Reg.State, St.PendingQValid);   // a Q result due: published below
                        int qRunOut = x.JmpRel32Placeholder();
                        x.PatchRel32(qIdle, x.Position);
                        x.Xor32RegReg(R9, R9);
                        x.PatchRel32(qRunOut, x.Position);
                        x.Xor32RegReg(RDX, RDX);
                        int qDone = x.JmpRel32Placeholder();
                        x.PatchRel32(qStill, x.Position);
                        if (qInterlock)
                            slow.Add(x.JmpRel32Placeholder()); // this pair waits on Q
                        x.Xor32RegReg(R9, R9);
                        x.PatchRel32(qDone, x.Position);
                        x.Mov32(R8, Reg.State, St.PBusy);
                        x.Cmp32Imm(R8, 0);
                        int pIdle = x.JleRel32Placeholder();
                        x.Sub32RegReg(R8, RAX);
                        int pStill = x.JgRel32Placeholder();
                        x.PatchRel32(pIdle, x.Position);
                        x.Xor32RegReg(R8, R8);
                        int pDone = x.JmpRel32Placeholder();
                        x.PatchRel32(pStill, x.Position);
                        if (!qInterlock)
                            slow.Add(x.JmpRel32Placeholder()); // this pair waits on P
                        x.PatchRel32(pDone, x.Position);
                        x.MovMem32(Reg.State, St.QBusy, RDX);
                        x.MovMem32(Reg.State, St.PBusy, R8);
                        x.MovMem64(Reg.State, St.SmartAgeCycle, RCX);
                        x.Test64RegReg(R9, R9);
                        int noResult = x.JzRel32Placeholder();
                        EmitInlineCommitQ(x, RAX, RDX);
                        x.PatchRel32(noResult, x.Position);
                        x.PatchRel32(x.JmpRel32Placeholder(), pipesIdleTail);
                        if (live)
                            foreach (int j in slow) x.PatchRel32(j, x.Position);
                        else
                            waitJumps = slow;
                    }

                    void Wait()
                    {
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
                    else if (predictedWait)
                    {
                        // Compiled for the pipe this wait leaves: exactly fWait cycles, or for
                        // 3, any wait of 3+ (every stage retired). This copy carries on,
                        // charged the wait. Any other wait (or none, from the idle path) goes
                        // live.
                        x.Cmp64Imm(RAX, fWait[fc]);
                        waitedPatch[fc] = fWait[fc] == 3 ? x.JbRel32Placeholder() : x.JnzRel32Placeholder();
                        x.Sub64RegReg(R10, RAX);
                    }
                    else
                    {
                        // No wait: the compile-time pipe still holds. A wait goes live.
                        x.Test64RegReg(RAX, RAX);
                        waitedPatch[fc] = x.JnzRel32Placeholder();
                    }
                    }
                    if (live)
                        Wait();
                    else
                    {
                        // Busy pipes and the wait itself are out of line (EmitColdPaths).
                        int waited = x.Position;
                        x.AddColdPath(pipesBusy, _ =>
                        {
                            Busy();
                            foreach (int j in waitJumps) x.PatchRel32(j, x.Position);
                            Wait();
                            x.PatchRel32(x.JmpRel32Placeholder(), waited);
                        });
                    }
                    if (predictedWait)
                        waitedIdlePatch[fc] = pipesIdleDone;
                    else if (pipesIdleDone >= 0)
                        x.PatchRel32(pipesIdleDone, x.Position);
                }

                // A BAL/JALR parked in this delay pair links to the landing branch's
                // target + 1: known here for a static landing branch, which never spills it.
                _smartParkedOuterTarget = delayPair && isBranch[i] ? staticTarget[i - 1] : -1;
                _smartStoreChecked = fastBlock && storeInRun[i];
                int cost = EmitSmartPair(x, in p, i, staticStall, needsMacStatus[i],
                    delayPair && isBranch[i], dynamicInterlock);
                _smartStoreChecked = false;
                if (cost < 0)
                {
                    if (lineBias != 0)
                        x.Add64Imm(R10, -lineBias);
                    lineBias = 0;
                    unsupported++;
                    ConsoleOutput.PrintLine(ConsoleColor.Red,
                        $"[smartVU1] pair 0x{i * 8:X4} emitter refused: upper={p.UpperIndex} lower={p.LowerIndex}");
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, i * 2, 2);
                    EmitStopJump(x, cachedVf, writtenVf);
                    continue;
                }

                // ---- retire --------------------------------------------------------
                // R10 is an architectural synchronization/event budget: a run ends at exactly
                // the pair that spends it.  A block's pairs were charged and tested together at
                // its first pair, which only runs them here when the budget outlasts them all;
                // every other pair is charged and tested as it retires.
                if (!fastBlock)
                    x.Add64Imm(R10, -cost);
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
                if (!fastBlock)
                {
                    if (flagsLost)
                        x.Test64RegReg(R10, R10);
                    exitPatch[v] = x.JleRel32Placeholder();
                }
                // A careful copy runs on into the next one of its block, laid out behind it.
                bool carefulNext = alt && iter >= carefulFrom && nextLaidOut && blocked[i + 1] && blockOf[i + 1] == blockOf[i];

                if (!nextLaidOut)
                {
                    if (!live)
                    {
                        EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                    }
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, ((i + 1) & PairIndexMask) * 2, 2);
                    EmitCrossProgramJump(x, cachedVf, writtenVf);
                }
                else if (carefulNext) { }
                else if (!live && (alt || !Fits(i, i + 1) && !RelevantFits(i, i + 1)))
                {
                    // Not laid out next (an alternative copy), or this pipe is not the one the
                    // next fast copy assumes: on in the copy compiled for it, else hand it to
                    // the run-time pipe and carry on in the next pair's live copy.
                    int onward = FastEdge(fc, i + 1);
                    if (onward < 0)
                    {
                        EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                        onward = 2 * PairCount + i + 1;
                    }
                    jumpPos.Add(x.JmpRel32Placeholder()); jumpPair.Add(onward); jumpKind.Add(0);
                }
            }
            x.EmitColdPaths();
            _smartPipeLive = true;

            // ---- cold pass --------------------------------------------------------
            // Pairs emitted from here on (parked-branch variants) keep every VI backup and
            // check it live.
            _smartSkipViBackup = false;
            _smartBranchBackupReg = -2;
            _smartFlagReadSlot = -1;
            _smartSkipFlagRing = false;
            _smartSkipClipRing = false;
            _smartFlagsAtStopOnly = false;
            _smartFlagWays = FlagWaysBoth;
            _smartPublishSettled = false;
            _smartStickyOnly = false;
            _smartQDue = false;
            _smartQDone = false;
            _smartPDue = false;
            _smartMacDemand = 0xFFFF;
            _smartCycleBias = 0;
            int[] noBranchEntry = ReuseSmartScratch(ref arrayScratch.Ints, 21, 3 * PairCount + SmartV2CopyMax);   // indexed like codePos
            int[] genericEntry = ReuseSmartScratch(ref arrayScratch.Ints, 22, PairCount);
            int[] toDispatchStub = ReuseSmartScratch(ref arrayScratch.Ints, 23, PairCount);
            // In-image JR/JALR landing: per published entry pair, a stub that enters the
            // pair with the program's registers already live; jrTableImm are the imm64s
            // that receive the address of the image's pair -> stub table.
            int[] jrLanding = ReuseSmartScratch(ref arrayScratch.Ints, 24, PairCount);
            List<int> jrTableImm = collections.JrTableImm;
            int parkedWarnings = 0;
            for (int v = 0; v < 3 * PairCount + SmartV2CopyMax; v++)
                noBranchEntry[v] = -1;
            for (int i = 0; i < PairCount; i++)
            {
                genericEntry[i] = -1;
                toDispatchStub[i] = -1;
                jrLanding[i] = -1;
            }
            // Profile labels only: where each pair's cold code starts, per copy.
            int[] coldPos = new int[2 * PairCount + SmartV2CopyMax];
            for (int mode = 0; mode < 3; mode++)
            for (int iter = 0; iter < (mode == 2 ? altCount : PairCount); iter++)
            {
                int i = mode == 2 ? altPair[iter] : iter;
                if (!inProgram[i])
                    continue;

                bool live = mode == 1;
                bool alt = mode == 2;
                int fc = alt ? PairCount + iter : i;
                int v = alt ? 2 * PairCount + iter : mode * PairCount + i;
                coldPos[v] = x.Position;
                VU1.VU_ICacheEntry p = d[i];
                bool delayPair = i > 0 && inProgram[i - 1] && isBranch[i - 1];
                int next = (i + 1) & PairIndexMask;
                bool nextLaidOut = i + 1 < PairCount && inProgram[i + 1];

                if (mode == 0)
                {
                    // Generic entry: what the table holds. Fills the program's cached VF
                    // registers, takes whatever branch the state says is in flight into the
                    // frame and runs the pair -- through the live copy's gate, since only the
                    // run-time pipe knows what reached this PC.
                    genericEntry[i] = x.Position;
                    EmitSetVfWindow(x);
                    for (int k = 0; k < cachedVf.Count; k++)
                        x.MovdquLoad((byte)_smartVfCache[cachedVf[k]], VfBase(cachedVf[k]), VfDisp(cachedVf[k]));
                    EmitLoadKeptVi(x);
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
                            x.PatchRel32(x.JmpRel32Placeholder(),
                                sel == 0 ? FastEntry(i) : codePos[sel * PairCount + i]);
                        }
                    }

                    // Continuing somewhere only dispatch can resolve: a pair outside this
                    // image, or a computed branch target. Position is already set.
                    toDispatchStub[i] = x.Position;
                    EmitJumpToRoutine(x, SmartToDispatchSlot);
                }
                if (alt && delayPair)
                {
                    noBranchEntry[3 * PairCount + iter] = x.Position;
                    x.MovMem32Imm32(X64Reg.RSP, Reg.ScratchBranch, 0);
                    if (biasAt[i] != 0)
                        x.Add64Imm(R10, biasAt[i]);
                    x.PatchRel32(x.JmpRel32Placeholder(), codePos[3 * PairCount + iter]);
                }
                if (!live)
                {

                    // The fast copy's static stall would reach SmartEvent: hand its pipe to
                    // the run-time pipe and take the stall cycle by cycle in the live copy.
                    if (stallLivePatch[fc] >= 0)
                    {
                        x.PatchRel32(stallLivePatch[fc], x.Position);
                        EmitStoreFmacPipe(x, fIn0[fc], fIn1[fc], fIn2[fc]);
                        x.PatchRel32(x.JmpRel32Placeholder(), codePos[2 * PairCount + i]);
                    }

                    // The fast copy's Q/P wait really waited (RAX cycles): the pipe after its
                    // static stall, aged by the wait, continues in the live copy past its wait.
                    if (waitedPatch[fc] >= 0)
                    {
                        x.PatchRel32(waitedPatch[fc], x.Position);
                        if (waitedIdlePatch[fc] >= 0)
                            x.PatchRel32(waitedIdlePatch[fc], x.Position);
                        EmitStoreFmacPipe(x, fMid0[fc], fMid1[fc], fMid2[fc]);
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
                        EmitStoreFmacPipe(x, fMid0[fc], fMid1[fc], fMid2[fc]);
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
                        {
                            EmitStoreCodeAddress(x, Reg.State, St.BranchTarget, (staticTarget[i - 1] << 3) & 0x3FFF, 8);
                        }
                        else
                        {
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                            x.MovMem32(Reg.State, St.BranchTarget, RAX);
                        }
                    }

                    EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, i * 2, 2);
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
                    x.MovReg64Imm64(RAX, 0);
                    immPos.Add(x.Position - 8); immPair.Add(i); immKind.Add(2);
                    x.MovMem64(Reg.State, St.SmartResume, RAX);
                    EmitSmartNow(x);
                    EmitCallRoutine(x, SmartMaterializeSlot);
                    x.JmpMem(Reg.State, St.SmartExit);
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
                        {
                            EmitStoreCodeAddress(x, Reg.State, St.BranchTarget, (staticTarget[i - 1] << 3) & 0x3FFF, 8);
                        }
                        else
                        {
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                            x.MovMem32(Reg.State, St.BranchTarget, RAX);
                        }
                    }

                    EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, i * 2, 2);
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
                    x.MovReg64Imm64(RAX, 0);
                    immPos.Add(x.Position - 8); immPair.Add(i); immKind.Add(2);
                    x.Xor32RegReg(RDX, RDX);
                    EmitJumpToRoutine(x, SmartEventSlot);
                }

                if (!supported[i])
                    continue;

                // A store run that is not clear of the transfer: the careful copies from here.
                if (mode == 0 && storeRunOf[i] == i)
                {
                    foreach (var (at, pair) in insidePatch)
                        if (pair == i) x.PatchRel32(at, x.Position);
                    x.Add64Imm(R10, blockCost[blockOf[i]] - blockPrefix[i]);
                    x.PatchRel32(x.JmpRel32Placeholder(), codePos[3 * PairCount + carefulOf[i]]);
                }

                // A block that does not fit the budget: nothing of it has issued. Give back
                // what was charged and run its careful copy.
                if (mode == 0 && toCarefulPatch[i] >= 0)
                {
                    x.PatchRel32(toCarefulPatch[i], x.Position);
                    x.Add64Imm(R10, blockCost[blockOf[i]]);
                    x.PatchRel32(x.JmpRel32Placeholder(), codePos[3 * PairCount + carefulOf[i]]);
                }

                if (exitPatch[v] >= 0)
                {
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
                int ftOnward = !live && nextLaidOut ? FastEdge(fc, next) : -1;
                int ftCode = live ? PairCount + next : ftOnward >= 0 ? ftOnward : 2 * PairCount + next;

                // A branch pair leaving before its delay pair ran hands the outcome to
                // the state, which the delay pair's generic entry takes back.
                bool saveBranch = isBranch[i];

                // ---- budget / event --------------------------------------------------
                x.PatchRel32(exitPatch[v], x.Position);
                if (!live)
                {
                    EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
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
                    {
                        EmitStoreCodeAddress(x, Reg.State, St.BranchTarget, (savedTarget << 3) & 0x3FFF, 8);
                    }
                    else
                    {
                        x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);
                        x.MovMem32(Reg.State, St.BranchTarget, RAX);
                    }
                }
                EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, next * 2, 2);
                EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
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
                    x.PatchRel32(x.JmpRel32Placeholder(), FastEntry(ftCode));
                }
                }

                // ---- XGKICK ---------------------------------------------------------
                if (xgkickPatch[v] >= 0)
                {
                    x.PatchRel32(xgkickPatch[v], x.Position);
                    if (!live)
                    {
                        EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                    }
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, next * 2, 2);
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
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
                        EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                    }
                    x.MovMem32Imm32(Reg.State, p.T_BIT ? St.TBitPending : St.DBitPending, 1);
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, next * 2, 2);
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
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
                        EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                    }
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, next * 2, 2);
                    EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
                    EmitStopJump(x, cachedVf, writtenVf);
                }

                // ---- taken branch: this delay pair's branch lands now -------------------
                bool blockTaken = mode == 0 && blocked[i];
                if (takenPatch[v] >= 0)
                {
                    int b = i - 1;
                    int target = staticTarget[b];
                    bool staticIn = target >= 0 && inProgram[target];
                    // Nothing to do between a block's delay pair and fast code at its target.
                    int straight = blockTaken && staticIn && !isBranch[i] && !d[b].E_BIT ? FastEdge(fc, target) : -1;
                    if (straight >= 0)
                    {
                        jumpPos.Add(takenPatch[v]);
                        jumpPair.Add(straight);
                        jumpKind.Add(target > 0 && inProgram[target - 1] && isBranch[target - 1] ? 1 : 0);
                        continue;
                    }
                    x.PatchRel32(takenPatch[v], x.Position);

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
                            EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                        }

                        int t1 = target;
                        VU1.VU_ICacheEntry pt = t1 >= 0 ? d[t1] : default;
                        bool variantOk = t1 >= 0 &&
                            SupportsUpper(pt.UpperIndex) && (pt.I_BIT || SupportsLower(pt.LowerIndex));
                        if (variantOk)
                        {
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, t1 * 2, 2);
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
                            _smartClampedVf = 1u;
                            _smartClampedLanes = 0xF;
                            _smartAccLanes = 0;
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
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, t1 * 2, 2);
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, t1, 1);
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
                                EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, after * 2, 2);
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
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, after * 2, 2);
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
                                EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, t2 * 2, 2);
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
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, after * 2, 2);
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
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
                            EmitJumpToRoutine(x, SmartToDispatchSlot);
                        }
                        x.PatchRel32(notParked, x.Position);
                    }

                    // Position/TPC are architectural state for code OUTSIDE this smart
                    // image. Do not publish them on the hot internal branch path: a static
                    // loop can execute thousands of times without anything external being
                    // able to observe either field. Materialize them only on a slow handoff
                    // (XGKICK, interrupt, stop, budget event, or dispatch outside the image).
                    void EmitLandingPosition()
                    {
                        if (target >= 0)
                        {
                            EmitStoreCodeAddress(x, Reg.Vu, Vu.Position, target * 2, 2);
                        }
                        else
                        {
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);     // byte address
                            x.Shr32Imm(RAX, 2);
                            x.MovMem32(Reg.Vu, Vu.Position, RAX);
                        }
                    }
                    void EmitLandingState()
                    {
                        EmitLandingPosition();
                        EmitStoreCodeAddress(x, Reg.Vu, Vu.TPC, i, 1);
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
                            EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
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
                            EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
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
                            EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                        }
                        EmitLandingState();
                        EmitStopJump(x, cachedVf, writtenVf);
                        x.PatchRel32(noStop, x.Position);
                    }

                    // Diagnostic-only: keep the last 64 taken branch edges entirely
                    // in native state. This records hot internal loops which deliberately
                    // do not publish Position/TPC on every landing.


                if (!blockTaken)
                {
                x.Test64RegReg(R10, R10);
                int hasBudget = x.JgRel32Placeholder();
                if (!live)
                {
                    EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                }
                EmitLandingState();
                x.MovReg64Imm64(RAX, 0);
                // Resume straight at the target's code for the pipe this landing knows.
                int tkOnward = tkKind == 3 || live ? -1 : FastEdge(fc, tkPair);
                int tkResume = tkKind == 3 ? tkPair
                    : live ? PairCount + tkPair
                    : tkOnward >= 0 ? tkOnward : 2 * PairCount + tkPair;
                immPos.Add(x.Position - 8); immPair.Add(tkResume); immKind.Add(tkKind);
                x.Xor32RegReg(RDX, RDX);
                EmitJumpToRoutine(x, SmartEventSlot);
                x.PatchRel32(hasBudget, x.Position);
                }

                    if (staticIn)
                    {
                        // Live: through the target's gate. Fast: straight into the target's
                        // fast copy when this pipe is the one it assumes (a loop's back edge),
                        // otherwise the pipe goes to the run-time pipe and the target's live copy.
                        int tkCode = PairCount + target;
                        if (!live)
                        {
                            int onward = FastEdge(fc, target);
                            if (onward >= 0)
                                tkCode = onward;
                            else
                            {
                                EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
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
                            EmitStoreFmacPipe(x, fOut0[fc], fOut1[fc], fOut2[fc]);
                        }
                        // A computed target this image publishes (a JR back to a link
                        // point, the common subroutine return): land on it directly, the
                        // pipe in memory and its gate choosing fast or live code. Anything
                        // else -- another program's pair, an uncompiled one -- goes through
                        // dispatch as before. The budget was tested just above.
                        // Computed targets only (target < 0): this path is also every
                        // STATIC branch whose target another program compiled, and a static
                        // branch never writes ScratchTarget -- it still holds the last JR's.
                        if (SmartJrDirectEnabled && target < 0 && jrHi >= jrLo)
                        {
                            // The landing table covers only [jrLo, jrHi], the pairs this image
                            // can land a JR on.
                            x.Mov32(RAX, X64Reg.RSP, Reg.ScratchTarget);   // byte address
                            x.Shr32Imm(RAX, 3);
                            x.And32Imm(RAX, PairIndexMask);
                            x.Sub32(RAX, Reg.State, St.SmartImageDelta);
                            x.Sub32Imm(RAX, jrLo);
                            x.Cmp32Imm(RAX, jrHi - jrLo + 1);
                            int jrOutside = x.JaeRel32Placeholder();
                            x.MovReg64Imm64(RCX, 0);
                            jrTableImm.Add(x.Position - 8);
                            x.Mov64BaseIndexScale8Disp32(RCX, RCX, RAX, 0);
                            x.Test64RegReg(RCX, RCX);
                            int jrNotInImage = x.JzRel32Placeholder();
                            x.JmpReg(RCX);
                            x.PatchRel32(jrNotInImage, x.Position);
                            x.PatchRel32(jrOutside, x.Position);
                        }
                        EmitLandingPosition();
                        EmitCrossProgramJump(x, cachedVf, writtenVf);
                    }
                }
            }

            // Where fast code is entered from outside its own straight line. Part-way into a
            // block: what remains of the block is charged first, or its careful copies run it
            // when the remainder does not fit.
            int FastEntry(int c)
            {
                if (c >= PairCount || !blocked[c] || blockStart[c])
                    return codePos[c];
                if (midEntry[c] >= 0)
                    return midEntry[c];
                int remaining = blockCost[blockOf[c]] - blockPrefix[c];
                midEntry[c] = x.Position;
                x.Add64Imm(R10, -remaining);
                if (storeRunOf[c] >= 0 && storeRunOf[c] != c)
                {
                    int spent = x.JleRel32Placeholder();
                    runInside.Clear();
                    StoreRunCheck(c, storeRunEnd[storeRunOf[c]]);
                    x.PatchRel32(x.JmpRel32Placeholder(), codePos[c]);
                    x.PatchRel32(spent, x.Position);
                    foreach (int j in runInside) x.PatchRel32(j, x.Position);
                }
                else
                    x.PatchRel32(x.JgRel32Placeholder(), codePos[c]);
                x.Add64Imm(R10, remaining);
                x.PatchRel32(x.JmpRel32Placeholder(), codePos[3 * PairCount + carefulOf[c]]);
                return midEntry[c];
            }

            x.EmitColdPaths();
            int stubsPos = x.Position;
            for (int k = 0; k < jumpPos.Count; k++)
            {
                int pair = jumpPair[k];
                int dest = jumpKind[k] == 1 ? noBranchEntry[pair] : jumpKind[k] == 2 ? genericEntry[pair] : FastEntry(pair);
                if (jumpKind[k] == 0 && biasAt[CodePair(pair)] != 0)
                {
                    int credit = x.Position;
                    x.Add64Imm(R10, biasAt[CodePair(pair)]);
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
                    5 => FastEntry(pair),      // the pair's code, no reload (in-run carry-on)
                    7 => pair,                 // a raw position, no reload (in-run carry-on)
                    _ => FastEntry(pair),
                };
                if (immKind[k] is 0 or 5 && biasAt[CodePair(pair)] != 0)
                {
                    int credit = x.Position;
                    x.Add64Imm(R10, biasAt[CodePair(pair)]);
                    x.PatchRel32(x.JmpRel32Placeholder(), dest);
                    dest = credit;
                }
                if ((cachedVf.Count != 0 || keptVi != 0 || _smartVfWindow >= 0) && immKind[k] is 0 or 1 or 4)
                {
                    int stub = reloadStub.GetValueOrDefault(dest, -1);
                    if (stub < 0)
                    {
                        stub = x.Position;
                        EmitSetVfWindow(x);
                        for (int c = 0; c < cachedVf.Count; c++)
                            x.MovdquLoad((byte)_smartVfCache[cachedVf[c]], VfBase(cachedVf[c]), VfDisp(cachedVf[c]));
                        EmitLoadKeptVi(x);
                        x.MovReg64Imm64(RAX, cacheMapAddress);
                        x.MovMem64(Reg.State, St.SmartCacheMap, RAX);
                        x.PatchRel32(x.JmpRel32Placeholder(), dest);
                        reloadStub[dest] = stub;
                    }
                    dest = stub;
                }
                immDest[k] = dest;
            }

            _smartEmit = false;
            _smartV2Emit = false;
            _smartMacDemand = 0xFFFF;
            _smartClampedVf = 0;
            _smartClampedLanes = 0;
            _smartAccLanes = 0;
            _smartVfWindow = -1;
            Array.Fill(_smartViHost, -1);
            for (int r = 0; r < 32; r++)
                _smartVfCache[r] = -1;

            // The image's pair -> JR landing table, after the code: pairs jrLo..jrHi.
            while ((x.Position & 7) != 0) x.Code.Add(0xCC);
            int jrTableOffset = x.Position;
            for (int i = jrLo; i <= jrHi; i++) x.Code.AddI64(0);

            IntPtr image = SmartV2Arena.Take(x.Position);
            x.Code.CopyTo(image);
            {
                long jrTable = (long)(image + jrTableOffset);
                for (int k = 0; k < jrTableImm.Count; k++)
                    *(long*)(image + jrTableImm[k]) = jrTable;
                for (int i = jrLo; i <= jrHi; i++)
                    if (jrLanding[i] >= 0)
                        *(long*)(jrTable + (long)(i - jrLo) * 8) = (long)(image + jrLanding[i]);
            }
            int firstRoot = roots.Count != 0 ? roots[0] : 0;
            int[] pairOffsets = codePos.AsSpan(0, PairCount).ToArray();
            JITx86ExecutableMemory.NameArenaRegion(image, x.Position,
                $"smartV2 {(full ? "program" : "entry")} @0x{firstRoot * 8:X4}", pairOffsets);
            // The profiler names a sample by the nearest label at or before it: every pair's
            // fast copy, live gate, live copy and both copies' cold code, then the shared
            // entry/credit/reload stubs. Diagnostic only; nothing here is emitted code.
            {
                List<string> labelNames = new List<string>(5 * pairTotal + 1);
                List<int> labelOffsets = new List<int>(5 * pairTotal + 1);
                string[] kinds = { "fast", "gate", "live", "cold fast", "cold live" };
                for (int i = 0; i < PairCount; i++)
                {
                    if (!inProgram[i])
                        continue;
                    for (int kind = 0; kind < 5; kind++)
                    {
                        int at = kind < 3 ? codePos[kind * PairCount + i] : coldPos[(kind - 3) * PairCount + i];
                        if (at < 0)
                            continue;
                        labelNames.Add($"{kinds[kind]} 0x{i * 8:X4}");
                        labelOffsets.Add(at);
                    }
                }
                for (int a = 0; a < altCount; a++)
                {
                    labelNames.Add($"{(a >= carefulFrom ? "careful" : "alt")} 0x{altPair[a] * 8:X4}");
                    labelOffsets.Add(codePos[3 * PairCount + a]);
                    labelNames.Add($"cold alt 0x{altPair[a] * 8:X4}");
                    labelOffsets.Add(coldPos[2 * PairCount + a]);
                }
                labelNames.Add("entry/reload stubs");
                labelOffsets.Add(stubsPos);
                JITx86ExecutableMemory.NameRegionLabels(image, $"smartV2 {(full ? "program" : "entry")} @0x{firstRoot * 8:X4}",
                    labelNames.ToArray(), labelOffsets.ToArray());
            }
            for (int k = 0; k < immPos.Count; k++)
                *(long*)(image + immPos[k]) = (long)(image + immDest[k]);


            // What the cache publishes: only the pairs this image was compiled to be
            // ENTERED at -- the roots, which assume nothing about the registers or the
            // pipeline. Every other pair's code relies on what the program's own path put
            // there (which registers already hold a clamped value, what the pipeline holds).
            SmartV2Compiled compiled = new SmartV2Compiled
            {
                Image = image,
                ImageBytes = x.Position,
                InProgram = inProgram,
                EntryOffset = new int[PairCount],
                PairCount = pairTotal,
                RootCount = roots.Count,
            };
            for (int i = 0; i < PairCount; i++)
                compiled.EntryOffset[i] = inProgram[i] && (root[i] || i == 0 || !inProgram[i - 1]) ? genericEntry[i] : -1;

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

            SmartV2CompiledPrograms++;
            SmartV2CompiledPairs += pairTotal;
            string compileLine =
                $"[smartV2] compiled {(full ? "program" : "entry stub")} @0x{firstRoot * 8:X4} (region {region}, {SmartV2CompileReason}): {pairTotal} pairs, {roots.Count} entries, " +
                $"flags {publishing}/{producers}{(stickyReader ? " (sticky reader)" : "")} ring {ringPublishing}, sticky-only {stickyOnlyPublishing}, clip ring {clipRingPublishing}/{clipProducers}, {staticReads} static flag reads, " +
                $"{stalledPairs} static stalls, {carefulFrom} alt copies, {cachedVf.Count} VF in XMM ({string.Join(",", cachedVf)}), {x.Position} bytes ({(pairTotal != 0 ? x.Position / pairTotal : 0)}/pair)" +
                $"{(unsupported != 0 ? $", {unsupported} UNSUPPORTED" : "")}" +
                $"{(missingEmitters != 0 ? $", {missingEmitters} half-NOP (no emitter)" : "")}" +
                $"{(parkedWarnings != 0 ? $", {parkedWarnings} branch-in-delay-slot" : "")} -- " +
                $"programs={SmartV2CompiledPrograms} pairs={SmartV2CompiledPairs} " +
                $"({System.Diagnostics.Stopwatch.GetElapsedTime(compileStarted).TotalMilliseconds:F1} ms)";
            ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, compileLine);

            return compiled;
        }
    }
}
