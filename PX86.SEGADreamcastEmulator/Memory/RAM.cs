using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public static unsafe class RAM
    {
        //========================================================================================================== Reg
        // Memory Backings for CPU Registers
        public static readonly uint[] CPU_REGISTERS_SH4 = new uint[69];
        public static readonly uint[] CPU_REGISTERS_ARM7 = new uint[128];

        //========================================================================================================== Mem
        // PHYSICAL REGIONS + COMMON MIRRORS
        // Mirrors are aliases only: every region repeats in U0/P0, P1, P2 and P3.

        //----------------------------------------------------------------------------------------------------------
        // BOOT ROM
        // Physical : 0x00000000 - 0x001FFFFF
        public const int SIZE_BIOS = 0x200000;
        public static readonly uint[] BIOS = new uint[SIZE_BIOS / 4];

        //----------------------------------------------------------------------------------------------------------
        // FLASH ROM
        // Physical : 0x00200000 - 0x0021FFFF
        public const int SIZE_FLASH = 0x20000;
        public static readonly uint[] FLASH = new uint[SIZE_FLASH / 4];

        //----------------------------------------------------------------------------------------------------------
        // AICA WAVE MEMORY
        // Physical : 0x00800000 - 0x009FFFFF  (mirrored to 0x00FFFFFF)
        // ARM7     : 0x00000000 - 0x001FFFFF  (mirrored to 0x007FFFFF)
        public const int SIZE_AICA_RAM = 0x200000;
        public static readonly uint* AICA_RAM = (uint*)(UnifiedMemory.Base + MemoryLayout.AICA_RAM);

        //----------------------------------------------------------------------------------------------------------
        // PVR TEXTURE MEMORY
        // Physical : 0x04000000 - 0x047FFFFF  (64-bit path)
        // Physical : 0x05000000 - 0x057FFFFF  (32-bit path)
        public const int SIZE_PVR_VRAM = 0x800000;
        public static readonly uint* PVR_VRAM = (uint*)(UnifiedMemory.Base + MemoryLayout.PVR_VRAM);

        //----------------------------------------------------------------------------------------------------------
        // SYSTEM MEMORY
        // Physical : 0x0C000000 - 0x0CFFFFFF  (mirrored to 0x0FFFFFFF)
        public const int SIZE_MAIN_RAM = 0x1000000;
        public static readonly uint* MAIN_RAM = (uint*)(UnifiedMemory.Base + MemoryLayout.MAIN_RAM);

        // A region as the bytes the bus addresses.
        public static Span<byte> Bytes(uint[] region) => MemoryMarshal.AsBytes(region.AsSpan());
        public static Span<byte> Bytes(uint* region) =>
            new(region, region == MAIN_RAM ? SIZE_MAIN_RAM : region == PVR_VRAM ? SIZE_PVR_VRAM : SIZE_AICA_RAM);
    }
}
