using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.Memory
{
    public unsafe partial class TLB
    {
        private const int AliasCount = 2;

        private void InitializeTable(bool slave)
        {
            MapRegion(RAM.BIOS, RAM.SIZE_BIOS, 0x00000000u, 0x100000u, RAM_TYPE_ROM, 1);
            MapHardware(0x00100000u, 0x100000u);
            MapRegion(RAM.LOW_RAM, RAM.SIZE_LOW_RAM, 0x00200000u, 0x200000u, RAM_TYPE_RAM, 2);
            // The unpopulated CS0 subregion is wired to return zero.
            MapSpecial(0x00400000u, 0x40, RAM_TYPE_ZERO);
            MapSpecial(0x20400000u, 0x40, RAM_TYPE_ZERO);
            MapHardware(0x01000000u, 0x800000u);
            MapHardware(0x01800000u, 0x800000u);
            // Route A-bus cartridge chip-selects to the inserted device. CS2 belongs to the CD block.
            MapSpecial(0x02000000u, 0x300, RAM_TYPE_CARTRIDGE);
            MapSpecial(0x22000000u, 0x300, RAM_TYPE_CARTRIDGE);
            // Expansion memory control window.
            MapSpecial(0x05000000u, 0x80, RAM_TYPE_CARTRIDGE);
            MapSpecial(0x25000000u, 0x80, RAM_TYPE_CARTRIDGE);
            MapRegion(RAM.HIGH_RAM, RAM.SIZE_HIGH_RAM, 0x06000000u, 0x2000000u, RAM_TYPE_RAM, 3);
            MapHardware(0x05800000u, 0x00100000u);
            MapRegion(RAM.SCSP_RAM, RAM.SIZE_SCSP_RAM, 0x05A00000u, 0x100000u, RAM_TYPE_RAM, 4);
            MapHardware(0x05B00000u, 0x100000u);
            MapHardware(0x05C00000u, 0x00400000u);
            // Programs also run from VDP1 VRAM. The VDP1 itself still takes every access.
            for (uint alias = 0; alias < AliasCount; alias++)
                for (uint offset = 0; offset < RAM.SIZE_VDP1_VRAM; offset += 0x10000u)
                {
                    ref MapEntry video = ref table[((alias << 29) + 0x05C00000u + offset) >> 16];
                    video.region = 6;
                    video.mem8 = RAM.VDP1_VRAM;
                }
            // A28/A27 do not reach the external bus. Populate the other
            // three 128 MiB mirrors in each cache/cache-through area once.
            // Keep virtual bases so instruction fetch preserves the guest PC.
            const int physicalPages = 0x800;
            for (int area = 0; area < AliasCount; area++)
            {
                int first = area * 0x2000;
                for (int mirror = 1; mirror < 4; mirror++)
                {
                    int delta = mirror * physicalPages;
                    for (int page = 0; page < physicalPages; page++)
                    {
                        MapEntry entry = table[first + page];
                        if (entry.ramType == RAM_TYPE_UNMAPPED) continue;
                        entry.vBase += (uint)delta << 16;
                        table[first + delta + page] = entry;
                    }
                }
            }

            MapSpecial(0xFFFF0000u, 1, RAM_TYPE_ONCHIP);
            // A31-A29 select the space: 2 and 5 are associative purge, 3 the
            // address array, 4 and 6 the cache data array.
            MapSpecial(0x40000000u, 0x2000, RAM_TYPE_PURGE);
            MapSpecial(0xA0000000u, 0x2000, RAM_TYPE_PURGE);
            MapSpecial(0x60000000u, 0x2000, RAM_TYPE_ADDRESS_ARRAY);

            // The cache data array shares the processor's directly addressable
            // on-chip RAM. Only A11-A0 select a byte: it repeats every 4 KiB
            // across both data-array spaces.
            byte* dataArray = slave ? RAM.SH2_SLAVE_DATA_RAM : RAM.SH2_MASTER_DATA_RAM;
            foreach (uint space in (ReadOnlySpan<uint>)[0x8000u, 0xC000u])
                for (uint page = space; page < space + 0x2000u; page++)
                {
                    ref MapEntry data = ref table[page];
                    data.vBase = page << 16;
                    data.ramType = RAM_TYPE_DATA_RAM;
                    data.region = 5;
                    data.mem8 = dataArray;
                }
        }

        private void MapRegion(byte* backing, uint size, uint address, uint span, int ramType, int region)
        {
            for (uint alias = 0; alias < AliasCount; alias++)
            {
                uint baseAddress = alias << 29;
                for (uint offset = 0; offset < span; offset += 0x10000u)
                {
                    uint va = baseAddress + address + offset;
                    ref MapEntry entry = ref table[va >> 16];
                    entry.vBase = va - offset % size;
                    entry.ramType = ramType;
                    entry.region = region;
                    entry.mem8 = backing;
                }
            }
        }

        private void MapHardware(uint address, uint span)
        {
            for (uint alias = 0; alias < AliasCount; alias++)
            {
                uint baseAddress = alias << 29;
                for (uint offset = 0; offset < span; offset += 0x10000u)
                {
                    ref MapEntry entry = ref table[(baseAddress + address + offset) >> 16];
                    entry.vBase = baseAddress;
                    entry.ramType = RAM_TYPE_HW;
                }
            }
        }

        private void MapSpecial(uint address, uint pages, int ramType)
        {
            uint first = address >> 16;
            for (uint i = 0; i < pages; i++)
                table[first + i].ramType = ramType;
        }
    }
}
