namespace PX86.GCEmulator.Memory
{
    public static unsafe class RAM
    {
        //========================================================================================================== Register Memory
        // GEKKO REGISTERS
        // Host-only backing; not mapped into the guest address space.
        // uint offsets:
        //     0 -   31 : GPr[32], 32-bit general-purpose registers.
        //    32 -  159 : FPr[32], two 64-bit paired-single lanes per register.
        //   160 - 1183 : SPr[1024], special-purpose registers indexed by SPR number.
        //  1184 - 1199 : SR[16], segment registers.
        //  1200       : CR, condition register.
        //  1201       : MSR, machine state register.
        //  1202       : FPSCR, floating-point status and control register.
        public static readonly uint[] CPU_REGISTERS_GEKKO = new uint[1203];

        //---------------------------------------------------------------------------------------------------------- DSP REGISTERS
        // Host-only backing; not mapped into either DSP memory bus.
        // ushort offsets follow DSP16.Registers:
        //   0 -  3 : AR0-AR3, address registers.
        //   4 -  7 : IX0-IX3, address increments.
        //   8 - 11 : WR0-WR3, address wrapping registers.
        //  12 - 15 : ST0-ST3, hardware stack tops.
        //  16 - 17 : ACH0-ACH1, accumulator high words (8 significant bits).
        //  18 - 19 : CR and SR, control and status.
        //  20 - 23 : PRODL, PRODM, PRODH and PRODM2, multiplier product.
        //  24 - 27 : AX0L, AX1L, AX0H and AX1H, auxiliary accumulators.
        //  28 - 31 : AC0L, AC1L, AC0M and AC1M, accumulator low/middle words.
        public static readonly ushort[] CPU_REGISTERS_DSP = new ushort[32];

        // DSP STACK STORAGE
        // Host-only backing for values below ST0-ST3; not on either DSP bus.
        // Eight ushort slots per stack, indexed [stack * 8 + depth].
        // ST0 has eight levels; ST1-ST3 have four. Current tops remain in R12-R15.
        public static readonly ushort[] DSP_STACKS = new ushort[4 * 8];
        // Number of saved values in each of ST0-ST3, one byte per stack.
        public static readonly byte[] DSP_STACK_DEPTH = new byte[4];

        //========================================================================================================== Memory Regions
        // Gekko uint backings store guest words in host numeric order, as in the
        // existing word-backed CPUs. Byte/halfword accesses select big-endian lanes.
        // Aliases share these arrays; BAT/page-table translation selects the backing.

        //---------------------------------------------------------------------------------------------------------- MAIN RAM
        // Physical : 0x00000000 - 0x017FFFFF (24 MiB, 1T-SRAM).
        // Common EA: 0x80000000 - 0x817FFFFF, cached SDK BAT mapping.
        // Common EA: 0xC0000000 - 0xC17FFFFF, uncached SDK BAT mapping.
        // These effective-address mappings depend on guest BAT configuration.
        public const uint SIZE_MAIN_RAM = 0x01800000;
        public static readonly uint* MAIN_RAM = (uint*)(UnifiedMemory.Base + MemoryLayout.MAIN_RAM);
        // Native Gekko FIFO gather uses the same hardware transport backing as CP.
        // The counter is a pinned single word shared by native x64 and CP.
        public static readonly uint[] GX_FIFO_GATHER_COUNT = new uint[1];
        public static readonly ulong[] GX_FIFO_NATIVE_COUNTS = new ulong[2];

        // Host-to-Vulkan guest-memory coherence. CPU stores only stamp their
        // 4 KiB page; the Vulkan owner uploads changed pages on demand.
        // Epoch advances once per Gekko execution slice, not once per store.
        public const int GX_RAM_PAGE_SIZE = 4096;
        public const int GX_RAM_PAGE_COUNT = (int)(SIZE_MAIN_RAM / GX_RAM_PAGE_SIZE);
        public static readonly ulong[] GX_RAM_PAGE_STAMP = new ulong[GX_RAM_PAGE_COUNT];
        public static ulong GX_RAM_WRITE_EPOCH = 1;

