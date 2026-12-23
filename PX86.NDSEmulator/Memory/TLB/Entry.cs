using System.Runtime.InteropServices;

namespace PX86.NDSEmulator.Memory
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
            // RAM_TYPE_DBGWATCH: the page's own type (Debugger/TLBWatches.cs).
            [FieldOffset(20)] public int watchType;
        }

        public readonly MapEntry[] table = new MapEntry[1 << 20];
    }
}
