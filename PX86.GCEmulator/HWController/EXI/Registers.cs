namespace PX86.GCEmulator.HWController
{
    public static partial class EXI
    {
        // Three channels, five 32-bit registers each, at physical 0x0C006800.
        public const int BASE = 0x6800 / 4;
        public const int CSR = 0, DMA_ADDRESS = 1, DMA_LENGTH = 2, CONTROL = 3, DATA = 4;
    }
}
