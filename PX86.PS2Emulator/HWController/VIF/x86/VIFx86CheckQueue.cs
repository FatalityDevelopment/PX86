using PX86;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ======================================================================================
    //  VIF1's CheckQueue, as native code: the main loop's pass over what VIF1 holds --
    //  CheckQueueCore(completeDma: true) under queueProcessing, then the DMA resume a
    //  refused transfer is owed.
    //
    //  int Vif1CheckQueue()   0: declined, the managed CheckQueue runs (VU1 on its
    //                         thread); 1: done (including the idle early-out)
    //
    //  A held MSCAL / MSCALF / MSCNT / FLUSHA is retried through the parser's RetryHeld
    //  entry, its launch with the catch-up run; the retained words go through the parser.
    //  Managed code runs at the point it would: ProcessCommand for any other held command,
    //  ProcessWord for a word the parser stops at, the rest of CheckQueueCore for an open
    //  command, a stall, a pending interrupt or a queued start, the interrupt latch, and
    //  the DMA resume / completion at the end (Dmac.ResumeVif / CompleteDMA).
    //  SchedulerNative[5] is set while this runs (the parser may run VU1) and clear
    //  across every managed call.
    // ======================================================================================
    internal static unsafe partial class VIFx86
    {
        private const int QueueFrame = 0x58;
        private const int C_Outer = 0x30, C_Allow = 0x34;
        // Each unit's QueuePass entry (CheckQueueCore(completeDma: false)), for its walk; a
        // unit with no emitted pass holds ManagedPass (2: the walk runs the managed pass).
        internal static readonly long* QueuePassCell = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16);
        // The ResumeDeferred entry (ResumeDeferredInput), for FBRST.STC.
        internal static readonly long* ResumeDeferredCell = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16);

        // Dmac.ResumeVif(id) for a transfer refused inside the pass: the DMAC's resume of
        // the unit's channel (its tests, the emitted walk, the managed handler where the walk
        // hands back). SchedulerNative[5] is clear across it, as across every call out of the pass.
        private static void EmitVifResume(X64Emitter x, int id)
        {
            x.MovMem32Imm32(R13, 20, 0);
            x.MovReg32Imm32(RCX, id);
            x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
            x.CallReg(RAX);
            x.MovMem32Imm32(R13, 20, 1);
        }

        // id 0: VIF0's (VU0's running state; no VU thread to decline for).
        internal static nint BuildCheckQueue(VifRuntimeState* state, nint parser, nint retryHeld, nint openUnpack, int id = 1)
        {
            X64Emitter x = new X64Emitter();
            long sched = (long)Vif.SchedulerNative;
            long vu1Run = id == 0 ? (long)VuSyncContext.Vu0Run : (long)VuSyncContext.Vu1Run;   // the unit's VU
            long commit = unitCommit[id];
            long stateBase = (long)state;
            int sQueueProcessing = Off(nameof(VifRuntimeState.QueueProcessing));
            int sRefused = Off(nameof(VifRuntimeState.DmaRefusedDuringQueue));
            int sSourcePause = Off(nameof(VifRuntimeState.DmaSourceChainPause));

            void Commit() { x.MovReg64Imm64(RAX, commit); x.CallReg(RAX); }
            void Managed(nint fn)
            {
                x.MovMem32Imm32(R13, 20, 0);
                x.MovReg64Imm64(RAX, fn);
                x.CallReg(RAX);
                x.MovMem32Imm32(R13, 20, 1);
            }
            void VpsAfter(bool countRetained)
            {
                var wait = new List<int>();
                x.CmpMem32Imm8(RBX, St.PendingCommandWords, 0); wait.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RBX, St.PendingDirect, 0); wait.Add(x.JnzRel32Placeholder());
                if (countRetained)
                {
                    x.Mov32(RAX, RBX, St.DeferredInputRead);
                    x.Cmp32(RAX, RBX, St.DeferredInputCount);
                    wait.Add(x.JlRel32Placeholder());
                }
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsIdle);
                int done = x.JmpRel32Placeholder();
                foreach (int j in wait) x.PatchRel32(j, x.Position);
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                x.PatchRel32(done, x.Position);
            }
            var coreDone = new List<int>();
            var restManaged = new List<int>();
            // After a word or a retry: latched again, or a launch, ends the pass (false).
            void SynchronizedEnd(bool launchCountsRetained)
            {
                x.CmpMem32Imm8(RBX, St.WaitingExecCommandValid, 0);
                int notLatched = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                Commit();
                coreDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notLatched, x.Position);
                x.CmpMem32Imm8(RBX, St.MicroLaunchJustStarted, 0);
                int notLaunched = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);
                x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
                if (launchCountsRetained) VpsAfter(countRetained: true);
                else x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                Commit();
                coreDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notLaunched, x.Position);
            }

            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -QueueFrame);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, stateBase);
            x.MovReg64Imm64(R13, sched);
            // VU1 on its thread: IsVuMicroRunning reads the worker, the managed pass runs.
            int declined = -1;
            if (id == 1)
            {
                x.CmpMem32Imm8(R13, 12, 0);
                declined = x.JnzRel32Placeholder();
            }

            // ---- CheckQueue's idle early-out ----
            x.Mov32(RAX, RBX, St.WaitingExecCommandValid);
            x.Or32(RAX, RBX, St.MicroLaunchJustStarted);
            x.Or32(RAX, RBX, St.DeferredWaitForVu);
            x.Or32(RAX, RBX, St.DeferredResumeScheduled);
            x.Or32(RAX, RBX, St.VuFinishScheduled);
            x.Or32(RAX, RBX, St.PendingInterruptStall);
            x.Or32(RAX, RBX, St.DmaCompletionPendingFlag);
            x.Or32(RAX, RBX, St.QueuedVuCount);
            x.Or32(RAX, RBX, St.DeferredInputCount);
            x.Or32(RAX, RBX, St.DeferredInputRead);
            x.Or32(RAX, RBX, St.PendingCommandWords);
            x.Or32(RAX, RBX, St.PendingDirect);
            x.Or32(RAX, RBX, St.Vps);
            x.MovReg64Imm64(RCX, vu1Run);
            x.Mov32(RCX, RCX, VuRunningOffset);
            x.Xor32(RCX, RBX, St.VuExecuting);
            x.Or32RegReg(RAX, RCX);
            x.Cmp32Imm(RAX, 0);
            int idle = x.JzRel32Placeholder();

            x.Mov32(RAX, RBX, sQueueProcessing);
            x.MovMem32(RBP, C_Outer, RAX);
            x.MovMem32Imm32(RBX, sQueueProcessing, 1);
            x.Mov32(RAX, R13, 20);
            x.MovMem32(RBP, C_Allow, RAX);
            x.MovMem32Imm32(R13, 20, 1);

            // CheckQueueCore's body: once for CheckQueue (completeDma: true), once as the
            // completeDma: false pass the walk drains retained input with.
            var passTrue = new List<int>();
            // resume: ResumeDeferredInput's body instead (FBRST.STC's resume) -- no VU-running
            // refresh, no launch yield and no queued start up front, the held command's VU test
            // without a VPS write, and its own completion (`resumeEnd`).
            var resumeEnd = new List<int>();
            void EmitCore(bool completeDma, bool resume = false)
            {
                // ---- CheckQueueCore ----
                if (!resume)
                {
                    x.MovReg64Imm64(RAX, vu1Run);
                    x.Mov32(RAX, RAX, VuRunningOffset);
                    x.MovMem32(RBX, St.VuExecuting, RAX);
                }
                x.MovMem32Imm32(RBX, St.DeferredResumeScheduled, 0);
                if (!resume)
                {
                    x.CmpMem32Imm8(RBX, St.MicroLaunchJustStarted, 0);
                    int noYield = x.JzRel32Placeholder();
                    x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);
                    x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
                    VpsAfter(countRetained: true);
                    Commit();
                    coreDone.Add(x.JmpRel32Placeholder());
                    x.PatchRel32(noYield, x.Position);
                }
                // The held synchronised command, retried once VU1 has stopped.
                x.CmpMem32Imm8(RBX, St.WaitingExecCommandValid, 0);
                int noHeld = x.JzRel32Placeholder();
                if (resume)
                {
                    x.MovReg64Imm64(RAX, vu1Run);
                    x.CmpMem32Imm8(RAX, VuRunningOffset, 0);
                }
                else
                    x.CmpMem32Imm8(RBX, St.VuExecuting, 0);
                int vuStopped = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 1);
                if (!resume)
                    x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                Commit();
                coreDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(vuStopped, x.Position);
                x.Mov32(RCX, RBX, Off(nameof(VifRuntimeState.WaitingExecCommand)));
                x.MovMem32Imm32(RBX, St.WaitingExecCommandValid, 0);
                x.MovMem32Imm32(RBX, Off(nameof(VifRuntimeState.WaitingExecCommand)), 0);
                x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
                x.MovReg32Reg32(RSI, RCX);
                x.MovReg64Imm64(RAX, retryHeld);
                x.CallReg(RAX);
                x.Cmp32Imm(RAX, 0);
                int retried = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RCX, RSI);
                Managed((id == 0 ? Vif.NativeVif0ProcessCommandEntry : Vif.NativeVif1ProcessCommandEntry));
                x.PatchRel32(retried, x.Position);
                SynchronizedEnd(launchCountsRetained: resume);
                x.PatchRel32(noHeld, x.Position);
                if (!resume)
                {
                    // A queued start: the rest of the pass in managed code.
                    x.CmpMem32Imm8(RBX, St.VuExecuting, 0);
                    int vuBusy = x.JnzRel32Placeholder();
                    x.CmpMem32Imm8(RBX, St.QueuedVuCount, 0);
                    restManaged.Add(x.JnzRel32Placeholder());
                    x.PatchRel32(vuBusy, x.Position);
                }

                // ---- the retained words ----
                int loop = x.Position;
                x.Mov32(RAX, RBX, St.DeferredInputRead);
                x.Cmp32(RAX, RBX, St.DeferredInputCount);
                int loopEnd = x.JgeRel32Placeholder();
                // An I bit retires before the next command is dequeued.
                {
                    x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
                    int retainLatch = x.JzRel32Placeholder();
                    x.Mov32(RCX, RBX, St.PendingCommandWords);
                    x.Or32(RCX, RBX, St.PendingDirect);
                    int retainLatch2 = x.JnzRel32Placeholder();
                    EmitLatchInterrupt(x, id);
                    x.PatchRel32(retainLatch, x.Position);
                    x.PatchRel32(retainLatch2, x.Position);
                }
                // A stall keeps the retained words: VPS WAIT, the pass ends.
                x.Mov32(RCX, RBX, St.StalledStop);
                x.Or32(RCX, RBX, St.StalledForceBreak);
                x.Or32(RCX, RBX, St.StalledInterrupt);
                x.Cmp32Imm(RCX, 0);
                int notStalled = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
                Commit();
                coreDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(notStalled, x.Position);
                // An open DIRECT, an open UNPACK, in the retained words.
                EmitRetainedDirect(x, Commit, sched, () => { }, loop, restManaged, coreDone);
                EmitRetainedUnpack(x, openUnpack, unitDrainUnpack[id], () => { }, loop, restManaged);
                // An open command (UNPACK payload, STROW...) or a pending interrupt.
                x.Mov32(RCX, RBX, St.PendingInterruptStall);
                x.Or32(RCX, RBX, St.PendingDirect);
                x.Or32(RCX, RBX, St.PendingCommandWords);
                x.Cmp32Imm(RCX, 0);
                restManaged.Add(x.JnzRel32Placeholder());
                x.MovReg64Imm64(RCX, stateBase + DeferredWordsOffset);
                x.Lea64BaseIndexScale4(RCX, RCX, RAX);
                x.MovReg64Imm64(RDX, stateBase + DeferredSlotsOffset);
                x.Add64RegReg(RDX, RAX);
                x.MovMem64(X64Reg.RSP, 0x20, RDX);
                x.Mov32(R8, RBX, St.DeferredInputCount);
                x.Sub32RegReg(R8, RAX);
                x.Xor32RegReg(RDX, RDX);
                x.Xor32RegReg(R9, R9);
                x.MovReg64Imm64(RAX, parser);
                x.CallReg(RAX);
                x.Cmp32Imm(RAX, 0);
                int parsedNone = x.JzRel32Placeholder();
                x.Add32(RAX, RBX, St.DeferredInputRead);
                x.MovMem32(RBX, St.DeferredInputRead, RAX);
                SynchronizedEnd(launchCountsRetained: true);
                x.PatchRel32(x.JmpRel32Placeholder(), loop);
                x.PatchRel32(parsedNone, x.Position);
                x.Mov32(RAX, RBX, St.DeferredInputRead);
                x.MovReg64Imm64(R8, stateBase + DeferredWordsOffset);
                x.Mov32BaseIndexScale4Disp32(RCX, R8, RAX, 0);
                x.MovReg64Imm64(R8, stateBase + DeferredSlotsOffset);
                x.Add64RegReg(R8, RAX);
                x.Movzx32FromMem8(RDX, R8, 0);
                x.And32Imm(RDX, 3);
                x.Add32Imm(RAX, 1);
                x.MovMem32(RBX, St.DeferredInputRead, RAX);
                x.MovReg32Imm32(R8, -1);
                Managed((id == 0 ? Vif.NativeVif0ProcessWordEntry : Vif.NativeVif1ProcessWordEntry));
                SynchronizedEnd(launchCountsRetained: true);
                x.PatchRel32(x.JmpRel32Placeholder(), loop);

                // ---- the end of the retained input ----
                x.PatchRel32(loopEnd, x.Position);
                x.MovMem32Imm32(RBX, St.DeferredInputRead, 0);
                x.MovMem32Imm32(RBX, St.DeferredInputCount, 0);
                x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
                x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
                int noLatch = x.JzRel32Placeholder();
                x.Mov32(RAX, RBX, St.PendingCommandWords);
                x.Or32(RAX, RBX, St.PendingDirect);
                x.Or32(RAX, RBX, St.WaitingExecCommandValid);
                x.Cmp32Imm(RAX, 0);
                int noLatch2 = x.JnzRel32Placeholder();
                EmitLatchInterrupt(x, id);                                    // LatchPendingInterrupt
                x.PatchRel32(noLatch, x.Position);
                x.PatchRel32(noLatch2, x.Position);
                VpsAfter(countRetained: false);
                Commit();
                if (resume)
                {
                    // Processing is done: the guard lifts before the unit resumes its own DMA.
                    x.Mov32(RAX, RBP, C_Outer);
                    x.MovMem32(RBX, sQueueProcessing, RAX);
                    x.CmpMem32Imm8(RBX, St.DmaCompletionPendingFlag, 0);
                    resumeEnd.Add(x.JzRel32Placeholder());
                    x.Mov32(RAX, RBX, St.WaitingExecCommandValid);
                    x.Or32(RAX, RBX, St.DeferredWaitForVu);
                    x.Or32(RAX, RBX, St.GifWait);
                    x.Cmp32Imm(RAX, 0);
                    resumeEnd.Add(x.JnzRel32Placeholder());
                    x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 0);
                    x.MovMem32Imm32(R13, 20, 0);
                    x.MovReg32Imm32(RCX, id);
                    x.CmpMem32Imm8(RBX, sSourcePause, 0);
                    int completeIt = x.JzRel32Placeholder();
                    x.MovMem32Imm32(RBX, sSourcePause, 0);
                    x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);            // Dmac.ResumeVif(1)
                    int callIt = x.JmpRel32Placeholder();
                    x.PatchRel32(completeIt, x.Position);
                    x.MovReg64Imm64(RAX, DmacNative.CompleteEntry);          // Dmac.CompleteDMA(1)
                    x.PatchRel32(callIt, x.Position);
                    x.CallReg(RAX);
                    x.MovMem32Imm32(R13, 20, 1);
                    resumeEnd.Add(x.JmpRel32Placeholder());
                    return;
                }
                if (!completeDma)
                {
                    passTrue.Add(x.JmpRel32Placeholder());
                    return;
                }
                // The DMA the stall held completes, or its chain resumes.
                x.CmpMem32Imm8(RBX, St.DmaCompletionPendingFlag, 0);
                coreDone.Add(x.JzRel32Placeholder());
                x.Mov32(RAX, RBX, St.WaitingExecCommandValid);
                x.Or32(RAX, RBX, St.DeferredWaitForVu);
                x.Or32(RAX, RBX, St.GifWait);
                x.Cmp32Imm(RAX, 0);
                coreDone.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, RBX, St.DeferredInputRead);
                x.Cmp32(RAX, RBX, St.DeferredInputCount);
                coreDone.Add(x.JlRel32Placeholder());
                x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 0);
                x.CmpMem32Imm8(RBX, sSourcePause, 0);
                int complete = x.JzRel32Placeholder();
                x.MovMem32Imm32(RBX, sSourcePause, 0);
                // Inside CheckQueue's processing: owed when it ends, as a refused transfer is.
                x.MovMem32Imm32(RBX, sRefused, 1);
                coreDone.Add(x.JmpRel32Placeholder());
                x.PatchRel32(complete, x.Position);
                // Dmac.CompleteDMA(1): the native DMAC's (SchedulerNative[5] clear, as across any call out).
                x.MovMem32Imm32(R13, 20, 0);
                x.MovReg32Imm32(RCX, id);
                x.MovReg64Imm64(RAX, DmacNative.CompleteEntry);
                x.CallReg(RAX);
                x.MovMem32Imm32(R13, 20, 1);
                coreDone.Add(x.JmpRel32Placeholder());

            }
            EmitCore(completeDma: true);

            // The rest of CheckQueueCore in managed code (its prologue repeats what is done).
            foreach (int j in restManaged) x.PatchRel32(j, x.Position);
            Managed((id == 0 ? Vif.NativeVif0CheckQueueCoreEntry : Vif.NativeVif1CheckQueueCoreEntry));

            // ---- CheckQueue's tail ----
            foreach (int j in coreDone) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, RBP, C_Outer);
            x.MovMem32(RBX, sQueueProcessing, RAX);
            x.Cmp32Imm(RAX, 0);
            int nested = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(RBX, sRefused, 0);
            int notRefused = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, sRefused, 0);
            EmitVifResume(x, id);
            x.PatchRel32(nested, x.Position);
            x.PatchRel32(notRefused, x.Position);
            x.Mov32(RAX, RBP, C_Allow);
            x.MovMem32(R13, 20, RAX);
            x.PatchRel32(idle, x.Position);
            x.MovReg32Imm32(RAX, 1);
            int epilogue = x.JmpRel32Placeholder();
            if (declined >= 0) x.PatchRel32(declined, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(epilogue, x.Position);
            x.Add64Imm(X64Reg.RSP, QueueFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            // ---- int QueuePass(): CheckQueueCore(completeDma: false) ----
            // 1 drained, 0 stopped (a stall, a wait, a launch, the GIF), 2 the rest is the
            // managed CheckQueueCore's (an open command, a pending interrupt, a queued start).
            // Called from the walk (SchedulerNative[5] set), it leaves [5] set.
            int passEntry = x.Position;
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -QueueFrame);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, stateBase);
            x.MovReg64Imm64(R13, sched);
            coreDone = new List<int>();
            restManaged = new List<int>();
            passTrue = new List<int>();
            if (id == 1)
            {
                x.CmpMem32Imm8(R13, 12, 0);                              // VU1 on its thread
                restManaged.Add(x.JnzRel32Placeholder());
            }
            EmitCore(completeDma: false);
            var passEnd = new List<int>();
            foreach (int j in coreDone) x.PatchRel32(j, x.Position);
            x.Xor32RegReg(RAX, RAX);
            passEnd.Add(x.JmpRel32Placeholder());
            foreach (int j in restManaged) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RAX, 2);
            passEnd.Add(x.JmpRel32Placeholder());
            foreach (int j in passTrue) x.PatchRel32(j, x.Position);
            x.MovReg32Imm32(RAX, 1);
            foreach (int j in passEnd) x.PatchRel32(j, x.Position);
            x.Add64Imm(X64Reg.RSP, QueueFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            // ---- void ResumeDeferred(): ResumeDeferredInput (FBRST.STC's resume) ----
            int resumeEntry = x.Position;
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -QueueFrame);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, stateBase);
            x.MovReg64Imm64(R13, sched);
            var resumeOut = new List<int>();
            int resumeThread = -1;
            if (id == 1)
            {
                x.CmpMem32Imm8(R13, 12, 0);                              // VU1 on its thread
                resumeThread = x.JnzRel32Placeholder();
            }
            x.Mov32(RAX, RBX, sQueueProcessing);
            x.MovMem32(RBP, C_Outer, RAX);
            x.MovMem32Imm32(RBX, sQueueProcessing, 1);
            x.Mov32(RAX, R13, 20);
            x.MovMem32(RBP, C_Allow, RAX);
            x.MovMem32Imm32(R13, 20, 1);
            coreDone = new List<int>();
            restManaged = new List<int>();
            passTrue = new List<int>();
            resumeEnd = new List<int>();
            EmitCore(completeDma: false, resume: true);
            // resumeExit: the guard lifts; resumeRefused: a transfer refused meanwhile resumes.
            foreach (int j in coreDone) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, RBP, C_Outer);
            x.MovMem32(RBX, sQueueProcessing, RAX);
            foreach (int j in resumeEnd) x.PatchRel32(j, x.Position);
            x.CmpMem32Imm8(RBP, C_Outer, 0);
            int rNested = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(RBX, sRefused, 0);
            int rNotRefused = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, sRefused, 0);
            EmitVifResume(x, id);
            x.PatchRel32(rNested, x.Position);
            x.PatchRel32(rNotRefused, x.Position);
            x.Mov32(RAX, RBP, C_Allow);
            x.MovMem32(R13, 20, RAX);
            resumeOut.Add(x.JmpRel32Placeholder());
            // The rest in managed ResumeDeferredInput, from where this stands (the guard lifted).
            foreach (int j in restManaged) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, RBP, C_Outer);
            x.MovMem32(RBX, sQueueProcessing, RAX);
            x.Mov32(RAX, RBP, C_Allow);
            x.MovMem32(R13, 20, RAX);
            if (resumeThread >= 0) x.PatchRel32(resumeThread, x.Position);
            x.MovReg64Imm64(RAX, id == 0 ? Vif.NativeVif0ResumeDeferredEntry : Vif.NativeVif1ResumeDeferredEntry);
            x.CallReg(RAX);
            foreach (int j in resumeOut) x.PatchRel32(j, x.Position);
            x.Add64Imm(X64Reg.RSP, QueueFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            System.IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, id == 0 ? "VIF0 CheckQueue" : "VIF1 CheckQueue",
                new[] { "check queue", "queue pass", "resume deferred" }, new[] { 0, passEntry, resumeEntry });
            QueuePassCell[id] = (long)code + passEntry;
            ResumeDeferredCell[id] = (long)code + resumeEntry;
            return code;
        }

        // UpdatePayloadNum's bytes per source vector, by the UNPACK code's low nibble.
        private static readonly byte* UnpackSourceVectorBytes = InitSourceVectorBytes();
        private static byte* InitSourceVectorBytes()
        {
            byte* t = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16);
            byte[] v = { 4, 2, 1, 0, 8, 4, 2, 0, 12, 6, 3, 0, 16, 8, 4, 2 };
            for (int i = 0; i < 16; i++) t[i] = v[i];
            return t;
        }

        // UpdatePayloadNum for an open UNPACK with words still to come (RBX the unit state):
        // NUM, the vectors still owed, from the staged source bytes and CYCLE.
        // Clobbers RAX, RCX, RDX, R8.
        private static void EmitUnpackNum(X64Emitter x)
        {
            int sVectors = Off(nameof(VifRuntimeState.UnpackVectorCount));
            int sSourceVectors = Off(nameof(VifRuntimeState.UnpackSourceVectorCount));
            int sCode = Off(nameof(VifRuntimeState.PendingCommandCode));
            int sCycle = Off(nameof(VifRuntimeState.Cycle));
            x.Mov32(RCX, RBX, sCode);
            x.And32Imm(RCX, 0xF);
            x.MovReg64Imm64(RAX, (long)UnpackSourceVectorBytes);
            x.Add64RegReg(RAX, RCX);
            x.Movzx32FromMem8(R8, RAX, 0);
            x.Mov32(RAX, RBX, sVectors);
            x.Test32RegReg(R8, R8);
            int noBytes = x.JzRel32Placeholder();                          // NUM = the vectors
            x.Mov32(RAX, RBX, St.UnpackPayloadOffset);
            x.Xor32RegReg(RDX, RDX);
            x.Div32Reg(R8);                                                 // source vectors
            x.Cmp32(RAX, RBX, sSourceVectors);
            int sOk = x.JbeRel32Placeholder();
            x.Mov32(RAX, RBX, sSourceVectors);
            x.PatchRel32(sOk, x.Position);
            x.Mov32(RCX, RBX, sCycle);
            x.MovReg32Reg32(R8, RCX);
            x.And32Imm(R8, 0xFF);                                           // CL
            x.Shr32Imm(RCX, 8);
            x.And32Imm(RCX, 0xFF);                                          // WL
            int wlOk = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RCX, 256);
            x.PatchRel32(wlOk, x.Position);
            x.Cmp32RegReg(R8, RCX);
            int filling = x.JaeRel32Placeholder();                          // CL >= WL: as sent
            x.Test32RegReg(R8, R8);
            int clSet = x.JnzRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            int clamp = x.JmpRel32Placeholder();
            x.PatchRel32(clSet, x.Position);
            x.Xor32RegReg(RDX, RDX);
            x.Div32Reg(R8);
            x.Imul32RegReg(RAX, RCX);
            x.Add32RegReg(RAX, RDX);                                        // (sv / CL) * WL + sv % CL
            x.PatchRel32(filling, x.Position);
            x.PatchRel32(clamp, x.Position);
            x.Cmp32(RAX, RBX, sVectors);
            int tOk = x.JbeRel32Placeholder();
            x.Mov32(RAX, RBX, sVectors);
            x.PatchRel32(tOk, x.Position);
            x.Mov32(RDX, RBX, sVectors);
            x.Sub32RegReg(RDX, RAX);
            x.MovReg32Reg32(RAX, RDX);
            x.PatchRel32(noBytes, x.Position);
            x.MovMem32(RBX, St.Num, RAX);
        }

        // The word that completes a staged UNPACK (ProcessPayloadWord's last word, then
        // DecodeAndWriteUnpack from the staging buffer): EDX the word, R9D its slot. The
        // caller has checked PendingUnpack, UnpackWordsRemaining == PendingCommandWords == 1
        // and no pending interrupt. The word goes after the staged ones and the whole payload
        // runs through the parser's open-UNPACK entry from the staging buffer, the header's
        // slot placed one word before it. Falls through decoded (the unit as the managed
        // completion leaves it); with words dropped or the entry declining, the open state
        // is put back and it jumps to `declined`, the word not taken.
        private static void EmitStagedUnpackComplete(X64Emitter x, long openUnpack, List<int> declined)
        {
            x.Mov32(R10, RBX, St.UnpackPayloadOffset);
            x.Shr32Imm(R10, 2);
            x.Add32Imm(R10, 1);                                             // n: the payload's words
            x.Mov32(RCX, RBX, St.PayloadIndex);
            x.Add32Imm(RCX, 1);
            x.Cmp32RegReg(RCX, R10);
            declined.Add(x.JnzRel32Placeholder());                          // words were dropped
            x.MovReg32Reg32(RCX, R10);
            x.Shl32Imm(RCX, 2);
            x.Cmp32(RCX, RBX, St.UnpackPayloadBytes);
            declined.Add(x.JgRel32Placeholder());
            x.Mov32(RAX, RBX, St.UnpackPayloadOffset);
            x.Lea64(RCX, RBX, St.UnpackPayload);
            x.MovMem32BaseIndexDisp(RCX, RAX, 0, RDX);
            x.MovMem32Imm32(RBX, St.UnpackPayloadOffset, 0);
            x.MovMem32(RBX, St.UnpackWordsRemaining, R10);
            x.MovMem32(RBX, St.PendingCommandWords, R10);
            x.MovReg32Reg32(RDX, R9);
            x.Sub32RegReg(RDX, R10);
            x.And32Imm(RDX, 3);                                             // the header's slot
            x.MovReg32Reg32(R8, R10);
            x.Add32Imm(R8, 1);
            x.MovReg32Imm32(R9, 1);
            x.Lea64(RCX, RBX, St.UnpackPayload - 4);
            x.MovMem64Imm32(X64Reg.RSP, 0x20, 0);
            x.MovReg64Imm64(RAX, openUnpack);
            x.CallReg(RAX);
            x.Cmp32Imm(RAX, 1);
            int taken = x.JgRel32Placeholder();
            x.Mov32(RCX, RBX, St.UnpackWordsRemaining);                     // untouched: n
            x.Sub32Imm(RCX, 1);
            x.Shl32Imm(RCX, 2);
            x.MovMem32(RBX, St.UnpackPayloadOffset, RCX);
            x.MovMem32Imm32(RBX, St.UnpackWordsRemaining, 1);
            x.MovMem32Imm32(RBX, St.PendingCommandWords, 1);
            declined.Add(x.JmpRel32Placeholder());
            x.PatchRel32(taken, x.Position);
        }

        // ==================================================================================
        //  An open UNPACK in the retained words (RBX the unit state, read < count, no stall):
        //  CheckQueueCore's DrainUnpackPayloadNative -- the whole payload retained decodes in
        //  place (the parser's open-UNPACK entry on the retained words), else the emitted
        //  staging drain up to the last word -- and that last word's ProcessPayloadWord.
        //  Each step ends at `progress` then `loop`; what it does not take jumps to `managed`.
        //  No open UNPACK falls through.
        // ==================================================================================
        private static void EmitRetainedUnpack(X64Emitter x, long openUnpack, long drainUnpack,
            Action progress, int loop, List<int> managed)
        {
            int sPendingUnpack = Off(nameof(VifRuntimeState.PendingUnpack));
            x.CmpMem32Imm8(RBX, sPendingUnpack, 0);
            int notUnpack = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RBX, St.PendingDirect, 0);
            managed.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBX, St.UnpackWordsRemaining);
            x.Test32RegReg(RAX, RAX);
            managed.Add(x.JzRel32Placeholder());
            x.Cmp32(RAX, RBX, St.PendingCommandWords);
            managed.Add(x.JnzRel32Placeholder());
            // The whole payload retained, nothing staged: decoded where it lies.
            var notWhole = new List<int>();
            x.CmpMem32Imm8(RBX, St.UnpackPayloadOffset, 0);
            notWhole.Add(x.JnzRel32Placeholder());
            x.MovReg32Reg32(RCX, RAX);
            x.Shl32Imm(RCX, 2);
            x.Cmp32(RCX, RBX, St.UnpackPayloadBytes);
            notWhole.Add(x.JgRel32Placeholder());
            x.Mov32(R10, RBX, St.DeferredInputCount);
            x.Sub32(R10, RBX, St.DeferredInputRead);
            x.Cmp32RegReg(R10, RAX);
            notWhole.Add(x.JlRel32Placeholder());
            x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
            managed.Add(x.JnzRel32Placeholder());
            // The slots run on from the first payload word (the entry computes them so).
            x.Mov32(R11, RBX, St.DeferredInputRead);
            x.Lea64(R8, RBX, DeferredSlotsOffset);
            x.Add64RegReg(R8, R11);
            x.Movzx32FromMem8(RDX, R8, 0);                                  // first payload slot
            x.MovReg32Reg32(R9, RAX);
            x.Sub32Imm(R9, 1);
            x.Add64RegReg(R8, R9);
            x.Movzx32FromMem8(R9, R8, 0);                                   // last payload slot
            x.MovReg32Reg32(RCX, RDX);
            x.Add32RegReg(RCX, RAX);
            x.Sub32Imm(RCX, 1);
            x.Xor32RegReg(RCX, R9);
            x.Test32Imm(RCX, 3);
            managed.Add(x.JnzRel32Placeholder());
            x.Sub32Imm(RDX, 1);
            x.And32Imm(RDX, 3);                                             // the header's slot
            x.MovReg32Reg32(R8, RAX);
            x.Add32Imm(R8, 1);
            x.MovReg32Imm32(R9, 1);
            x.Lea64(RCX, RBX, DeferredWordsOffset - 4);
            x.Lea64BaseIndexScale4(RCX, RCX, R11);
            x.MovMem64Imm32(X64Reg.RSP, 0x20, 0);
            x.MovReg64Imm64(RAX, openUnpack);
            x.CallReg(RAX);
            x.Cmp32Imm(RAX, 1);
            managed.Add(x.JleRel32Placeholder());                           // declined, untouched
            x.Sub32Imm(RAX, 1);
            x.Add32(RAX, RBX, St.DeferredInputRead);
            x.MovMem32(RBX, St.DeferredInputRead, RAX);
            progress();
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            // Staging: the emitted drain, up to the payload's last word.
            foreach (int j in notWhole) x.PatchRel32(j, x.Position);
            x.CmpMem32Imm8(RBX, St.PendingCommandWords, 1);
            int lastWord = x.JleRel32Placeholder();
            x.MovReg32Imm32(RCX, int.MaxValue);
            x.MovReg64Imm64(RAX, drainUnpack);
            x.CallReg(RAX);
            x.Test32RegReg(RAX, RAX);
            managed.Add(x.JzRel32Placeholder());
            EmitUnpackNum(x);
            progress();
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            // The last word.
            x.PatchRel32(lastWord, x.Position);
            x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
            managed.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Mov32BaseIndexScale4Disp32(RDX, RBX, RAX, DeferredWordsOffset);
            x.Lea64(R8, RBX, DeferredSlotsOffset);
            x.Add64RegReg(R8, RAX);
            x.Movzx32FromMem8(R9, R8, 0);
            x.And32Imm(R9, 3);
            EmitStagedUnpackComplete(x, openUnpack, managed);
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Add32Imm(RAX, 1);
            x.MovMem32(RBX, St.DeferredInputRead, RAX);
            progress();
            x.PatchRel32(x.JmpRel32Placeholder(), loop);
            x.PatchRel32(notUnpack, x.Position);
        }


        // ==================================================================================
        //  An open DIRECT in the retained words (RBX the unit state, read < count): what
        //  CheckQueueCore's loop runs for it -- ShouldPauseDirectForGif, DrainDirectBulk (the
        //  WritePath2Qwords ring enqueue), DrainDirectWordsNative's staging qword, and the
        //  word that completes it (ProcessDirectWord). Each step ends at `progress` then
        //  `loop`; the pause commits and jumps to `paused`; a pending interrupt with the
        //  DIRECT open, or a full PATH2 ring for the completing qword, jumps to `managed`.
        //  No open DIRECT falls through.
        // ==================================================================================
        private static void EmitRetainedDirect(X64Emitter x, Action commit, long sched, Action progress,
            int loop, List<int> managed, List<int> paused)
        {
            int sDirectCount = Off(nameof(VifRuntimeState.DirectWordCount));
            int sDirectQwc = Off(nameof(VifRuntimeState.PendingDirectQwc));
            int sDirectHl = Off(nameof(VifRuntimeState.PendingDirectHl));
            int sDirectQwords = Off(nameof(VifRuntimeState.DirectQwordCount));
            int sDirectGifWait = Off(nameof(VifRuntimeState.DirectGifWait));
            int sGifWait = Off(nameof(VifRuntimeState.GifWait));
            int sSourcePause = Off(nameof(VifRuntimeState.DmaSourceChainPause));
            // ActiveWordInQword / StreamWordOffset from the slot of the word before RCX.
            void SlotBefore()
            {
                x.MovReg32Reg32(R10, RCX);
                x.Sub32Imm(R10, 1);
                x.Lea64(RDX, RBX, DeferredSlotsOffset);
                x.Add64RegReg(RDX, R10);
                x.Movzx32FromMem8(R10, RDX, 0);
                x.And32Imm(R10, 3);
                x.MovMem32(RBX, St.ActiveWordInQword, R10);
                x.Add32Imm(R10, 1);
                x.And32Imm(R10, 3);
                x.MovMem32(RBX, St.StreamWordOffset, R10);
            }
            void Loop()
            {
                progress();
                x.PatchRel32(x.JmpRel32Placeholder(), loop);
            }
            // Num from PendingDirectQwc in R9D; the DIRECT closes at 0.
            void DirectTail()
            {
                x.MovReg32Reg32(RAX, R9);
                x.Cmp32Imm(RAX, 0xFF);
                int numOk = x.JbeRel32Placeholder();
                x.MovReg32Imm32(RAX, 0xFF);
                x.PatchRel32(numOk, x.Position);
                x.MovMem32(RBX, St.Num, RAX);
                x.Test32RegReg(R9, R9);
                int open = x.JnzRel32Placeholder();
                x.MovMem32Imm32(RBX, St.PendingDirect, 0);
                x.MovMem32Imm32(RBX, sDirectHl, 0);
                x.PatchRel32(open, x.Position);
                Loop();
            }
            void CallGif(int cell)
            {
                x.MovReg64Imm64(R11, sched);
                x.MovMem32Imm32(R11, 20, 0);
                x.MovReg64Imm64(RAX, (long)(GIFx86.Path3Cells + cell));
                x.Mov64(RAX, RAX, 0);
                x.CallReg(RAX);
                x.MovReg64Imm64(R11, sched);
                x.MovMem32Imm32(R11, 20, 1);
            }
            x.CmpMem32Imm8(RBX, St.PendingDirect, 0);
            int notDirect = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RBX, St.PendingInterruptStall, 0);
            managed.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RBX, sDirectCount, 0);
            int partial = x.JnzRel32Placeholder();
            x.Mov32(RCX, RBX, sDirectHl);
            CallGif(8);                                              // Path2Admission
            x.Test32RegReg(RAX, RAX);
            int pause = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RBX, sDirectGifWait, 0);
            int noWait = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, sDirectGifWait, 0);
            x.MovMem32Imm32(RBX, sGifWait, 0);
            x.PatchRel32(noWait, x.Position);
            // DrainDirectBulk: min(whole qwords retained, the DIRECT's, the GIF's credit).
            x.Mov32(RDX, RBX, St.DeferredInputCount);
            x.Sub32(RDX, RBX, St.DeferredInputRead);
            x.Shr32Imm(RDX, 2);
            x.Cmp32(RDX, RBX, sDirectQwc);
            int q1 = x.JbeRel32Placeholder();
            x.Mov32(RDX, RBX, sDirectQwc);
            x.PatchRel32(q1, x.Position);
            x.Cmp32RegReg(RDX, RAX);
            int q2 = x.JbeRel32Placeholder();
            x.MovReg32Reg32(RDX, RAX);
            x.PatchRel32(q2, x.Position);
            x.Test32RegReg(RDX, RDX);
            int noBulk = x.JzRel32Placeholder();
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Lea64(RCX, RBX, DeferredWordsOffset);
            x.Lea64BaseIndexScale4(RCX, RCX, RAX);
            x.Mov32(R8, RBX, sDirectHl);
            x.Or32Imm(R8, 2);
            CallGif(7);                                              // Path2Write, ring only
            x.Test32RegReg(RAX, RAX);
            int bulkNone = x.JleRel32Placeholder();
            x.Mov64(RCX, RBX, sDirectQwords);
            x.Add64RegReg(RCX, RAX);
            x.MovMem64(RBX, sDirectQwords, RCX);
            x.Mov32(R9, RBX, sDirectQwc);
            x.Sub32RegReg(R9, RAX);
            x.MovMem32(RBX, sDirectQwc, R9);
            x.Shl32Imm(RAX, 2);
            x.Add32(RAX, RBX, St.DeferredInputRead);
            x.MovMem32(RBX, St.DeferredInputRead, RAX);
            x.MovReg32Reg32(RCX, RAX);
            SlotBefore();
            DirectTail();
            // The staging qword: up to three words straight into DirectWords.
            x.PatchRel32(partial, x.Position);
            x.PatchRel32(noBulk, x.Position);
            x.PatchRel32(bulkNone, x.Position);
            x.Mov32(R9, RBX, sDirectCount);
            x.Cmp32Imm(R9, 3);
            int fourth = x.JgeRel32Placeholder();
            x.Mov32(RCX, RBX, St.DeferredInputRead);
            x.Mov32(R8, RBX, St.DeferredInputCount);
            int stage = x.Position;
            x.Mov32BaseIndexScale4Disp32(RDX, RBX, RCX, DeferredWordsOffset);
            x.MovMem32BaseIndexScale4Disp32(RBX, R9, St.DirectWords, RDX);
            x.Add32Imm(R9, 1);
            x.Add32Imm(RCX, 1);
            x.Cmp32Imm(R9, 3);
            int staged = x.JgeRel32Placeholder();
            x.Cmp32RegReg(RCX, R8);
            x.PatchRel32(x.JlRel32Placeholder(), stage);
            x.PatchRel32(staged, x.Position);
            x.MovMem32(RBX, sDirectCount, R9);
            x.MovMem32(RBX, St.DeferredInputRead, RCX);
            SlotBefore();
            Loop();
            // The fourth word: the staged qword to PATH2.
            x.PatchRel32(fourth, x.Position);
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Mov32BaseIndexScale4Disp32(RDX, RBX, RAX, DeferredWordsOffset);
            x.MovMem32(RBX, St.DirectWords + 12, RDX);
            x.Lea64(RCX, RBX, St.DirectWords);
            x.MovReg32Imm32(RDX, 1);
            x.Mov32(R8, RBX, sDirectHl);
            x.Or32Imm(R8, 2);
            CallGif(7);
            x.Test32RegReg(RAX, RAX);
            managed.Add(x.JleRel32Placeholder());                    // the ring full: managed
            x.Mov32(RCX, RBX, St.DeferredInputRead);
            x.Add32Imm(RCX, 1);
            x.MovMem32(RBX, St.DeferredInputRead, RCX);
            SlotBefore();
            x.MovMem32Imm32(RBX, sDirectCount, 0);
            x.Mov64(RCX, RBX, sDirectQwords);
            x.Add64Imm(RCX, 1);
            x.MovMem64(RBX, sDirectQwords, RCX);
            x.Mov32(R9, RBX, sDirectQwc);
            x.Test32RegReg(R9, R9);
            int qwcZero = x.JzRel32Placeholder();
            x.Sub32Imm(R9, 1);
            x.MovMem32(RBX, sDirectQwc, R9);
            x.PatchRel32(qwcZero, x.Position);
            DirectTail();
            // ShouldPauseDirectForGif: VIF1 waits on the GIF, its DMA held; the pass ends.
            x.PatchRel32(pause, x.Position);
            x.MovMem32Imm32(RBX, sDirectGifWait, 1);
            x.MovMem32Imm32(RBX, sGifWait, 1);
            x.MovMem32Imm32(RBX, St.DmaCompletionPendingFlag, 1);
            x.MovMem32Imm32(RBX, sSourcePause, 1);
            x.MovMem32Imm32(RBX, St.Vps, (int)VpsWait);
            commit();
            paused.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notDirect, x.Position);
        }
    }
}
