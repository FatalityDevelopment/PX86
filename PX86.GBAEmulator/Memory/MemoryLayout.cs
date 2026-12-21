namespace PX86.GBAEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int EWRAM = 0;
        public const int IWRAM = (EWRAM + RAM.SIZE_EWRAM + 63) & ~63;
        public const int Palette = (IWRAM + RAM.SIZE_IWRAM + 63) & ~63;
        public const int VRAM = (Palette + RAM.SIZE_Palette + 63) & ~63;
        public const int OAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;

        public static readonly int ICACHE = (OAM + RAM.SIZE_OAM + 63) & ~63;

        public static readonly nuint TOTAL = (nuint)((ICACHE + (int)CPU.CPU.CacheEntries * sizeof(ARM7TDMI.ICacheEntry) + 63) & ~63);
    }
}
