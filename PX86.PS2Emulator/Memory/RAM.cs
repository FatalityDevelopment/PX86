namespace PX86.PS2Emulator.Memory
{
    public static unsafe class RAM
    {
        //========================================================================================================== Register Memory
        // Memory Backings for CPU Registers
        public static readonly uint[] CPU_REGISTERS_EE = new uint[300];
        public static readonly uint[] CPU_REGISTERS_IOP = new uint[100];
        // Native, with the tables the emitted code reads off it (Vu0NearMemory).
        public const int SIZE_CPU_REGISTERS_VU0 = 200 * sizeof(uint);
        public static readonly uint* CPU_REGISTERS_VU0 = Vu0NearMemory.Registers;
        public static readonly uint[] CPU_REGISTERS_VU1 = new uint[200];

        //========================================================================================================== Memory Regions
        // PHYSICAL REGIONS + COMMON MIRRORS
        // Mirrors are aliases only. Do not allocate duplicate backing arrays for them.

        //----------------------------------------------------------------------------------------------------------
        // HLE MEMORY
        // Physical : 0x05390000 - 0x0539FFFF
        public const uint SIZE_HLE_RAM = 0x00010000;
        public static readonly uint[] HLE_RAM = new uint[SIZE_HLE_RAM / 4];

        //----------------------------------------------------------------------------------------------------------
        // EXPANSION PACK MEMORY
        // Physical : 0x05400000 - 0x058FFFFF
        public const uint SIZE_EE_EXPANSION_RAM = 0x00400000;
        public static readonly uint* EE_EXPANSION_RAM = (uint*)(UnifiedMemory.Base + MemoryLayout.EE_EXPANSION_RAM);

        //----------------------------------------------------------------------------------------------------------
        // EE MAIN RAM
        // Physical : 0x00000000 - 0x01FFFFFF  (32MB)
        // Mirror   : 0x20000000 - 0x21FFFFFF  (uncached)
        // Mirror   : 0x30000000 - 0x31FFFFFF  (uncached accelerated)
        // KSEG0    : 0x80000000 - 0x81FFFFFF  (cached)
        // KSEG1    : 0xA0000000 - 0xA1FFFFFF  (uncached)
        public const uint SIZE_EE = 0x02000000;
        public static readonly uint* EE = (uint*)(UnifiedMemory.Base + MemoryLayout.EE);

        //----------------------------------------------------------------------------------------------------------
        // EE SCRATCHPAD
        // Physical : 0x70000000 - 0x70003FFF
        public const uint SIZE_EE_SCRATCHPAD = 0x00004000;
        public static readonly uint* EE_SCRATCHPAD = (uint*)(UnifiedMemory.Base + MemoryLayout.EE_SCRATCHPAD);

        //----------------------------------------------------------------------------------------------------------
        // EE HARDWARE REGISTERS
        // Physical : 0x10000000 - 0x1000FFFF
        // Mirror   : 0xB0000000 - 0xB000FFFF
        public const uint SIZE_HW_REGS = 0x00010000;
        public static readonly uint[] HW_REGS = new uint[SIZE_HW_REGS / 4];

        //----------------------------------------------------------------------------------------------------------
        // GS PRIVILEGED REGISTERS
        // Physical : 0x12000000 - 0x12001FFF
        // Mirror   : 0xB2000000 - 0xB2001FFF
        public const uint SIZE_GS_REGS = 0x00002000;
        public static readonly uint[] GS_REGS = new uint[SIZE_GS_REGS / 4];

        //----------------------------------------------------------------------------------------------------------
        // BIOS ROM0
        // Physical : 0x1FC00000 - 0x1FFFFFFF
        // Mirror   : 0x9FC00000 - 0x9FFFFFFF
        // Mirror   : 0xBFC00000 - 0xBFFFFFFF
        public const uint SIZE_ROM0 = 0x00400000;
        public static readonly uint* ROM0 = (uint*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(SIZE_ROM0);

        //----------------------------------------------------------------------------------------------------------
        // ROM1
        // Physical : 0x1E000000 - 0x1E03FFFF
        // Mirror   : 0x9E000000 - 0x9E03FFFF
        // Mirror   : 0xBE000000 - 0xBE03FFFF
        public const uint SIZE_ROM1 = 0x00040000;
        public static readonly uint[] ROM1 = new uint[SIZE_ROM1 / 4];

        //----------------------------------------------------------------------------------------------------------
        // ROM2
        // Physical : 0x1E400000 - 0x1E47FFFF    // matches your working model
        // Mirror   : 0x9E400000 - 0x9E47FFFF
        // Mirror   : 0xBE400000 - 0xBE47FFFF
        public const uint SIZE_ROM2 = 0x00080000;
        public static readonly uint[] ROM2 = new uint[SIZE_ROM2 / 4];

        //----------------------------------------------------------------------------------------------------------
        // EROM
        // Physical : 0x1A000000 - 0x1A1BFFFF    // matches your working model
        // Mirror   : 0xBA000000 - 0xBA1BFFFF
        public const uint SIZE_EROM = 0x001C0000;
        public static readonly uint[] EROM = new uint[SIZE_EROM / 4];

        //----------------------------------------------------------------------------------------------------------
        // NVM
        // Physical : n/a
        // Mirror   : n/a
        public const uint SIZE_NVM = 0x00000400;
        public static readonly uint[] NVM = new uint[SIZE_NVM / 4];

        //----------------------------------------------------------------------------------------------------------
        // IOP RAM
        // EE View  : 0x1C000000 - 0x1C1FFFFF
        // Mirror   : 0xBC000000 - 0xBC1FFFFF
        public const uint SIZE_IOP = 0x00200000;
        public static readonly uint* IOP = (uint*)(UnifiedMemory.Base + MemoryLayout.IOP);

        //----------------------------------------------------------------------------------------------------------
        // PS1 Expansion RAM
        // EE View  : 0x1F000000 - 0x1C00FFFF
        // Mirror   : 0x9F000000 - 0x9C00FFFF
        // Mirror   : 0xBF000000 - 0xBC00FFFF
        public const uint SIZE_PS1_EXPANSION = 0x00010000;
        public static readonly uint* PS1_EXPANSION = (uint*)(UnifiedMemory.Base + MemoryLayout.PS1_EXPANSION);

        //----------------------------------------------------------------------------------------------------------
        // IOP SCRATCHPAD
        // Physical : 0x1F800000 - 0x1F8003FF (IOP-local canonical)
        // Mirror   : 0xBF800000 - 0xBF8003FF
        public const uint SIZE_IOP_SCRATCHPAD = 0x00001000;
        public static readonly uint* IOP_SCRATCHPAD = (uint*)(UnifiedMemory.Base + MemoryLayout.IOP_SCRATCHPAD);

        //----------------------------------------------------------------------------------------------------------
        // CDVD REGISTERS
        // Physical : 0x1F402000 - 0x1F402FFF
        public const uint SIZE_CDVD_REGS = 0x00001000;
        public static readonly uint[] CDVD_REGS = new uint[SIZE_CDVD_REGS / 4];

        //----------------------------------------------------------------------------------------------------------
        // IOP HARDWARE REGISTERS
        // Physical : 0x1F801000 - 0x1F81FFFF  (128 KB)
        // Mirror   : 0xBF801000 - 0xBF81FFFF
        public const uint SIZE_IOP_HW_REGS = 0x00010000; // 128 KB
        public static readonly uint[] IOP_HW_REGS = new uint[SIZE_IOP_HW_REGS / 4];

        //----------------------------------------------------------------------------------------------------------
        // SPU2 RAM / WINDOW
        // Physical : 0x1F900000 - 0x1F902FFF
        // Mirror   : 0xBF900000 - 0xBF902FFF
        public const uint SIZE_SPU2_REGS = 0x00003000;
        public static readonly uint[] SPU2_REGS = new uint[SIZE_SPU2_REGS / 4];

        //----------------------------------------------------------------------------------------------------------
        // SPU2 RAM / WINDOW
        // Physical : N/A - N/A
        // Mirror   : N/A - N/A
        public const uint SIZE_SPU2_RAM = 0x00200000;
        public static readonly uint* SPU2_RAM = (uint*)(UnifiedMemory.Base + MemoryLayout.SPU2_RAM);

        //----------------------------------------------------------------------------------------------------------
        // CONFIG REGISTERS
        // Physical : 0x1F801000 - 0x1F801FFF
        // Mirror   : 0xBF801000 - 0xBF801FFF
        public const uint SIZE_CONFIG_REGS = 0x00001000;
        public static readonly uint[] CONFIG_REGS = new uint[SIZE_CONFIG_REGS / 4];

        //----------------------------------------------------------------------------------------------------------
        // KSEG3 / CPU CONTROL AREA
        // Physical : 0xFFFE0000 - 0xFFFFFFFF
        // Special CPU control / cache-related region. Small explicit region is fine for decode completeness.
        public const uint SIZE_KSEG3 = 0x00020000;
        public static readonly uint* KSEG3 = (uint*)(UnifiedMemory.Base + MemoryLayout.KSEG3);

        //----------------------------------------------------------------------------------------------------------
        // 0x0BC1xxxx SPECIAL WINDOW
        // Base     : 0x0BC10000
        // Size here is a placeholder decode page. If your working model already treats this as a page-sized region,
        // keep it explicit until you discover the exact device semantics.
        public const uint SIZE_0BC1 = 0x00010000;
        public static readonly uint* _0BC1 = (uint*)(UnifiedMemory.Base + MemoryLayout._0BC1);

        //----------------------------------------------------------------------------------------------------------
        // VU0 MEMORIES
        // MicroMem : 0x11000000 – 0x11000FFF 4KB code
        // DataMem  : 0x11004000 – 0x11004FFF 4KB data
        public const uint SIZE_VU0_CODE = 0x00001000;
        public static readonly uint[] VU0_CODE = new uint[SIZE_VU0_CODE / 4];

        public const uint SIZE_VU0_DATA = 0x00001000;
        public static readonly uint[] VU0_DATA = new uint[SIZE_VU0_DATA / 4];

        //----------------------------------------------------------------------------------------------------------
        // VU1 MEMORIES
        // MicroMem : 0x11008000 – 0x1100BFFF 16KB code
        // DataMem  : 0x1100C000 – 0x1100FFFF 16KB data
        public const uint SIZE_VU1_CODE = 0x00004000;
        public static readonly uint[] VU1_CODE = new uint[SIZE_VU1_CODE / 4];

        public const uint SIZE_VU1_DATA = 0x00004000;
        public static readonly uint[] VU1_DATA = new uint[SIZE_VU1_DATA / 4];

        //----------------------------------------------------------------------------------------------------------
        // GS LOCAL MEMORY (eDRAM / video memory)
        // Size : 4MB
        public const uint SIZE_GS_LOCAL = 0x00400000;
        public static readonly uint* GS_LOCAL = (uint*)(UnifiedMemory.Base + MemoryLayout.GS_LOCAL);

        //----------------------------------------------------------------------------------------------------------
        // IOP SIF REGISTERS
        // Physical : 0x1D000000 - 0x1D0000FF
        // Mirror   : 0xBD000000 - 0xBD0000FF
        // Size     : 0x00000100
        public const uint SIZE_IOP_SIF = 0x00000100;
        public static readonly uint[] IOP_SIF = new uint[SIZE_IOP_SIF / 4];

        //----------------------------------------------------------------------------------------------------------
        // IOP KSEG3 (CPU-local, not shared with EE)
        // Virtual : 0xFFFE0000 - 0xFFFFFFFF
        // Mirror  : (none)
        // Size    : 0x00020000  // 128 KB, same as EE KSEG3
        public const uint SIZE_IOP_KSEG3 = 0x00020000;
        public static readonly uint* IOP_KSEG3 = (uint*)(UnifiedMemory.Base + MemoryLayout.IOP_KSEG3);

        //----------------------------------------------------------------------------------------------------------
        // IOP ISC (Isolated Cache, not a designated memory region)
        // Virtual : n/a
        // Mirror  : (none)
        public const uint SIZE_IOP_ISC = 0x00010000;
        public static readonly uint* IOP_ISC = (uint*)(UnifiedMemory.Base + MemoryLayout.IOP_ISC);

        //----------------------------------------------------------------------------------------------------------
        // DEV9 / Expansion Bus
        // Physical : 0x1E000000 - 0x1EFFFFFF
        // Mirror   : (none)
        // Size     : 0x01000000
        public const uint SIZE_DEV9 = 0x01000000;
        public static readonly uint* DEV9 = (uint*)(UnifiedMemory.Base + MemoryLayout.DEV9);

        // A region as the bytes the bus addresses.
        public static Span<byte> Bytes(uint* region, uint size) => new(region, (int)size);

        // The words of a region the TLB handed out.
        public static int Words(uint* region)
        {
            if (region == EE) return (int)(SIZE_EE / 4);
            if (region == ROM0) return (int)(SIZE_ROM0 / 4);
            if (region == IOP) return (int)(SIZE_IOP / 4);
            if (region == EE_EXPANSION_RAM) return (int)(SIZE_EE_EXPANSION_RAM / 4);
            if (region == EE_SCRATCHPAD) return (int)(SIZE_EE_SCRATCHPAD / 4);
            if (region == IOP_SCRATCHPAD) return (int)(SIZE_IOP_SCRATCHPAD / 4);
            if (region == IOP_KSEG3) return (int)(SIZE_IOP_KSEG3 / 4);
            if (region == IOP_ISC) return (int)(SIZE_IOP_ISC / 4);
            if (region == PS1_EXPANSION) return (int)(SIZE_PS1_EXPANSION / 4);
            if (region == KSEG3) return (int)(SIZE_KSEG3 / 4);
            if (region == _0BC1) return (int)(SIZE_0BC1 / 4);
            if (region == DEV9) return (int)(SIZE_DEV9 / 4);
            foreach ((nint address, int words) in pinned)
                if (address == (nint)region) return words;
            return 0;
        }

        // The regions that keep arrays of their own (device registers, VU memories, ROMs, NVM),
        // each pinned once for the life of the process.
        private static readonly List<(nint Address, int Words)> pinned = [];

        public static uint* Pin(uint[] region)
        {
            uint* address = (uint*)System.Runtime.InteropServices.GCHandle.Alloc(region,
                System.Runtime.InteropServices.GCHandleType.Pinned).AddrOfPinnedObject();
            foreach ((nint known, int words) in pinned)
                if (known == (nint)address) return address;
            pinned.Add(((nint)address, region.Length));
            return address;
        }

        public static void FlushRAM(uint* ram, uint startAddr, uint endAddr)
        {
            for (uint i = startAddr / 4; i < endAddr / 4; i++)
                ram[i] = 0;
        }
    }

}
