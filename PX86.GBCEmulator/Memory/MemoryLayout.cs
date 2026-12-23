namespace PX86.GBCEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int WRAM = 0;
        public const int VRAM = (WRAM + RAM.SIZE_WRAM + 63) & ~63;
        public const int OAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int HRAM = (OAM + RAM.SIZE_OAM + 63) & ~63;
        public const int Palette = (HRAM + RAM.SIZE_HRAM + 63) & ~63;
        public const int ICACHE = (Palette + RAM.SIZE_Palette + 63) & ~63;

        public const int ICACHE_ENTRIES = 0x8000 + 0x7F;
        // Debugger breakpoints: one entry per executable byte of the ROM, save RAM, work RAM and HRAM.
        public const int BREAKPOINT_ROM = 0, BREAKPOINT_SAVE = BREAKPOINT_ROM + 0x800000, BREAKPOINT_WRAM = BREAKPOINT_SAVE + 0x20000;
        public const int BREAKPOINT_HRAM = BREAKPOINT_WRAM + RAM.SIZE_WRAM, BREAKPOINT_ENTRIES = BREAKPOINT_HRAM + 0x80;
        public static readonly int BREAKPOINTS = (ICACHE + ICACHE_ENTRIES * sizeof(SM83.ICacheEntry) + 63) & ~63;
        public static readonly nuint TOTAL = (nuint)(BREAKPOINTS + BREAKPOINT_ENTRIES * sizeof(BreakpointEntry));
    }
}
