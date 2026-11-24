namespace PX86.GCEmulator.HWController
{
    public static partial class VI
    {
        // Word indices into RAM.HW_REGS. The bus exposes 16-bit ports; each
        // numeric word stores the lower-addressed port in its upper half.
        public const int BASE = 0x2000 / 4;
        public const int VERTICAL = BASE;
        public const int HORIZONTAL0 = BASE + 1;
        public const int BLANK_ODD = BASE + 3;
        public const int BLANK_EVEN = BASE + 4;
        public const int XFB_TOP = BASE + 7;
        public const int XFB_BOTTOM = BASE + 9;
        public const int BEAM = BASE + 11;
        public const int INTERRUPT0 = BASE + 12;
        public const int PICTURE = BASE + 18;
        public const int CLOCK = BASE + 27;
        public const int WIDTH = BASE + 28;
    }
}
