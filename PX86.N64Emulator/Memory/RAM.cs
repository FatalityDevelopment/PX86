using System.Runtime.InteropServices;

namespace PX86.N64Emulator.Memory
{
    public static unsafe class RAM
    {
        // Backing stores are native-width arrays; all byte addresses index the pinned views.
        public static readonly ulong[] CPU_REGISTERS = new ulong[68];
        // Vulkan imports this same backing; no second RDRAM image is maintained.
        // Keep the aligned view in native words, exactly as the CPU mappings expect.
        public const uint RDRAMAlignment = 0x10000;
        private static readonly uint[] rdramStorage = new uint[(RDRAMSize + RDRAMAlignment) / 4];
        public static Span<uint> RDRAM => new(RDRAMPtr, (int)RDRAMSize / 4);
        public static readonly uint[] SP_DMEM = new uint[0x1000 / 4];
        public static readonly uint[] SP_IMEM = new uint[0x1000 / 4];
        public const uint RDRAMSize = 0x800000; // Maximum backing and Vulkan import size.
        public static uint InstalledRDRAMSize = RDRAMSize; // 4 MiB or 8 MiB; only changes on cold start.
        public const uint SPMemorySize = 0x1000;

        private static readonly GCHandle RDRAMPin = GCHandle.Alloc(rdramStorage, GCHandleType.Pinned);
        private static readonly GCHandle SPDMEMPin = GCHandle.Alloc(SP_DMEM, GCHandleType.Pinned);
        private static readonly GCHandle SPIMEMPin = GCHandle.Alloc(SP_IMEM, GCHandleType.Pinned);
        public static readonly byte* RDRAMPtr = (byte*)(((nuint)RDRAMPin.AddrOfPinnedObject() + RDRAMAlignment - 1) & ~(nuint)(RDRAMAlignment - 1));
        public static readonly byte* SPDMEMPtr = (byte*)SPDMEMPin.AddrOfPinnedObject();
        public static readonly byte* SPIMEMPtr = (byte*)SPIMEMPin.AddrOfPinnedObject();

    }
}
