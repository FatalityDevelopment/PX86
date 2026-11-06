namespace PX86.GBCEmulator.Memory
{
    public sealed class RAM
    {
        //========================================================================================================== CPU REGISTERS
        // Host backing for the SM83 register file; not a guest memory region.
        public readonly byte[] CPU_REGISTERS = new byte[16];

        //---------------------------------------------------------------------------------------------------------- WORK RAM
        // CPU       : 0xC000 - 0xCFFF (fixed bank 0)
        // CPU       : 0xD000 - 0xDFFF (switchable bank 1-7)
        // Mirror    : 0xE000 - 0xFDFF (echo of the corresponding WRAM banks)
        // Backing   : 8 banks x 4 KiB; Bus handles SVBK selection and echo mapping.
        public readonly byte[] WRAM = new byte[0x8000];

        //---------------------------------------------------------------------------------------------------------- VIDEO RAM
        // CPU       : 0x8000 - 0x9FFF
        // Backing   : 2 banks x 8 KiB, selected through VBK (0xFF4F).
        // PPU access restrictions and the selected bank are handled by Bus.
        public readonly byte[] VRAM = new byte[0x4000];

        //---------------------------------------------------------------------------------------------------------- OBJECT ATTRIBUTE MEMORY
        // CPU       : 0xFE00 - 0xFE9F
        // Unusable  : 0xFEA0 - 0xFEFF (not part of OAM).
        public readonly byte[] OAM = new byte[0xA0];

        //---------------------------------------------------------------------------------------------------------- HIGH RAM
        // CPU       : 0xFF80 - 0xFFFE
        // CPU 0xFFFF is the IE register, not part of HRAM.
        public readonly byte[] HRAM = new byte[0x7F];

        //---------------------------------------------------------------------------------------------------------- COLOR PALETTE RAM
        // 0x40 bytes BG + 0x40 bytes OBJ; accessed through indexed PPU I/O registers.
        // Palette data is not a direct CPU-addressable RAM window.
        public readonly byte[] Palette = new byte[0x80];

        //---------------------------------------------------------------------------------------------------------- BOOT ROM
        // CPU       : 0x0000 - 0x00FF and 0x0200 - 0x08FF while CGB BIOS is mapped.
        // Actual loaded image length varies; Bus owns the boot ROM overlay.
        public byte[] BIOS = [];
    }
}
