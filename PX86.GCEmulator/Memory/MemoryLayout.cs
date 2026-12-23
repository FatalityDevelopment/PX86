namespace PX86.GCEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    // The DSP's memories and decode entries stay its own: its reset frees the owner lists
    // those entries hold, so nothing else may write there between sessions.
    public static unsafe class MemoryLayout
    {
        public const int MAIN_RAM = 0;
        public const int LOCKED_CACHE = (MAIN_RAM + (int)RAM.SIZE_MAIN_RAM + 63) & ~63;
        public const int ARAM = (LOCKED_CACHE + (int)RAM.SIZE_LOCKED_CACHE + 63) & ~63;
        public const int IPL = (ARAM + (int)RAM.SIZE_ARAM + 63) & ~63;
        public const int GX_TMEM = (IPL + (int)RAM.SIZE_IPL + 63) & ~63;
        public const int EFB_COLOR = (GX_TMEM + (int)RAM.SIZE_GX_TMEM + 63) & ~63;
        public const int EFB_DEPTH = (EFB_COLOR + RAM.SIZE_EFB_PLANE + 63) & ~63;
        public const int GX_VERTEX_RECORDS = (EFB_DEPTH + RAM.SIZE_EFB_PLANE + 63) & ~63;

        // One decode entry and one handler per instruction word of main RAM, the IPL and the locked cache.
        public const int GEKKO_ICACHE_ENTRIES = (int)(RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL + RAM.SIZE_LOCKED_CACHE) / 4;
        public const int GEKKO_ICACHE = (GX_VERTEX_RECORDS + RAM.SIZE_GX_VERTEX_RECORDS + 63) & ~63;
        public static readonly int GEKKO_XCACHE = (GEKKO_ICACHE + GEKKO_ICACHE_ENTRIES * sizeof(PX86.Gekko.ICacheEntry) + 63) & ~63;

        // Debugger breakpoints: one per instruction word, by the instruction cache's index.
        public static readonly int GEKKO_BREAKPOINTS = (GEKKO_XCACHE + GEKKO_ICACHE_ENTRIES * sizeof(Gekko.Gekko.XCacheEntry) + 63) & ~63;
        // One DSP breakpoint per instruction word: IRAM (backing 0), then IROM (backing 1).
        public const int DSP_BREAKPOINT_ENTRIES = 2 * 4096;
        public static readonly int DSP_BREAKPOINTS = (GEKKO_BREAKPOINTS + GEKKO_ICACHE_ENTRIES * sizeof(BreakpointEntry) + 63) & ~63;
        public static readonly nuint TOTAL = (nuint)(DSP_BREAKPOINTS + DSP_BREAKPOINT_ENTRIES * sizeof(BreakpointEntry));
    }
}
