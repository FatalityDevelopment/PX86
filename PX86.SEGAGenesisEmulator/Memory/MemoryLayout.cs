namespace PX86.SEGAGenesisEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int MainRAM = 0;
        public const int Z80_RAM = (MainRAM + RAM.SIZE_MAIN_RAM + 63) & ~63;
        public const int VRAM = (Z80_RAM + RAM.SIZE_Z80_RAM + 63) & ~63;
        public const int CRAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int VSRAM = (CRAM + RAM.SIZE_CRAM + 63) & ~63;

        // Debugger breakpoints. 68000: one per halfword of the cartridge ROM (16 MiB) and main
        // RAM; Z80: one per byte of its RAM.
        public const int BREAKPOINT_ROM = 0, BREAKPOINT_MAIN_RAM = BREAKPOINT_ROM + 0x1000000 / 2;
        public const int BREAKPOINT_M68000_ENTRIES = BREAKPOINT_MAIN_RAM + RAM.SIZE_MAIN_RAM / 2;
        public const int M68000_BREAKPOINTS = (VSRAM + RAM.SIZE_VSRAM + 63) & ~63;
        public const int Z80_BREAKPOINTS = (M68000_BREAKPOINTS + BREAKPOINT_M68000_ENTRIES * 2 + 63) & ~63;
        public static readonly nuint TOTAL = (nuint)((Z80_BREAKPOINTS + RAM.SIZE_Z80_RAM * 2 + 63) & ~63);
    }
}
