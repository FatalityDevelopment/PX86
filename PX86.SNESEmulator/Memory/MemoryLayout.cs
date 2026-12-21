namespace PX86.SNESEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int WRAM = 0;
        public const int ARAM = (WRAM + RAM.SIZE_WRAM + 63) & ~63;
        public const int VRAM = (ARAM + RAM.SIZE_ARAM + 63) & ~63;
        public const int CGRAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int OAM = (CGRAM + RAM.SIZE_CGRAM + 63) & ~63;

        public static readonly int SCPU_ICACHE = (OAM + RAM.SIZE_OAM + 63) & ~63;
        public static readonly int SMP_ICACHE = (SCPU_ICACHE + RAM.SIZE_WRAM * sizeof(W65C816.ICacheEntry) + 63) & ~63;
        public static readonly int GSU_ICACHE = (SMP_ICACHE + RAM.SIZE_ARAM * sizeof(SPC700.ICacheEntry) + 63) & ~63;

        public static readonly nuint TOTAL = (nuint)((GSU_ICACHE + 0x20000 * sizeof(PX86.GSU.ICacheEntry) + 63) & ~63);
    }
}
