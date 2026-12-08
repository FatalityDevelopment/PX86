using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS1Emulator.Memory
{
    public partial class TLB
    {
        // All four views refer to the same pinned backing address. Keep the
        // 4-byte packing used by native JIT loads (pointer begins at byte 12).
        // 32 bytes, not the 20 the fields need: the JITs index the table with a shift
        // instead of a multiply, and an entry never straddles a cache line.
        [StructLayout(LayoutKind.Explicit, Pack = 4, Size = 32)]
        public unsafe struct MapEntry
        {
            [FieldOffset(0)] public uint vBase;
            [FieldOffset(4)] public uint size;
            [FieldOffset(8)] public int ramType;
            [FieldOffset(12)] public byte* mem8;
            [FieldOffset(12)] public ushort* mem16;
            [FieldOffset(12)] public uint* mem32;
            [FieldOffset(12)] public ulong* mem64;
            // Reserved for native code cache binding, matching the IOP layout.
            [FieldOffset(20)] public byte* icache;
        }
        [StructLayout(LayoutKind.Sequential, Pack = 4)]
        public unsafe struct MapEntry2
        {
            // Backing array
            public uint[] backing32;
            public GCHandle handle;   // keeps the array pinned
        }

        public bool IsolatedCacheMode;
        public HWController.HWController hw = null!;
        public MapEntry IsolatedCacheEntry;
        public MapEntry[] table;
        public MapEntry2[] tableHandles;
    }
}
