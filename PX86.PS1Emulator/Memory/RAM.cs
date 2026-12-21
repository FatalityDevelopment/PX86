namespace PX86.PS1Emulator.Memory
{
    public static unsafe class RAM
    {
        public static readonly uint[] CPU_REGISTERS = new uint[100];
        public static readonly uint[] GTE_REGISTERS = new uint[64];
        public const uint SIZE_RAM = 0x00200000;
        public static readonly uint* MainRAM = (uint*)(UnifiedMemory.Base + MemoryLayout.MainRAM);
        public const uint SIZE_ROM0 = 0x00080000;
        public static readonly uint* ROM0 = (uint*)(UnifiedMemory.Base + MemoryLayout.ROM0);
        public const uint SIZE_SCRATCHPAD = 0x400;
        public static readonly uint* SCRATCHPAD = (uint*)(UnifiedMemory.Base + MemoryLayout.SCRATCHPAD);
        public const uint SIZE_HW_REGS = 0x1080; // I/O registers and Expansion Region 2 (128 bytes)
        public static readonly uint* HW_REGS = (uint*)(UnifiedMemory.Base + MemoryLayout.HW_REGS);
        public const int SIZE_SPU_RAM = 0x80000;
        public static readonly ushort* SPU_RAM = (ushort*)(UnifiedMemory.Base + MemoryLayout.SPU_RAM);
        // Guest-visible BIU register only; instruction fetching does not use it.
        public const int SIZE_CACHE_CONTROL = 4;
        public static readonly uint* CACHE_CONTROL = (uint*)(UnifiedMemory.Base + MemoryLayout.CACHE_CONTROL);
    }
}
