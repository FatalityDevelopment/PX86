namespace PX86.GCEmulator.HWController
{
    public static partial class DI
    {
        // Word indices in RAM.HW_REGS; physical base 0x0C006000.
        public const int STATUS = 0x6000 / 4;
        public const int COVER = 0x6004 / 4;
        public const int COMMAND0 = 0x6008 / 4;
        public const int COMMAND1 = 0x600C / 4;
        public const int COMMAND2 = 0x6010 / 4;
        public const int DMA_ADDRESS = 0x6014 / 4;
        public const int DMA_LENGTH = 0x6018 / 4;
        public const int CONTROL = 0x601C / 4;
        public const int IMMEDIATE = 0x6020 / 4;
        public const int CONFIG = 0x6024 / 4;
    }
}
