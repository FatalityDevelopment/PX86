namespace PX86.NESEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int WRAM = 0;
        public const int VRAM = (WRAM + RAM.SIZE_WRAM + 63) & ~63;
        public const int OAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int Palette = (OAM + RAM.SIZE_OAM + 63) & ~63;
        public const int ICACHE = (Palette + RAM.SIZE_Palette + 63) & ~63;

        public const int ICACHE_ENTRIES = 0x800 + 0x2000;
        // Debugger breakpoints: one entry per executable byte of work RAM, PRG-RAM and PRG-ROM.
        public const int BREAKPOINT_WRAM = 0, BREAKPOINT_PRG_RAM = 0x800, BREAKPOINT_PRG_ROM = BREAKPOINT_PRG_RAM + 0x20000;
        public const int BREAKPOINT_ENTRIES = BREAKPOINT_PRG_ROM + 0x100000;
        public static readonly int BREAKPOINTS = (ICACHE + ICACHE_ENTRIES * sizeof(M6502.ICacheEntry) + 63) & ~63;
        public static readonly nuint TOTAL = (nuint)(BREAKPOINTS + BREAKPOINT_ENTRIES * sizeof(BreakpointEntry));
    }
}
