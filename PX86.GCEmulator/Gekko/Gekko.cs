using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko : IDisposable
    {
        public const int UnknownInstruction = -1;
        public const int HardwareUnavailable = -2;
        public const int HardwarePending = -3;

        public readonly TLB tlb;
        public bool InterruptPending
        {
            get => runState != null && runState->JitInterruptPending;
            set
            {
                if (runState == null) return;
                runState->JitInterruptPending = value;
                // Raised while compiled code runs (an MMIO callback): the next
                // deadline compare leaves the path for the dispatcher (see
                // JITx86_Gekko.PublishTimeDeadline). Between slices the chain
                // entry computes the deadline afresh.
                if (value && (*MSR & 0x8000) != 0) runState->SliceEnd = 0;
            }
        }
        public string LastError = string.Empty;

        public Gekko()
        {
            tlb = new TLB(this);
        }

        public void Setx86Limit(int limit) => JITx86_Gekko.DefaultLinearScanLimit = limit;

        // Set by InitializeX86Chain. The caller enters native x86-64 directly.
        public delegate* unmanaged<long, long> RunX86Chain;

        public void Dispose()
        {
            JITx86_Gekko.DisposeChain();
            tlb.Dispose();
            if (ramInstructionPin.IsAllocated) ramInstructionPin.Free();
            if (romInstructionPin.IsAllocated) romInstructionPin.Free();
            if (lockedInstructionPin.IsAllocated) lockedInstructionPin.Free();
            if (ramExecutionPin.IsAllocated) ramExecutionPin.Free();
            if (romExecutionPin.IsAllocated) romExecutionPin.Free();
            if (lockedExecutionPin.IsAllocated) lockedExecutionPin.Free();
            selectedCodePointer = null;
            selectedInstructionPointer = null;
            selectedExecutionPointer = null;
            if (registerPin.IsAllocated)
                registerPin.Free();
            if (statePin.IsAllocated)
                statePin.Free();

            GPr = null;
            FPr = null;
            SPr = null;
            SR = null;
            CR = null;
            MSR = null;
            FPSCR = null;
            runState = null;
        }
    }
}
