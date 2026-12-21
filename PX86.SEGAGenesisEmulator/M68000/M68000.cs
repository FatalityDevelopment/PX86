using System.Runtime.InteropServices;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.M68000
{
    public unsafe partial class M68000 : IDisposable
    {
        public const int D0 = 0, D1 = 1, D2 = 2, D3 = 3;
        public const int D4 = 4, D5 = 5, D6 = 6, D7 = 7;
        public const int A0 = 8, A1 = 9, A2 = 10, A3 = 11;
        public const int A4 = 12, A5 = 13, A6 = 14, A7 = 15;
        public const int PC = 16, USP = 17, SSP = 18;
        public const ushort X = 0x10, N = 8, Z = 4, V = 2, C = 1;
        public const ushort S = 0x2000, T = 0x8000, I = 0x0700;

        public readonly TLB tlb = new(0);
        private GCHandle registerPin;
        public Register* GPr;
        public RuntimeState* runState;
        public uint Position
        {
            get => runState->Address;
            set
            {
                runState->Address = value;
                GPr[PC].u32 = value;
            }
        }
        internal HWController.VDP vdp = null!;
        public ushort* SR;
        internal long SliceCycles;
        internal long SliceOverrun;
        // Execution time of the instruction in progress, in 68000 clock periods.
        internal int Cycles;
        public bool Stopped;
        public string LastError = string.Empty;

        public void Dispose()
        {
            tlb.Dispose();
            NativeMemory.Free(runState);
            runState = null;
            if (registerPin.IsAllocated)
                registerPin.Free();
            GPr = null;
            SR = null;
        }
    }
}
