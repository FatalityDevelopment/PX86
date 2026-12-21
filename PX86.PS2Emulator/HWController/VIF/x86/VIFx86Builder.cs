using PX86;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.Memory.X86;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  Builds the VIF's native entry points once, at VU link time.
    //
    //  Nothing here is recompiled from guest code: the VIF is fixed hardware, so every
    //  routine is emitted once and never rebuilt. What varies between the two units --
    //  `id`, the HW_REGS base, the FQC ceiling and the state block's address -- is folded
    //  in as a constant, so each unit gets its own straight-line copy with no runtime test
    //  for which unit it is.
    //
    //  Routines built here:
    //    CheckQueueNeeded   is either parser waiting on something (one branchless test)
    //    ReadRegister       a guest read of any VIF register
    //    WriteRegister      a guest write of any VIF register, falling into Commit
    //    Commit             rebuild STAT and mirror the register file into RAM.HW_REGS
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        internal static class St
        {
            internal static readonly int VuExecuting = Off(nameof(VifRuntimeState.VuExecuting));
            internal static readonly int Vps = Off(nameof(VifRuntimeState.Vps));
            internal static readonly int PendingCommandWords = Off(nameof(VifRuntimeState.PendingCommandWords));
            internal static readonly int PendingDirect = Off(nameof(VifRuntimeState.PendingDirect));
            internal static readonly int PendingInterruptStall = Off(nameof(VifRuntimeState.PendingInterruptStall));
            internal static readonly int QueuedVuCount = Off(nameof(VifRuntimeState.QueuedVuCount));
            internal static readonly int DeferredInputRead = Off(nameof(VifRuntimeState.DeferredInputRead));
            internal static readonly int DeferredInputCount = Off(nameof(VifRuntimeState.DeferredInputCount));
            internal static readonly int DeferredWaitForVu = Off(nameof(VifRuntimeState.DeferredWaitForVu));
            internal static readonly int DeferredResumeScheduled = Off(nameof(VifRuntimeState.DeferredResumeScheduled));
            internal static readonly int MicroLaunchJustStarted = Off(nameof(VifRuntimeState.MicroLaunchJustStarted));
            internal static readonly int DmaCompletionPendingFlag = Off(nameof(VifRuntimeState.DmaCompletionPendingFlag));
            internal static readonly int WaitingExecCommandValid = Off(nameof(VifRuntimeState.WaitingExecCommandValid));
            internal static readonly int VuFinishScheduled = Off(nameof(VifRuntimeState.VuFinishScheduled));

            internal static readonly int Stat = Off(nameof(VifRuntimeState.Stat));
            internal static readonly int Err = Off(nameof(VifRuntimeState.Err));
            internal static readonly int StatErr0 = Off(nameof(VifRuntimeState.StatErr0));
            internal static readonly int StatErr1 = Off(nameof(VifRuntimeState.StatErr1));
            internal static readonly int Mark = Off(nameof(VifRuntimeState.Mark));
            internal static readonly int Cycle = Off(nameof(VifRuntimeState.Cycle));
            internal static readonly int Mode = Off(nameof(VifRuntimeState.Mode));
            internal static readonly int Num = Off(nameof(VifRuntimeState.Num));
            internal static readonly int Mask = Off(nameof(VifRuntimeState.Mask));
            internal static readonly int Code = Off(nameof(VifRuntimeState.Code));
            internal static readonly int Itops = Off(nameof(VifRuntimeState.Itops));
            internal static readonly int BaseReg = Off(nameof(VifRuntimeState.BaseReg));
            internal static readonly int Ofst = Off(nameof(VifRuntimeState.Ofst));
            internal static readonly int Tops = Off(nameof(VifRuntimeState.Tops));
            internal static readonly int Itop = Off(nameof(VifRuntimeState.Itop));
            internal static readonly int Top = Off(nameof(VifRuntimeState.Top));
            internal static readonly int Fqc = Off(nameof(VifRuntimeState.Fqc));
            internal static readonly int Row = Off(nameof(VifRuntimeState.Row));
            internal static readonly int Col = Off(nameof(VifRuntimeState.Col));

            internal static readonly int StalledStop = Off(nameof(VifRuntimeState.StalledStop));
            internal static readonly int StalledForceBreak = Off(nameof(VifRuntimeState.StalledForceBreak));
            internal static readonly int StalledInterrupt = Off(nameof(VifRuntimeState.StalledInterrupt));
            internal static readonly int InterruptDetected = Off(nameof(VifRuntimeState.InterruptDetected));
            internal static readonly int MarkDetected = Off(nameof(VifRuntimeState.MarkDetected));
            internal static readonly int DoubleBufferFlag = Off(nameof(VifRuntimeState.DoubleBufferFlag));
            internal static readonly int FifoDirectionRead = Off(nameof(VifRuntimeState.FifoDirectionRead));
            internal static readonly int GifWait = Off(nameof(VifRuntimeState.GifWait));

            internal static readonly int LastCommitValid = Off(nameof(VifRuntimeState.LastCommitValid));
            internal static readonly int CommitDirty = Off(nameof(VifRuntimeState.CommitDirty));
            internal static readonly int LastCommitStat = Off(nameof(VifRuntimeState.LastCommitStat));
            internal static readonly int LastCommitErr = Off(nameof(VifRuntimeState.LastCommitErr));
            internal static readonly int LastCommitMark = Off(nameof(VifRuntimeState.LastCommitMark));
            internal static readonly int LastCommitCycle = Off(nameof(VifRuntimeState.LastCommitCycle));
            internal static readonly int LastCommitMode = Off(nameof(VifRuntimeState.LastCommitMode));
            internal static readonly int LastCommitNum = Off(nameof(VifRuntimeState.LastCommitNum));
            internal static readonly int LastCommitMask = Off(nameof(VifRuntimeState.LastCommitMask));
            internal static readonly int LastCommitCode = Off(nameof(VifRuntimeState.LastCommitCode));
            internal static readonly int LastCommitItops = Off(nameof(VifRuntimeState.LastCommitItops));
            internal static readonly int LastCommitItop = Off(nameof(VifRuntimeState.LastCommitItop));
            internal static readonly int LastCommitBaseReg = Off(nameof(VifRuntimeState.LastCommitBaseReg));
            internal static readonly int LastCommitOfst = Off(nameof(VifRuntimeState.LastCommitOfst));
            internal static readonly int LastCommitTops = Off(nameof(VifRuntimeState.LastCommitTops));
            internal static readonly int LastCommitTop = Off(nameof(VifRuntimeState.LastCommitTop));
            internal static readonly int PayloadIndex = Off(nameof(VifRuntimeState.PayloadIndex));
            internal static readonly int ActiveWordInQword = Off(nameof(VifRuntimeState.ActiveWordInQword));
            internal static readonly int StreamWordOffset = Off(nameof(VifRuntimeState.StreamWordOffset));
            internal static readonly int UnpackWordsRemaining = Off(nameof(VifRuntimeState.UnpackWordsRemaining));
            internal static readonly int UnpackPayloadBytes = Off(nameof(VifRuntimeState.UnpackPayloadBytes));
            internal static readonly int UnpackPayloadOffset = Off(nameof(VifRuntimeState.UnpackPayloadOffset));
            internal static readonly int UnpackPayload = Off(nameof(VifRuntimeState.UnpackPayload));
            internal static readonly int DeferredInputWords = Off(nameof(VifRuntimeState.DeferredInputWords));
            internal static readonly int DeferredInputSlots = Off(nameof(VifRuntimeState.DeferredInputSlots));
            internal static readonly int DirectWords = Off(nameof(VifRuntimeState.DirectWords));
            internal static readonly int DirectWordCount = Off(nameof(VifRuntimeState.DirectWordCount));
            internal static readonly int LastCommitRow = Off(nameof(VifRuntimeState.LastCommitRow));
            internal static readonly int LastCommitCol = Off(nameof(VifRuntimeState.LastCommitCol));

            private static int Off(string field) =>
                (int)System.Runtime.InteropServices.Marshal.OffsetOf<VifRuntimeState>(field);
        }

        // VU RuntimeState keeps Running first, and both units agree on that.
        private const int VuRunningOffset = 0;

        // The EE hardware register file, as emitted code sees it.
        private static long NativeHwRegsBase => (long)HwRegisterFile.Ee;

        private static bool _built;
        // Each unit's emitted Commit, for the parser's own commits (VU-synchronised commands).
        private static readonly nint[] unitCommit = new nint[2];
        // Each unit's emitted DrainUnpackPayload(int maxWords), for the queue passes.
        private static readonly nint[] unitDrainUnpack = new nint[2];

        internal static void Initialize(Vif vif, VifRuntimeState* unit0, VifRuntimeState* unit1,
            void* vu0RunState, void* vu1RunState)
        {
            if (_built || vif == null || unit0 == null || unit1 == null)
                return;

            X64Emitter gate = new X64Emitter();
            EmitCheckQueueNeeded(gate, unit0, unit1, vu0RunState, vu1RunState);
            vif.CheckQueueNeededX86 =
                (delegate* unmanaged[SuppressGCTransition]<int>)JITx86ExecutableMemory.AllocateRaw(gate.Code.ToArray());

            BuildUnit(vif, unit0, id: 0, maxFqc: 8, hwRegsUnitBase: Vif.VIF0_BASE);
            BuildUnit(vif, unit1, id: 1, maxFqc: 16, hwRegsUnitBase: Vif.VIF1_BASE);
            VuSyncContext.Capture();
            if (VuSyncContext.Available)
            {
                long* stop = PX86.PS2Emulator.VU.VU1.VU1_JITx86.StopContext;
                stop[0] = unitCommit[1];
                stop[2] = (long)VuSyncContext.EeCount;
                stop[3] = (long)VuSyncContext.Vu0VpuStat;
                stop[5] = (long)&unit1->FifoDirectionRead;
                stop[6] = (long)&unit1->VuExecuting;
                stop[7] = (long)&unit1->DeferredWaitForVu;
                stop[4] = 1;
                long* stop0 = PX86.PS2Emulator.VU.VU0.VU0_V2.StopContext;
                stop0[0] = unitCommit[0];
                stop0[1] = (long)&unit0->VuExecuting;
                stop0[2] = (long)&unit0->DeferredWaitForVu;
                stop0[3] = (long)VuSyncContext.EeCount;
                stop0[5] = (long)VuSyncContext.Vu0VpuStat;
                stop0[4] = 1;
            }
            DmacNative.Build();                                   // the walks and CheckQueue call into it
            nint parser0 = BuildParser(unit0, 0, out nint open0, out nint retry0);
            nint parser1 = BuildParser(unit1, 1, out nint open1, out nint retry1);
            vif.PublishNativeParser(0, (delegate* unmanaged<uint*, int, int, int, byte*, int>)parser0,
                (delegate* unmanaged<uint*, int, int, int, byte*, int>)open0);
            vif.PublishNativeParser(1, (delegate* unmanaged<uint*, int, int, int, byte*, int>)parser1,
                (delegate* unmanaged<uint*, int, int, int, byte*, int>)open1);
            // The EE's quadword stores into either FIFO.
            BuildFifo(unit0, 0, parser0);
            BuildFifo(unit1, 1, parser1);
            // The VIF1 MFIFO walk calls VIF1's parser and launches VU1 through it.
            if (VuSyncContext.Available)
            {
                Dmac.Vif1WalkX86 = (delegate* unmanaged<int>)BuildWalk(unit1, parser1, open1, chain: false);
                Dmac.Vif1ChainWalkX86 = (delegate* unmanaged<int>)BuildWalk(unit1, parser1, open1, chain: true);
                Vif.Vif1CheckQueueX86 = (delegate* unmanaged<int>)BuildCheckQueue(unit1, parser1, retry1, open1);
                // Channel 1's emitted resume runs the walks directly.
                DmacNative.Vif1Cells[0] = (long)Dmac.Vif1WalkX86;
                DmacNative.Vif1Cells[1] = (long)Dmac.Vif1ChainWalkX86;
                DmacNative.Vif1Cells[2] = (long)unit1;
                DmacNative.Build();
                DmacNative.BuildVif1Channel();
            }
            // VIF0's walk (channel 0, start and resume), VU0 on smartV2 brought level per
            // transfer; VIF0's queue pass is the managed one until it is emitted.
            // VIF0's CheckQueue (the scheduler pass's, and its walk's queue pass).
            if (VuSyncContext.Vu0Run != null)
                Vif.Vif0CheckQueueX86 = (delegate* unmanaged<int>)BuildCheckQueue(unit0, parser0, retry0, open0, id: 0);
            else
                QueuePassCell[0] = (long)BuildManagedPassStub();
            if (VuSyncContext.Vu0Available && (long)Vif.EeCountAddress != 0)
            {
                DmacNative.Vif0Cells[0] = (long)BuildWalk(unit0, parser0, open0, chain: true, id: 0);
                DmacNative.Build();
                DmacNative.BuildVif0Channel();
            }
            // Both units' register stores and loads (the EE store and load paths' VIF classes).
            BuildVifStore(unit0, 0);
            BuildVifStore(unit1, 1);

            _built = true;
        }

        // A queue pass that hands back 2: the walk then runs the managed CheckQueueCore.
        private static nint BuildManagedPassStub()
        {
            X64Emitter x = new X64Emitter();
            x.MovReg32Imm32(RAX, 2);
            x.Ret();
            return JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        // One buffer per unit holding all three register routines, so the write routine
        // reaches the commit tail with a relative jump and never leaves the page.
        private static void BuildUnit(Vif vif, VifRuntimeState* state, int id, int maxFqc,
            uint hwRegsUnitBase)
        {
            X64Emitter x = new X64Emitter();

            int readEntry = x.Position;
            EmitReadRegister(x, state, id, maxFqc, hwRegsUnitBase);

            int writeEntry = x.Position;
            EmitWriteRegister(x, state, id, maxFqc, hwRegsUnitBase, out int commitEntry);
            // A commit only marks the mirror stale: nothing reads STAT or RAM.HW_REGS's VIF
            // slots (register reads build from live state) except a quadword load, the
            // direct-storage load forms and a savestate, which flush first.
            x.MovReg64Imm64(R11, (long)state);
            x.MovMem32Imm32(R11, St.CommitDirty, 1);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            int flushEntry = x.Position;
            x.MovReg64Imm64(R11, (long)state);
            x.MovMem32Imm32(R11, St.CommitDirty, 0);
            EmitCommit(x, state, id, maxFqc, hwRegsUnitBase, entryLoadsState: false);

            int drainEntry = x.Position;
            EmitDrainUnpackPayload(x, state);

            int directEntry = x.Position;
            EmitDrainDirectWords(x, state);

            System.IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, $"VIF{id} unit",
                new[] { "read", "write", "commit", "flush", "drain unpack", "drain direct" },
                new[] { readEntry, writeEntry, commitEntry, flushEntry, drainEntry, directEntry });
            unitCommit[id] = code + commitEntry;
            unitDrainUnpack[id] = code + drainEntry;
            unitWrite[id] = code + writeEntry;
            unitRead[id] = code + readEntry;
            vif.PublishNativeRegisterRoutines(
                id,
                (delegate* unmanaged[SuppressGCTransition]<uint, uint*, int>)(code + readEntry),
                (delegate* unmanaged[SuppressGCTransition]<uint, uint, int>)(code + writeEntry),
                (delegate* unmanaged[SuppressGCTransition]<int>)(code + flushEntry),
                (delegate* unmanaged[SuppressGCTransition]<int, int>)(code + drainEntry),
                (delegate* unmanaged[SuppressGCTransition]<int, int>)(code + directEntry));
        }

        // Returns 0 when both units are idle, non-zero when either needs its parser
        // resumed. Every field is stored as 0 or 1 (or a count that is 0 when empty) and
        // STAT_VPS_IDLE is 0, so the whole test is a chain of ORs with no branches --
        // the answer falls out of the accumulator being non-zero.
        //
        // vuExecuting is the one input that can change without VIF having done anything,
        // because BuildStat folds it into STAT's VEW bit, so it is XORed against the VU's
        // live Running flag rather than assumed unchanged.
        private static void EmitCheckQueueNeeded(X64Emitter x, VifRuntimeState* unit0,
            VifRuntimeState* unit1, void* vu0RunState, void* vu1RunState)
        {
            x.Xor32RegReg(RAX, RAX);

            EmitUnit(x, unit0, vu0RunState);
            EmitUnit(x, unit1, vu1RunState);

            x.Ret();
        }

        private static void EmitUnit(X64Emitter x, VifRuntimeState* state, void* vuRunState)
        {
            x.MovReg64Imm64(R11, (long)state);

            // vuExecuting != (VU is running)
            if (vuRunState != null)
            {
                x.MovReg64Imm64(R10, (long)vuRunState);
                x.Mov32(RCX, R10, VuRunningOffset);
                x.Xor32(RCX, R11, St.VuExecuting);
                x.Or32RegReg(RAX, RCX);
            }

            x.Or32(RAX, R11, St.Vps);
            x.Or32(RAX, R11, St.PendingCommandWords);
            x.Or32(RAX, R11, St.PendingDirect);
            x.Or32(RAX, R11, St.PendingInterruptStall);
            x.Or32(RAX, R11, St.QueuedVuCount);
            x.Or32(RAX, R11, St.DeferredInputRead);
            x.Or32(RAX, R11, St.DeferredInputCount);
            x.Or32(RAX, R11, St.DeferredWaitForVu);
            x.Or32(RAX, R11, St.DeferredResumeScheduled);
            x.Or32(RAX, R11, St.MicroLaunchJustStarted);
            x.Or32(RAX, R11, St.DmaCompletionPendingFlag);
            x.Or32(RAX, R11, St.WaitingExecCommandValid);
            x.Or32(RAX, R11, St.VuFinishScheduled);
        }
    }
}
