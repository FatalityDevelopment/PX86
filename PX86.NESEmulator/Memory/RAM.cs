namespace PX86.NESEmulator.Memory
{
    public sealed unsafe class RAM
    {
        //========================================================================================================== CPU WORK RAM
        // CPU       : 0x0000 - 0x07FF (2 KiB physical SRAM)
        // Mirror    : 0x0800 - 0x1FFF (three 2 KiB mirrors)
        // Cartridge PRG RAM at 0x6000 - 0x7FFF is owned by the cartridge, not here.
        public const int SIZE_WRAM = 0x800;
        public readonly byte* WRAM = UnifiedMemory.Base + MemoryLayout.WRAM;

        //---------------------------------------------------------------------------------------------------------- PPU NAMETABLE RAM
        // PPU       : 0x2000 - 0x2FFF (four 1 KiB nametable slots)
        // Mirror    : 0x3000 - 0x3EFF
        // Backing   : 4 KiB supports two-screen and four-screen cartridge mirroring.
        // Pattern tables at 0x0000 - 0x1FFF are handled by the cartridge CHR device.
        public const int SIZE_VRAM = 0x1000;
        public readonly byte* VRAM = UnifiedMemory.Base + MemoryLayout.VRAM;

        //---------------------------------------------------------------------------------------------------------- PPU OBJECT ATTRIBUTE MEMORY
        // PPU-local 256-byte sprite OAM; CPU uses 0x2003/0x2004 or OAM DMA.
        // No direct CPU address range maps this storage.
        public const int SIZE_OAM = 0x100;
        public readonly byte* OAM = UnifiedMemory.Base + MemoryLayout.OAM;

        //---------------------------------------------------------------------------------------------------------- PPU PALETTE RAM
        // PPU       : 0x3F00 - 0x3F1F (32 bytes)
        // Mirror    : 0x3F20 - 0x3FFF; universal background-color aliases apply.
        // CPU reaches this through PPU address/data registers, not direct RAM.
        public const int SIZE_Palette = 0x20;
        public readonly byte* Palette = UnifiedMemory.Base + MemoryLayout.Palette;
    }
}
