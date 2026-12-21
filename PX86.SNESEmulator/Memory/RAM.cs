using System;

namespace PX86.SNESEmulator.Memory
{
    public static unsafe class RAM
    {
        //========================================================================================================== PROCESSOR REGISTERS
        // Host-only register storage; these arrays are not SNES bus memory regions.
        public static readonly byte[] CPU_REGISTERS_SCPU = new byte[0x40];
        public static readonly byte[] CPU_REGISTERS_SMP = new byte[0x20];
        public static readonly byte[] CPU_REGISTERS_GSU = new byte[0x60];

        //---------------------------------------------------------------------------------------------------------- S-CPU WORK RAM
        // CPU       : 0x7E0000 - 0x7FFFFF (128 KiB physical WRAM)
        // Mirror    : banks 00-3F and 80-BF at offsets 0x0000 - 0x1FFF.
        // WRAM data port is accessed through 0x2180-0x2183 in mapped I/O banks.
        public const int SIZE_WRAM = 0x20000;
        public static readonly byte* WRAM = UnifiedMemory.Base + MemoryLayout.WRAM;

        //---------------------------------------------------------------------------------------------------------- S-SMP AUDIO RAM
        // SMP       : 0x0000 - 0xFFFF (64 KiB ARAM, local to the SPC700)
        // IPL ROM overlays the top 64 bytes when enabled; it is not part of ARAM.
        // S-CPU communicates with the SMP through I/O ports, not a direct ARAM mapping.
        public const int SIZE_ARAM = 0x10000;
        public static readonly byte* ARAM = UnifiedMemory.Base + MemoryLayout.ARAM;

        //---------------------------------------------------------------------------------------------------------- S-PPU VIDEO RAM
        // PPU-local 64 KiB VRAM; accessed by the S-CPU through PPU data ports.
        // Does not occupy a direct S-CPU RAM address range.
        public const int SIZE_VRAM = 0x10000;
        public static readonly byte* VRAM = UnifiedMemory.Base + MemoryLayout.VRAM;

        //---------------------------------------------------------------------------------------------------------- S-PPU COLOR GENERATOR RAM
        // PPU-local 512-byte CGRAM (256 x 15-bit color entries).
        // S-CPU reaches it through 0x2121/0x2122, not direct bus memory.
        public const int SIZE_CGRAM = 0x200;
        public static readonly byte* CGRAM = UnifiedMemory.Base + MemoryLayout.CGRAM;

        //---------------------------------------------------------------------------------------------------------- S-PPU OBJECT ATTRIBUTE MEMORY
        // PPU-local 544-byte OAM (512-byte low table + 32-byte high table).
        // S-CPU accesses it via 0x2102-0x2104, not a direct RAM mapping.
        public const int SIZE_OAM = 0x220;
        public static readonly byte* OAM = UnifiedMemory.Base + MemoryLayout.OAM;
    }
}
