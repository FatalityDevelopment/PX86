using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.VU.VU0
{
    public static unsafe partial class VU0_V2
    {
        // ====================================================================
        //  smartV2's VU0 chain image, entered only through VU0's SmartV2* entrances.
        //
        //  The entrances keep the CD chain's contracts exactly -- SyncX86 runs what VU0
        //  owes the EE, RunX86Pairs an explicit budget, FinishX86/WaitX86 one bounded
        //  slice towards the end of the program (and the M-bit park) -- so the EE's macro
        //  gate, its chain tail and every managed caller are unchanged by the switch.
        //
        //  Dispatch reads the unit's row table, whose rows the VIF cache writes when it
        //  publishes a program; a row with no entry is resolved once by the cache and
        //  dispatch goes round again. A run that ended mid-program resumes where it
        //  left off, through the live gate of the pair it stopped before.
        // ====================================================================
        internal const int PairIndexMask = 511;

        internal static IntPtr SmartV2ChainEntry;
        internal static IntPtr SmartV2RoutineTable;
        internal static bool Initialized => SmartV2ChainEntry != IntPtr.Zero;

        private static VU0 _vu;
        private static GCHandle _dataPin;

        internal const int TouchDistanceStride = 64;
        internal const int TouchDistanceCap = 64;
        internal static byte* TouchDistance;

        // Per pair, from its words alone: which register lanes it keeps (0xFF) or touches
        // (0), whether it ends in an event, and where it can go next (-1 none, -2 unknown).
        private static byte* _touchKeep;
        private static readonly bool[] _touchEvent = new bool[PairIndexMask + 1];
        private static readonly int[] _touchNext = new int[PairIndexMask + 1];
        private static readonly int[] _touchTarget = new int[PairIndexMask + 1];
        // False until the first relaxation (the all-zero table is "always sync").
        private static bool _touchValid;

        // Per pair index, the facts of the last two word pairs seen there (bit 0 of
        // _memoValid: slot 0 holds one, bit 1: slot 1). Flags: 1 event, 2 E bit, 4 branch.
        private static readonly ulong[] _memoWords0 = new ulong[PairIndexMask + 1];
        private static readonly ulong[] _memoWords1 = new ulong[PairIndexMask + 1];
        private static readonly ulong[] _memoTouched0 = new ulong[PairIndexMask + 1];
        private static readonly ulong[] _memoTouched1 = new ulong[PairIndexMask + 1];
        private static readonly byte[] _memoFlags0 = new byte[PairIndexMask + 1];
        private static readonly byte[] _memoFlags1 = new byte[PairIndexMask + 1];
        private static readonly byte[] _memoValid = new byte[PairIndexMask + 1];

        // Byte b -> eight keep lanes: 0xFF where bit j of b is clear, 0 where it is set.
        private static readonly ulong[] KeepLanes = BuildKeepLanes();

        private static ulong[] BuildKeepLanes()
        {
            ulong[] table = new ulong[256];
            for (int b = 0; b < 256; b++)
                for (int j = 0; j < 8; j++)
                    if (((b >> j) & 1) == 0)
                        table[b] |= 0xFFUL << (j * 8);
            return table;
        }

        // Every VF and VI a pair could touch, over-approximated from its fields: more
        // registers only ever means more syncs. VF00 is a constant no pair can change, so
        // nothing a pair does depends on when the EE transfers it: its lane is the distance
        // to the next event alone.
        private static ulong TouchedRegisters(in VU0.VU_ICacheEntry d)
        {
            ulong touched = 0;
            if (d.UpperIndex != global::PX86.MicroUpperAsm.OpIndexes.ASM_UPPER_NOP)
                touched |= (1UL << d.U_FS) | (1UL << d.U_FT) | (1UL << d.U_FD);
            if (!d.I_BIT && d.LowerIndex >= 0)
            {
                if (!SupportsLower(d.LowerIndex))
                    touched = ~0UL;
                touched |= (1UL << d.L_FS) | (1UL << d.L_FT);
                touched |= (1UL << (32 + d.L_IS)) | (1UL << (32 + d.L_IT)) | (1UL << (32 + d.L_ID)) | (1UL << 33);
            }
            touched |= 1UL << 32;                  // VI00 is never deferred
            return touched & ~1UL;
        }

        // A VU0 parked in a spin loop (Builder.SpinIterationCost) repeats the same iteration
        // until something outside it changes a register the loop reads, and the only thing
        // that can is the EE's transfer of that register, which syncs. So while it is parked
        // no other transfer depends on when VU0 runs: the row the EE's gate reads holds 0 for
        // what the loop touches and "as far as a row can say" for the rest. One row per
        // distinct register set, for the life of the process; a set past the capacity simply
        // does not park.
        private const int SpinRowCapacity = 64;
        private static readonly ulong[] _spinRowTouched = new ulong[SpinRowCapacity];
        private static int _spinRowCount;
        private static byte* _spinRows;

        internal static byte* SpinGateRow(ulong touched)
        {
            for (int i = 0; i < _spinRowCount; i++)
                if (_spinRowTouched[i] == touched)
                    return _spinRows + i * TouchDistanceStride;
            if (_spinRowCount == SpinRowCapacity)
                return null;
            byte* row = _spinRows + _spinRowCount * TouchDistanceStride;
            for (int r = 0; r < TouchDistanceStride; r++)
                row[r] = r < 48 && ((touched >> r) & 1) == 0 ? (byte)255 : (byte)0;
            _spinRowTouched[_spinRowCount++] = touched;
            return row;
        }

        // Refresh after the words of [firstPair, endPair) changed: their own facts (and the
        // pair after, whose successors depend on whether this one branches), then the
        // whole table, since a branch carries a change anywhere.
        internal static void RefreshTouchDistance(int firstPair, int endPair)
        {
            if (TouchDistance == null || _vu == null)
                return;
            // The words a parked spin was proven from may be the ones that changed.
            _vu.runState->SmartGateRow = 0;
            int hi = Math.Min(PairIndexMask, endPair);
            int lo = Math.Max(0, firstPair);
            bool factsChanged = !_touchValid;
            uint[] code = _vu.CodeMem;
            // The pair before lo is read for its E bit and branch only.
            bool prevE = false, prevBranch = false;
            for (int p = lo > 0 ? lo - 1 : lo; p <= hi; p++)
            {
                // A pair's facts are a function of its two words. Code that swaps VU0 programs
                // in and out of the same micro memory constantly: two remembered word
                // pairs per pair index serve the swap without decoding again.
                ulong words = code[p * 2] | ((ulong)code[p * 2 + 1] << 32);
                ulong touched;
                byte flags;
                if ((_memoValid[p] & 1) != 0 && _memoWords0[p] == words)
                {
                    touched = _memoTouched0[p];
                    flags = _memoFlags0[p];
                }
                else if ((_memoValid[p] & 2) != 0 && _memoWords1[p] == words)
                {
                    touched = _memoTouched1[p];
                    flags = _memoFlags1[p];
                }
                else
                {
                    VU0.VU_ICacheEntry d = _vu.DecodeCyclePair(p);

                    touched = TouchedRegisters(d);

                    // VU0 data memory is no event: everything else that reaches it levels
                    // VU0 first (Vif.SyncVu0ToEe: the EE's accesses, VIF0; SPR DMA finishes
                    // it). TOP and ITOP belong to VIF0, which runs on its own.
                    bool memoryPair = !d.I_BIT && d.LowerIndex is
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XTOP or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_XITOP;
                    // A delay pair ends the line: what follows is the branch's to decide.
                    bool branch = !d.I_BIT && d.LowerIndex is
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_B or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_BAL or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JR or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_JALR or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBEQ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBNE or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGEZ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBGTZ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLEZ or
                        global::PX86.MicroLowerAsm.OpIndexes.ASM_LOWER_IBLTZ;
                    flags = (byte)((d.M_BIT || d.T_BIT || d.D_BIT || memoryPair ? 1 : 0) |
                        (d.E_BIT ? 2 : 0) | (branch ? 4 : 0));

                    // The newer word pair takes slot 0; the one it displaces, slot 1.
                    _memoWords1[p] = _memoWords0[p];
                    _memoTouched1[p] = _memoTouched0[p];
                    _memoFlags1[p] = _memoFlags0[p];
                    _memoWords0[p] = words;
                    _memoTouched0[p] = touched;
                    _memoFlags0[p] = flags;
                    _memoValid[p] = (byte)(((_memoValid[p] & 1) << 1) | 1);
                }

                if (p >= lo)
                {
                    // Lane r keeps (0xFF) when the pair does not touch register r (r < 48).
                    ulong* keep = (ulong*)(_touchKeep + p * TouchDistanceStride);
                    for (int k = 0; k < 6; k++)
                    {
                        ulong lanes = KeepLanes[(int)((touched >> (k * 8)) & 0xFFUL)];
                        factsChanged |= keep[k] != lanes;
                        keep[k] = lanes;
                    }
                    factsChanged |= keep[6] != 0 || keep[7] != 0;
                    keep[6] = 0;
                    keep[7] = 0;

                    bool evt = (flags & 1) != 0 || (p > 0 && prevE);
                    factsChanged |= _touchEvent[p] != evt;
                    _touchEvent[p] = evt;

                    int next = p < PairIndexMask ? p + 1 : -2;
                    int target = -1;
                    if (p > 0 && prevBranch)
                        next = -2;
                    factsChanged |= _touchNext[p] != next || _touchTarget[p] != target;
                    _touchNext[p] = next;
                    _touchTarget[p] = target;
                }
                prevE = (flags & 2) != 0;
                prevBranch = (flags & 4) != 0;
            }
            // Words rewritten with the same registers, events and paths: the table stands.
            if (!factsChanged)
                return;
            bool wasValid = _touchValid;
            _touchValid = true;

            // A row depends only on the row after it (no branch is followed: next is p + 1
            // or unknown), so one pass from the highest changed pair down is the fixed point.
            // Rows above hi kept their facts and successors. Below lo, the first row that
            // comes out unchanged ends it: every row under it depends on nothing else that
            // moved. (This ran a full reset and two whole-table sweeps on every VU0 code
            // upload -- 4% of the emulation thread when VU0 code is swapped constantly.)
            System.Runtime.Intrinsics.Vector128<byte> one = System.Runtime.Intrinsics.Vector128.Create((byte)1);
            for (int p = wasValid ? hi : PairIndexMask; p >= 0; p--)
            {
                byte* row = TouchDistance + p * TouchDistanceStride;
                byte* keep = _touchKeep + p * TouchDistanceStride;
                int next = _touchNext[p];
                int target = _touchTarget[p];
                bool evt = _touchEvent[p];
                bool rowChanged = false;
                for (int lane = 0; lane < TouchDistanceStride; lane += 16)
                {
                    System.Runtime.Intrinsics.Vector128<byte> value;
                    if (evt)
                    {
                        value = System.Runtime.Intrinsics.Vector128<byte>.Zero;
                    }
                    else
                    {
                        System.Runtime.Intrinsics.Vector128<byte> after = next >= 0
                            ? System.Runtime.Intrinsics.Vector128.Load(TouchDistance + next * TouchDistanceStride + lane)
                            : System.Runtime.Intrinsics.Vector128<byte>.Zero;
                        if (next >= 0 && target >= 0)
                            after = System.Runtime.Intrinsics.X86.Sse2.Min(after,
                                System.Runtime.Intrinsics.Vector128.Load(TouchDistance + target * TouchDistanceStride + lane));
                        value = System.Runtime.Intrinsics.X86.Sse2.AddSaturate(after, one)
                              & System.Runtime.Intrinsics.Vector128.Load(keep + lane);
                    }
                    if (!System.Runtime.Intrinsics.Vector128.EqualsAll(value, System.Runtime.Intrinsics.Vector128.Load(row + lane)))
                    {
                        System.Runtime.Intrinsics.Vector128.Store(value, row + lane);
                        rowChanged = true;
                    }
                }
                if (wasValid && !rowChanged && p < lo)
                    break;
            }
        }

        // VU0.SmartV2_IndexEntry[512], allocated once at initialize, never moved.
        private static VU0.SmartV2_IndexEntry* _smartV2Rows;

        /// <summary>Builds the chain image once. Safe to call repeatedly.</summary>
        public static void Initialize(VU0 vu)
        {
            if (vu == null || Initialized)
                return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return;
            if (vu.v0registers == null || vu.runState == null || vu.DataMem == null)
                return;

            _vu = vu;
            _dataPin = GCHandle.Alloc(vu.DataMem, GCHandleType.Pinned);

            // One 16-byte row per pair index, for the life of the process. No row has an
            // entry until the VIF cache publishes a program.
            _smartV2Rows = (VU0.SmartV2_IndexEntry*)NativeMemory.AllocZeroed(
                (nuint)(PairIndexMask + 1), (nuint)sizeof(VU0.SmartV2_IndexEntry));
            for (int i = 0; i <= PairIndexMask; i++)
                _smartV2Rows[i].Owner = -1;
            vu.SmartV2_Table = _smartV2Rows;
            TouchDistance = (byte*)NativeMemory.AllocZeroed((nuint)((PairIndexMask + 2) * TouchDistanceStride));
            _touchKeep = (byte*)NativeMemory.AllocZeroed((nuint)((PairIndexMask + 1) * TouchDistanceStride));
            _spinRows = (byte*)NativeMemory.AllocZeroed((nuint)(SpinRowCapacity * TouchDistanceStride));
            for (int p = 0; p <= PairIndexMask; p++)
            {
                _touchNext[p] = -2;
                _touchTarget[p] = -1;
            }

            BuildSmartV2ChainImage();
        }

        // R10 <- SmartEventLimit - R13. VU0 has no transfer in flight, so the next event
        // is the end of the invocation's budget.
        private static void EmitSmartSetEvent(X64Emitter x)
        {
            x.Mov64(RAX, Reg.State, St.SmartLimit);
            x.MovMem64(Reg.State, St.SmartEventLimit, RAX);
            x.MovReg64Reg64(R10, RAX);
            x.Sub64RegReg(R10, Reg.Cycles);
        }

        // R13 <- now.
        private static void EmitSmartNow(X64Emitter x)
        {
            x.Mov64(Reg.Cycles, Reg.State, St.SmartEventLimit);
            x.Sub64RegReg(Reg.Cycles, R10);
        }

        // Address of the EE's CP0 COUNT. What VU0 owes the EE is COUNT minus its own
        // clock, so this is the only EE-side thing the chain has to reach.
        private static long EeSyncCounterAddress()
        {
            PX86.PS2Emulator.EE.EE ee = _vu.Cpu;
            if (ee == null || ee.runState == null)
                return 0;
            return (long)(ee.CPr + 9);
        }

        // DIAG: one emitted increment of a Diagnostics.Headless native counter (R11 scratch).
        private static void EmitDiagCount(X64Emitter x, int index)
        {
            if (PX86.PS2Emulator.Diagnostics.Headless.NativeCounters == null)
                return;
            x.MovReg64Imm64(R11, (long)(PX86.PS2Emulator.Diagnostics.Headless.NativeCounters + index));
            x.AddMem64Imm8(R11, 0, 1);
        }

        private static void BuildSmartV2ChainImage()
        {
            X64Emitter x = AcquireCompileEmitter();

            // ===================== entrances =====================
            // SyncX86 owns its running/re-entrancy gate and derives the EE->VU debt, then
            // joins the shared prologue.
            int syncEntry = x.Position;
            EmitDiagCount(x, 0);
            x.MovReg64Imm64(R11, (long)_vu.runState);
            x.CmpMem32Imm8(R11, St.Running, 0);
            int syncIdle = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R11, St.InRun, 0);
            int syncBusy = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, 0); int syncEeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.Mov32(RDX, R11, St.Count);
            x.Sub32RegReg(RCX, RDX);
            // Clamp signed modular debt, not the unsigned clock values themselves.
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);
            // Nothing owed: a run would go through the whole prologue only to find its
            // budget spent at dispatch. Leave exactly what that run leaves -- budget
            // expired, nothing retired, TPC at the PC -- and return without entering.
            // (Everything else it writes is the run's own clock, rebuilt on every entry.)
            x.Cmp32Imm(RCX, 0);
            int syncOwes = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R11, St.ExitReason, (int)ExitReason.BudgetExpired);
            x.MovMem32Imm32(R11, St.CyclesRan, 0);
            x.MovMem32Imm32(R11, St.CycleLimit, 0);
            x.MovReg64Imm64(RDX, (long)_vu.v0registers);
            x.Mov32(RAX, RDX, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(RDX, Vu.TPC, RAX);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
            x.PatchRel32(syncOwes, x.Position);
            EmitDiagCount(x, 1);
            int syncBudgetReady = x.JmpRel32Placeholder();

            int runEntry = x.Position;
            EmitDiagCount(x, 2);
            x.MovReg64Imm64(RAX, 0); int eeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.MovReg64Imm64(R11, (long)_vu.runState);
            x.Mov32(RDX, R11, St.Count);
            x.Sub32RegReg(RCX, RDX);
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);

            // RCX is an unsigned budget from here on: RunX86Pairs, and FinishX86/WaitX86,
            // which have to run past the EE's COUNT because the EE is stalled on the
            // macro that called them, enter here directly.
            int budgetEntry = x.Position;
            x.PatchRel32(syncBudgetReady, budgetEntry);
            EmitDiagCount(x, 3);

            EmitPrologue(x);

            // Host FP environment is restored at exit. 0xFFC0 is exceptions masked, RC =
            // toward zero, and DAZ + FTZ. LDMXCSR only when it is not already the VU's.
            // The EE thread's MXCSR is known (JITx86.EeThreadMxcsr, kept by every chain that
            // changes it): STMXCSR stalls ~15 cycles and its result was read back at once.
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(X64Reg.RSP, Reg.MxcsrSaved, RAX);
            // Only the control bits decide: the saved word also carries the sticky
            // exception-status flags (precision is set by nearly every float op), which made
            // this test fail on every entry and every exit paid two serializing LDMXCSRs.
            // EAX still holds the word just saved.
            x.And32Imm(RAX, 0xFFC0);
            x.Cmp32Imm(RAX, 0xFFC0);
            int mxcsrAlreadySet = x.JzRel32Placeholder();
            x.MovMem32Imm32(X64Reg.RSP, Reg.MxcsrChain, unchecked((int)0xFFC0));
            EmitMxcsr(x, true, Reg.MxcsrChain);
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32Imm32(RAX, 0, unchecked((int)0xFFC0));
            x.PatchRel32(mxcsrAlreadySet, x.Position);

            x.MovReg32Reg32(Reg.Limit, RCX);              // invocation budget for now
            x.MovReg64Imm64(Reg.Vu, (long)_vu.v0registers);
            x.MovReg64Imm64(Reg.State, (long)_vu.runState);
            // Parked only until the next run: a spin it stays in parks again at its back edge.
            x.MovMem64Imm32(Reg.State, St.SmartGateRow, 0);

            // XMM6 is the host's: it goes to the frame. ACC comes from memory on every way
            // in -- the EE may have run since the last run left. VU0 caches no VF register
            // (the builder), so XMM7-XMM15 are never touched and never saved.
            x.MovdquStore(X64Reg.RSP, Reg.SavedAccXmm, Reg.AccXmm);
            x.MovdquLoad(Reg.AccXmm, Reg.Vu, Vu.ACC);
            x.Mov32(Reg.Cycles, Reg.State, St.Count);
            x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
            x.MovMem32(Reg.State, St.CycleLimit, Reg.Limit);   // unsigned invocation budget
            x.Add32RegReg(Reg.Limit, Reg.Cycles);              // transient wrapping COUNT target
            x.MovReg64Imm64(Reg.Data, _dataPin.AddrOfPinnedObject().ToInt64());
            x.MovReg64Imm64(Reg.Routines, 0); int routineTableImm = x.Position - 8;
            x.MovReg64Imm64(Reg.Exit, 0); int exitImm = x.Position - 8;

            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);

            // A run is not re-entrant: managed code a terminal calls can ask VU0 to sync,
            // and that lands back here with nothing to retire.
            x.CmpMem32Imm8(Reg.State, St.InRun, 0);
            int reentered = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.InRun, 1);


            // ---- the run's clock ----
            // CycleLimit is the unsigned invocation budget. SmartLimit is the run's 64-bit
            // unwrapped deadline; flagCycle, the Q/P age and the VI backup window become
            // absolute cycles on it, so nothing per pair has to count them.
            // CycleLimit (the unsigned budget) + now, unwrapped: the budget is still in
            // RCX (Reg.Limit took a copy of it and was advanced by now).
            x.MovReg32Reg32(RAX, RCX);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartLimit, RAX);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.Sub64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartFlagDelta, RAX);
            x.MovMem64(Reg.State, St.SmartAgeCycle, Reg.Cycles);
            x.Mov32(RAX, Reg.State, St.VIBackupCycles);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartViExpire, RAX);

            // ===================== dispatch =====================
            // R13 is "now" on every way in.
            int dispatch = x.Position;
            x.Mov64(RAX, Reg.State, St.SmartLimit);
            x.Cmp64RegReg(Reg.Cycles, RAX);
            // RAX = SmartLimit from here to the event set below (nothing between writes it).
            int noBudget = x.JaeRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int notRunning = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Stalled, 0);
            int stalled = x.JnzRel32Placeholder();

            // InterpVU0::Execute clears the M-bit park every time execution actually
            // resumes -- after the gates, so a call which executes nothing keeps it.
            x.MovMem32Imm32(Reg.Vu, Vu.MBitBreak, 0);
            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);
            // EmitSmartSetEvent with SmartLimit already in RAX.
            x.MovMem64(Reg.State, St.SmartEventLimit, RAX);
            x.MovReg64Reg64(R10, RAX);
            x.Sub64RegReg(R10, Reg.Cycles);

            // Where the last run left off, exactly -- the live gate of that pair.
            x.Mov64(RAX, Reg.State, St.SmartResume);
            x.Test64RegReg(RAX, RAX);
            int noResume = x.JzRel32Placeholder();
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            x.JmpReg(RAX);
            x.PatchRel32(noResume, x.Position);

            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);

            // Not resuming: the pair's entry, straight off the unit's row table (16-byte
            // rows, Entry at +0). The table never moves, so its address is baked in.
            x.MovReg64Imm64(R11, (long)_smartV2Rows);
            x.MovReg64Reg64(R8, RAX);
            x.Shl64Imm(R8, 4);
            x.Add64RegReg(R11, R8);
            x.Mov64(R11, R11, 0);
            x.Test64RegReg(R11, R11);
            int notCompiled = x.JzRel32Placeholder();
            x.JmpReg(R11);

            // No published program can be entered at this pair: the cache resolves it
            // once, then dispatch again. Zero back means nothing in micro memory could
            // give it an entry and the program stops, as an unpublished slot does.
            x.PatchRel32(notCompiled, x.Position);
            x.MovReg64Imm64(R11, (long)(delegate* unmanaged[Cdecl]<int>)&NativeSmartV2Compile);
            x.CallReg(R11);
            x.Cmp32Imm(RAX, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), dispatch);

            // ===================== terminal blocks =====================
            // E bit retired: the program is over. Running is cleared before the managed
            // stop, which flushes the pipes, notifies VIF and levels Count with the EE.
            int stopBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Stopped);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            EmitCallRoutine(x, Routine.ManagedFinish);
            int stopToExit = x.JmpRel32Placeholder();

            // T or D bit armed by FBRST: the pair has executed and the program stops.
            int interruptBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Interrupt);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            EmitCallRoutine(x, Routine.ManagedInterrupt);
            int interruptToExit = x.JmpRel32Placeholder();

            // ===================== exit =====================
            int exitBlock = x.Position;
            x.PatchRel32(noBudget, exitBlock);
            x.PatchRel32(stalled, exitBlock);
            x.PatchRel32(stopToExit, exitBlock);
            x.PatchRel32(interruptToExit, exitBlock);
            x.PatchRel32(notRunning, exitBlock);
            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32Imm32(Reg.State, St.InRun, 0);

            // Count is the VU0 time actually reached while the program still runs (a
            // budget, an M-bit park or a stall leaves the unspent debt for the next run).
            // A stopped program was already levelled to the EE's COUNT by the managed stop.
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int stoppedClockAlreadySettled = x.JzRel32Placeholder();
            x.MovMem32(Reg.State, St.Count, Reg.Cycles);
            x.PatchRel32(stoppedClockAlreadySettled, x.Position);

            // What actually retired: Cycles minus where this run started.
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32RegReg(RAX, Reg.Limit);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);

            // Shared teardown. The re-entry path joins here with EAX already zero.
            int teardown = x.Position;
            x.Mov32(RDX, X64Reg.RSP, Reg.MxcsrSaved);
            x.And32Imm(RDX, 0xFFC0);
            x.Cmp32Imm(RDX, 0xFFC0);
            int mxcsrUnchanged = x.JzRel32Placeholder();
            EmitMxcsr(x, true, Reg.MxcsrSaved);
            x.Mov32(RDX, X64Reg.RSP, Reg.MxcsrSaved);
            x.MovReg64Imm64(R11, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32(R11, 0, RDX);
            x.PatchRel32(mxcsrUnchanged, x.Position);
            x.MovdquLoad(Reg.AccXmm, X64Reg.RSP, Reg.SavedAccXmm);
            x.AddRspImm32(Reg.FrameBytes);
            for (int i = Reg.Preserved.Length - 1; i >= 0; i--)
                x.Pop(Reg.Preserved[i]);
            x.Ret();

            // A sync asked for from inside a run: nothing to do, nothing retired.
            x.PatchRel32(reentered, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), teardown);

            int syncIdleReturn = x.Position;
            x.PatchRel32(syncIdle, syncIdleReturn);
            x.PatchRel32(syncBusy, syncIdleReturn);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            // ===================== smartV2 routines =====================

            // SmartEvent -- jumped to when R10 reaches zero. RAX = where a later run
            // resumes (through the reload), RDX = where this run carries on directly with
            // its registers intact, or 0 to carry on through the reload as well -- which
            // then needs the registers flushed first. VU0's only event is the end of the
            // budget, so a run that is spent leaves here.
            int smartEvent = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            x.MovMem64(Reg.State, St.SmartCarryOn, RDX);
            EmitSmartNow(x);
            x.Cmp64(Reg.Cycles, Reg.State, St.SmartLimit);
            int eventBudgetSpent = x.JaeRel32Placeholder();
            EmitSmartSetEvent(x);
            x.Mov64(RAX, Reg.State, St.SmartCarryOn);
            x.Test64RegReg(RAX, RAX);
            x.Mov64(RCX, Reg.State, St.SmartResume);
            x.Cmove64RegReg(RAX, RCX);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            x.JmpReg(RAX);

            // SmartMBit -- an M-bit pair retired, RAX = where the next run resumes. The
            // program parks: Running stays set, the EE's macro gate reads mBitBreak and
            // decides whether to let it continue.
            int smartMBit = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            EmitSmartNow(x);
            x.MovMem32Imm32(Reg.Vu, Vu.MBitBreak, 1);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.MBitBreak);

            // Shared leave: the resume pointer stays for the next run.
            int leave = x.Position;
            x.PatchRel32(eventBudgetSpent, leave);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.JmpReg(Reg.Exit);

            // SmartToDispatch -- a jump whose destination only dispatch can resolve (a
            // computed target, or a pair outside this image). Position is set. Dispatch
            // can leave the run from here, so everything is brought up to now first --
            // all of it is idempotent if the run carries on instead.
            int smartToDispatch = x.Position;
            EmitSmartNow(x);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);

            // SmartMaterialize -- R13 = now. Everything outside the run reads the pipeline
            // countdowns, flagCycle, ACC and the VF registers from memory, so they are
            // brought up to now before anything else looks.
            int smartMaterialize = x.Position;
            x.Mov32(RAX, Reg.State, St.QBusy);
            x.Or32(RAX, Reg.State, St.PBusy);
            int materializePipesIdle = x.JzRel32Placeholder();
            x.MovReg64Reg64(RCX, Reg.Cycles);
            EmitCallRoutine(x, SmartAgeSlot);
            x.PatchRel32(materializePipesIdle, x.Position);
            // VIBackupCycles = max(0, SmartViExpire - now), compared before subtracting so
            // an expired window cannot underflow into a huge positive distance.
            x.Mov64(RAX, Reg.State, St.SmartViExpire);
            x.Cmp64RegReg(RAX, Reg.Cycles);
            int viExpired = x.JbeRel32Placeholder();
            x.Sub64RegReg(RAX, Reg.Cycles);
            int viDone = x.JmpRel32Placeholder();
            x.PatchRel32(viExpired, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(viDone, x.Position);
            x.MovMem32(Reg.State, St.VIBackupCycles, RAX);
            x.Mov64(RAX, Reg.State, St.SmartFlagDelta);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.Vu, Vu.FlagCycle, RAX);
            x.MovdquStore(Reg.Vu, Vu.ACC, Reg.AccXmm);
            x.Ret();

            // SmartAge -- RCX = the cycle to bring Q and P up to. A Q result whose
            // countdown finishes inside the gap is published exactly as the per-cycle
            // routine publishes it.
            int smartAge = x.Position;
            x.Cmp64(RCX, Reg.State, St.SmartAgeCycle);
            int ageNothing = x.JbeRel32Placeholder();
            x.MovReg64Reg64(RAX, RCX);
            x.Sub64(RAX, Reg.State, St.SmartAgeCycle);
            x.MovMem64(Reg.State, St.SmartAgeCycle, RCX);
            x.Cmp64Imm(RAX, 0x7FFFFFFF);
            int ageFits = x.JbeRel32Placeholder();
            x.MovReg32Imm32(RAX, 0x7FFFFFFF);
            x.PatchRel32(ageFits, x.Position);

            x.Mov32(RDX, Reg.State, St.QBusy);
            x.Cmp32Imm(RDX, 0);
            int ageNoQ = x.JleRel32Placeholder();
            x.Cmp32RegReg(RDX, RAX);
            int ageQStill = x.JgRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.QBusy, 0);
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int ageNoPending = x.JzRel32Placeholder();
            x.Push(RAX);
            EmitCallRoutine(x, Routine.CommitQ);
            x.Pop(RAX);
            x.PatchRel32(ageNoPending, x.Position);
            int ageQDone = x.JmpRel32Placeholder();
            x.PatchRel32(ageQStill, x.Position);
            x.Sub32RegReg(RDX, RAX);
            x.MovMem32(Reg.State, St.QBusy, RDX);
            x.PatchRel32(ageNoQ, x.Position);
            x.PatchRel32(ageQDone, x.Position);

            x.Mov32(RDX, Reg.State, St.PBusy);
            x.Cmp32Imm(RDX, 0);
            int ageNoP = x.JleRel32Placeholder();
            x.Sub32RegReg(RDX, RAX);
            int agePStill = x.JgRel32Placeholder();
            x.Xor32RegReg(RDX, RDX);
            x.PatchRel32(agePStill, x.Position);
            x.MovMem32(Reg.State, St.PBusy, RDX);
            x.PatchRel32(ageNoP, x.Position);

            x.PatchRel32(ageNothing, x.Position);
            x.Ret();

            // SmartWaitQ / SmartWaitP -- RCX = the cycle at which this pair would reach
            // its Q/P interlock. RDX is the maximum additional wait which can be paid
            // before SmartLimit, or -1 for an unchecked caller. Probe first: a wait larger
            // than RDX returns -1 WITHOUT aging anything, so the pair is left unissued and
            // retried by the next run. On success, age once to (now + wait), RAX = wait.
            int smartWaitQ = -1, smartWaitP = -1;
            for (int pipe = 0; pipe < 2; pipe++)
            {
                int busy = pipe == 0 ? St.QBusy : St.PBusy;
                if (pipe == 0) smartWaitQ = x.Position; else smartWaitP = x.Position;
                x.Mov32(RAX, Reg.State, busy);
                x.Cmp32Imm(RAX, 0);
                int waitNoBusy = x.JleRel32Placeholder();

                // R8 = elapsed since Q/P were last materialized: the countdown as it would
                // look at RCX, without mutating runtime state yet.
                x.MovReg64Reg64(R8, RCX);
                x.Cmp64(R8, Reg.State, St.SmartAgeCycle);
                int waitNoElapsed = x.JbeRel32Placeholder();
                x.Sub64(R8, Reg.State, St.SmartAgeCycle);
                x.Cmp64Imm(R8, 0x7FFFFFFF);
                int waitElapsedFits = x.JbeRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);          // any live countdown is <= int.MaxValue
                int waitHaveEffective = x.JmpRel32Placeholder();
                x.PatchRel32(waitElapsedFits, x.Position);
                x.Cmp32RegReg(RAX, R8);
                int waitStillBusy = x.JgRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                int waitAfterSubtract = x.JmpRel32Placeholder();
                x.PatchRel32(waitStillBusy, x.Position);
                x.Sub32RegReg(RAX, R8);
                x.PatchRel32(waitAfterSubtract, x.Position);
                x.PatchRel32(waitNoElapsed, x.Position);
                x.PatchRel32(waitHaveEffective, x.Position);

                x.Cmp64Imm(RDX, -1);
                int waitUnlimited = x.JeRel32Placeholder();
                x.Cmp64RegReg(RAX, RDX);
                int waitDenied = x.JaRel32Placeholder();
                x.PatchRel32(waitUnlimited, x.Position);
                x.Add64RegReg(RCX, RAX);
                x.Push(RAX);
                EmitCallRoutine(x, SmartAgeSlot);
                x.Pop(RAX);
                x.Ret();

                x.PatchRel32(waitNoBusy, x.Position);
                x.Xor32RegReg(RAX, RAX);
                x.Push(RAX);
                EmitCallRoutine(x, SmartAgeSlot); // still age the OTHER pipe to RCX
                x.Pop(RAX);
                x.Ret();

                x.PatchRel32(waitDenied, x.Position);
                x.MovReg64Imm64(RAX, -1);
                x.Ret();
            }

            // CommitQ -- publish a finished FDIV result into Q and fold its I/D bits into
            // STATUS and all four STATUS instances.
            int commitQ = x.Position;
            x.Mov32(RAX, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, RAX);
            x.Mov32(RCX, Reg.State, St.PendingQStatus);
            x.And32Imm(RCX, 0xC30);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RAX, 0xFCF);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RAX);
            x.MovdquLoad(0, Reg.Vu, Vu.StatusPipe);
            x.MovReg32Imm32(RDX, 0xFCF);
            x.MovdXmmFromReg32(1, RDX);
            x.Pshufd(1, 1, 0x00);
            x.PandXmm(0, 1);
            x.MovdXmmFromReg32(1, RCX);
            x.Pshufd(1, 1, 0x00);
            x.PorXmm(0, 1);
            x.MovdquStore(Reg.Vu, Vu.StatusPipe, 0);
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 0);
            x.Ret();

            // FinishX86 / WaitX86 -- what the EE's macro gate calls: one bounded slice
            // towards the end of the program (Wait also stops at the M-bit park). VU0
            // microcode may legitimately poll state which changes outside this call, so an
            // unbounded native loop would turn a guest wait into a host deadlock: EAX = 1
            // tells the gate to yield and retry the macro next tick. Windows ABI: the
            // 40-byte frame realigns X64Reg.RSP and is the callee's home area.
            int finishEntry = -1, waitEntry = -1;
            Span<int> finishTargetImm = stackalloc int[2];
            for (int variant = 0; variant < 2; variant++)
            {
                bool stopOnMBit = variant == 1;
                if (stopOnMBit) waitEntry = x.Position; else finishEntry = x.Position;
                x.SubRspImm32(40);

                x.MovReg64Imm64(R11, (long)_vu.runState);
                x.CmpMem32Imm8(R11, St.Running, 0);
                int done = x.JzRel32Placeholder();

                x.Mov32(RAX, R11, St.Count);
                x.MovMem32(X64Reg.RSP, 32, RAX);
                int alreadyParked = -1;
                if (stopOnMBit)
                {
                    x.MovReg64Imm64(R11, (long)_vu.v0registers);
                    x.Xor32RegReg(RAX, RAX);
                    x.CmpMem32Imm8(R11, Vu.MBitBreak, 0);
                    alreadyParked = x.JnzRel32Placeholder();
                }

                x.MovReg32Imm32(RCX, 2048);
                x.MovReg64Imm64(R11, 0); finishTargetImm[variant] = x.Position - 8;
                x.CallReg(R11);

                if (alreadyParked >= 0)
                    x.PatchRel32(alreadyParked, x.Position);
                // EAX is elapsed VU time. The stop callback may have rebased Count, so
                // derive the reached clock from the saved start, not that field.
                x.Add32(RAX, X64Reg.RSP, 32);
                x.MovReg64Imm64(RDX, EeSyncCounterAddress());
                x.Mov32(RCX, RDX, 0);
                x.MovReg32Reg32(R8, RAX);
                x.Sub32RegReg(R8, RCX);
                x.Cmp32Imm(R8, 0);
                int eeAlreadyCaughtUp = x.JleRel32Placeholder();
                x.MovMem32(RDX, 0, RAX);
                x.MovReg32Reg32(RCX, RAX);
                x.PatchRel32(eeAlreadyCaughtUp, x.Position);

                x.MovReg64Imm64(R11, (long)_vu.runState);
                x.CmpMem32Imm8(R11, St.Running, 0);
                int stillRunning = x.JnzRel32Placeholder();
                x.MovMem32(R11, St.Count, RCX);
                int stopped = x.JmpRel32Placeholder();
                x.PatchRel32(stillRunning, x.Position);

                int parked = -1;
                if (stopOnMBit)
                {
                    x.MovReg64Imm64(R11, (long)_vu.v0registers);
                    x.CmpMem32Imm8(R11, Vu.MBitBreak, 0);
                    parked = x.JnzRel32Placeholder();
                }

                x.MovReg32Imm32(RAX, 1);
                int returnResult = x.JmpRel32Placeholder();

                int success = x.Position;
                x.PatchRel32(done, success);
                x.PatchRel32(stopped, success);
                if (parked >= 0)
                    x.PatchRel32(parked, success);
                x.Xor32RegReg(RAX, RAX);

                x.PatchRel32(returnResult, x.Position);
                x.AddRspImm32(40);
                x.Ret();
            }

            // ===================== routine table =====================
            while ((x.Position & 15) != 0) x.Code.Add(0xCC);
            int table = x.Position;
            for (int slot = 0; slot < Routine.Slots; slot += 8) x.Code.AddI64(0);
            for (int pad = Routine.Slots; pad < Routine.ConstBlock; pad += 8) x.Code.AddI64(0);

            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F7FFFFF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xFF7FFFFFu));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x00800000);
            for (int slot = 0; slot < SmartTableQwords; slot++) x.Code.AddI64(0);

            // CLIP interleave: index = (lanes over +|W|) | (lanes under -|W|) << 3, value =
            // the six CLIP bits +x -x +y -y +z -z.
            for (int index = 0; index < 64; index++)
            {
                int over = index & 7;
                int under = index >> 3;
                int bits = 0;
                for (int lane = 0; lane < 3; lane++)
                    bits |= (((over >> lane) & 1) << (lane * 2)) | (((under >> lane) & 1) << (lane * 2 + 1));
                x.Code.Add((byte)bits);
            }
            {
                ReadOnlySpan<uint> broadcast =
                [
                    0x41800000u, 0x45800000u, 0x47000000u,
                    0x3D800000u, 0x39800000u, 0x38000000u,
                    0x7FFFFFFFu, 0x4EFFFFFFu, 0x80000000u,
                    // VF00 broadcasts -- w is 1.0, x/y/z are 0.
                    0x3F800000u, 0x00000000u,
                ];
                for (int c = 0; c < broadcast.Length; c++)
                    for (int lane = 0; lane < 4; lane++)
                        x.Code.AddI32(unchecked((int)broadcast[c]));
            }
            // MAC lane masks (SmartV2ConstMacLanes): per DEST mask, the bytes of the packed
            // Z|S|U|O flag vector that belong to written lanes (byte k is lane k & 3, w
            // first, as the reversed MAC nibbles have it). The U bytes are always zero:
            // under FTZ nothing underflows, and EmitMacBits packs a second O copy there.
            for (int mask = 0; mask < 16; mask++)
                for (int k = 0; k < 16; k++)
                    x.Code.Add(((mask >> (k & 3)) & 1) != 0 && (k >> 2) != 2 ? (byte)0xFF : (byte)0);
            // SmartV2ConstVf0: VF00 itself, (0, 0, 0, 1) -- x first in memory.
            x.Code.AddI32(0); x.Code.AddI32(0); x.Code.AddI32(0); x.Code.AddI32(0x3F800000);
            // ConstAlign: the FMAC adder alignment vectors.
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0C000000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xBF800000u));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0);

            IntPtr baseAddress = JITx86ExecutableMemory.Allocate(x, x.Position);
            JITx86ExecutableMemory.NameRegionLabels(baseAddress, "smartV2 VU0 chain",
                ["syncEntry", "runEntry", "budgetEntry", "dispatch", "stopBlock", "interruptBlock",
                 "exitBlock", "teardown", "syncIdleReturn", "smartEvent", "smartMBit", "leave",
                 "smartToDispatch", "smartMaterialize", "smartAge", "smartWaitQ", "smartWaitP", "commitQ",
                 "finishEntry", "waitEntry", "table"],
                [syncEntry, runEntry, budgetEntry, dispatch, stopBlock, interruptBlock,
                 exitBlock, teardown, syncIdleReturn, smartEvent, smartMBit, leave,
                 smartToDispatch, smartMaterialize, smartAge, smartWaitQ, smartWaitP, commitQ,
                 finishEntry, waitEntry, table]);

            SmartV2RoutineTable = baseAddress + table;

            *(long*)(baseAddress + routineTableImm) = baseAddress + table;
            *(long*)(baseAddress + exitImm) = baseAddress + exitBlock;
            *(long*)(baseAddress + table + Routine.FinishProgram) = baseAddress + stopBlock;
            *(long*)(baseAddress + table + Routine.CommitQ) = baseAddress + commitQ;
            *(long*)(baseAddress + table + Routine.Interrupt) = baseAddress + interruptBlock;
            *(long*)(baseAddress + table + Routine.ManagedFinish) = (long)VU0_JITx86.NativeFinishProgramPtr;
            *(long*)(baseAddress + table + Routine.ManagedInterrupt) = (long)VU0_JITx86.NativeRaiseInterruptPtr;
            *(long*)(baseAddress + table + SmartDispatchSlot) = baseAddress + dispatch;
            *(long*)(baseAddress + table + SmartEventSlot) = baseAddress + smartEvent;
            *(long*)(baseAddress + table + SmartMBitSlot) = baseAddress + smartMBit;
            *(long*)(baseAddress + table + SmartAgeSlot) = baseAddress + smartAge;
            *(long*)(baseAddress + table + SmartWaitQSlot) = baseAddress + smartWaitQ;
            *(long*)(baseAddress + table + SmartWaitPSlot) = baseAddress + smartWaitP;
            *(long*)(baseAddress + table + SmartMaterializeSlot) = baseAddress + smartMaterialize;
            *(long*)(baseAddress + table + SmartToDispatchSlot) = baseAddress + smartToDispatch;

            *(long*)(baseAddress + syncEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + eeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + finishTargetImm[0]) = baseAddress + budgetEntry;
            *(long*)(baseAddress + finishTargetImm[1]) = baseAddress + budgetEntry;

            _vu.SmartV2RunX86Chain = (delegate* unmanaged<int>)(baseAddress + runEntry);
            _vu.SmartV2RunX86Pairs = (delegate* unmanaged<uint, int>)(baseAddress + budgetEntry);
            _vu.SmartV2SyncX86 = (delegate* unmanaged<int>)(baseAddress + syncEntry);
            _vu.SmartV2FinishX86 = (delegate* unmanaged<int>)(baseAddress + finishEntry);
            _vu.SmartV2WaitX86 = (delegate* unmanaged<int>)(baseAddress + waitEntry);
            SmartV2ChainEntry = baseAddress + runEntry;
        }

        // Reached from dispatch when no published program can be entered at the pair at
        // Position. The VIF cache resolves it; returns whether the pair now has an entry.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeSmartV2Compile()
        {
            VU0 vu = _vu;
            int pair = (int)((vu.v0registers->position >> 1) & PairIndexMask);
            PX86.PS2Emulator.HWController.Vif.CompleteEeMicroUpload();
            return PX86.PS2Emulator.HWController.Vif.GetVu0MicroProgramCache(vu)
                .SmartV2Vu0EnsureEntry(vu.CodeMem, pair) ? 1 : 0;
        }
    }
}
