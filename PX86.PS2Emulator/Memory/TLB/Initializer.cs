using System;
using System.Collections.Generic;
using System.Drawing;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS2Emulator.Memory
{
    public partial class TLB
    {
        unsafe private void MapRegion(uint vStart, uint size, uint[] backing, int ramType)
        {
            ulong v = vStart;
            ulong vEnd = (ulong)vStart + (ulong)size;

            GCHandle handle = GCHandle.Alloc(backing, GCHandleType.Pinned);
            uint* p32 = (uint*)handle.AddrOfPinnedObject();

            while (v < vEnd)
            {
                uint va = (uint)v;          // safe: v < 0x1_0000_0000
                int idx = (int)(va >> 12);  // 4 KB page index

                ref MapEntry e = ref table[idx];
                ref MapEntry2 e2 = ref tableHandles[idx];

                e.vBase = vStart;
                e.size = size;
                e.ramType = ramType;

                e.mem32 = p32;

                e2.backing32 = backing;
                e2.handle = handle;

                v += 0x1000UL;              // next 4 KB page
            }
        }
        unsafe private void MapIsolatedCache()
        {
            GCHandle handle = GCHandle.Alloc(RAM.IOP_ISC, GCHandleType.Pinned);
            uint* p32 = (uint*)handle.AddrOfPinnedObject();

            IsolatedCacheEntry.vBase = 0;
            IsolatedCacheEntry.size = RAM.SIZE_IOP_ISC;
            IsolatedCacheEntry.ramType = RAM_TYPE_ISOLATED_CACHE;

            IsolatedCacheEntry.mem32 = p32;

            IsolatedCacheHandle.backing32 = RAM.IOP_ISC;
            IsolatedCacheHandle.handle = handle;
        }

        private void Initialize_EE_Table()
        {
            // EE RAM mirrors
            MapRegion(0x00000000u, RAM.SIZE_EE, RAM.EE, RAM_TYPE_CACHED);
            MapRegion(0x20000000u, RAM.SIZE_EE, RAM.EE, RAM_TYPE_CACHED);
            MapRegion(0x30000000u, RAM.SIZE_EE, RAM.EE, RAM_TYPE_CACHED);
            MapRegion(0x80000000u, RAM.SIZE_EE, RAM.EE, RAM_TYPE_CACHED);
            MapRegion(0xA0000000u, RAM.SIZE_EE, RAM.EE, RAM_TYPE_CACHED);

            // EE SCRATCHPAD
            MapRegion(0x70000000u, RAM.SIZE_EE_SCRATCHPAD, RAM.EE_SCRATCHPAD, RAM_TYPE_UNCACHED);

            // HW REGISTERS
            MapRegion(0x10000000u, RAM.SIZE_HW_REGS, RAM.HW_REGS, RAM_TYPE_EE_HW);
            MapRegion(0xB0000000u, RAM.SIZE_HW_REGS, RAM.HW_REGS, RAM_TYPE_EE_HW);
            // GS REGISTERS
            MapRegion(0x12000000u, RAM.SIZE_GS_REGS, RAM.GS_REGS, RAM_TYPE_GS);
            MapRegion(0xB2000000u, RAM.SIZE_GS_REGS, RAM.GS_REGS, RAM_TYPE_GS);

            // ROM0
            MapRegion(0x1FC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_CACHED);
            MapRegion(0x9FC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_CACHED);
            MapRegion(0xBFC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_CACHED);
            // ROM1
            MapRegion(0x1E000000u, RAM.SIZE_ROM1, RAM.ROM1, RAM_TYPE_UNCACHED);
            MapRegion(0x9E000000u, RAM.SIZE_ROM1, RAM.ROM1, RAM_TYPE_UNCACHED);
            MapRegion(0xBE000000u, RAM.SIZE_ROM1, RAM.ROM1, RAM_TYPE_UNCACHED);
            // ROM2
            MapRegion(0x1E400000u, RAM.SIZE_ROM2, RAM.ROM2, RAM_TYPE_UNCACHED);
            MapRegion(0x9E400000u, RAM.SIZE_ROM2, RAM.ROM2, RAM_TYPE_UNCACHED);
            MapRegion(0xBE400000u, RAM.SIZE_ROM2, RAM.ROM2, RAM_TYPE_UNCACHED);
            // EROM
            MapRegion(0x1A000000u, RAM.SIZE_EROM, RAM.EROM, RAM_TYPE_UNCACHED);
            MapRegion(0xBA000000u, RAM.SIZE_EROM, RAM.EROM, RAM_TYPE_UNCACHED);

            // IOP RAM
            MapRegion(0x1C000000u, RAM.SIZE_IOP, RAM.IOP, RAM_TYPE_CACHED);
            MapRegion(0xBC000000u, RAM.SIZE_IOP, RAM.IOP, RAM_TYPE_CACHED);

            // CDVD
            MapRegion(0x1F402000u, RAM.SIZE_CDVD_REGS, RAM.CDVD_REGS, RAM_TYPE_CDVD);

            // IOP HW
            MapRegion(0x1F801000u, RAM.SIZE_IOP_HW_REGS, RAM.IOP_HW_REGS, RAM_TYPE_IOP_HW);
            MapRegion(0xBF801000u, RAM.SIZE_IOP_HW_REGS, RAM.IOP_HW_REGS, RAM_TYPE_IOP_HW);

            // VU0
            MapRegion(0x11000000u, RAM.SIZE_VU0_CODE, RAM.VU0_CODE, RAM_TYPE_VU0_CODE);
            MapRegion(0x11004000u, RAM.SIZE_VU0_DATA, RAM.VU0_DATA, RAM_TYPE_VU0_DATA);

            // VU1
            MapRegion(0x11008000u, RAM.SIZE_VU1_CODE, RAM.VU1_CODE, RAM_TYPE_VU1_CODE);
            MapRegion(0x1100C000u, RAM.SIZE_VU1_DATA, RAM.VU1_DATA, RAM_TYPE_UNCACHED);

            // KSEG3
            MapRegion(0xFFFE0000u, RAM.SIZE_KSEG3, RAM.KSEG3, RAM_TYPE_UNCACHED);

            // 0x0BC1xxxx
            MapRegion(0x0BC10000u, RAM.SIZE_0BC1, RAM._0BC1, RAM_TYPE_UNCACHED);

            // HLE RAM
            MapRegion(0x05390000u, RAM.SIZE_HLE_RAM, RAM.HLE_RAM, RAM_TYPE_HLE);

            // EE EXPANSION RAM
            MapRegion(0x05400000u, RAM.SIZE_EE_EXPANSION_RAM, RAM.EE_EXPANSION_RAM, RAM_TYPE_CACHED);

            // PS1 Expansion RAM
            MapRegion(0x1F000000u, RAM.SIZE_PS1_EXPANSION, RAM.PS1_EXPANSION, RAM_TYPE_UNCACHED);
            MapRegion(0x9F000000u, RAM.SIZE_PS1_EXPANSION, RAM.PS1_EXPANSION, RAM_TYPE_UNCACHED);
            MapRegion(0xBF000000u, RAM.SIZE_PS1_EXPANSION, RAM.PS1_EXPANSION, RAM_TYPE_UNCACHED);
        }

        private void Initialize_IOP_Table()
        {
            // IOP RAM (2 MB)
            MapRegion(0x00000000u, RAM.SIZE_IOP, RAM.IOP, RAM_TYPE_CACHED); // KUSEG
            MapRegion(0x80000000u, RAM.SIZE_IOP, RAM.IOP, RAM_TYPE_CACHED); // KSEG0 cached
            MapRegion(0xA0000000u, RAM.SIZE_IOP, RAM.IOP, RAM_TYPE_CACHED); // KSEG1 uncached
            MapRegion(0xBC000000u, RAM.SIZE_IOP, RAM.IOP, RAM_TYPE_CACHED); // KSEG1 uncached

            // IOP SCRATCHPAD
            MapRegion(0x1F800000u, RAM.SIZE_IOP_SCRATCHPAD, RAM.IOP_SCRATCHPAD, RAM_TYPE_UNCACHED);
            MapRegion(0xBF800000u, RAM.SIZE_IOP_SCRATCHPAD, RAM.IOP_SCRATCHPAD, RAM_TYPE_UNCACHED);

            // IOP Hardware Registers (PS1-style)
            // Physical : 0x1F801000 - 0x1F801FFF
            // Mirror   : 0xBF801000 - 0xBF801FFF
            MapRegion(0x1F801000u, RAM.SIZE_IOP_HW_REGS, RAM.IOP_HW_REGS, RAM_TYPE_IOP_HW);
            MapRegion(0xBF801000u, RAM.SIZE_IOP_HW_REGS, RAM.IOP_HW_REGS, RAM_TYPE_IOP_HW);

            // SIF Registers (IOP side)
            // Physical : 0x1D000000 - 0x1D0000FF
            // Mirror   : 0xBD000000 - 0xBD0000FF
            MapRegion(0x1D000000u, RAM.SIZE_IOP_SIF, RAM.IOP_SIF, RAM_TYPE_IOP_SIF);
            MapRegion(0xBD000000u, RAM.SIZE_IOP_SIF, RAM.IOP_SIF, RAM_TYPE_IOP_SIF);

            // SPU2 Regs
            // Physical : 0x1F900000 - 0x1F902FFF
            // Mirror   : 0xBF900000 - 0xBF902FFF
            MapRegion(0x1F900000u, RAM.SIZE_SPU2_REGS, RAM.SPU2_REGS, RAM_TYPE_SPU2);
            MapRegion(0xBF900000u, RAM.SIZE_SPU2_REGS, RAM.SPU2_REGS, RAM_TYPE_SPU2);

            // CDVD
            // Physical : 0x1F402000
            // Mirror   : 0xBF402000
            MapRegion(0x1F402000u, RAM.SIZE_CDVD_REGS, RAM.CDVD_REGS, RAM_TYPE_CDVD);
            MapRegion(0xBF402000u, RAM.SIZE_CDVD_REGS, RAM.CDVD_REGS, RAM_TYPE_CDVD);

            // ROM1 (IOP BIOS)
            // Physical : 0x1FC00000 - 0x1FC7FFFF
            // Mirrors  : 0x9FC00000, 0xBFC00000
            MapRegion(0x1FC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_CACHED);
            MapRegion(0x9FC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_CACHED);
            MapRegion(0xBFC00000u, RAM.SIZE_ROM0, RAM.ROM0, RAM_TYPE_CACHED);

            // DEV9 / Expansion
            // Canonical DEV9/SPEED : 0x10000000 - 0x10FFFFFF
            // KSEG0/KSEG1 mirrors  : 0x90000000 / 0xB0000000
            // Expansion aliases    : 0x1E000000 / 0xBE000000
            MapRegion(0x10000000u, RAM.SIZE_DEV9, RAM.DEV9, RAM_TYPE_DEV9);
            MapRegion(0x90000000u, RAM.SIZE_DEV9, RAM.DEV9, RAM_TYPE_DEV9);
            MapRegion(0xB0000000u, RAM.SIZE_DEV9, RAM.DEV9, RAM_TYPE_DEV9);
            MapRegion(0x16000000u, RAM.SIZE_DEV9, RAM.DEV9, RAM_TYPE_DEV9);
            MapRegion(0xB6000000u, RAM.SIZE_DEV9, RAM.DEV9, RAM_TYPE_DEV9);
            MapRegion(0x1E000000u, RAM.SIZE_DEV9, RAM.DEV9, RAM_TYPE_DEV9);
            MapRegion(0xBE000000u, RAM.SIZE_DEV9, RAM.DEV9, RAM_TYPE_DEV9);

            // IOP KSEG3 (CPU-local)
            MapRegion(0xFFFE0000u, RAM.SIZE_IOP_KSEG3, RAM.IOP_KSEG3, RAM_TYPE_UNCACHED);

            MapIsolatedCache();
        }

    }
}
