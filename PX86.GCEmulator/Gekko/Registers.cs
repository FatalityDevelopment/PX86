using System.Runtime.InteropServices;

namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        //=============================================================== Special Registers
        public const int XER = 1, LR = 8, CTR = 9;
        public const int DSISR = 18, DAR = 19, DEC = 22;
        public const int SDR1 = 25, SRR0 = 26, SRR1 = 27;
        public const uint XER_CA = 0x20000000;
        public const uint XER_OV = 0x40000000;
        public const uint XER_SO = 0x80000000;

        //=============================================================== Register Views
        // Every pointer below addresses CPU_REGISTERS_GEKKO. There are no
        // separate allocations or copies of the architectural register banks.
        public Register32* GPr;
        public FloatingRegister* FPr;
        public uint* SPr;
        public uint* SR;
        public uint* CR;
        public uint* MSR;
        public uint* FPSCR;
        private GCHandle registerPin;

        //=============================================================== Execution State
        // Host bookkeeping, pinned for the same pointer-based access as registers.
        private readonly RuntimeState[] state = new RuntimeState[1];
        private GCHandle statePin;
        public RuntimeState* runState;

        public uint[] execRAM = null!;
    }
}
