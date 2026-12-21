namespace PX86.NESEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int WRAM = 0;
        public const int VRAM = (WRAM + RAM.SIZE_WRAM + 63) & ~63;
        public const int OAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int Palette = (OAM + RAM.SIZE_OAM + 63) & ~63;
        public const int ICACHE = (Palette + RAM.SIZE_Palette + 63) & ~63;

        public const int ICACHE_ENTRIES = 0x800 + 0x2000;
        public static readonly nuint TOTAL = (nuint)(ICACHE + ICACHE_ENTRIES * sizeof(M6502.ICacheEntry));
    }
}
