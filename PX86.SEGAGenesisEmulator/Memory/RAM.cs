namespace PX86.SEGAGenesisEmulator.Memory
{
    public static unsafe class RAM
    {
        public const int SIZE_MAIN_RAM = 0x10000;
        public const int SIZE_Z80_RAM = 0x2000;
        public const int SIZE_VRAM = 0x10000;
        public const int SIZE_CRAM = 0x80;
        public const int SIZE_VSRAM = 0x50;

        public static readonly byte[] M68000_REGISTERS = new byte[0x50];
        public static readonly byte[] Z80_REGISTERS = new byte[0x20];

        public static readonly byte* MainRAM = UnifiedMemory.Base + MemoryLayout.MainRAM;
        public static readonly byte* Z80_RAM = UnifiedMemory.Base + MemoryLayout.Z80_RAM;
        public static readonly byte* VRAM = UnifiedMemory.Base + MemoryLayout.VRAM;
        public static readonly byte* CRAM = UnifiedMemory.Base + MemoryLayout.CRAM;
        public static readonly byte* VSRAM = UnifiedMemory.Base + MemoryLayout.VSRAM;
    }
}
