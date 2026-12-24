namespace PX86.SEGADreamcastEmulator.Memory
{
    // The console's section of UnifiedMemory: byte offsets, each block after the last.
    // The boot ROM and the flash stay the console's own: the ROM is read once per selected
    // file, and the flash is written back to disk between sessions.
    public static unsafe class MemoryLayout
    {
        public const int MAIN_RAM = 0;
        public const int PVR_VRAM = (MAIN_RAM + RAM.SIZE_MAIN_RAM + 63) & ~63;
        public const int AICA_RAM = (PVR_VRAM + RAM.SIZE_PVR_VRAM + 63) & ~63;

        // One decode entry and one handler per halfword the SH4 can execute, and per word of
        // wave memory for the ARM7.
        public const int SH4_ICACHE_ENTRIES = (RAM.SIZE_BIOS + RAM.SIZE_FLASH + RAM.SIZE_MAIN_RAM + RAM.SIZE_AICA_RAM) / 2;
        public const int ARM7_ICACHE_ENTRIES = RAM.SIZE_AICA_RAM / 4;
        public const int SH4_ICACHE = (AICA_RAM + RAM.SIZE_AICA_RAM + 63) & ~63;
        public static readonly int SH4_XCACHE = (SH4_ICACHE + SH4_ICACHE_ENTRIES * sizeof(PX86.SH4.ICacheEntry) + 63) & ~63;
        public static readonly int ARM7_ICACHE = (SH4_XCACHE + SH4_ICACHE_ENTRIES * sizeof(SH4.SH4.XCacheEntry) + 63) & ~63;
        public static readonly int ARM7_XCACHE = (ARM7_ICACHE + ARM7_ICACHE_ENTRIES * sizeof(ARMv3.ICacheEntry) + 63) & ~63;

        // Debugger breakpoints: one entry per executable halfword (SH4) and word (ARM7).
        public static readonly int SH4_BREAKPOINTS = (ARM7_XCACHE + ARM7_ICACHE_ENTRIES * sizeof(ARM7.ARM7.XCacheEntry) + 63) & ~63;
        public static readonly int ARM7_BREAKPOINTS = (SH4_BREAKPOINTS + SH4_ICACHE_ENTRIES * sizeof(BreakpointEntry) + 63) & ~63;

        // The tile accelerator's two render contexts.
        public static readonly int RENDER_CONTEXTS = (ARM7_BREAKPOINTS + ARM7_ICACHE_ENTRIES * sizeof(BreakpointEntry) + 63) & ~63;

        // Guest instructions of the compiled blocks, for the profile's names.
        public static readonly int SH4_ATTRIBUTION = (RENDER_CONTEXTS + 2 * PVR.PVR.RenderContext.Bytes + 63) & ~63;

        public static readonly nuint TOTAL = (nuint)(SH4_ATTRIBUTION + SH4.JITx86.JITx86ExecutableMemory.AttributionBytes);
    }
}
