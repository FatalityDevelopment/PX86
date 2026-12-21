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

        public static readonly nuint TOTAL = (nuint)(RSP_ICACHE + RSP_ICACHE_ENTRIES * sizeof(global::PX86.RSP.ICacheEntry));
    }
}
