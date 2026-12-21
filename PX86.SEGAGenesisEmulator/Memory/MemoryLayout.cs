namespace PX86.SEGAGenesisEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int MainRAM = 0;
        public const int Z80_RAM = (MainRAM + RAM.SIZE_MAIN_RAM + 63) & ~63;
        public const int VRAM = (Z80_RAM + RAM.SIZE_Z80_RAM + 63) & ~63;
        public const int CRAM = (VRAM + RAM.SIZE_VRAM + 63) & ~63;
        public const int VSRAM = (CRAM + RAM.SIZE_CRAM + 63) & ~63;

        public static readonly nuint TOTAL = (nuint)((VSRAM + RAM.SIZE_VSRAM + 63) & ~63);
    }
}
