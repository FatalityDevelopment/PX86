namespace PX86.GBCEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int WRAM = 0;
        public const int VRAM = (WRAM + RAM.SIZE_WRAM + 63) & ~63;
        public const int OAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int HRAM = (OAM + RAM.SIZE_OAM + 63) & ~63;
        public const int Palette = (HRAM + RAM.SIZE_HRAM + 63) & ~63;
        public const int ICACHE = (Palette + RAM.SIZE_Palette + 63) & ~63;

        public const int ICACHE_ENTRIES = 0x8000 + 0x7F;
        public static readonly nuint TOTAL = (nuint)(ICACHE + ICACHE_ENTRIES * sizeof(SM83.ICacheEntry));
    }
}
