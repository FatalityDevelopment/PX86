namespace PX86.NESEmulator.Memory
{
    public sealed class RAM
    {
        //========================================================================================================== NES MEMORY
        // CPU internal 2 KiB, mirrored through $1FFF. Mirrors are handled by Bus, never duplicated.
        public const int SIZE_WRAM = 0x800;
        public readonly byte[] WRAM = new byte[SIZE_WRAM];

        //---------------------------------------------------------------------------------------------------------- PPU MEMORY
        // 4 KiB accommodates both ordinary two-screen mirroring and four-screen cartridges.
        // Pattern tables reside in the cartridge CHR device, not in this array.
        public const int SIZE_VRAM = 0x1000;
        public readonly byte[] VRAM = new byte[SIZE_VRAM];
        public readonly byte[] OAM = new byte[0x100];
        public readonly byte[] Palette = new byte[0x20];
    }
}
