using PX86;
using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.VU.VU1
{
    public static unsafe partial class VU1_JITx86
    {
        // ====================================================================
        //  smartV2's chain image. Built unconditionally, next to smartVU's, and
        //  entered only through the four SmartV2* entrances on VU1.
        //
        //  The frame, the bases, the terminals and every routine are smartVU's, in the
        //  same routine-table slots, so the pair emitters run under either image. What
        //  differs is how a pair is found: dispatch reads the unit's one row table,
        //  whose rows the VIF cache writes when it publishes a program. A row with no
        //  entry is resolved once by the cache and dispatch goes round again.
        // ====================================================================
        internal static IntPtr SmartV2ChainEntry;
        internal static IntPtr SmartV2RoutineTable;
        // smartV2's two constants after smartVU's broadcast block (+176..+319): VF00.w and
        // VF00.x/y/z broadcast, read as SSE memory operands off the routine table.
        internal const int SmartV2ConstOne = Routine.ConstBlock + 320;
        // Second copies of the constants nearly every arithmetic pair reads, below the routine
        // table: within a one-byte displacement of its base, three bytes less per operand.
        // VU1 programs outgrow the instruction cache, so their size is time.
        internal const int SmartV2NearSign = -128;      // 0x80000000 (SmartConstSign)
        internal const int SmartV2NearStatusKeep = -112; // 0xFCF: STATUS without its divide bits
        internal const int SmartV2NearMaxDenormal = -96; // 0x007FFFFF
        internal const int SmartV2NearExponent = -80;   // 0x7F800000 (Routine.ConstAlign)
        internal const int SmartV2NearAlignShift = -64; // X64Emitter.AlignShiftConstant
        internal const int SmartV2NearShiftMax = -48;   // 23 << 23 (Routine.ConstAlign + 64)
        internal const int SmartV2NearMaxFloat = -32;   // 0x7F7FFFFF (Routine.ConstMaxFloat)
        internal const int SmartV2NearMinFloat = -16;   // 0xFF7FFFFF (Routine.ConstMinFloat)
        internal const int SmartV2ConstZero = Routine.ConstBlock + 336;
        // 16 x 16 bytes: the MAC lane mask for each DEST mask.
        internal const int SmartV2ConstMacLanes = Routine.ConstBlock + 352;
        // VF00 as a vector, (0, 0, 0, 1).
        internal const int SmartV2ConstVf0 = Routine.ConstBlock + 608;
        // 256 words by MAC word (S and Z nibbles, all a result under FTZ and round-toward-zero
        // can set): the STATUS nibble and its sticky copy in bits 6..9. Then the sticky copy alone.
        internal const int SmartV2ConstStatus = Routine.ConstAlign + 80;
        internal const int SmartV2ConstSticky = SmartV2ConstStatus + 512;
        // The MAC word is Z and S only, and STATUS is read from those tables.
        internal static bool SmartV2CompactMac => X64Emitter.UseAvx && !VuFastMath;

        // VU1.SmartV2_IndexEntry[2048], allocated once at initialize, never moved.
        private static VU1.SmartV2_IndexEntry* _smartV2Rows;

        // Before the running program's code goes on after R13 held the cycle. A flush took the
        // map away: then it goes on through a reload, which sets R13 itself.
        private static void EmitRestoreVfWindow(X64Emitter x)
        {
            x.Mov64(RCX, Reg.State, St.SmartCacheMap);
            x.Test64RegReg(RCX, RCX);
            int reloads = x.JzRel32Placeholder();
            x.Mov64(Reg.Cycles, RCX, SmartCacheMapWindow * 8);
            x.PatchRel32(reloads, x.Position);
        }

        // smartV2's flush of the cached VF registers: once flushed, the map is cleared, so a
        // later flush on the same way out (the event routine, then materialize) is a test
        // and a branch. Every way back into compiled code reloads the registers and sets
        // the map again; nothing materializes and then carries on without that reload.
        private static void EmitSmartV2CacheFlush(X64Emitter x)
        {
            x.Mov64(RDX, Reg.State, St.SmartCacheMap);
            x.Test64RegReg(RDX, RDX);
            int nothingCached = x.JzRel32Placeholder();
            for (int k = 0; k < SmartCacheXmmCount; k++)
            {
                x.Mov64(RCX, RDX, k * 8);
                x.MovdquStore(RCX, 0, (byte)(SmartCacheFirstXmm + k));
            }
            for (int k = 0; k < SmartViHosts.Length; k++)
            {
                x.Mov64(RCX, RDX, (SmartCacheXmmCount + k) * 8);
                x.MovMem16FromReg16(RCX, 0, SmartViHosts[k]);
            }
            x.MovMem64Imm32(Reg.State, St.SmartCacheMap, 0);
            x.PatchRel32(nothingCached, x.Position);
        }

        // What the emitted stop reaches outside VU1, as qwords. VIF fills it when it builds
        // its own code; slot 4 turns the emitted stop on.
        //   0 VIF1's emitted commit   2 the EE's COUNT   3 VU0's VPU_STAT
        //   4 enabled   5 fifoDirectionRead   6 vuExecuting   7 deferredWaitForVu
        internal static readonly long* StopContext = (long*)NativeMemory.AllocZeroed(8, 8);

        // A program's E-bit stop, FinishNativeProgram + NotifyVuMicroStopped as emitted code:
        // one per microprogram, and VU1 only stops being native here for what is not VU1.
        // Left to the managed stop, before anything is written: VU1 on its own thread, VIF1
        // in reverse FIFO mode (its commit is managed), and a transfer the GIF will not take.
        // XGKICK credit += R13 - SmartXgBase, a transfer known to be in flight.
        private static void EmitSmartCreditToNow(X64Emitter x)
        {
            x.MovReg64Reg64(RAX, Reg.Cycles);
            x.Sub64(RAX, Reg.State, St.SmartXgBase);
            x.Add32MemReg(Reg.State, St.XgkickCycleCredit, RAX);
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
        }

        private static void EmitSmartV2Stop(X64Emitter x, out int toRestore)
        {
            List<int> managed = new List<int>(5);
            var managedSynced = new List<int>(1);
            long context = (long)StopContext;
            x.MovReg64Imm64(R11, context);
            x.CmpMem64Imm8(R11, 4 * 8, 0);
            managed.Add(x.JzRel32Placeholder());
            x.MovReg64Imm64(RAX, (long)PX86.PS2Emulator.HWController.Vif.SchedulerNative);
            x.CmpMem32Imm8(RAX, 12, 0);
            managed.Add(x.JnzRel32Placeholder());
            x.Mov64(RAX, R11, 5 * 8);
            x.Test64RegReg(RAX, RAX);
            int noVif = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RAX, 0, 0);
            managed.Add(x.JnzRel32Placeholder());
            x.PatchRel32(noVif, x.Position);

            // The rest of a transfer the program left in flight: the same drain the program
            // ran on, with credit for all of it. A forced transfer spends no credit, so the
            // count goes back. What the GIF will not take now is the managed forced drain's.
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int noTransfer = x.JzRel32Placeholder();
            EmitSmartCreditToNow(x);
            x.Mov32(RAX, Reg.State, St.XgkickCycleCredit);
            x.Push(RAX);
            x.MovMem32Imm32(Reg.State, St.XgkickCycleCredit, 0x40000000);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.Pop(RCX);
            x.MovMem32(Reg.State, St.XgkickCycleCredit, RCX);
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            managedSynced.Add(x.JnzRel32Placeholder());
            x.PatchRel32(noTransfer, x.Position);

            x.MovMem64Imm32(Reg.State, St.EndsAfterPair, 0);         // and TBitPending
            x.MovMem32Imm32(Reg.State, St.DBitPending, 0);
            // The cycle the program stopped at, on VU1's own clock, then the clock levelled.
            x.Mov32(RAX, Reg.State, St.Count);
            x.Add32(RAX, Reg.State, St.CyclesRan);
            x.MovMem32(Reg.State, St.StopCount, RAX);
            x.MovMem32Imm32(Reg.State, St.StopCountValid, 1);
            x.MovReg64Imm64(R11, context);
            x.Mov64(RAX, R11, 2 * 8);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(Reg.State, St.Count, RAX);
            x.MovMem32Imm32(Reg.State, St.XgkickDrainDue, 0);

            // FlushMicroPipelines. A Q result still waiting is published whatever is left of its
            // countdown, so the pipes are not aged to now first; its STATUS bits go to STATUS
            // alone, as the whole STATUS pipe is filled from it just below.
            x.CmpMem32Imm8(Reg.State, St.PendingQValid, 0);
            int noQ = x.JzRel32Placeholder();
            x.Mov32(RAX, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, RAX);
            x.Mov32(RCX, Reg.State, St.PendingQStatus);
            x.And32Imm(RCX, 0xC30);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RAX, 0xFCF);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RAX);
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 0);
            x.PatchRel32(noQ, x.Position);
            x.PxorXmm(0, 0);
            x.MovdquStore(Reg.State, St.WaitForQ, 0);                // WaitForQ, WaitForP, QBusy, PBusy
            x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);
            x.Mov32(RAX, Reg.Vu, Vu.P);
            x.MovMem32(Reg.State, St.PreviousP, RAX);
            x.MovMem32Imm32(Reg.State, St.VIBackupCycles, 0);
            x.MovMem64Imm32(Reg.State, St.VIRegNumber, 0);           // and VIOldValue
            // FillFlagPipe(MAC, STATUS).
            x.Mov32(RAX, Reg.Vu, Vu.MAC);
            x.MovMem32(Reg.State, St.CommittedMac, RAX);
            x.MovdXmmFromReg32(0, RAX);
            x.Pshufd(0, 0, 0x00);
            x.MovdquStore(Reg.Vu, Vu.MacPipe, 0);
            x.Mov32(RAX, Reg.Vu, Vu.STATUS);
            x.MovMem32(Reg.State, St.CommittedStatus, RAX);
            x.MovdXmmFromReg32(0, RAX);
            x.Pshufd(0, 0, 0x00);
            x.MovdquStore(Reg.Vu, Vu.StatusPipe, 0);
            x.Mov32(RAX, Reg.Vu, Vu.CLIP);
            x.MovMem32(Reg.State, St.CommittedClip, RAX);
            x.MovdXmmFromReg32(0, RAX);
            x.Pshufd(0, 0, 0x00);
            x.MovdquStore(Reg.Vu, Vu.ClipPipe, 0);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.MovMem64(Reg.State, St.CommittedFlagReady, RAX);
            x.MovMem64(Reg.State, St.CommittedClipReady, RAX);
            x.MovqXmmFromReg64(0, RAX);
            x.Punpcklqdq(0, 0);
            x.MovdquStore(Reg.Vu, Vu.FlagReady, 0);
            x.MovdquStore(Reg.Vu, Vu.FlagReady + 16, 0);
            x.MovdquStore(Reg.Vu, Vu.ClipReady, 0);
            x.MovdquStore(Reg.Vu, Vu.ClipReady + 16, 0);
            x.MovMem32Imm32(Reg.Vu, Vu.NextFlagWrite, 0);
            x.MovMem32Imm32(Reg.Vu, Vu.NextClipWrite, 0);

            x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0x0100u));
            x.MovReg64Imm64(R11, context);
            x.Mov64(RAX, R11, 3 * 8);
            x.Test64RegReg(RAX, RAX);
            int noVu0 = x.JzRel32Placeholder();
            // Not locked: with VU1 on its own thread the managed stop was taken above, so only
            // this thread writes the word (the launch in VIFx86VuSync likewise).
            x.AndMem32Imm32(RAX, 0, unchecked((int)~0x0100u));
            x.PatchRel32(noVu0, x.Position);

            // VIF's gate opens; queue parsing stays CheckQueue's.
            x.Mov64(RAX, R11, 6 * 8);
            x.Test64RegReg(RAX, RAX);
            int noCommit = x.JzRel32Placeholder();
            x.MovMem32Imm32(RAX, 0, 0);
            x.Mov64(RAX, R11, 7 * 8);
            x.MovMem32Imm32(RAX, 0, 0);
            x.Mov64(RAX, R11, 0);
            x.CallReg(RAX);
            x.PatchRel32(noCommit, x.Position);

            // The exit block for a program that stopped: not running, no drain due, the cycles
            // it ran already published. Only a store's mark still waiting takes the whole one.
            x.CmpMem64Imm8(Reg.State, St.XgkickMarkTime, 0);
            int done = x.JnzRel32Placeholder();
            x.Mov32(RAX, Reg.State, St.SmartCountTarget);
            x.MovMem32(Reg.State, St.Count, RAX);
            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32Imm32(Reg.State, St.InRun, 0);
            x.Mov32(RAX, Reg.State, St.CyclesRan);
            toRestore = x.JmpRel32Placeholder();

            foreach (int j in managed) x.PatchRel32(j, x.Position);
            EmitSmartCreditSync(x);
            foreach (int j in managedSynced) x.PatchRel32(j, x.Position);
            EmitCallRoutine(x, Routine.ManagedFinish);
            x.PatchRel32(done, x.Position);
        }

        private static void BuildSmartV2ChainImage()
        {
            X64Emitter x = AcquireCompileEmitter();

            // ===================== entrances =====================
            // SmartSyncX86 is a real entrance into this image, not a trampoline to
            // SmartRunX86Chain. It performs its own running/re-entrancy gate and debt
            // derivation, then joins the shared smart prologue.
            int syncEntry = x.Position;
            x.MovReg64Imm64(R11, (long)_vu.runState + St.Base);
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
            int syncBudgetReady = x.JmpRel32Placeholder();

            int runEntry = x.Position;
            x.MovReg64Imm64(RAX, 0); int eeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.MovReg64Imm64(R11, (long)_vu.runState + St.Base);
            x.Sub32(RCX, R11, St.Count);
            // Clamp signed modular debt, not the unsigned clock values themselves.
            x.MovReg32Imm32(RDX, 0);
            x.Cmp32Imm(RCX, 0);
            x.Cmovl32RegReg(RCX, RDX);
            int budgetReady = x.JmpRel32Placeholder();

            // Worker entrance (thread mode): RCX is the first slice; the exit block keeps
            // the frame and extends the budget while the EE has published more cycles.
            int workerEntry = x.Position;
            x.MovReg32Imm32(R8, 1);
            int workerBudgetReady = x.JmpRel32Placeholder();

            int budgetEntry = x.Position;         // RCX already is an unsigned budget
            x.Xor32RegReg(R8, R8);

            int sharedEntry = x.Position;
            x.PatchRel32(syncBudgetReady, budgetEntry);
            x.PatchRel32(budgetReady, budgetEntry);
            x.PatchRel32(workerBudgetReady, sharedEntry);

            EmitPrologue(x);
            x.MovMem32(X64Reg.RSP, Reg.WorkerContinuation, R8);

            // The EE thread's MXCSR is known (JITx86.EeThreadMxcsr, kept by every chain that
            // changes it): STMXCSR stalls ~15 cycles and its result was read back at once.
            // The thread-mode worker runs on its own thread with its own word: it reads it.
            x.Test32RegReg(R8, R8);
            int mxcsrWorker = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.Mov32(RAX, RAX, 0);
            x.MovMem32(X64Reg.RSP, MxcsrSaved, RAX);
            int mxcsrRead = x.Position;
            // Only the control bits decide: the saved word also carries the sticky
            // exception-status flags (precision is set by nearly every float op), which made
            // this test fail on every entry and every exit paid two serializing LDMXCSRs.
            x.And32Imm(RAX, 0xFFC0);
            x.Cmp32Imm(RAX, 0xFFC0);
            int mxcsrAlreadySet = x.JzRel32Placeholder();
            x.MovMem32Imm32(X64Reg.RSP, MxcsrChain, unchecked((int)0xFFC0));
            EmitMxcsr(x, true, MxcsrChain);
            x.CmpMem32Imm8(X64Reg.RSP, Reg.WorkerContinuation, 0);
            int mxcsrSetWorker = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RAX, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32Imm32(RAX, 0, unchecked((int)0xFFC0));
            x.PatchRel32(mxcsrSetWorker, x.Position);
            x.PatchRel32(mxcsrAlreadySet, x.Position);

            x.MovReg32Reg32(Reg.Limit, RCX);              // invocation budget for now
            x.MovReg64Imm64(Reg.Vu, (long)_vu.v1registers + Vu.Base);
            x.MovReg64Imm64(Reg.State, (long)_vu.runState + St.Base);
            // The drain's remembered GIF admission starts unknown; the worker never keeps one.
            x.MovMem32Imm32(Reg.State, St.XgkickAdmissionOpen, 0);
            x.Xor32Imm(R8, 1);
            x.MovMem32(Reg.State, St.XgkickAdmissionAllowed, R8);

            x.MovdquStore(X64Reg.RSP, Reg.SavedAccXmm, Reg.AccXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedQXmm, Reg.QXmm);
            x.MovdquStore(X64Reg.RSP, Reg.SavedIXmm, Reg.IXmm);
            x.MovdquLoad(Reg.AccXmm, Reg.Vu, Vu.ACC);
            x.Mov32(Reg.Cycles, Reg.State, St.Count);
            x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
            x.MovMem32(Reg.State, St.CycleLimit, Reg.Limit);   // unsigned invocation budget
            // The wrapping COUNT target and the exit block, in the state: compiled code keeps VIs
            // in R14 and R15.
            x.Add32RegReg(Reg.Limit, Reg.Cycles);
            x.MovMem32(Reg.State, St.SmartCountTarget, Reg.Limit);
            x.MovReg64Imm64(Reg.Cache, CacheBase.ToInt64());
            x.MovReg64Imm64(Reg.Data, DataBase.ToInt64());
            x.MovReg64Imm64(Reg.Routines, 0); int routineTableImm = x.Position - 8;
            x.MovReg64Imm64(Reg.Exit, 0); int exitImm = x.Position - 8;
            x.MovMem64(Reg.State, St.SmartExit, Reg.Exit);

            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);

            x.CmpMem32Imm8(Reg.State, St.InRun, 0);
            int reentered = x.JnzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.InRun, 1);
            // Data memory may have changed since the last run (VIF): the transfer's extent is walked afresh.
            x.MovMem32Imm32(Reg.State, St.XgkickExtentLen, -1);

            // SmartVU1 uses XMM7-XMM15 for hot VF residency. XMM7/XMM8 are already
            // saved in the chain frame (the old Q/I mirror slots), while XMM9-XMM15 use
            // RuntimeState.SmartSavedXmm. Do not extend that seven-slot state area: it is
            // intentionally packed immediately before the smart VI/flag state.
            for (int k = 0; k < SmartCacheXmmCount; k++)
            {
                int xmm = SmartCacheFirstXmm + k;
                if (xmm >= 9)
                    x.MovdquStore(Reg.State, St.SmartSavedXmm + (xmm - 9) * 16, (byte)xmm);
            }
            // Nothing is cached until a program entry loads its registers and its map.
            x.MovMem64Imm32(Reg.State, St.SmartCacheMap, 0);

            {
                PX86.PS2Emulator.VU.VU0.VU0 vu0 = PX86.PS2Emulator.VU.VU0.VU0.instance;
                if (vu0 != null && vu0.v0registers != null)
                {
                    x.MovReg64Imm64(R11, (long)&vu0.v0registers->vu1Control);
                    x.Mov32(RAX, R11, 0);
                    x.Cmp32Imm(RAX, 0);
                    int noRequest = x.JzRel32Placeholder();

                    x.Test32Imm(RAX, 1);
                    int startRequested = x.JnzRel32Placeholder();

                    x.Test32Imm(RAX, 2);
                    int nothingToReset = x.JzRel32Placeholder();
                    x.MovMem32Imm32(Reg.State, St.Running, 0);
                    x.MovMem32Imm32(Reg.State, St.Stalled, 0);
                    x.MovMem32Imm32(Reg.State, St.WaitForQ, 0);
                    x.MovMem32Imm32(Reg.State, St.WaitForP, 0);
                    x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
                    x.PxorXmm(0, 0);
                    x.MovdquStore(Reg.Vu, Vu.FmacPipe, 0);
                    x.AndMem32Imm32(Reg.Vu, Vu.VPU_STAT, unchecked((int)~0xFF00u));
                    x.MovReg64Imm64(R10, (long)&vu0.v0registers->VPU_STAT);
                    x.LockAndMem32Imm32(R10, 0, unchecked((int)~0xFF00u));
                    x.MovReg64Imm64(R10, (long)&vu0.v0registers->FBRST);
                    x.LockAndMem32Imm32(R10, 0, unchecked((int)~0xFF00u));
                    x.And32Imm(RAX, ~2);
                    x.MovMem32(R11, 0, RAX);
                    x.PatchRel32(nothingToReset, x.Position);
                    int resetDone = x.JmpRel32Placeholder();

                    x.PatchRel32(startRequested, x.Position);
                    EmitCallRoutine(x, Routine.ApplyVu0Control);
                    x.Mov32(Reg.Cycles, Reg.State, St.Count);
                    x.MovMem32Imm32(Reg.State, St.CyclesRan, 0);
                    x.Mov32(RAX, Reg.State, St.SmartCountTarget);
                    x.Sub32RegReg(RAX, Reg.Cycles);
                    x.MovMem32(Reg.State, St.CycleLimit, RAX);

                    x.PatchRel32(resetDone, x.Position);
                    x.PatchRel32(noRequest, x.Position);
                }
            }

            // ---- the run's clock ----
            // CycleLimit is the unsigned invocation budget. SmartLimit is only an
            // internal 64-bit unwrapped deadline for this one native invocation.
            x.Mov32(RAX, Reg.State, St.CycleLimit);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartLimit, RAX);
            x.Mov64(RAX, Reg.Vu, Vu.FlagCycle);
            x.Sub64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartFlagDelta, RAX);
            x.MovMem64(Reg.State, St.SmartAgeCycle, Reg.Cycles);
            // The VI backup countdown becomes the cycle it expires at.
            x.Mov32(RAX, Reg.State, St.VIBackupCycles);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartViExpire, RAX);

            // ===================== dispatch =====================
            // R13 is "now" on every way in, and the XGKICK credit is current to it.
            int dispatch = x.Position;
            x.Mov64(RAX, Reg.State, St.SmartLimit);
            x.Cmp64RegReg(Reg.Cycles, RAX);
            int noBudget = x.JaeRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int notRunning = x.JzRel32Placeholder();

            x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);

            // The credit is current to now, and the event (EmitSmartSetEvent) follows from it:
            // RAX still holds the limit.
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int noTransfer = x.JzRel32Placeholder();
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
            EmitSmartTransferEvent(x);
            x.PatchRel32(noTransfer, x.Position);
            EmitXgkickMarkRebase(x);
            EmitSmartStoreEvent(x);

            // Where the last run left off, exactly.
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

            // Not resuming: the pair's entry, straight off the unit's row table (32-byte
            // rows, Entry at +0). The table never moves, so its address is baked in.
            x.MovReg64Imm64(R11, (long)_smartV2Rows);
            x.MovReg64Reg64(R8, RAX);
            x.Shl64Imm(R8, 5);
            x.Add64RegReg(R11, R8);
            x.Mov64(R11, R11, 0);
            x.Test64RegReg(R11, R11);
            int notCompiled = x.JzRel32Placeholder();
            x.JmpReg(R11);

            // No published program can be entered at this pair: the cache resolves it
            // once (recompiling the owner with it as a root, or compiling the run of code
            // around it), then dispatch again. Zero back means nothing in micro memory
            // could give it an entry and the program stops, as an unpublished slot does.
            x.PatchRel32(notCompiled, x.Position);
            x.MovReg64Imm64(R11, (long)(delegate* unmanaged[Cdecl]<int>)&NativeSmartV2Compile);
            x.CallReg(R11);
            x.Cmp32Imm(RAX, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), dispatch);

            // ===================== terminal blocks =====================
            int stopBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Stopped);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            // The stop's own cycle, for VIF: what this invocation ran up to here, the
            // exit block's formula (start = target - budget).
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32(RAX, Reg.State, St.SmartCountTarget);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);
            // What anything outside reads: the flag clock and ACC. The pipes and the VI backup
            // end with the program.
            x.Mov64(RAX, Reg.State, St.SmartFlagDelta);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.Vu, Vu.FlagCycle, RAX);
            x.MovMem64Imm32(Reg.State, St.SmartCacheMap, 0);
            x.MovdquStore(Reg.Vu, Vu.ACC, Reg.AccXmm);
            EmitSmartV2Stop(x, out int stopToRestore);
            int stopToExit = x.JmpRel32Placeholder();

            int xgkickBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.XGKick);
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.Cmp32Imm(RAX, 0);
            int xgkickToExit = x.JzRel32Placeholder();
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.BudgetExpired);
            int xgkickToDispatch = x.JmpRel32Placeholder();

            int interruptBlock = x.Position;
            x.MovMem32Imm32(Reg.State, St.Running, 0);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.Interrupt);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            // The stop's own cycle, for VIF: what this invocation ran up to here, the
            // exit block's formula (start = target - budget).
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32(RAX, Reg.State, St.SmartCountTarget);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);
            EmitCallRoutine(x, Routine.ManagedInterrupt);
            int interruptToExit = x.JmpRel32Placeholder();

            // ===================== exit =====================
            int exitBlock = x.Position;
            x.PatchRel32(noBudget, exitBlock);
            x.PatchRel32(stopToExit, exitBlock);
            x.PatchRel32(xgkickToExit, exitBlock);
            x.PatchRel32(interruptToExit, exitBlock);
            x.PatchRel32(notRunning, exitBlock);
            x.PatchRel32(xgkickToDispatch, dispatch);

            EmitXgkickMarkReplay(x);
            x.CmpMem32Imm8(Reg.State, St.XgkickDrainDue, 0);
            x.PatchRel32(x.JnzRel32Placeholder(), xgkickBlock);

            // Preserve the actual VU1 clock on an early return while still Running.
            // Only a stopped program levels to the requested target.
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int keepActualCount = x.JnzRel32Placeholder();
            x.Mov32(RAX, Reg.State, St.SmartCountTarget);
            x.MovMem32(Reg.State, St.Count, RAX);
            int countDone = x.JmpRel32Placeholder();
            x.PatchRel32(keepActualCount, x.Position);
            x.MovMem32(Reg.State, St.Count, Reg.Cycles);
            x.PatchRel32(countDone, x.Position);

            // Thread mode: only the worker extends a spent budget, without leaving the
            // frame. COUNT is already published above, so an EE spinning in a sync sees the
            // progress; the extension is what the EE has retired since, capped by what is
            // left of the slice. Anything else -- a stop, a stall, a GIF refusal, the EE
            // caught up, the slice spent -- leaves to the worker loop.
            x.CmpMem32Imm8(X64Reg.RSP, Reg.WorkerContinuation, 0);
            int workerFixed = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.ExitReason, (sbyte)ExitReason.BudgetExpired);
            int workerBlocked = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Running, 0);
            int workerStopped = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.Stalled, 0);
            int workerStalled = x.JnzRel32Placeholder();
            // The worker's bounded slice: however far the EE runs ahead, one invocation
            // never retires more than this, so pause/stop requests are seen. Its end is
            // the invocation's starting COUNT + the slice, and that start is the COUNT
            // target less the budget (which every extension moves together).
            x.Mov32(RDX, Reg.State, St.SmartCountTarget);
            x.Sub32(RDX, Reg.State, St.CycleLimit);
            x.Add32Imm(RDX, VU1.WorkerCycleSlice);
            x.Sub32RegReg(RDX, Reg.Cycles);
            int workerSliceSpent = x.JleRel32Placeholder();
            x.MovReg64Imm64(RAX, 0); int workerEeCountImm = x.Position - 8;
            x.Mov32(RCX, RAX, 0);
            x.Sub32RegReg(RCX, Reg.Cycles);
            int workerCaughtUp = x.JleRel32Placeholder();
            x.Cmp32RegReg(RCX, RDX);
            int workerFits = x.JleRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.PatchRel32(workerFits, x.Position);
            // Only a deadline the EE has actually moved: a pair that refused to issue
            // (its Q/P wait does not fit) leaves the clock where it was, and extending to
            // the same deadline again would spin here instead of returning to the loop.
            x.MovReg32Reg32(RAX, RCX);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.Cmp64(RAX, Reg.State, St.SmartLimit);
            int workerNoNewCycles = x.JbeRel32Placeholder();
            // CycleLimit = what this invocation ran so far + the extension; the COUNT
            // target and the 64-bit deadline move out by the extension.
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32(RAX, Reg.State, St.SmartCountTarget);
            x.Add32RegReg(RAX, RCX);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CycleLimit, RAX);
            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Add32RegReg(RAX, RCX);
            x.MovMem32(Reg.State, St.SmartCountTarget, RAX);
            x.MovReg32Reg32(RAX, RCX);
            x.Add64RegReg(RAX, Reg.Cycles);
            x.MovMem64(Reg.State, St.SmartLimit, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);
            int workerDone = x.Position;
            x.PatchRel32(workerFixed, workerDone);
            x.PatchRel32(workerBlocked, workerDone);
            x.PatchRel32(workerStopped, workerDone);
            x.PatchRel32(workerStalled, workerDone);
            x.PatchRel32(workerSliceSpent, workerDone);
            x.PatchRel32(workerCaughtUp, workerDone);
            x.PatchRel32(workerNoNewCycles, workerDone);
            x.Mov32(RAX, Reg.Vu, Vu.Position);
            x.Shr32Imm(RAX, 1);
            x.And32Imm(RAX, PairIndexMask);
            x.MovMem32(Reg.Vu, Vu.TPC, RAX);
            x.MovMem32Imm32(Reg.State, St.InRun, 0);

            x.MovReg32Reg32(RAX, Reg.Cycles);
            x.Sub32(RAX, Reg.State, St.SmartCountTarget);
            x.Add32(RAX, Reg.State, St.CycleLimit);
            x.MovMem32(Reg.State, St.CyclesRan, RAX);

            x.PatchRel32(stopToRestore, x.Position);
            for (int k = 0; k < SmartCacheXmmCount; k++)
            {
                int xmm = SmartCacheFirstXmm + k;
                if (xmm >= 9)
                    x.MovdquLoad((byte)xmm, Reg.State, St.SmartSavedXmm + (xmm - 9) * 16);
            }

            int teardown = x.Position;
            x.Mov32(RDX, X64Reg.RSP, MxcsrSaved);
            x.And32Imm(RDX, 0xFFC0);
            x.Cmp32Imm(RDX, 0xFFC0);
            int mxcsrUnchanged = x.JzRel32Placeholder();
            EmitMxcsr(x, true, MxcsrSaved);
            x.CmpMem32Imm8(X64Reg.RSP, Reg.WorkerContinuation, 0);
            int mxcsrRestoreWorker = x.JnzRel32Placeholder();
            x.Mov32(RDX, X64Reg.RSP, MxcsrSaved);
            x.MovReg64Imm64(R11, PX86.PS2Emulator.EE.JITx86.EeThreadMxcsrAddress);
            x.MovMem32(R11, 0, RDX);
            x.PatchRel32(mxcsrRestoreWorker, x.Position);
            x.PatchRel32(mxcsrUnchanged, x.Position);
            x.MovdquLoad(Reg.AccXmm, X64Reg.RSP, Reg.SavedAccXmm);
            x.MovdquLoad(Reg.QXmm, X64Reg.RSP, Reg.SavedQXmm);
            x.MovdquLoad(Reg.IXmm, X64Reg.RSP, Reg.SavedIXmm);
            x.AddRspImm32(Reg.FrameBytes);
            for (int i = Reg.Preserved.Length - 1; i >= 0; i--)
                x.Pop(Reg.Preserved[i]);
            x.Ret();

            x.PatchRel32(reentered, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), teardown);

            int syncIdleReturn = x.Position;
            x.PatchRel32(syncIdle, syncIdleReturn);
            x.PatchRel32(syncBusy, syncIdleReturn);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();

            x.PatchRel32(mxcsrWorker, x.Position);
            EmitMxcsr(x, false, MxcsrSaved);
            x.Mov32(RAX, X64Reg.RSP, MxcsrSaved);
            x.PatchRel32(x.JmpRel32Placeholder(), mxcsrRead);

            // ===================== smartVU routines =====================

            // SmartEvent -- jumped to when R10 reaches zero, RAX = where to continue.
            // Pays the transfer in flight, then either carries on or leaves.
            // RAX = where a later run resumes (through the reload), RDX = where this run
            // carries on directly with its registers intact, or 0 to carry on through the
            // reload as well -- which then needs the registers flushed first.
            int smartEvent = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            x.MovMem64(Reg.State, St.SmartCarryOn, RDX);
            x.Test64RegReg(RDX, RDX);
            int eventDirect = x.JnzRel32Placeholder();
            EmitSmartV2CacheFlush(x);
            x.PatchRel32(eventDirect, x.Position);
            EmitSmartNow(x);
            EmitSmartCreditSync(x);
            EmitXgkickMarkReplay(x);
            x.CmpMem32Imm8(Reg.State, St.XgkickEnabled, 0);
            int eventNoTransfer = x.JzRel32Placeholder();
            x.CmpMem32Imm8(Reg.State, St.XgkickCycleCredit, VU1.XgkickDrainCreditThreshold);
            int eventNotDue = x.JlRel32Placeholder();
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
            x.Cmp32Imm(RAX, 0);
            int eventGifFull = x.JzRel32Placeholder();
            x.PatchRel32(eventNoTransfer, x.Position);
            x.PatchRel32(eventNotDue, x.Position);
            x.Cmp64(Reg.Cycles, Reg.State, St.SmartLimit);
            int eventBudgetSpent = x.JaeRel32Placeholder();
            EmitSmartSetEvent(x);
            x.Mov64(RAX, Reg.State, St.SmartCarryOn);
            x.Test64RegReg(RAX, RAX);
            x.Mov64(RCX, Reg.State, St.SmartResume);
            x.Cmove64RegReg(RAX, RCX);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            EmitRestoreVfWindow(x);
            x.JmpReg(RAX);

            // SmartXgkick -- an XGKICK pair just retired, RAX = where to continue. The
            // drain arms it (the GIF flush of whatever it supersedes, plus the arming
            // cycle's credit) and hands over whatever is already due.
            int smartXgkick = x.Position;
            x.MovMem64(Reg.State, St.SmartResume, RAX);
            x.MovMem64(Reg.State, St.SmartCarryOn, RDX);
            x.Test64RegReg(RDX, RDX);
            int kickDirect = x.JnzRel32Placeholder();
            EmitSmartV2CacheFlush(x);
            x.PatchRel32(kickDirect, x.Position);
            EmitSmartNow(x);
            EmitSmartCreditSync(x);
            EmitXgkickMarkReplay(x);
            x.SubRspImm32(8);
            EmitCallRoutine(x, Routine.XgkickDrain);
            x.AddRspImm32(8);
            x.MovMem64(Reg.State, St.SmartXgBase, Reg.Cycles);
            x.Cmp32Imm(RAX, 0);
            int kickGifFull = x.JzRel32Placeholder();
            x.Cmp64(Reg.Cycles, Reg.State, St.SmartLimit);
            int kickBudgetSpent = x.JaeRel32Placeholder();
            EmitSmartSetEvent(x);
            x.Mov64(RAX, Reg.State, St.SmartCarryOn);
            x.Test64RegReg(RAX, RAX);
            x.Mov64(RCX, Reg.State, St.SmartResume);
            x.Cmove64RegReg(RAX, RCX);
            x.MovMem64Imm32(Reg.State, St.SmartResume, 0);
            EmitRestoreVfWindow(x);
            x.JmpReg(RAX);

            // Shared leave: the GIF would not take the qword, or the budget is spent.
            // The resume pointer stays for the next run.
            int gifFull = x.Position;
            x.PatchRel32(eventGifFull, gifFull);
            x.PatchRel32(kickGifFull, gifFull);
            x.MovMem32Imm32(Reg.State, St.ExitReason, (int)ExitReason.XGKick);
            int leave = x.Position;
            x.PatchRel32(eventBudgetSpent, leave);
            x.PatchRel32(kickBudgetSpent, leave);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.JmpMem(Reg.State, St.SmartExit);

            // SmartToDispatch -- a jump whose destination only dispatch can resolve
            // (a computed target, or a pair outside this image). Position is set.
            // Dispatch can leave the run from here, so everything is brought up to now
            // first -- all of it is idempotent if the run carries on instead.
            int smartToDispatch = x.Position;
            EmitSmartNow(x);
            EmitCallRoutine(x, SmartMaterializeSlot);
            x.PatchRel32(x.JmpRel32Placeholder(), dispatch);

            // SmartCrossJump -- the way compiled code reaches SmartToDispatch. When the run
            // carries on into a published entry (budget left, VU1 running and not stalled, no
            // resume pending, the row filled), dispatch would only flush the cached registers
            // (the target's entry loads its own), set TPC, clear BranchDelaySlotActive and jump
            // to the row: done here. Materializing the rest -- Q/P ageing, the VI backup, the
            // flag clock, the XGKICK credit, the event -- is only for leaving the run; in it
            // they are all kept lazily against now, the same either way. Anything else goes
            // the whole way, with nothing touched.
            int smartCrossJump = x.Position;
            {
                var full = new List<int>(6);
                x.Test64RegReg(R10, R10);
                full.Add(x.JleRel32Placeholder());
                x.CmpMem32Imm8(Reg.State, St.Running, 0);
                full.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(Reg.State, St.Stalled, 0);
                full.Add(x.JnzRel32Placeholder());
                x.CmpMem64Imm8(Reg.State, St.SmartResume, 0);
                full.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, Reg.Vu, Vu.Position);
                x.Shr32Imm(RAX, 1);
                x.And32Imm(RAX, PairIndexMask);
                x.MovReg64Imm64(R11, (long)_smartV2Rows);
                x.MovReg64Reg64(R8, RAX);
                x.Shl64Imm(R8, 5);
                x.Add64RegReg(R11, R8);
                x.Mov64(R11, R11, 0);
                x.Test64RegReg(R11, R11);
                full.Add(x.JzRel32Placeholder());
                x.MovMem32(Reg.Vu, Vu.TPC, RAX);
                x.MovMem32Imm32(Reg.State, St.BranchDelaySlotActive, 0);
                EmitSmartV2CacheFlush(x);
                x.JmpReg(R11);
                foreach (int f in full) x.PatchRel32(f, x.Position);
                x.PatchRel32(x.JmpRel32Placeholder(), smartToDispatch);
            }

            // SmartMaterialize -- R13 = now. Everything outside smartVU reads the
            // pipeline countdowns, flagCycle and the credit from memory, so they are
            // brought up to now before anything else looks.
            int smartMaterialize = x.Position;
            EmitSmartV2CacheFlush(x);
            // Q/P are idle for the overwhelming majority of transform code. Do not pay
            // a native CALL/RET plus SmartAge's own age arithmetic every time a smart
            // program materializes if there is literally no pipeline result to age.
            x.Mov32(RAX, Reg.State, St.QBusy);
            x.Or32(RAX, Reg.State, St.PBusy);
            int materializePipesIdle = x.JzRel32Placeholder();
            x.MovReg64Reg64(RCX, Reg.Cycles);
            EmitCallRoutine(x, SmartAgeSlot);
            x.PatchRel32(materializePipesIdle, x.Position);
            // VIBackupCycles = max(0, SmartViExpire - now). SmartVU's local
            // timeline is unsigned; compare before subtracting so an expired window
            // cannot underflow into a huge positive distance.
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
            EmitSmartCreditSync(x);
            // ACC remains register-resident. Smart I is published by each I-bit pair,
            // because XMM8 is now an additional hot VF cache register.
            x.MovdquStore(Reg.Vu, Vu.ACC, Reg.AccXmm);
            x.Ret();

            // SmartAge -- RCX = the cycle to bring Q and P up to (the VI backup is an
            // absolute cycle inside a run, SmartViExpire, and never needs aging). A Q
            // result whose countdown finishes inside the gap is published exactly as
            // the per-cycle routine publishes it.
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
            // CommitQ, inline: RAX (the age) stays live, so RDX (dead: QBusy is written)
            // and RCX (CommitQ's own scratch) carry it.
            x.Mov32(RDX, Reg.State, St.PendingQ);
            x.MovMem32(Reg.Vu, Vu.Q, RDX);
            x.Mov32(RCX, Reg.State, St.PendingQStatus);
            x.And32Imm(RCX, 0xC30);
            x.Mov32(RDX, Reg.Vu, Vu.STATUS);
            x.And32Imm(RDX, 0xFCF);
            x.Or32RegReg(RDX, RCX);
            x.MovMem32(Reg.Vu, Vu.STATUS, RDX);
            for (int k = 0; k < 4; k++)
            {
                x.Mov32(RDX, Reg.Vu, Vu.StatusPipe + 4 * k);
                x.And32Imm(RDX, 0xFCF);
                x.Or32RegReg(RDX, RCX);
                x.MovMem32(Reg.Vu, Vu.StatusPipe + 4 * k, RDX);
            }
            x.MovMem32Imm32(Reg.State, St.PendingQValid, 0);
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

            // SmartWaitQ / SmartWaitP -- RCX = the cycle at which this pair would
            // reach its Q/P interlock. RDX is the maximum additional wait which can be
            // paid before SmartLimit, or -1 for an unchecked internal/legacy caller.
            //
            // IMPORTANT: probe first. If the effective wait is larger than RDX, return
            // -1 WITHOUT aging Q/P or SmartAgeCycle. The generic compiler then leaves at
            // the current pair and retries it on the next scheduler invocation. This is
            // what keeps a single FDIV/EFU/WAITQ/WAITP pair from crossing the requested
            // synchronization deadline after the per-pair retire fix.
            //
            // On success, age once to (now + effective wait) and return that wait in RAX.
            int smartWaitQ = x.Position;
            x.Mov32(RAX, Reg.State, St.QBusy);
            x.Cmp32Imm(RAX, 0);
            int waitQNoBusy = x.JleRel32Placeholder();

            // R8 = elapsed since Q/P were last materialized. Compute the Q countdown as
            // it would look at RCX without mutating runtime state yet.
            x.MovReg64Reg64(R8, RCX);
            x.Cmp64(R8, Reg.State, St.SmartAgeCycle);
            int waitQNoElapsed = x.JbeRel32Placeholder();
            x.Sub64(R8, Reg.State, St.SmartAgeCycle);
            x.Cmp64Imm(R8, 0x7FFFFFFF);
            int waitQElapsedFits = x.JbeRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);          // any live Q countdown is <= int.MaxValue
            int waitQHaveEffective = x.JmpRel32Placeholder();
            x.PatchRel32(waitQElapsedFits, x.Position);
            x.Cmp32RegReg(RAX, R8);
            int waitQStillBusy = x.JgRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            int waitQAfterSubtract = x.JmpRel32Placeholder();
            x.PatchRel32(waitQStillBusy, x.Position);
            x.Sub32RegReg(RAX, R8);
            x.PatchRel32(waitQAfterSubtract, x.Position);
            x.PatchRel32(waitQNoElapsed, x.Position);
            x.PatchRel32(waitQHaveEffective, x.Position);

            x.Cmp64Imm(RDX, -1);
            int waitQUnlimited = x.JeRel32Placeholder();
            x.Cmp64RegReg(RAX, RDX);
            int waitQDenied = x.JaRel32Placeholder();
            x.PatchRel32(waitQUnlimited, x.Position);
            x.Add64RegReg(RCX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot);
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitQNoBusy, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot); // still age the OTHER pipe to RCX
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitQDenied, x.Position);
            x.MovReg64Imm64(RAX, -1);
            x.Ret();

            int smartWaitP = x.Position;
            x.Mov32(RAX, Reg.State, St.PBusy);
            x.Cmp32Imm(RAX, 0);
            int waitPNoBusy = x.JleRel32Placeholder();

            // Same probe for the EFU/P countdown.
            x.MovReg64Reg64(R8, RCX);
            x.Cmp64(R8, Reg.State, St.SmartAgeCycle);
            int waitPNoElapsed = x.JbeRel32Placeholder();
            x.Sub64(R8, Reg.State, St.SmartAgeCycle);
            x.Cmp64Imm(R8, 0x7FFFFFFF);
            int waitPElapsedFits = x.JbeRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            int waitPHaveEffective = x.JmpRel32Placeholder();
            x.PatchRel32(waitPElapsedFits, x.Position);
            x.Cmp32RegReg(RAX, R8);
            int waitPStillBusy = x.JgRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            int waitPAfterSubtract = x.JmpRel32Placeholder();
            x.PatchRel32(waitPStillBusy, x.Position);
            x.Sub32RegReg(RAX, R8);
            x.PatchRel32(waitPAfterSubtract, x.Position);
            x.PatchRel32(waitPNoElapsed, x.Position);
            x.PatchRel32(waitPHaveEffective, x.Position);

            x.Cmp64Imm(RDX, -1);
            int waitPUnlimited = x.JeRel32Placeholder();
            x.Cmp64RegReg(RAX, RDX);
            int waitPDenied = x.JaRel32Placeholder();
            x.PatchRel32(waitPUnlimited, x.Position);
            x.Add64RegReg(RCX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot);
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitPNoBusy, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.Push(RAX);
            EmitCallRoutine(x, SmartAgeSlot);
            x.Pop(RAX);
            x.Ret();

            x.PatchRel32(waitPDenied, x.Position);
            x.MovReg64Imm64(RAX, -1);
            x.Ret();

            // ===================== shared helpers =====================
            int commitQ = x.Position;
            EmitCommitQRoutine(x, false);

            int xgkickDrain = x.Position;
            EmitXgkickDrain(x, admissionCache: XgkickAdmissionCache);

            int xgkickExtent = x.Position;
            EmitXgkickExtentRoutine(x);

            int finishEntry = x.Position;
            EmitFinishRoutine(x, out int finishTargetImm);

            // ===================== routine table =====================
            while ((x.Position & 15) != 0) x.Code.Add(0xCC);
            // SmartV2Near*: just below the table.
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0x80000000u));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0xFCF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x007FFFFF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(X64Emitter.AlignShiftConstant);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0B800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F7FFFFF);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xFF7FFFFFu));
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
                uint[] broadcast =
                {
                    0x41800000u, 0x45800000u, 0x47000000u,
                    0x3D800000u, 0x39800000u, 0x38000000u,
                    0x7FFFFFFFu, 0x4EFFFFFFu, 0x80000000u,
                    // smartV2: VF00 broadcasts -- w is 1.0, x/y/z are 0.
                    0x3F800000u, 0x00000000u,
                };
                for (int c = 0; c < broadcast.Length; c++)
                    for (int lane = 0; lane < 4; lane++)
                        x.Code.AddI32(unchecked((int)broadcast[c]));
            }
            // smartV2 MAC lane masks (SmartV2ConstMacLanes): per DEST mask, bit 7 of the bytes of the
            // packed Z|S|U|O flag vector that belong to written lanes (byte k is lane k & 3,
            // w first, as the reversed MAC nibbles have it). The U bytes are always zero:
            // under FTZ nothing underflows, and EmitMacBits packs a second O copy there.
            for (int mask = 0; mask < 16; mask++)
                for (int k = 0; k < 16; k++)
                    x.Code.Add(((mask >> (k & 3)) & 1) != 0 && (k >> 2) != 2 ? (byte)0x80 : (byte)0);
            // SmartV2ConstVf0: VF00 itself, (0, 0, 0, 1) -- x first in memory.
            x.Code.AddI32(0); x.Code.AddI32(0); x.Code.AddI32(0); x.Code.AddI32(0x3F800000);
            // ConstAlign: the FMAC adder alignment vectors.
            for (int at = x.Position - table; at < Routine.ConstAlign; at += 4) x.Code.AddI32(0);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x7F800000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0C000000);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(unchecked((int)0xBF800000u));
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0);
            for (int lane = 0; lane < 4; lane++) x.Code.AddI32(0x0B800000);   // +64: 23 << 23 (AlignAddendsAvx)
            // SmartV2ConstStatus, SmartV2ConstSticky.
            foreach (int copies in new[] { 0x41, 0x40 })
                for (int mac = 0; mac < 256; mac++)
                {
                    int status = ((mac & 0x0F) != 0 ? 1 : 0) | ((mac & 0xF0) != 0 ? 2 : 0);
                    x.Code.Add((byte)(status * copies));
                    x.Code.Add((byte)((status * copies) >> 8));
                }

            // The constants away from the page offsets of the registers the programs store.
            IntPtr baseAddress = JITx86ExecutableMemory.AllocateAtPageOffset(x, x.Position, table,
                (int)((long)_vu.v1registers + 0x800) & 4095);
            JITx86ExecutableMemory.NameRegionLabels(baseAddress, "smartV2 chain",
                ["syncEntry", "runEntry", "budgetEntry", "sharedEntry", "dispatch", "stopBlock", "xgkickBlock",
                 "interruptBlock", "exitBlock", "teardown", "syncIdleReturn", "smartEvent", "smartXgkick", "gifFull",
                 "leave", "smartToDispatch", "smartCrossJump", "smartMaterialize", "smartAge", "smartWaitQ", "smartWaitP", "commitQ",
                 "xgkickDrain", "finishEntry", "table"],
                [syncEntry, runEntry, budgetEntry, sharedEntry, dispatch, stopBlock, xgkickBlock,
                 interruptBlock, exitBlock, teardown, syncIdleReturn, smartEvent, smartXgkick, gifFull,
                 leave, smartToDispatch, smartCrossJump, smartMaterialize, smartAge, smartWaitQ, smartWaitP, commitQ,
                 xgkickDrain, finishEntry, table]);

            SmartV2ChainEntry = baseAddress + runEntry;
            XgkickExtentEntry = baseAddress + xgkickExtent;
            SmartV2RoutineTable = baseAddress + table;

            *(long*)(baseAddress + routineTableImm) = baseAddress + table;
            *(long*)(baseAddress + exitImm) = baseAddress + exitBlock;
            *(long*)(baseAddress + table + Routine.FinishProgram) = baseAddress + stopBlock;
            *(long*)(baseAddress + table + Routine.CommitQ) = baseAddress + commitQ;
            *(long*)(baseAddress + table + Routine.Xgkick) = baseAddress + xgkickBlock;
            *(long*)(baseAddress + table + Routine.Interrupt) = baseAddress + interruptBlock;
            *(long*)(baseAddress + table + Routine.ApplyVu0Control) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeApplyVu0Control;
            *(long*)(baseAddress + table + Routine.ManagedFinish) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeFinishProgram;
            *(long*)(baseAddress + table + Routine.ManagedXgkick) = (long)(delegate* unmanaged[Cdecl]<int>)&NativeXgkick;
            *(long*)(baseAddress + table + Routine.ManagedInterrupt) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeRaiseInterrupt;
            *(long*)(baseAddress + table + Routine.ManagedXgkickArm) = (long)(delegate* unmanaged[Cdecl]<void>)&NativeXgkickArm;
            *(long*)(baseAddress + table + Routine.ManagedXgkickPublish) = XgkickPublishEntry;
            *(long*)(baseAddress + table + Routine.XgkickDrain) = baseAddress + xgkickDrain;
            *(long*)(baseAddress + table + SmartDispatchSlot) = baseAddress + dispatch;
            *(long*)(baseAddress + table + SmartEventSlot) = baseAddress + smartEvent;
            *(long*)(baseAddress + table + SmartXgkickSlot) = baseAddress + smartXgkick;
            *(long*)(baseAddress + table + SmartAgeSlot) = baseAddress + smartAge;
            *(long*)(baseAddress + table + SmartWaitQSlot) = baseAddress + smartWaitQ;
            *(long*)(baseAddress + table + SmartWaitPSlot) = baseAddress + smartWaitP;
            *(long*)(baseAddress + table + SmartMaterializeSlot) = baseAddress + smartMaterialize;
            *(long*)(baseAddress + table + SmartToDispatchSlot) = baseAddress + smartCrossJump;

            *(long*)(baseAddress + syncEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + eeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + workerEeCountImm) = EeSyncCounterAddress();
            *(long*)(baseAddress + finishTargetImm) = baseAddress + budgetEntry;

            _vu.SmartV2RunX86Chain = (delegate* unmanaged<int>)(baseAddress + runEntry);
            _vu.SmartV2RunX86Pairs = (delegate* unmanaged<uint, int>)(baseAddress + budgetEntry);
            _vu.SmartV2RunX86WorkerPairs = (delegate* unmanaged<uint, int>)(baseAddress + workerEntry);
            _vu.SmartV2SyncX86 = (delegate* unmanaged<int>)(baseAddress + syncEntry);
            // The emitted VIF1 parser's FLUSH brings VU1 level through it.
            PX86.PS2Emulator.HWController.VIFx86.VuSyncContext.Vu1SmartV2SyncCell[0] = (long)(baseAddress + syncEntry);
            _vu.SmartV2FinishX86 = (delegate* unmanaged<int>)(baseAddress + finishEntry);
        }

        // Reached from smartV2's dispatch when no published program can be entered at
        // the pair at Position. The VIF cache resolves it; returns whether the pair now
        // has an entry to dispatch into.
        [UnmanagedCallersOnly(CallConvs = new[] { typeof(CallConvCdecl) })]
        private static int NativeSmartV2Compile()
        {
            VU1 vu = _vu;
            int pair = (int)((vu.v1registers->position >> 1) & PairIndexMask);
            return PX86.PS2Emulator.HWController.Vif.GetVu1MicroProgramCache(vu)
                .SmartV2EnsureEntry(vu.CodeMem, pair) ? 1 : 0;
        }
    }
}
