namespace PX86.SNESEmulator.HWController
{
    public sealed partial class APUPorts
    {
        // CPU-to-APU and APU-to-CPU registers are independent 8-bit latches.
        public readonly byte[] CPUToAPU = new byte[4];
        public readonly byte[] APUToCPU = new byte[4];
        public readonly byte[] DSPRegisters = new byte[128];
        public byte DSPAddress;
    }
}
