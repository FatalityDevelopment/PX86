namespace PX86.GBAEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int EWRAM = 0;
        public const int IWRAM = (EWRAM + RAM.SIZE_EWRAM + 63) & ~63;
        public const int Palette = (IWRAM + RAM.SIZE_IWRAM + 63) & ~63;
        public const int VRAM = (Palette + RAM.SIZE_Palette + 63) & ~63;
        public const int OAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;

        public static readonly int ICACHE = (OAM + RAM.SIZE_OAM + 63) & ~63;

        // Debugger breakpoints: one entry per halfword of the BIOS, EWRAM, IWRAM and the cartridge ROM.
        public const int BREAKPOINT_BIOS = 0, BREAKPOINT_EWRAM = BREAKPOINT_BIOS + 0x4000 / 2, BREAKPOINT_IWRAM = BREAKPOINT_EWRAM + RAM.SIZE_EWRAM / 2;
        public const int BREAKPOINT_ROM = BREAKPOINT_IWRAM + RAM.SIZE_IWRAM / 2, BREAKPOINT_ENTRIES = BREAKPOINT_ROM + 0x2000000 / 2;
        public static readonly int BREAKPOINTS = (ICACHE + (int)CPU.CPU.CacheEntries * sizeof(ARM7TDMI.ICacheEntry) + 63) & ~63;
        public static readonly nuint TOTAL = (nuint)(BREAKPOINTS + BREAKPOINT_ENTRIES * sizeof(BreakpointEntry));
    }
}
