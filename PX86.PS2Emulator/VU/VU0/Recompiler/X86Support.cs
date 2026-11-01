using PX86;
using System;

namespace PX86.PS2Emulator.VU.VU0
{
    public unsafe partial class VU0
    {
        /// <summary>
        /// Raises the VU0 interrupt a T or D bit asked for. The chain has already
        /// stopped the program; this is the INTC side of it.
        /// </summary>
        internal void RaiseNativeInterrupt()
        {
            if (runState->TBitPending != 0)
            {
                runState->TBitPending = 0;
                System.Threading.Interlocked.Or(ref v0registers->VPU_STAT, 0x04u);
            }
            if (runState->DBitPending != 0)
            {
                runState->DBitPending = 0;
                System.Threading.Interlocked.Or(ref v0registers->VPU_STAT, 0x02u);
            }
            HWController.Intc.SetInterrupt(HWController.Intc.IRQ.VU0);
            FinishNativeProgram();
        }

        /// <summary>
        /// Completes an E-bit stop the chain detected, matching the interpreter's own
        /// end-of-program cleanup exactly. The chain has already cleared Running;
        /// everything here is state outside the VU core.
        /// </summary>
        internal void FinishNativeProgram()
        {
            FlushMicroPipelines();

            Running = false;
            System.Threading.Interlocked.And(ref v0registers->VPU_STAT, ~0x1u);

            HWController.Vif.NotifyVuMicroStopped(0);

            EBitPending = false;
            TBitPending = false;
            DBitPending = false;

            if (BranchPending)
                Position = (int)BranchTarget;
            BranchPending = false;
            BranchTarget = 0;
            DelayBranchPending = false;
            DelayBranchTarget = 0;
            BranchDelaySlotActive = false;
            BranchDelaySlotTarget = 0;

            // A stopped VU owes the EE nothing; the unrun remainder of this budget is
            // not a debt the next program inherits.
            runState->Count = Cpu.CPr[9];
        }
    }
}
