using System.Runtime.InteropServices;

namespace PX86.N64Emulator.Memory
{
    public static unsafe class RAM
    {
        //========================================================================================================== VR4300 REGISTERS
        // Host-only 64-bit register backing; no CPU or RCP physical address maps here.
        public static readonly ulong[] CPU_REGISTERS = new ulong[68];

        //---------------------------------------------------------------------------------------------------------- RDRAM
        // Physical  : 0x00000000 - 0x007FFFFF (8 MiB maximum backing)
        // Installed : 0x00000000 - 0x003FFFFF (4 MiB standard)
        // Installed : 0x00000000 - 0x007FFFFF (8 MiB with Expansion Pak)
        // KSEG0     : 0x80000000 - 0x807FFFFF (cached direct physical mapping)
        // KSEG1     : 0xA0000000 - 0xA07FFFFF (uncached direct physical mapping)
        // Only InstalledRDRAMSize is guest-visible; Vulkan imports this same backing.
        public const uint RDRAMSize = 0x800000;
        public const uint RDRAMAlignment = 0x10000;
        private static readonly uint[] rdramStorage = new uint[(RDRAMSize + RDRAMAlignment) / 4];
        public static Span<uint> RDRAM => new(RDRAMPtr, (int)RDRAMSize / 4);
        public static uint InstalledRDRAMSize = RDRAMSize;

        //---------------------------------------------------------------------------------------------------------- SIGNAL PROCESSOR DATA MEMORY
        // Physical  : 0x04000000 - 0x04000FFF (4 KiB RSP DMEM)
        // CPU KSEG1 : 0xA4000000 - 0xA4000FFF; SP DMA uses physical addresses.
        public const uint SPMemorySize = 0x1000;
        public static readonly uint[] SP_DMEM = new uint[SPMemorySize / 4];

        //---------------------------------------------------------------------------------------------------------- SIGNAL PROCESSOR INSTRUCTION MEMORY
        // Physical  : 0x04001000 - 0x04001FFF (4 KiB RSP IMEM)
        // CPU KSEG1 : 0xA4001000 - 0xA4001FFF; RSP executes its microcode here.
        public static readonly uint[] SP_IMEM = new uint[SPMemorySize / 4];

        //---------------------------------------------------------------------------------------------------------- PINNED MEMORY VIEWS
        // Native byte-addressed views into the same physical backing stores above.
        // The RDRAM view is 64 KiB aligned for imported Vulkan buffer requirements.
        // These pins do not allocate additional guest-visible memory regions.
        private static readonly GCHandle RDRAMPin = GCHandle.Alloc(rdramStorage, GCHandleType.Pinned);
        private static readonly GCHandle SPDMEMPin = GCHandle.Alloc(SP_DMEM, GCHandleType.Pinned);
        private static readonly GCHandle SPIMEMPin = GCHandle.Alloc(SP_IMEM, GCHandleType.Pinned);
        public static readonly byte* RDRAMPtr = (byte*)(((nuint)RDRAMPin.AddrOfPinnedObject() + RDRAMAlignment - 1) & ~(nuint)(RDRAMAlignment - 1));
        public static readonly byte* SPDMEMPtr = (byte*)SPDMEMPin.AddrOfPinnedObject();
        public static readonly byte* SPIMEMPtr = (byte*)SPIMEMPin.AddrOfPinnedObject();
    }
}
