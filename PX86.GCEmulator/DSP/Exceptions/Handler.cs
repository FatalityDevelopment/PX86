using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP
    {
        public int ProcessException(int vector)
        {
            if (RAM.DSP_STACK_DEPTH[0] == 8 || RAM.DSP_STACK_DEPTH[1] == 4)
            {
                LastError = "DSP exception stack overflow.";
                return StackFault;
            }

            RAM.DSP_STACKS[RAM.DSP_STACK_DEPTH[0]++] = R[12];
            RAM.DSP_STACKS[8 + RAM.DSP_STACK_DEPTH[1]++] = R[13];
            R[12] = unchecked((ushort)(runState->BaseAddress + runState->GlobalIndex));
            R[13] = R[SR];
            if (vector == EXC_External)
            {
                R[SR] &= 0xF7FF;
                RAM.HW_REGS[HWController.DSPInterface.CONTROL] &= ~2u;
            }
            else
            {
                R[SR] &= 0xFDFF;
                runState->PendingExceptions &= ~(1u << (vector / 2));
            }
            SetExecutionAddress((ushort)vector);
            return 0;
        }
    }
}
