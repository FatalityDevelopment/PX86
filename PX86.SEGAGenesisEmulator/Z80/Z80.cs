using System.Runtime.InteropServices;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.Z80
{
    public unsafe partial class Z80 : IDisposable
    {
        public const int AF = 0, BC = 1, DE = 2, HL = 3;
        public const int AF2 = 4, BC2 = 5, DE2 = 6, HL2 = 7;
        public const int IX = 8, IY = 9, SP = 10, PC = 11, IR = 12;
        public const byte FLAG_S = 0x80, FLAG_Z = 0x40, FLAG_Y = 0x20, FLAG_H = 0x10;
        public const byte FLAG_X = 8, FLAG_PV = 4, FLAG_N = 2, FLAG_C = 1;

        public readonly TLB tlb = new(1);
        private GCHandle registerPin;
        public Register* GPr;
        public RuntimeState* runState;
        public uint Position
        {
            get => runState->Address;
            set
            {
                runState->Address = value;
                GPr[PC].u16 = (ushort)value;
            }
        }
        internal HWController.VDP vdp = null!;
        internal HWController.CPUIO cpuio = null!;
        internal long synchronizedCount;
        internal long SliceCycles;
        private int instructionClocks;
        public int InterruptDelay;
        public byte* IFF1;
        public byte* IFF2;
        public byte* IM;
        public bool Halted;
        public string LastError = string.Empty;

        public void Dispose()
        {
            tlb.Dispose();
            NativeMemory.Free(runState);
            runState = null;
            if (registerPin.IsAllocated)
                registerPin.Free();
            GPr = null;
            IFF1 = null;
            IFF2 = null;
            IM = null;
        }
    }
}
