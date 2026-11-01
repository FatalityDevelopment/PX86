namespace PX86.GBAEmulator.Memory
{
    // Physical GBA memory backing. The Bus owns address decoding and mirroring;
    // these arrays hold each physical region only once.
    public static class RAM
    {
        // ARM7TDMI BIOS: 16 KiB at 0x00000000-0x00003FFF.
        // BIOS reads outside the BIOS execution region use the latched bus value.
        public static readonly byte[] BIOS = new byte[0x4000];

        // External Work RAM: 256 KiB at 0x02000000-0x0203FFFF.
        // Mirrored through the 0x02xxxxxx address region.
        public static readonly byte[] EWRAM = new byte[0x40000];

        // Internal Work RAM: 32 KiB at 0x03000000-0x03007FFF.
        // Mirrored through the 0x03xxxxxx address region.
        public static readonly byte[] IWRAM = new byte[0x8000];

        // Background/OBJ palette RAM: 1 KiB at 0x05000000-0x050003FF.
        // Stores palette entries; pixel compositing remains on the Vulkan GPU.
        public static readonly byte[] Palette = new byte[0x400];

        // Video RAM: 96 KiB at 0x06000000-0x06017FFF.
        // The Bus maps the GBA's special 96 KiB VRAM mirror behavior.
        // The renderer uploads VRAM state; it does not draw pixels on the CPU.
        public static readonly byte[] VRAM = new byte[0x18000];

        // Object Attribute Memory: 1 KiB at 0x07000000-0x070003FF.
        // Contains sprite attributes and affine parameters.
        public static readonly byte[] OAM = new byte[0x400];

        // Emulator-only ARM7TDMI register storage: 512 bytes, not GBA-mapped RAM.
        // The CPU pins this array for registers, banked registers, and CPSR/SPSR.
        public static readonly byte[] CPU_REGISTERS = new byte[0x200];
    }
}
