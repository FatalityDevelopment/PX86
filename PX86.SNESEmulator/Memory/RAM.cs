using System;

namespace PX86.SNESEmulator.Memory
{
    public static class RAM
    {
        //========================================================================================================== Register Memory
        // CPU register backings remain byte-oriented. Each CPU owns its own register layout.
        public static readonly byte[] CPU_REGISTERS_SCPU = new byte[0x40];
        public static readonly byte[] CPU_REGISTERS_SMP = new byte[0x20];
        public static readonly byte[] CPU_REGISTERS_GSU = new byte[0x60];

        //========================================================================================================== Memory Regions
        // Physical memory only. Mirrored address ranges must not allocate duplicate storage.

        //---------------------------------------------------------------------------------------------------------- S-CPU WRAM
        // Banks 7E:0000-7F:FFFF, mirrored in 00-3F/80-BF:0000-1FFF.
        public const int SIZE_WRAM = 0x20000;
        public static readonly byte[] WRAM = new byte[SIZE_WRAM];

        //---------------------------------------------------------------------------------------------------------- S-SMP ARAM
        // SMP 0000-FFFF. The 64-byte startup protocol is implemented by SMP.IPLInit() and IPLRunX().
        public const int SIZE_ARAM = 0x10000;
        public static readonly byte[] ARAM = new byte[SIZE_ARAM];

        //---------------------------------------------------------------------------------------------------------- PPU VRAM
        // PPU-local storage. The S-CPU reaches it through PPU registers, not directly.
        public const int SIZE_VRAM = 0x10000;
        public static readonly byte[] VRAM = new byte[SIZE_VRAM];

        //---------------------------------------------------------------------------------------------------------- PPU CGRAM
        public const int SIZE_CGRAM = 0x200;
        public static readonly byte[] CGRAM = new byte[SIZE_CGRAM];

        //---------------------------------------------------------------------------------------------------------- PPU OAM
        public const int SIZE_OAM = 0x220;
        public static readonly byte[] OAM = new byte[SIZE_OAM];
    }
}
