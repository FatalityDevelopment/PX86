namespace PX86.GBCEmulator.Memory
{
    public sealed class RAM
    {
        // Each console instance owns its backing memory; CPU accesses go through Bus.
        public readonly byte[] CPU_REGISTERS = new byte[16];
        public readonly byte[] WRAM = new byte[0x8000];
        public readonly byte[] VRAM = new byte[0x4000];
        public readonly byte[] OAM = new byte[0xA0];
        public readonly byte[] HRAM = new byte[0x7F];
        public readonly byte[] Palette = new byte[0x80];
        public byte[] BIOS = [];
    }
}