        // Deferred GX EFB-copy results. An EFB copy into main RAM is submitted
        // without waiting for the GPU; its destination pages are marked here
        // (and FLAG_SLOW in the Gekko data maps) until the copy is written into
        // MAIN_RAM. Anything that reads or writes main RAM by other means calls
        // ResolveGpuWrites for its range first (ResolveAllGpuWrites where the
        // range is not known or the access is rare), so every observer sees
        // exactly the RAM contents the synchronous copy produced.
        public static int GpuPendingCopies;
        public static readonly byte[] GpuPendingPages = GC.AllocateArray<byte>(GX_RAM_PAGE_COUNT, pinned: true);
        internal static readonly nint GpuPendingPagesPointer =
            System.Runtime.InteropServices.Marshal.UnsafeAddrOfPinnedArrayElement(GpuPendingPages, 0);
        public static Func<int>? GpuCopyResolver;
        // First error of a resolution made outside the renderer; the renderer
        // reports it at its next Advance.
        public static int GpuResolveError;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public static void ResolveGpuWrites(uint address, uint bytes)
        {
            if (GpuPendingCopies != 0) ResolveGpuWritesRange(address, bytes);
        }
        public static void ResolveAllGpuWrites()
        {
            if (GpuPendingCopies != 0) RunGpuResolver();
        }
        private static void ResolveGpuWritesRange(uint address, uint bytes)
        {
            if (bytes == 0) return;
            address &= 0x03FFFFFF;
            if (address >= SIZE_MAIN_RAM) return;
            ulong end = Math.Min((ulong)address + bytes, SIZE_MAIN_RAM) - 1;
            for (uint page = address >> 12; page <= (uint)(end >> 12); page++)
                if (GpuPendingPages[page] != 0)
                {
                    // Pages only filter. A copy completes when its own bytes
                    // overlap the range; a neighbour on a shared page waits for nothing.
                    int result = GpuRangeResolver != null ? GpuRangeResolver(address, (uint)(end + 1 - address)) : -2;
                    if (result < 0 && GpuResolveError == 0) GpuResolveError = result;
                    return;
                }
        }
        public static Func<uint, uint, int>? GpuRangeResolver;
        private static void RunGpuResolver()
        {
            int result = GpuCopyResolver != null ? GpuCopyResolver() : -2;
            if (result < 0 && GpuResolveError == 0) GpuResolveError = result;
        }

        // For DMA engines and state restores. Not called from the CPU store path.
        public static void MarkGXMainRamWrite(uint address, uint bytes)
        {
            if (bytes == 0) return;
            uint end = address + bytes - 1;
            if (end >= SIZE_MAIN_RAM) return;
            ulong stamp = ++GX_RAM_WRITE_EPOCH;
            for (uint page = address >> 12; page <= (end >> 12); page++)
                GX_RAM_PAGE_STAMP[page] = stamp;
            Gekko.JITx86_Gekko.InvalidateCodeWrite(0, address, bytes);
        }


        //---------------------------------------------------------------------------------------------------------- GEKKO LOCKED DATA CACHE
        // Physical locked-cache window 0xE0000000-0xE0003FFF. This is
        // Gekko's 16 KiB lockable data-cache bank, not an alias of main RAM.
        // dcbz_l allocates a 32-byte zero line here; DMAU/DMAL transfer
        // data between this bank and external memory.
        public const uint SIZE_LOCKED_CACHE = 0x00004000;
        public static readonly uint* LOCKED_CACHE = (uint*)(UnifiedMemory.Base + MemoryLayout.LOCKED_CACHE);

        //---------------------------------------------------------------------------------------------------------- AUDIO RAM
        // ARAM bus : 0x00000000 - 0x00FFFFFF (16 MiB).
        // HSP bus  : 0x01000000 - 0x03FFFFFF; no expansion device or backing.
        // The 26-bit ARAM/HSP bus wraps at 64 MiB.
        // CPU      : transferred through the DSP interface's ARAM DMA registers.
        // This is a separate bus; ARAM address zero does not alias main RAM zero.
        public const uint SIZE_ARAM = 0x01000000;
        public static readonly uint* ARAM = (uint*)(UnifiedMemory.Base + MemoryLayout.ARAM);

        //---------------------------------------------------------------------------------------------------------- IPL ROM
        // Physical : 0xFFF00000 - 0xFFFFFFFF (upper 1 MiB CPU boot window).
        // EXI      : complete 2 MiB IPL image, selected through EXI channel 0/device 1.
        // CPU reset: 0xFFF00100. CPU and EXI views use the same ROM backing.
        public const uint SIZE_IPL = 0x00200000;
        public static readonly uint* IPL = (uint*)(UnifiedMemory.Base + MemoryLayout.IPL);

        //---------------------------------------------------------------------------------------------------------- DSP INSTRUCTION RAM
        // DSP I bus: 0x0000 - 0x0FFF (4096 words, 8 KiB).
        // Loaded by the DSP's instruction DMA; addresses are 16-bit word indices.
        public const uint SIZE_DSP_IRAM = 0x00002000;
        public static readonly ushort[] DSP_IRAM = new ushort[SIZE_DSP_IRAM / 2];

