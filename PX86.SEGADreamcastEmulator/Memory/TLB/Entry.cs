using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public unsafe partial class TLB
    {
        // All views refer to the same pinned backing address. 32 bytes: the JIT indexes the
        // table with a shift, and an entry never straddles a cache line.
        [StructLayout(LayoutKind.Explicit, Pack = 4, Size = 32)]
        public struct MapEntry
        {
            [FieldOffset(0)] public uint vBase;
            [FieldOffset(4)] public uint size;
            [FieldOffset(8)] public int ramType;
            [FieldOffset(12)] public byte* mem8;
            [FieldOffset(12)] public ushort* mem16;
            [FieldOffset(12)] public uint* mem32;
            // Code-cached region backing the page (REGION_*), 0 for the rest.
            [FieldOffset(28)] public int region;
        }
    }
}
