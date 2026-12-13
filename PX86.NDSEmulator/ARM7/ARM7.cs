using System.Runtime.InteropServices;
using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.ARM7
{
    public unsafe partial class ARM7 : IDisposable
    {
        public const int SP = 13, LR = 14, PC = 15, DATA = 16, TMP = 17, DMA = 18;
        public const uint N = 0x80000000, Z = 0x40000000, C = 0x20000000, V = 0x10000000;
        public const uint I = 0x80, F = 0x40, T = 0x20;
        public readonly TLB tlb = new TLB(1);
        private GCHandle registerPin;
        private uint* banked;
        internal uint* SPSR;
        public Register* GPr;
        public uint* CPSR;
        public RuntimeState* runState;
        public uint Position { get => runState->Address; set => runState->Address = value; }
        public readonly HWController.CPUIO cpuio = new();
        public HWController.Timers timers = null!;
        public HWController.DMAC dmac = null!;
        public readonly HWController.RTC rtc = new();
        public HWController.Wifi wifi = null!;
        public HWController.SPU spu = null!;
        public bool Halted;
        public string LastError = string.Empty;

        public void Dispose()
        {
            tlb.Dispose();
            if (registerPin.IsAllocated) registerPin.Free();
            NativeMemory.Free(runState);
            runState = null;
            GPr = null;
            CPSR = banked = SPSR = null;
        }
    }
}
