namespace PX86.PS1Emulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int MainRAM = 0;
        public const int ROM0 = (MainRAM + (int)RAM.SIZE_RAM + 63) & ~63;
        public const int SCRATCHPAD = (ROM0 + (int)RAM.SIZE_ROM0 + 63) & ~63;
        public const int HW_REGS = (SCRATCHPAD + (int)RAM.SIZE_SCRATCHPAD + 63) & ~63;
        public const int SPU_RAM = (HW_REGS + (int)RAM.SIZE_HW_REGS + 63) & ~63;
        public const int CACHE_CONTROL = (SPU_RAM + (int)RAM.SIZE_SPU_RAM + 63) & ~63;

        // One decode entry and one handler per instruction word of main RAM and the BIOS.
        public const int ICACHE_ENTRIES = (int)(RAM.SIZE_RAM + RAM.SIZE_ROM0) / 4;
        public const int ICACHE = (CACHE_CONTROL + (int)RAM.SIZE_CACHE_CONTROL + 63) & ~63;
        public static readonly int XCACHE = (ICACHE + ICACHE_ENTRIES * sizeof(R3000A.ICacheEntry) + 63) & ~63;

        public static readonly int BREAKPOINTS = (XCACHE + ICACHE_ENTRIES * sizeof(CPU.CPU.XCacheEntry) + 63) & ~63;

        public static readonly nuint TOTAL = (nuint)(BREAKPOINTS + ICACHE_ENTRIES * sizeof(CPU.CPU.BreakpointEntry));
    }
}
