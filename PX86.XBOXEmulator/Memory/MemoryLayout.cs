namespace PX86.XBOXEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    // Main RAM is not here: it is the NV2A's unified memory, allocated by Vulkan.
    public static unsafe class MemoryLayout
    {
        public const int FLASH = 0;

        // JIT cache: one 8-byte JitCacheEntry per byte of main RAM, then of the flash window.
        public const int RAM_JIT_CACHE = (FLASH + RAM.FLASH_SIZE + 63) & ~63;
        public const int ROM_JIT_CACHE = RAM_JIT_CACHE + RAM.SIZE_RAM * 8;

        // Breakpoint cache: one 2-byte BreakpointEntry per executable byte, read only by
        // the recompiler.
        public const int RAM_BREAKPOINTS = ROM_JIT_CACHE + RAM.FLASH_SIZE * 8;
        public const int ROM_BREAKPOINTS = RAM_BREAKPOINTS + RAM.SIZE_RAM * 2;

        // Block heads: one 32-byte JitHead per byte a block (or recovery entry) starts at.
        public const int JIT_HEADS = (ROM_BREAKPOINTS + RAM.FLASH_SIZE * 2 + 63) & ~63;
        public const int JIT_HEAD_CAPACITY = 1 << 20;

        // Head-owner lists: per compiled byte, the heads of the blocks holding it.
        public const int JIT_OWNERS = JIT_HEADS + JIT_HEAD_CAPACITY * 32;
        public const int JIT_OWNER_BYTES = 128 << 20;

        // Entries of compiled code by guest address: one 28-byte SharedSection each, in hash chains.
        public const int JIT_SECTIONS = JIT_OWNERS + JIT_OWNER_BYTES;
        public const int JIT_SECTION_CAPACITY = 1 << 21;
        public const int JIT_SECTION_BUCKETS = (JIT_SECTIONS + JIT_SECTION_CAPACITY * 28 + 63) & ~63;
        public const int JIT_SECTION_BUCKET_BITS = 20;

        // Per block head: its place in the list of dependencies (40 bytes each).
        public const int JIT_DEPENDENCY_INDEX = JIT_SECTION_BUCKETS + (4 << JIT_SECTION_BUCKET_BITS);
        public const int JIT_DEPENDENCIES = JIT_DEPENDENCY_INDEX + JIT_HEAD_CAPACITY * 4;

        // The guest code each compiled graph was made from.
        public const int JIT_STORE = JIT_DEPENDENCIES + JIT_HEAD_CAPACITY * 40;
        public const int JIT_STORE_BYTES = 64 << 20;

        // Audio DSP breakpoints: one 2-byte BreakpointEntry per P-memory word, GP then EP.
        public const int DSP_BREAKPOINT_ENTRIES = 4096;
        public const int GP_BREAKPOINTS = JIT_STORE + JIT_STORE_BYTES;
        public const int EP_BREAKPOINTS = GP_BREAKPOINTS + DSP_BREAKPOINT_ENTRIES * 2;

        public const nuint TOTAL = EP_BREAKPOINTS + DSP_BREAKPOINT_ENTRIES * 2;
    }
}
