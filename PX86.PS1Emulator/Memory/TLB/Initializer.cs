using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS1Emulator.Memory
{
    public partial class TLB
    {
        unsafe private void MapRegion(uint vStart, uint size, uint[] backing, int ramType, uint pOffset = 0)
        {
            ulong v = vStart;
            ulong vEnd = (ulong)vStart + (ulong)size;

            GCHandle handle = GCHandle.Alloc(backing, GCHandleType.Pinned);
            pins.Add(handle);
            uint* p32 = (uint*)handle.AddrOfPinnedObject();

            while (v < vEnd)
            {
                uint va = (uint)v;          // safe: v < 0x1_0000_0000
                int idx = (int)(va >> 12);  // 4 KB page index

                ref MapEntry e = ref table[idx];
                ref MapEntry2 e2 = ref tableHandles[idx];

                e.vBase = vStart - pOffset;
                e.size = size + pOffset;
                e.ramType = ramType;

                e.mem32 = p32;

                e2.backing32 = backing;
                e2.handle = handle;

                v += 0x1000UL;              // next 4 KB page
            }
        }
        private void Initialize_CPU_Table()
        {
            unsafe
            {
                GCHandle handle = GCHandle.Alloc(RAM.ICACHE_DATA, GCHandleType.Pinned);
                pins.Add(handle);
                IsolatedCacheEntry.vBase = 0;
                IsolatedCacheEntry.size = (uint)RAM.ICACHE_DATA.Length * 4;
                IsolatedCacheEntry.ramType = RAM_TYPE_UNCACHED;
                IsolatedCacheEntry.mem32 = (uint*)handle.AddrOfPinnedObject();
            }

            for (uint mirror = 0; mirror < 0x00800000; mirror += RAM.SIZE_RAM)
            {
                MapRegion(mirror, RAM.SIZE_RAM, RAM.MainRAM, RAM_TYPE_CACHED);
                MapRegion(0x80000000u + mirror, RAM.SIZE_RAM, RAM.MainRAM, RAM_TYPE_CACHED);
                MapRegion(0xA0000000u + mirror, RAM.SIZE_RAM, RAM.MainRAM, RAM_TYPE_UNCACHED);
            }

            // Expansion Regions 1 and 3: no external ROM/RAM fitted.
            // Use physical addresses for hardware dispatch, without allocating expansion memory.
            uint[] expansion = Array.Empty<uint>();

            MapRegion(0x1F000000u, 0x00800000u, expansion, RAM_TYPE_HW, 0x1F000000u);
            MapRegion(0x9F000000u, 0x00800000u, expansion, RAM_TYPE_HW, 0x1F000000u);
            MapRegion(0xBF000000u, 0x00800000u, expansion, RAM_TYPE_HW, 0x1F000000u);

            MapRegion(0x1FA00000u, 0x00200000u, expansion, RAM_TYPE_HW, 0x1FA00000u);
            MapRegion(0x9FA00000u, 0x00200000u, expansion, RAM_TYPE_HW, 0x1FA00000u);
            MapRegion(0xBFA00000u, 0x00200000u, expansion, RAM_TYPE_HW, 0x1FA00000u);

            MapRegion(0x1FC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_ROM);
            MapRegion(0x9FC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_ROM);
            MapRegion(0xBFC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_ROM);
            MapRegion(0x1F800000u, RAM.SIZE_SCRATCHPAD, RAM.SCRATCHPAD, RAM_TYPE_UNCACHED);
            MapRegion(0x9F800000u, RAM.SIZE_SCRATCHPAD, RAM.SCRATCHPAD, RAM_TYPE_UNCACHED);
            MapRegion(0x1F801000u, RAM.SIZE_HW_REGS, RAM.HW_REGS, RAM_TYPE_HW);
            MapRegion(0x9F801000u, RAM.SIZE_HW_REGS, RAM.HW_REGS, RAM_TYPE_HW);
            MapRegion(0xBF801000u, RAM.SIZE_HW_REGS, RAM.HW_REGS, RAM_TYPE_HW);
            MapRegion(0xFFFE0130u, 4, RAM.CACHE_CONTROL, RAM_TYPE_UNCACHED);
        }
    }
}
