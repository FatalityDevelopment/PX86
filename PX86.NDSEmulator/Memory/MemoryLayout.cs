namespace PX86.NDSEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int MainRAM = 0;
        public const int SharedWRAM = (MainRAM + RAM.SIZE_MAIN_RAM + 63) & ~63;
        public const int ARM7_WRAM = (SharedWRAM + RAM.SIZE_SHARED_WRAM + 63) & ~63;
        public const int ARM9_BIOS = (ARM7_WRAM + RAM.SIZE_ARM7_WRAM + 63) & ~63;
        public const int ARM7_BIOS = (ARM9_BIOS + RAM.SIZE_ARM9_BIOS + 63) & ~63;
        public const int WifiRAM = (ARM7_BIOS + RAM.SIZE_ARM7_BIOS + 63) & ~63;
        public const int VRAM = (WifiRAM + RAM.SIZE_WIFI_RAM + 63) & ~63;
        public const int Palette = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int OAM = (Palette + RAM.SIZE_PALETTE + 63) & ~63;
        public const int ITCM = (OAM + RAM.SIZE_OAM + 63) & ~63;
        public const int DTCM = (ITCM + RAM.SIZE_ITCM + 63) & ~63;
        public const int ARM9_HW_REGS = (DTCM + RAM.SIZE_DTCM + 63) & ~63;
        public const int ARM7_HW_REGS = (ARM9_HW_REGS + RAM.SIZE_ARM9_HW_REGS + 63) & ~63;

        // One decode entry and one handler per halfword each processor can execute.
        public const int ARM9_ICACHE_ENTRIES = (RAM.SIZE_MAIN_RAM + RAM.SIZE_SHARED_WRAM + RAM.SIZE_ARM9_BIOS + RAM.SIZE_ITCM) / 2;
        public const int ARM7_ICACHE_ENTRIES = (RAM.SIZE_MAIN_RAM + RAM.SIZE_SHARED_WRAM + RAM.SIZE_ARM7_WRAM + RAM.SIZE_ARM7_BIOS + RAM.SIZE_ARM7_VRAM) / 2;
        public const int ARM9_ICACHE = (ARM7_HW_REGS + RAM.SIZE_ARM7_HW_REGS + 63) & ~63;
        public static readonly int ARM9_XCACHE = (ARM9_ICACHE + ARM9_ICACHE_ENTRIES * sizeof(ARM946ES.ICacheEntry) + 63) & ~63;
        public static readonly int ARM7_ICACHE = (ARM9_XCACHE + ARM9_ICACHE_ENTRIES * sizeof(ARM9.ARM9.XCacheEntry) + 63) & ~63;
        public static readonly int ARM7_XCACHE = (ARM7_ICACHE + ARM7_ICACHE_ENTRIES * sizeof(ARM7TDMI.ICacheEntry) + 63) & ~63;

        // Debugger breakpoints: one entry per halfword each processor can execute, by the same
        // region index as its instruction cache.
        public static readonly int ARM9_BREAKPOINTS = (ARM7_XCACHE + ARM7_ICACHE_ENTRIES * sizeof(ARM7.ARM7.XCacheEntry) + 63) & ~63;
        public static readonly int ARM7_BREAKPOINTS = (ARM9_BREAKPOINTS + ARM9_ICACHE_ENTRIES * sizeof(BreakpointEntry) + 63) & ~63;

        public static readonly nuint TOTAL = (nuint)(ARM7_BREAKPOINTS + ARM7_ICACHE_ENTRIES * sizeof(BreakpointEntry));
    }
}
