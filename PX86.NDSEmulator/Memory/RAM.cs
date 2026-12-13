namespace PX86.NDSEmulator.Memory
{
    public static class RAM
    {
        public const int SIZE_MAIN_RAM = 0x400000;
        public const int SIZE_SHARED_WRAM = 0x8000;
        public const int SIZE_ARM7_WRAM = 0x10000;
        public const int SIZE_ARM9_BIOS = 0x1000;
        public const int SIZE_ARM7_BIOS = 0x4000;

        // 02000000h - 023FFFFFh; shared by both processors.
        public static readonly byte[] MainRAM = new byte[SIZE_MAIN_RAM];
        // 03000000h - 03007FFFh; bank allocation controlled by WRAMCNT.
        public static readonly byte[] SharedWRAM = new byte[SIZE_SHARED_WRAM];
        // 03800000h - 0380FFFFh; ARM7 private work RAM.
        public static readonly byte[] ARM7_WRAM = new byte[SIZE_ARM7_WRAM];
        public static readonly byte[] ARM9_BIOS = new byte[SIZE_ARM9_BIOS];
        public static readonly byte[] ARM7_BIOS = new byte[SIZE_ARM7_BIOS];

        public static readonly byte[] WifiRAM = new byte[0x2000];

        public static readonly byte[] VRAM = new byte[0xA4000];
        public static readonly byte[] Palette = new byte[0x800];
        public static readonly byte[] OAM = new byte[0x800];

        public const int SIZE_ITCM = 0x8000;
        public const int SIZE_DTCM = 0x4000;
        public static readonly byte[] ITCM = new byte[SIZE_ITCM];
        public static readonly byte[] DTCM = new byte[SIZE_DTCM];

        public const int SIZE_ARM9_HW_REGS = 0x2000;
        public const int SIZE_ARM7_HW_REGS = 0x1000;
        public static readonly byte[] ARM9_HW_REGS = new byte[SIZE_ARM9_HW_REGS];
        public static readonly byte[] ARM7_HW_REGS = new byte[SIZE_ARM7_HW_REGS];

        public static readonly byte[] ARM9_REGISTERS = new byte[0x200];
        public static readonly byte[] ARM7_REGISTERS = new byte[0x200];
    }
}
