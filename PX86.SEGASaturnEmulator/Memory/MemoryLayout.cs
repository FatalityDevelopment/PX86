namespace PX86.SEGASaturnEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    public static unsafe class MemoryLayout
    {
        public const int BIOS = 0;
        public const int LOW_RAM = (BIOS + RAM.SIZE_BIOS + 63) & ~63;
        public const int HIGH_RAM = (LOW_RAM + RAM.SIZE_LOW_RAM + 63) & ~63;
        public const int VDP1_VRAM = (HIGH_RAM + RAM.SIZE_HIGH_RAM + 63) & ~63;
        public const int VDP2_VRAM = (VDP1_VRAM + RAM.SIZE_VDP1_VRAM + 63) & ~63;
        public const int VDP2_CRAM = (VDP2_VRAM + RAM.SIZE_VDP2_VRAM + 63) & ~63;
        public const int SCSP_RAM = (VDP2_CRAM + RAM.SIZE_VDP2_CRAM + 63) & ~63;
        public const int CD_BUFFER = (SCSP_RAM + RAM.SIZE_SCSP_RAM + 63) & ~63;
        public const int SCU_DSP_PROGRAM_RAM = (CD_BUFFER + RAM.SIZE_CD_BUFFER + 63) & ~63;
        public const int SCU_DSP_DATA_RAM = (SCU_DSP_PROGRAM_RAM + RAM.SIZE_SCU_DSP_PROGRAM_RAM + 63) & ~63;
        public const int SH2_MASTER_DATA_RAM = (SCU_DSP_DATA_RAM + RAM.SIZE_SCU_DSP_DATA_RAM + 63) & ~63;
        public const int SH2_SLAVE_DATA_RAM = (SH2_MASTER_DATA_RAM + RAM.SIZE_SH2_DATA_RAM + 63) & ~63;
        public const int EXPANSION_RAM = (SH2_SLAVE_DATA_RAM + RAM.SIZE_SH2_DATA_RAM + 63) & ~63;

        // One decode entry and one handler per halfword an SH-2 can execute, for each SH-2,
        // and per halfword of sound RAM for the 68000.
        public const int SH2_ICACHE_ENTRIES = (RAM.SIZE_BIOS + RAM.SIZE_LOW_RAM + RAM.SIZE_HIGH_RAM +
            RAM.SIZE_SCSP_RAM + RAM.SIZE_SH2_DATA_RAM) / 2;
        public const int M68000_ICACHE_ENTRIES = RAM.SIZE_SCSP_RAM / 2;
        public const int SH2_MASTER_ICACHE = (EXPANSION_RAM + RAM.SIZE_EXPANSION_RAM + 63) & ~63;
        public static readonly int SH2_SLAVE_ICACHE = (SH2_MASTER_ICACHE + SH2_ICACHE_ENTRIES * sizeof(PX86.SH2.ICacheEntry) + 63) & ~63;
        public static readonly int SH2_MASTER_XCACHE = (SH2_SLAVE_ICACHE + SH2_ICACHE_ENTRIES * sizeof(PX86.SH2.ICacheEntry) + 63) & ~63;
        public static readonly int SH2_SLAVE_XCACHE = (SH2_MASTER_XCACHE + SH2_ICACHE_ENTRIES * sizeof(SH2.SH2.XCacheEntry) + 63) & ~63;
        public static readonly int M68000_ICACHE = (SH2_SLAVE_XCACHE + SH2_ICACHE_ENTRIES * sizeof(SH2.SH2.XCacheEntry) + 63) & ~63;
        public static readonly int M68000_XCACHE = (M68000_ICACHE + M68000_ICACHE_ENTRIES * sizeof(PX86.M68000.ICacheEntry) + 63) & ~63;

        public static readonly nuint TOTAL = (nuint)(M68000_XCACHE + M68000_ICACHE_ENTRIES * sizeof(nint));
    }
}