        //---------------------------------------------------------------------------------------------------------- DSP INSTRUCTION ROM
        // DSP I bus: 0x8000 - 0x8FFF (4096 words, 8 KiB).
        // Separate instruction bus; does not alias DSP data memory.
        public const uint SIZE_DSP_IROM = 0x00002000;
        public static readonly ushort[] DSP_IROM = new ushort[SIZE_DSP_IROM / 2];

        //---------------------------------------------------------------------------------------------------------- DSP DATA RAM
        // DSP D bus: 0x0000 - 0x0FFF (4096 words, 8 KiB).
        // DSP data and instruction RAM at address zero are distinct backings.
        public const uint SIZE_DSP_DRAM = 0x00002000;
        public static readonly ushort[] DSP_DRAM = new ushort[SIZE_DSP_DRAM / 2];

        //---------------------------------------------------------------------------------------------------------- DSP COEFFICIENT ROM
        // DSP D bus: 0x1000 - 0x17FF (2048 words, 4 KiB).
        // Read-only coefficient table used by the DSP's audio microcode.
        public const uint SIZE_DSP_DROM = 0x00001000;
        public static readonly ushort[] DSP_DROM = new ushort[SIZE_DSP_DROM / 2];

        //---------------------------------------------------------------------------------------------------------- DSP HARDWARE REGISTERS
        // DSP D bus: 0xFF00 - 0xFFFF (256 words, 512 bytes).
        // IFX offsets: A0-AF ADPCM coefficients; C9-CF DMA; D1-DF accelerator;
        // EF ARAM request mask; FB interrupt request; FC-FF mailbox ports.
        // Mailbox ports share the DSP interface's Gekko-side register backing.
        // Access side effects belong to HW_Read_DSP / HW_Write_DSP.
        // 0xA0-0xAF: eight signed predictor coefficient pairs.
        // 0xD1-0xDF: accelerator format, addresses, history, gain and input.
        // Accelerator addresses are nibble/byte/word indices selected by FORMAT;
        // all halves and coefficients use host numeric order, like DSP registers.
        public static readonly ushort[] DSP_HW_REGS = new ushort[0x100];

        //---------------------------------------------------------------------------------------------------------- FLIPPER HARDWARE REGISTERS
        // Physical : 0x0C000000 - 0x0C00FFFF (64 KiB register decode window).
        // Common EA: 0xCC000000 - 0xCC00FFFF, configured by the SDK's DBAT mapping.
        // Offsets  : 0x0000 CP, 0x1000 PE, 0x2000 VI, 0x3000 PI, 0x4000 MI,
        //            0x5000 DSP, 0x6000 DI, 0x6400 SI, 0x6800 EXI, 0x6C00 AI.
        // The bus implements access widths and side effects. Reserved locations
        // are not general-purpose RAM; the 0x8000 FIFO port has no storage here.
        public const uint SIZE_HW_REGS = 0x00010000;
        public static readonly uint[] HW_REGS = new uint[SIZE_HW_REGS / 4];

        // CP FIFO address/distance pairs at offsets 0x20-0x3C above store numeric
        // uints. Their bus exposes the low 16-bit port before the high port.

        //---------------------------------------------------------------------------------------------------------- GX WRITE GATHER
        // Gekko writes 0x0C008000-0x0C00801F (normally EA 0xCC008000).
        // One 32-byte burst in guest byte order; full bursts go to the PI FIFO
        // in MAIN_RAM. This hardware transport buffer is not a CPU cache.
        // One 32-byte burst, plus room for the bytes of a store that crosses
        // into the next burst (the JIT's native commit carries them over).
        public static readonly byte[] GX_WRITE_GATHER = new byte[40];

        //---------------------------------------------------------------------------------------------------------- GX READ FIFO
        // One 32-byte CP fetch from MAIN_RAM, in guest byte order. No CPU mapping.
        // The CP retains unconsumed bytes independently of the PI write gather.
        public static readonly byte[] GX_READ_FIFO = new byte[32];

        //---------------------------------------------------------------------------------------------------------- GX COMMAND REGISTERS
        // CP: 256 uint slots (1 KiB), addressed by FIFO command 0x08.
        //     Matrix/VCD aliases use slots 0x30/40/50/60; VAT aliases use the
        //     low three index bits in 0x70/80/90. Array bases/strides use A0/B0.
        // XF: 0x1058 uint slots (0x4160 bytes), indexed by XF word address;
        //     matrix/light memory 0x0000-0x0FFF, transform registers 0x1000-0x1057.
        // BP: 256 uint slots (1 KiB), low 24 bits significant, FIFO command 0x61.
        // These are separate graphics buses, not aliases of the CPU MMIO ports.
        // Words are stored in host numeric order, matching MAIN_RAM.
        public static readonly uint[] GX_CP_REGS = new uint[256];
        public static readonly uint[] GX_XF_REGS = new uint[0x1058];
        public static readonly uint[] GX_BP_REGS = new uint[256];

