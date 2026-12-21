using System.Runtime.InteropServices;

namespace PX86.SEGAGenesisEmulator.Memory
{
    public unsafe partial class TLB
    {
        [StructLayout(LayoutKind.Explicit, Pack = 4, Size = 24)]
        public struct MapEntry
        {
            [FieldOffset(0)] public uint vBase;
            [FieldOffset(4)] public int ramType;
            [FieldOffset(8)] public int region;
            [FieldOffset(12)] public byte* mem8;
            [FieldOffset(12)] public ushort* mem16;
            [FieldOffset(12)] public uint* mem32;
        }
    }
}
