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

        // One entry per instruction word of main RAM, the IPL and the locked cache: the recompiler's
        // cache, then the breakpoints'. Those come last and are committed only once there is a
        // breakpoint (CommitBreakpoints). The interpreter's caches are not part of the section: the
        // Gekko allocates its own while it interprets (InterpreterCacheMemory).
        public const int GEKKO_ICACHE_ENTRIES = (int)(RAM.SIZE_MAIN_RAM + RAM.SIZE_IPL + RAM.SIZE_LOCKED_CACHE) / 4;
        public const int GEKKO_JIT_ICACHE = (GX_VERTEX_RECORDS + RAM.SIZE_GX_VERTEX_RECORDS + 4095) & ~4095;
        // The Gekko's page tables (TLB), one entry per 4 KiB page of an address space: loads and
        // stores of physical and of translated addresses, translated fetches, and the empty one
        // compiled stores use while a reservation is held. A page of a table takes RAM once written.
        public const int GEKKO_PAGE_TABLES = 6;
        public static readonly int GEKKO_PAGE_TABLE_BYTES = (1 << 20) * sizeof(TLB.MapEntry);
        public static readonly int GEKKO_PAGES = (GEKKO_JIT_ICACHE + GEKKO_ICACHE_ENTRIES * sizeof(Gekko.Gekko.JitICacheEntry) + 4095) & ~4095;
        // What a running console needs: everything before the breakpoints.
        public static readonly int RUNNING = GEKKO_PAGES + GEKKO_PAGE_TABLES * GEKKO_PAGE_TABLE_BYTES;

        public static readonly int GEKKO_BREAKPOINTS = RUNNING;
        // One DSP breakpoint per instruction word: IRAM (backing 0), then IROM (backing 1).
        public const int DSP_BREAKPOINT_ENTRIES = 2 * 4096;
        public static readonly int DSP_BREAKPOINTS = (GEKKO_BREAKPOINTS + GEKKO_ICACHE_ENTRIES * sizeof(BreakpointEntry) + 63) & ~63;
        public static readonly nuint TOTAL = (nuint)((DSP_BREAKPOINTS + DSP_BREAKPOINT_ENTRIES * sizeof(BreakpointEntry) + 4095) & ~4095);

        // The breakpoint caches, made usable (zero until written). Before a breakpoint is set, and
        // whenever something makes a CPU look for one.
        internal static void CommitBreakpoints() => UnifiedMemory.Commit((nuint)RUNNING, TOTAL - (nuint)RUNNING);
    }
}