        // TEV color/konst banks: two banks of eight uint words (64 bytes).
        // BP E0-E7 select a bank with bit 23. Each pair holds RA then BG,
        // with two signed 11-bit components in bits 0-10 and 12-22.
        // The BP bus latch retains the last write independently of both banks.
        // No CPU mapping; words use host numeric order like the BP registers.
        public static readonly uint[] GX_TEV_REGS = new uint[16];

        //---------------------------------------------------------------------------------------------------------- GX TEXTURE MEMORY
        // Flipper texture bus: 1 MiB, two 512 KiB banks. No Gekko address mapping.
        // BP 0x60-0x63 preload 32-byte lines from MAIN_RAM; RGBA8 AR/GB lines
        // have independent even/odd destinations. BP 0x64/0x65 load palettes
        // into this same backing, with destination units of 512 bytes.
        // Numeric uint words preserve the big-endian byte lanes used by MAIN_RAM.
        public const uint SIZE_GX_TMEM = 0x00100000;
        public static readonly uint* GX_TMEM = (uint*)(UnifiedMemory.Base + MemoryLayout.GX_TMEM);

        //---------------------------------------------------------------------------------------------------------- EMBEDDED FRAMEBUFFER
        // Flipper EFB: 640 x 528 pixels, with separate color and depth planes.
        // Color stores packed guest RGB8 (R:G:B), RGBA6 (R:G:B:A), or RGB565
        // in the low 24/24/16 bits; depth uses the low 24 bits. Host numeric
        // uints give each plane 1,351,680 bytes. BP 0x43 selects interpretation;
        // changing the format preserves the stored bits, rather than colors.
        // Three-sample MSAA storage for RGB565_Z16 is not yet represented.
        // CPU aperture: physical 0x08000000-0x0BFFFFFF, normally EA 0xC8000000.
        // Address bits 2-11 select X, 12-21 select Y and bit 22 selects depth.
        // Aperture aliases reach these same planes through the PE hardware bus.
        public const int EFB_WIDTH = 640;
        public const int EFB_HEIGHT = 528;
        public const int SIZE_EFB_PLANE = EFB_WIDTH * EFB_HEIGHT * 4;
        public static readonly uint* EFB_COLOR = (uint*)(UnifiedMemory.Base + MemoryLayout.EFB_COLOR);
        public static readonly uint* EFB_DEPTH = (uint*)(UnifiedMemory.Base + MemoryLayout.EFB_DEPTH);

        //---------------------------------------------------------------------------------------------------------- CP VERTEX INPUT
        // Host-side CP payload storage; not mapped on the Gekko memory bus.
        // One vertex can contain nine matrix bytes, XYZ, NBT, two colors and
        // eight ST pairs: at most 129 FIFO bytes. Partial bursts share this slot.
        public static readonly byte[] GX_VERTEX_FIFO = new byte[129];
        // Raw FIFO vertex records. Indexed arrays remain in guest MAIN_RAM
        // until each draw snapshots its referenced ranges for the GPU.
        // Live records use the decoded VAT's packed FIFO byte stride.
        // State files retain 144-byte record slots and the original backing
        // length of 192 bytes per maximum vertex; CP owns that serialization.
        public const int GX_VERTEX_RECORD_BYTES = 144;
        public const int GX_VERTEX_STATE_BYTES = 192;
        public const int GX_MAX_VERTICES = 65535;
        public const int SIZE_GX_VERTEX_RECORDS = GX_MAX_VERTICES * GX_VERTEX_STATE_BYTES;
        public static readonly byte* GX_VERTEX_RECORDS = UnifiedMemory.Base + MemoryLayout.GX_VERTEX_RECORDS;

        //---------------------------------------------------------------------------------------------------------- BATTERY-BACKED SRAM
        // EXI      : channel 0/device 1, SRAM command address 0x20000100.
        // Size     : 64 bytes of console configuration, checksums and RTC bias.
        // Not mapped directly into the Gekko physical address space.
        public const uint SIZE_SRAM = 0x00000040;
        public static readonly byte[] SRAM = new byte[SIZE_SRAM];
    }
}
