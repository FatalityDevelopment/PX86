using PX86;
using PX86.PS2Emulator.HWController;
using System;

namespace PX86.PS2Emulator.VU.VU1
{
    public unsafe partial class VU1
    {
        /// <summary>
        /// The GIF side of an XGKICK, which is the one part of it that is not the VU.
        /// Either the chain has just executed an XGKICK and needs the transfer armed,
        /// or a cycle paid for another qword of one already in flight. Both are the
        /// interpreter's own per-cycle sequence, so the pacing is identical: false
        /// means the GIF would not take it, which is where the interpreter breaks out
        /// of its run loop.
        /// </summary>
        internal bool DrainNativeXgkick()
        {
            if (runState->XgkickRequestPending != 0)
            {
                runState->XgkickRequestPending = 0;
                QueueXgkick(runState->XgkickRequestAddress);
                // The per-cycle routine skipped this cycle's credit because nothing
                // was armed when it ran. The interpreter arms inside the cycle and
                // pays for it at the end of the same one, so pay it here.
                runState->XgkickCycleCredit++;
            }

            runState->XgkickDrainDue = 0;
            return TransferXgkick(false);
        }

        /// <summary>
        /// Arms the transfer an XGKICK pair recorded, which is the GIF flush of any
        /// transfer the new one supersedes. The emitted drain walks the qwords.
        /// </summary>
        internal void ArmNativeXgkick()
        {
            runState->XgkickRequestPending = 0;
            QueueXgkick(runState->XgkickRequestAddress);
            // The per-cycle routine skipped this cycle's credit because nothing was
            // armed when it ran. The interpreter arms inside the cycle and pays for
            // it at the end of the same one, so pay it here.
            runState->XgkickCycleCredit++;
        }

        /// <summary>
        /// Publishes the GIF's emitted PATH1 admission entry into the runtime state,
        /// which is what the emitted drain calls through. Called from both sides so
        /// neither has to be constructed before the other.
        /// </summary>
        internal void PublishGifNativeEntries(Gif gif)
        {
            if (runState == null || gif == null)
                return;
            runState->GifCanAcceptPath1 = (ulong)gif.CanAcceptPath1X86;
            // The publish reads the transfer's end and count flags from this state.
            gif.runState->Vu1State = (ulong)runState;
            VU1_JITx86.XgkickNativeCells[0] = (long)gif.runState;
            VU1_JITx86.InstallXgkickPublish((long)gif.PublishPath1X86);
        }

        /// <summary>
        /// Raises the VU1 interrupt a T or D bit asked for. The chain has already
        /// stopped the program; this is the INTC side of it.
        /// </summary>
        internal void RaiseNativeInterrupt()
        {
            if (OnVuWorkerThread)
            {
                FinishNativeProgram();
                return;
            }
            if (runState->TBitPending != 0)
            {
                runState->TBitPending = 0;
                VpuStat |= 0x0400u;
            }
            if (runState->DBitPending != 0)
            {
                runState->DBitPending = 0;
                VpuStat |= 0x0200u;
            }
            HWController.Intc.SetInterrupt(HWController.Intc.IRQ.VU1);
            FinishNativeProgram();
        }

        /// <summary>
        /// Completes an E-bit stop the chain detected. The chain has already cleared
        /// Running; everything here is state outside the VU core -- the pipelines,
        /// VPU_STAT and VIF's view of the program.
        /// </summary>
        // When the last program stopped, on VU1's own clock (inline chains only); see
        // FinishNativeProgram and Vif ExecuteQueuedVu.
        internal uint StopCount { get => runState->StopCount; set => runState->StopCount = value; }
        internal bool StopCountValid { get => runState->StopCountValid != 0; set => runState->StopCountValid = value ? 1 : 0; }

        internal void FinishNativeProgram()
        {
            // The interpreter's stop clears the three deferred bits before it does
            // anything else. Without this, EndsAfterPair stays set past the stop, and
            // ResumeMicro deliberately does NOT clear it -- so the next MSCNT
            // continuation retires one pair and stops again, forever.
            EBitPending = false;
            if (!OnVuWorkerThread)
            {
                TBitPending = false;
                DBitPending = false;
                // The cycle the program stopped at, on VU1's own clock: the chain
                // published what this invocation ran up to the stop, and Count is still
                // where the invocation started. VIF starts the program it had waiting on
                // this one from here (Vif ExecuteQueuedVu), not from the EE's COUNT.
                StopCount = unchecked(runState->Count + runState->CyclesRan);
                StopCountValid = true;
            }
            runState->Count = Cpu.CPr[9];

            if (xgkickEnabled)
                TransferXgkick(true);
            runState->XgkickDrainDue = 0;

            FlushMicroPipelines();

            Running = false;
            VpuStat &= ~0x0100u;

            if (PX86.PS2Emulator.VU.VU0.VU0.instance != null)
                System.Threading.Interlocked.And(ref PX86.PS2Emulator.VU.VU0.VU0.instance.v0registers->VPU_STAT, ~0x100u);

            // Reopening VIF's gate commits the whole VIF register file into HW_REGS,
            // which the EE writes too -- so on the worker's thread it is recorded and the
            // EE performs it from its next sync instead. Everything above this line is
            // VU1's own state and stays here.
            if (OnVuWorkerThread)
            {
                return;
            }

            HWController.Vif.NotifyVuMicroStopped(1);
        }
    }
}
