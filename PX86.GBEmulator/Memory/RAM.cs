namespace PX86.GBEmulator.Memory
{
    public sealed unsafe class RAM
    {
        //========================================================================================================== CPU REGISTERS
        // Host backing for the SM83 register file; not a guest memory region.
        public readonly byte[] CPU_REGISTERS = new byte[16];

        //---------------------------------------------------------------------------------------------------------- WORK RAM
        // CPU       : 0xC000 - 0xDFFF (bank 0 and switchable bank 1)
        // Mirror    : 0xE000 - 0xFDFF (echo of 0xC000 - 0xDDFF)
        // Backing   : 0x8000 bytes; bank selection and echo mapping belong to Bus.
        public const int SIZE_WRAM = 0x8000;
        public readonly byte* WRAM = UnifiedMemory.Base + MemoryLayout.WRAM;

        //---------------------------------------------------------------------------------------------------------- VIDEO RAM
        // CPU       : 0x8000 - 0x9FFF
        // Backing   : 0x4000 bytes (two 8 KiB banks); DMG uses bank 0.
        // CPU access restrictions and bank selection are handled by Bus/PPU.
        public const int SIZE_VRAM = 0x4000;
        public readonly byte* VRAM = UnifiedMemory.Base + MemoryLayout.VRAM;

        //---------------------------------------------------------------------------------------------------------- OBJECT ATTRIBUTE MEMORY
        // CPU       : 0xFE00 - 0xFE9F
        // Unusable  : 0xFEA0 - 0xFEFF (not part of OAM).
        public const int SIZE_OAM = 0xA0;
        public readonly byte* OAM = UnifiedMemory.Base + MemoryLayout.OAM;

        //---------------------------------------------------------------------------------------------------------- HIGH RAM
        // CPU       : 0xFF80 - 0xFFFE
        // CPU 0xFFFF is the IE register, not part of HRAM.
        public const int SIZE_HRAM = 0x7F;
        public readonly byte* HRAM = UnifiedMemory.Base + MemoryLayout.HRAM;

        //---------------------------------------------------------------------------------------------------------- PALETTE DATA
        // PPU-local palette data, not an independently mapped CPU memory window.
        // Color-model palette registers are reached through the PPU I/O interface.
        public const int SIZE_Palette = 0x80;
        public readonly byte* Palette = UnifiedMemory.Base + MemoryLayout.Palette;

        //---------------------------------------------------------------------------------------------------------- BOOT ROM
        // CPU       : 0x0000 - 0x00FF while the DMG boot ROM is mapped.
        // Loaded image length is variable; the Bus controls boot ROM visibility.
        public byte[] BIOS = [];
    }
}
