namespace PX86.N64Emulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        // First, so it has the block's own alignment (64 KiB): Vulkan imports this RAM.
        public const int RDRAM = 0;
        public const int SP_DMEM = (RDRAM + (int)RAM.RDRAMSize + 63) & ~63;
        public const int SP_IMEM = (SP_DMEM + (int)RAM.SPMemorySize + 63) & ~63;

        // The VR4300's decode entries with the recompiler's two per-entry maps, then the RSP's.
        public const int VR4300_ICACHE = (SP_IMEM + (int)RAM.SPMemorySize + 63) & ~63;
        public static readonly int VR4300_CODE_VALID = (VR4300_ICACHE + CPU.CodeICacheEntries * sizeof(VR4300.ICacheEntry) + 63) & ~63;
        public static readonly int VR4300_POOL_SLOTS = (VR4300_CODE_VALID + CPU.CodeICacheEntries + 63) & ~63;
        public const int RSP_ICACHE_ENTRIES = (int)RAM.SPMemorySize / 4;
        public static readonly int RSP_ICACHE = (VR4300_POOL_SLOTS + CPU.CodeICacheEntries * sizeof(int) + 63) & ~63;

        // Debugger breakpoints: the VR4300's one per word of RDRAM and the SP memories (the
        // recompiler's code-cache index), then the RSP's one per IMEM word.
        public static readonly int VR4300_BREAKPOINTS = (RSP_ICACHE + RSP_ICACHE_ENTRIES * sizeof(global::PX86.RSP.ICacheEntry) + 63) & ~63;
        public static readonly int RSP_BREAKPOINTS = (VR4300_BREAKPOINTS + CPU.CodeICacheEntries * sizeof(BreakpointEntry) + 63) & ~63;
        // Debugger memory watches (Debugger.MemoryWatches): one bit per RDRAM byte, read then
        // write, then one byte per 4 KiB RDRAM page (bit 0 read-watched, bit 1 write-watched).
        // Untouched until a watch is set, so they take no RAM.
        public static readonly int WATCH_READ = (RSP_BREAKPOINTS + RSP_ICACHE_ENTRIES * sizeof(BreakpointEntry) + 63) & ~63;
        public static readonly int WATCH_WRITE = WATCH_READ + (int)(RAM.RDRAMSize >> 3);
        public static readonly int WATCH_PAGES = WATCH_WRITE + (int)(RAM.RDRAMSize >> 3);
        public static readonly nuint TOTAL = (nuint)(WATCH_PAGES + (int)(RAM.RDRAMSize >> 12));
    }
}
