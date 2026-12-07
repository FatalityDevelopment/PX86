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

        // Dmac.ResumeVif(1) for a transfer refused inside the pass: ResumeChannel(1)'s tests
        // (any of them failing, it returns having done nothing), the emitted walk it would call,
        // and -- for the walk's usual answer, 1 -- RecordVifGifAllAtOnceTransferBytes. Any other
        // answer finishes in managed code exactly as ResumeChannel goes on (its bus-error
        // catch included); a DMA trace or watch, or a walk not built, takes the managed resume.
        private static void EmitVif1Resume(X64Emitter x, System.Action<nint> managed)
        {
            nint mfifoWalk = (nint)Dmac.Vif1WalkX86, chainWalk = (nint)Dmac.Vif1ChainWalkX86;
            if (mfifoWalk == 0 || chainWalk == 0)
            {
                x.MovReg32Imm32(RCX, 6);
                managed(Vif.NativeVif1QueueResumeEntry);
                return;
            }
            int directCount = Off(nameof(VifRuntimeState.DirectQwordCount));
            var nothing = new List<int>();
            x.MovReg64Imm64(R8, (long)Dmac.Native);
            x.Mov32(RAX, R8, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Dmac.DmacRuntimeState>(nameof(Dmac.DmacRuntimeState.Enable)));
            x.Test32Imm(RAX, 0x10000);
            nothing.Add(x.JnzRel32Placeholder());                        // DMA suspended
            x.MovReg64Imm64(R9, (long)SprKickX86.HwRegsAddress);
            x.Mov32(RAX, R9, 0xE000);
            x.Test32Imm(RAX, 1);
            nothing.Add(x.JzRel32Placeholder());                         // DMAC disabled
            x.Mov64(RDX, R8, 8);                                         // Active[1]
            x.Test64RegReg(RDX, RDX);
            nothing.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(RDX, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Dmac.DmaRequestNative>(nameof(Dmac.DmaRequestNative.CompletionScheduled)), 0);
            nothing.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RDX, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Dmac.DmaRequestNative>(nameof(Dmac.DmaRequestNative.HandlerExecuting)), 0);
            nothing.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R9, 0x9000);                                    // D1_CHCR
            x.Test32Imm(RAX, 0x100);
            nothing.Add(x.JzRel32Placeholder());
            x.MovReg64Imm64(RAX, (long)DmaTrace.NativeActive);
            x.CmpMem32Imm8(RAX, 0, 0);
            int traced = x.JnzRel32Placeholder();
            // The MFIFO drain's walk or the source chain's.
            x.MovReg64Imm64(RAX, chainWalk);
            x.MovReg64Imm64(RCX, mfifoWalk);
            x.CmpMem32Imm8(R8, (int)System.Runtime.InteropServices.Marshal.OffsetOf<Dmac.DmacRuntimeState>(nameof(Dmac.DmacRuntimeState.MfifoDrainChannel)), 1);
            x.Cmove64RegReg(RAX, RCX);
            x.Mov64(RSI, RBX, directCount);                              // VIF1's DIRECT qwords before
            x.MovMem32Imm32(R13, 20, 0);
            x.CallReg(RAX);
            x.MovMem32Imm32(R13, 20, 1);
            x.Cmp32Imm(RAX, 1);
            int rest = x.JnzRel32Placeholder();
            // RecordVifGifAllAtOnceTransferBytes((after - before) * 16).
            int stat(string f) => (int)System.Runtime.InteropServices.Marshal.OffsetOf<Dmac.DmacRuntimeState>(f);
            x.Mov64(RCX, RBX, directCount);
            x.Sub64RegReg(RCX, RSI);
            x.Shl64Imm(RCX, 4);
            x.MovReg64Imm64(R8, (long)Dmac.Native);
            x.Cmp64(RCX, R8, stat(nameof(Dmac.DmacRuntimeState.MaxVifGifAllAtOnceBytes)));
            int notLarger = x.JbeRel32Placeholder();
            x.MovMem64(R8, stat(nameof(Dmac.DmacRuntimeState.MaxVifGifAllAtOnceBytes)), RCX);
            x.PatchRel32(notLarger, x.Position);
            x.Cmp64Imm(RCX, (int)Dmac.VifGifOd1Bytes);
            int notOd1 = x.JbRel32Placeholder();
            x.AddMem64Imm8(R8, stat(nameof(Dmac.DmacRuntimeState.VifGifOd1Count)), 1);
            x.AddMem64Imm8(R8, stat(nameof(Dmac.DmacRuntimeState.VifGifOverBudgetCount)), 1);
            nothing.Add(x.JmpRel32Placeholder());
            x.PatchRel32(notOd1, x.Position);
            x.Cmp64Imm(RCX, (int)Dmac.VifGifOd2Bytes);
            nothing.Add(x.JbRel32Placeholder());
            x.AddMem64Imm8(R8, stat(nameof(Dmac.DmacRuntimeState.VifGifOd2Count)), 1);
            x.AddMem64Imm8(R8, stat(nameof(Dmac.DmacRuntimeState.VifGifOverBudgetCount)), 1);
            nothing.Add(x.JmpRel32Placeholder());
            // Any other answer: the rest of ResumeChannel.
            x.PatchRel32(rest, x.Position);
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg64Reg64(RDX, RSI);
            managed(Dmac.NativeVif1ResumeAfterWalkEntry);
            nothing.Add(x.JmpRel32Placeholder());
            x.PatchRel32(traced, x.Position);
            x.MovReg32Imm32(RCX, 6);
            managed(Vif.NativeVif1QueueResumeEntry);
            foreach (int j in nothing) x.PatchRel32(j, x.Position);
        }

        internal static nint BuildCheckQueue(VifRuntimeState* state, nint parser, nint retryHeld)
        {
            X64Emitter x = new X64Emitter();
            long sched = (long)Vif.SchedulerNative;
            long vu1Run = (long)VuSyncContext.Vu1Run;
            long commit = unitCommit[1];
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

            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.Add64Imm(X64Reg.RSP, -QueueFrame);
            x.MovReg64Reg64(RBP, X64Reg.RSP);
            x.MovReg64Imm64(RBX, stateBase);
            x.MovReg64Imm64(R13, sched);
            // VU1 on its thread: IsVuMicroRunning reads the worker, the managed pass runs.
            x.CmpMem32Imm8(R13, 12, 0);
            int declined = x.JnzRel32Placeholder();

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

            // ---- CheckQueueCore(completeDma: true) ----
            x.MovReg64Imm64(RAX, vu1Run);
            x.Mov32(RAX, RAX, VuRunningOffset);
            x.MovMem32(RBX, St.VuExecuting, RAX);
            x.MovMem32Imm32(RBX, St.DeferredResumeScheduled, 0);
            x.CmpMem32Imm8(RBX, St.MicroLaunchJustStarted, 0);
            int noYield = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, St.MicroLaunchJustStarted, 0);
            x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 0);
            VpsAfter(countRetained: true);
            Commit();
            coreDone.Add(x.JmpRel32Placeholder());
            x.PatchRel32(noYield, x.Position);
            // The held synchronised command, retried once VU1 has stopped.
            x.CmpMem32Imm8(RBX, St.WaitingExecCommandValid, 0);
            int noHeld = x.JzRel32Placeholder();
            x.CmpMem32Imm8(RBX, St.VuExecuting, 0);
            int vuStopped = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, St.DeferredWaitForVu, 1);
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
            Managed(Vif.NativeVif1ProcessCommandEntry);
            x.PatchRel32(retried, x.Position);
            SynchronizedEnd(launchCountsRetained: false);
            x.PatchRel32(noHeld, x.Position);
            // A queued start: the rest of the pass in managed code.
            x.CmpMem32Imm8(RBX, St.VuExecuting, 0);
            int vuBusy = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(RBX, St.QueuedVuCount, 0);
            restManaged.Add(x.JnzRel32Placeholder());
            x.PatchRel32(vuBusy, x.Position);

            // ---- the retained words ----
            int loop = x.Position;
            x.Mov32(RAX, RBX, St.DeferredInputRead);
            x.Cmp32(RAX, RBX, St.DeferredInputCount);
            int loopEnd = x.JgeRel32Placeholder();
            // An open command (DIRECT/UNPACK payload, STROW...), a stall or a pending interrupt.
            x.Mov32(RCX, RBX, St.StalledStop);
            x.Or32(RCX, RBX, St.StalledForceBreak);
            x.Or32(RCX, RBX, St.StalledInterrupt);
            x.Or32(RCX, RBX, St.PendingInterruptStall);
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
            Managed(Vif.NativeVif1ProcessWordEntry);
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
            x.Xor32RegReg(RCX, RCX);
            Managed(Vif.NativeVif1LatchPendingInterruptEntry);
            x.PatchRel32(noLatch, x.Position);
            x.PatchRel32(noLatch2, x.Position);
            VpsAfter(countRetained: false);
            Commit();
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
            Managed(Vif.NativeVif1CompleteDmaEntry);
            coreDone.Add(x.JmpRel32Placeholder());

            // The rest of CheckQueueCore in managed code (its prologue repeats what is done).
            foreach (int j in restManaged) x.PatchRel32(j, x.Position);
            Managed(Vif.NativeVif1CheckQueueCoreEntry);

            // ---- CheckQueue's tail ----
            foreach (int j in coreDone) x.PatchRel32(j, x.Position);
            x.Mov32(RAX, RBP, C_Outer);
            x.MovMem32(RBX, sQueueProcessing, RAX);
            x.Cmp32Imm(RAX, 0);
            int nested = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(RBX, sRefused, 0);
            int notRefused = x.JzRel32Placeholder();
            x.MovMem32Imm32(RBX, sRefused, 0);
            EmitVif1Resume(x, Managed);
            x.PatchRel32(nested, x.Position);
            x.PatchRel32(notRefused, x.Position);
            x.Mov32(RAX, RBP, C_Allow);
            x.MovMem32(R13, 20, RAX);
            x.PatchRel32(idle, x.Position);
            x.MovReg32Imm32(RAX, 1);
            int epilogue = x.JmpRel32Placeholder();
            x.PatchRel32(declined, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.PatchRel32(epilogue, x.Position);
            x.Add64Imm(X64Reg.RSP, QueueFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            System.IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "VIF1 CheckQueue", new[] { "check queue" }, new[] { 0 });
            return code;
        }
    }
}
