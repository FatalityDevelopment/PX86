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
            set { if (runState != null) runState->JitInterruptPending = value; }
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
