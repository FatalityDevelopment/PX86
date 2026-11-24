namespace PX86.GCEmulator.HWController
{
    public static partial class PE
    {
        // Word indices in RAM.HW_REGS. Physical 0x0C001000 / SDK 0xCC001000.
        // Each word contains two big-endian 16-bit ports; CONTROL and TOKEN
        // occupy the low halves at 0x100A and 0x100E respectively.
        public const int BASE = 0x1000 / 4;
        public const int CONTROL = 0x1008 / 4;
        public const int TOKEN = 0x100C / 4;
        public const int BBOX_X = 0x1010 / 4;
        public const int BBOX_Y = 0x1014 / 4;
    }
}
