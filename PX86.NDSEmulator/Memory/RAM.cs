namespace PX86.NDSEmulator.Memory
{
    public static unsafe class RAM
    {
        public const int SIZE_MAIN_RAM = 0x400000;
        public const int SIZE_SHARED_WRAM = 0x8000;
        public const int SIZE_ARM7_WRAM = 0x10000;
        public const int SIZE_ARM9_BIOS = 0x1000;
        public const int SIZE_ARM7_BIOS = 0x4000;

        // 02000000h - 023FFFFFh; shared by both processors.
        public static readonly byte* MainRAM = UnifiedMemory.Base + MemoryLayout.MainRAM;
        // 03000000h - 03007FFFh; bank allocation controlled by WRAMCNT.
        public static readonly byte* SharedWRAM = UnifiedMemory.Base + MemoryLayout.SharedWRAM;
        // 03800000h - 0380FFFFh; ARM7 private work RAM.
        public static readonly byte* ARM7_WRAM = UnifiedMemory.Base + MemoryLayout.ARM7_WRAM;
        public static readonly byte* ARM9_BIOS = UnifiedMemory.Base + MemoryLayout.ARM9_BIOS;
        public static readonly byte* ARM7_BIOS = UnifiedMemory.Base + MemoryLayout.ARM7_BIOS;

        public const int SIZE_WIFI_RAM = 0x2000;
        public static readonly byte* WifiRAM = UnifiedMemory.Base + MemoryLayout.WifiRAM;

        public const int SIZE_VRAM = 0xA4000;
        public static readonly byte* VRAM = UnifiedMemory.Base + MemoryLayout.VRAM;
        // VRAM banks C and D, the two the ARM7 can map (and execute from) at 06000000h.
        public const int ARM7_VRAM_OFFSET = 0x40000, SIZE_ARM7_VRAM = 0x40000;
        public const int SIZE_PALETTE = 0x800;
        public static readonly byte* Palette = UnifiedMemory.Base + MemoryLayout.Palette;
        public const int SIZE_OAM = 0x800;
        public static readonly byte* OAM = UnifiedMemory.Base + MemoryLayout.OAM;

        public const int SIZE_ITCM = 0x8000;
        public const int SIZE_DTCM = 0x4000;
        public static readonly byte* ITCM = UnifiedMemory.Base + MemoryLayout.ITCM;
        public static readonly byte* DTCM = UnifiedMemory.Base + MemoryLayout.DTCM;

        public const int SIZE_ARM9_HW_REGS = 0x2000;
        public const int SIZE_ARM7_HW_REGS = 0x1000;
        public static readonly byte* ARM9_HW_REGS = UnifiedMemory.Base + MemoryLayout.ARM9_HW_REGS;
        public static readonly byte* ARM7_HW_REGS = UnifiedMemory.Base + MemoryLayout.ARM7_HW_REGS;

        public static readonly byte[] ARM9_REGISTERS = new byte[0x200];
        public static readonly byte[] ARM7_REGISTERS = new byte[0x200];
    }
}
