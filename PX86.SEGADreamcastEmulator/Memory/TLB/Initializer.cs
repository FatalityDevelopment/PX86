using System.Runtime.InteropServices;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public unsafe partial class TLB
    {
        // U0/P0 (four times), P1, P2 and P3 show the same 512 MB.
        private const int AliasCount = 7;

        // The two regions that keep arrays of their own.
        private uint* Pinned(uint[] backing, int region)
        {
            if (!pins[region - 1].IsAllocated) pins[region - 1] = GCHandle.Alloc(backing, GCHandleType.Pinned);
            return (uint*)pins[region - 1].AddrOfPinnedObject();
        }

        // One backing at one address, once.
        private void MapRegion(uint vStart, uint size, uint* backing, int ramType, int region = 0)
        {
            for (ulong v = vStart, vEnd = (ulong)vStart + size; v < vEnd; v += 0x1000UL)
            {
                ref MapEntry e = ref physical[v >> 12];
                e.vBase = vStart;
                e.size = size;
                e.ramType = ramType;
                e.region = region;
                e.mem32 = backing;
            }
        }

        // A backing repeated through its area, in every alias.
        private void MapMirrored(uint address, uint span, uint size, uint* backing, int ramType, int region)
        {
            for (uint alias = 0; alias < AliasCount; alias++)
                for (uint mirror = 0; mirror < span; mirror += size)
                    MapRegion((alias << 29) + address + mirror, size, backing, ramType, region);
        }

        // Devices get the physical address, so their pages need no base.
        private void MapHardware(uint address, uint span, int ramType = RAM_TYPE_HW)
        {
            for (uint alias = 0; alias < AliasCount; alias++)
                MapRegion((alias << 29) + address, span, null, ramType);
        }

        private void Initialize_SH4_Table()
        {
            // Area 0: boot ROM, flash, system bus devices, AICA wave memory (mirrored).
            MapMirrored(0x00000000u, RAM.SIZE_BIOS, RAM.SIZE_BIOS, Pinned(RAM.BIOS, REGION_BIOS), RAM_TYPE_ROM, REGION_BIOS);
            MapMirrored(0x00200000u, RAM.SIZE_FLASH, RAM.SIZE_FLASH, Pinned(RAM.FLASH, REGION_FLASH), RAM_TYPE_FLASH, REGION_FLASH);
            MapHardware(0x005F0000u, 0x00010000u);  // Holly: SB, Maple, GD-ROM, G1, G2, PVR
            MapHardware(0x00600000u, 0x00010000u);  // G2 modem
            MapHardware(0x00700000u, 0x00020000u);  // AICA registers, AICA RTC
            MapMirrored(0x00800000u, 0x00800000u, RAM.SIZE_AICA_RAM, RAM.AICA_RAM, RAM_TYPE_RAM, REGION_AICA_RAM);
            MapHardware(0x01000000u, 0x01000000u);  // G2 external device area
            // Area 1: PVR texture memory, 64-bit and 32-bit paths, each mirrored.
            MapHardware(0x04000000u, 0x04000000u);
            // Area 3: 16 MiB system memory mirrored over the 64 MiB area.
            MapMirrored(0x0C000000u, 0x04000000u, RAM.SIZE_MAIN_RAM, RAM.MAIN_RAM, RAM_TYPE_RAM, REGION_MAIN_RAM);
            // Area 4: tile accelerator FIFO / direct texture path (write only).
            MapHardware(0x10000000u, 0x04000000u);
            // Area 7: reserved below 0x1F000000 (no device responds), then the physical image of
            // the P4 control registers.
            MapHardware(0x1C000000u, 0x03000000u);
            MapHardware(0x1F000000u, 0x01000000u, RAM_TYPE_ONCHIP);
            // P4 space.
            MapRegion(0xE0000000u, 0x04000000u, null, RAM_TYPE_ONCHIP);     // store queues
            MapRegion(0xF0000000u, 0x08000000u, null, RAM_TYPE_ONCHIP);     // cache and TLB arrays
            MapRegion(0xFF000000u, 0x01000000u, null, RAM_TYPE_ONCHIP);     // control registers
            MapRegion(0x7C000000u, 0x04000000u, null, RAM_TYPE_OCRAM);
        }

        // ARM7: 2 MiB wave memory mirrored through 0x007FFFFF, AICA registers from 0x00800000.
        // The sound bus decodes only A23-A0, so the 16 MiB map repeats.
        private void Initialize_ARM7_Table()
        {
            for (ulong map = 0; map < 1UL << 32; map += 0x01000000u)
            {
                for (uint mirror = 0; mirror < 0x00800000u; mirror += RAM.SIZE_AICA_RAM)
                    MapRegion((uint)map + mirror, RAM.SIZE_AICA_RAM, RAM.AICA_RAM, RAM_TYPE_RAM, REGION_AICA_RAM);
                MapRegion((uint)map + 0x00800000u, 0x00800000u, null, RAM_TYPE_ARM7_HW);
            }
        }
    }
}
