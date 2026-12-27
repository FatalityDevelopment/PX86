using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.Memory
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
            // The EE code cache (ICache entries) covering this backing, for the stores'
            // self-modifying-code test: filled once when the EE JIT binds its code-cached
            // RAMs (main RAM's for every page no other code-cached RAM backs, as the
            // store's own backing choice defaulted). Lives in the entry's padding.
            [FieldOffset(20)] public byte* icache;
            // The IOP's table: the backing less vBase, so [bias + address] is the byte (0 = unmapped).
            [FieldOffset(20)] public byte* bias;
            // A watched page's bitmaps (RAM_TYPE_WATCH_*): their byte offset in the watch pool
            // (Debugger MemoryWatches). Lives in the entry's padding.
            [FieldOffset(28)] public int watchSlot;
        }

        // Single source of truth for R3000A cache-isolation state (SR bit 16).
        // The backing int is pinned so the IOP x86 JIT reads and writes it
        // directly from emitted code (MTC0) with no managed call, while the
        // interpreter uses the property over the identical memory. The two
        // views share one location and therefore can never desync.
        private readonly int[] _isolatedCacheModeStore = new int[1];
        private GCHandle _isolatedCacheModeHandle;
        public unsafe int* IsolatedCacheModePtr;

        public bool IsolatedCacheMode
        {
            get => _isolatedCacheModeStore[0] != 0;
            set => _isolatedCacheModeStore[0] = value ? 1 : 0;
        }

        public unsafe void PinIsolatedCacheMode()
        {
            if (!_isolatedCacheModeHandle.IsAllocated)
                _isolatedCacheModeHandle = GCHandle.Alloc(_isolatedCacheModeStore, GCHandleType.Pinned);
            IsolatedCacheModePtr = (int*)_isolatedCacheModeHandle.AddrOfPinnedObject();
        }

        public MapEntry[] table;
        public MapEntry IsolatedCacheEntry;
    }
}
