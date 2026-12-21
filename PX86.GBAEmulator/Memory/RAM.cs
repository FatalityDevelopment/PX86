namespace PX86.GBAEmulator.Memory
{
    public static unsafe class RAM
    {
        //========================================================================================================== BOOT ROM
        // CPU       : 0x00000000 - 0x00003FFF (16 KiB ARM7TDMI BIOS)
        // Access is restricted while executing outside BIOS; Bus emulates the BIOS latch.
        public static readonly byte[] BIOS = new byte[0x4000];

        //---------------------------------------------------------------------------------------------------------- EXTERNAL WORK RAM
        // CPU       : 0x02000000 - 0x0203FFFF (256 KiB)
        // Mirror    : remainder of the 0x02xxxxxx region, decoded by Bus.
        public const int SIZE_EWRAM = 0x40000;
        public static readonly byte* EWRAM = UnifiedMemory.Base + MemoryLayout.EWRAM;

        //---------------------------------------------------------------------------------------------------------- INTERNAL WORK RAM
        // CPU       : 0x03000000 - 0x03007FFF (32 KiB)
        // Mirror    : remainder of the 0x03xxxxxx region, decoded by Bus.
        public const int SIZE_IWRAM = 0x8000;
        public static readonly byte* IWRAM = UnifiedMemory.Base + MemoryLayout.IWRAM;

        //---------------------------------------------------------------------------------------------------------- PALETTE RAM
        // CPU       : 0x05000000 - 0x050003FF (1 KiB BG and OBJ colors)
        // Mirror    : within the 0x05xxxxxx region through Bus.
        public const int SIZE_Palette = 0x400;
        public static readonly byte* Palette = UnifiedMemory.Base + MemoryLayout.Palette;

        //---------------------------------------------------------------------------------------------------------- VIDEO RAM
        // CPU       : 0x06000000 - 0x06017FFF (96 KiB physical VRAM)
        // Mirror    : 0x06018000 - 0x0601FFFF aliases the upper 32 KiB.
        // Mirror    : further 128 KiB windows in the 0x06xxxxxx region.
        // Bus owns the VRAM mirroring; rendering remains on Vulkan.
        public const int SIZE_VRAM = 0x18000;
        public static readonly byte* VRAM = UnifiedMemory.Base + MemoryLayout.VRAM;

        //---------------------------------------------------------------------------------------------------------- OBJECT ATTRIBUTE MEMORY
        // CPU       : 0x07000000 - 0x070003FF (1 KiB sprite/affine OAM)
        // Mirror    : within the 0x07xxxxxx region through Bus.
        public const int SIZE_OAM = 0x400;
        public static readonly byte* OAM = UnifiedMemory.Base + MemoryLayout.OAM;

        //---------------------------------------------------------------------------------------------------------- CPU REGISTERS
        // Host-only ARM7TDMI register bank, including banked modes and CPSR/SPSR.
        // Not mapped into any GBA bus address range.
        public static readonly byte[] CPU_REGISTERS = new byte[0x200];
    }
}
