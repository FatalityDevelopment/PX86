using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.DSP
{
    public unsafe partial class DSP : IDisposable
    {
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;
        public const int StackFault = -3;

        public readonly TLB tlb;
        public string LastError = string.Empty;
        private bool BranchTaken;

        // Branch and exception targets select an instruction backing once, not
        // for every instruction in the dispatch loop.
        public void SetExecutionAddress(ushort address)
        {
            ref TLB.MapEntry mapping = ref tlb.dspInstructionMapPointer[address >> 8];
            if (mapping.mem16 == null)
            {
                runState->BaseAddress = 0;
                runState->GlobalIndex = address;
                runState->BackingIndex = -1;
                return;
            }
            runState->BaseAddress = (ushort)mapping.vBase;
            runState->GlobalIndex = (ushort)(address - mapping.vBase);
            runState->BackingIndex = mapping.backingIndex;
        }

        private void Branch(ushort address)
        {
            SetExecutionAddress(address);
            BranchTaken = true;
        }

        public DSP(TLB memory)
        {
            tlb = memory;
            memory.dsp = this;
        }

        public void Dispose()
        {
            DisposeNativeChain();
            if (ramInstructionPin.IsAllocated) ramInstructionPin.Free();
            if (romInstructionPin.IsAllocated) romInstructionPin.Free();
            if (ramExecutionPin.IsAllocated) ramExecutionPin.Free();
            if (romExecutionPin.IsAllocated) romExecutionPin.Free();
            ramInstructions = romInstructions = null;
            ramExecutors = romExecutors = null;
            if (registerPin.IsAllocated)
                registerPin.Free();
            if (statePin.IsAllocated)
                statePin.Free();
            R = null;
            runState = null;
            if (tlb.dsp == this)
                tlb.dsp = null;
        }
    }
}
