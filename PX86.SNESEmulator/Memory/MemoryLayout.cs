namespace PX86.SNESEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int WRAM = 0;
        public const int ARAM = (WRAM + RAM.SIZE_WRAM + 63) & ~63;
        public const int VRAM = (ARAM + RAM.SIZE_ARAM + 63) & ~63;
        public const int CGRAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int OAM = (CGRAM + RAM.SIZE_CGRAM + 63) & ~63;

        public static readonly int SCPU_ICACHE = (OAM + RAM.SIZE_OAM + 63) & ~63;
        public static readonly int SMP_ICACHE = (SCPU_ICACHE + RAM.SIZE_WRAM * sizeof(W65C816.ICacheEntry) + 63) & ~63;
        public static readonly int GSU_ICACHE = (SMP_ICACHE + RAM.SIZE_ARAM * sizeof(SPC700.ICacheEntry) + 63) & ~63;

        // Debugger breakpoints: one entry per executable byte. S-CPU: cartridge ROM, WRAM, SRAM;
        // SMP: ARAM, then the IPL ROM; GSU: the cartridge ROM and RAM it executes from.
        public const int BREAKPOINT_ROM = 0, BREAKPOINT_WRAM = BREAKPOINT_ROM + 0x600000, BREAKPOINT_SRAM = BREAKPOINT_WRAM + RAM.SIZE_WRAM;
        public const int BREAKPOINT_ARAM = BREAKPOINT_SRAM + 0x80000, BREAKPOINT_IPL = BREAKPOINT_ARAM + RAM.SIZE_ARAM;
        public const int BREAKPOINT_GSU_ROM = BREAKPOINT_IPL + 0x40, BREAKPOINT_GSU_SRAM = BREAKPOINT_GSU_ROM + 0x600000;
        public const int BREAKPOINT_ENTRIES = BREAKPOINT_GSU_SRAM + 0x80000;
        public static readonly int BREAKPOINTS = (GSU_ICACHE + 0x20000 * sizeof(PX86.GSU.ICacheEntry) + 63) & ~63;
        public static readonly nuint TOTAL = (nuint)(BREAKPOINTS + BREAKPOINT_ENTRIES * sizeof(BreakpointEntry));
    }
}
