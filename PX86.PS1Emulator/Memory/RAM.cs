namespace PX86.PS1Emulator.Memory
{
    public static class RAM
    {
        public static readonly uint[] CPU_REGISTERS = new uint[100];
        public static readonly uint[] GTE_REGISTERS = new uint[64];
        public const uint SIZE_RAM = 0x00200000;
        public static readonly uint[] MainRAM = new uint[SIZE_RAM / 4];
        public const uint SIZE_ROM0 = 0x00080000;
        public static readonly uint[] ROM0 = new uint[SIZE_ROM0 / 4];
        public const uint SIZE_SCRATCHPAD = 0x400;
        public static readonly uint[] SCRATCHPAD = new uint[SIZE_SCRATCHPAD / 4];
        public const uint SIZE_HW_REGS = 0x1080; // I/O registers and Expansion Region 2 (128 bytes)
        public static readonly uint[] HW_REGS = new uint[SIZE_HW_REGS / 4];
        public const int SIZE_SPU_RAM = 0x80000;
        public static readonly ushort[] SPU_RAM = new ushort[SIZE_SPU_RAM / 2];
        public static readonly uint[] ICACHE_DATA = new uint[1024];
        public static readonly uint[] ICACHE_TAG = new uint[256];
        public static readonly uint[] CACHE_CONTROL = new uint[1];
    }
}
