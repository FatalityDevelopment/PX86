namespace PX86.SEGASaturnEmulator.Memory
{
    public static unsafe class RAM
    {
        public const int SIZE_BIOS = 0x80000;
        public const int SIZE_LOW_RAM = 0x100000;
        public const int SIZE_HIGH_RAM = 0x100000;
        public const int SIZE_BACKUP_RAM = 0x8000;
        public const int SIZE_VDP1_VRAM = 0x80000;
        public const int SIZE_VDP1_FRAMEBUFFER0 = 0x40000;
        public const int SIZE_VDP1_FRAMEBUFFER1 = 0x40000;
        public const int SIZE_VDP2_VRAM = 0x80000;
        public const int SIZE_VDP2_CRAM = 0x1000;
        public const int SIZE_SCSP_RAM = 0x80000;
        public const int SIZE_CD_BUFFER = 0x80000;
        public const int SIZE_EXPANSION_RAM = 0x400000;
        public const int SIZE_SCU_DSP_PROGRAM_RAM = 0x400;
        public const int SIZE_SCU_DSP_DATA_RAM = 0x400;
        public static readonly byte* SCU_DSP_PROGRAM_RAM = UnifiedMemory.Base + MemoryLayout.SCU_DSP_PROGRAM_RAM;
        public static readonly byte* SCU_DSP_DATA_RAM = UnifiedMemory.Base + MemoryLayout.SCU_DSP_DATA_RAM;

        public const int SIZE_SH2_DATA_RAM = 0x1000;
        public static readonly byte* SH2_MASTER_DATA_RAM = UnifiedMemory.Base + MemoryLayout.SH2_MASTER_DATA_RAM;
        public static readonly byte* SH2_SLAVE_DATA_RAM = UnifiedMemory.Base + MemoryLayout.SH2_SLAVE_DATA_RAM;

        public static readonly byte[] SH2_MASTER_REGISTERS = new byte[0x5C];
        public static readonly byte[] SH2_SLAVE_REGISTERS = new byte[0x5C];
        public static readonly byte[] M68000_REGISTERS = new byte[0x50];

        public static readonly byte* BIOS = UnifiedMemory.Base + MemoryLayout.BIOS;
        public static readonly byte* LOW_RAM = UnifiedMemory.Base + MemoryLayout.LOW_RAM;
        public static readonly byte* HIGH_RAM = UnifiedMemory.Base + MemoryLayout.HIGH_RAM;
        public static readonly byte[] BACKUP_RAM = new byte[SIZE_BACKUP_RAM];
        public static readonly byte* VDP1_VRAM = UnifiedMemory.Base + MemoryLayout.VDP1_VRAM;
        public static readonly byte* VDP2_VRAM = UnifiedMemory.Base + MemoryLayout.VDP2_VRAM;
        public static readonly byte* VDP2_CRAM = UnifiedMemory.Base + MemoryLayout.VDP2_CRAM;
        public static readonly byte* SCSP_RAM = UnifiedMemory.Base + MemoryLayout.SCSP_RAM;
        public static readonly byte* CD_BUFFER = UnifiedMemory.Base + MemoryLayout.CD_BUFFER;
    }
}
