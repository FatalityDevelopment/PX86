using System.Runtime.InteropServices;
using PX86.SEGAGenesisEmulator.HWController;

namespace PX86.SEGAGenesisEmulator.Memory
{
    public unsafe partial class TLB
    {
        private void MapRegion(uint vStart, uint size, int region, int ramType, uint pOffset = 0)
        {
            uint vEnd = vStart + size;
            for (uint v = vStart; v < vEnd; v += 0x1000)
            {
                ref MapEntry entry = ref table[v >> 12];
                entry.vBase = vStart - pOffset;
                entry.ramType = ramType;
                entry.region = region;
                entry.mem8 = region >= 0 ? pointers[region] : null;
            }
        }

        private void InitializeTable()
        {
            pointers[MAIN_RAM] = RAM.MainRAM;
            pointers[Z80_RAM] = RAM.Z80_RAM;
            if (cpu == 0)
                Initialize_M68000_Table();
            else
                Initialize_Z80_Table();
        }

        private void Initialize_M68000_Table()
        {
            InitializeCartridge();
            MapRegion(0xA00000, 0x8000, -1, RAM_TYPE_Z80_BUS);
            MapRegion(0xA08000, 0x8000, -1, RAM_TYPE_Z80_BUS);
            MapRegion(0xA10000, 0x2000, -1, RAM_TYPE_M68000_HW);
            MapRegion(0xA13000, 0x1000, -1, RAM_TYPE_M68000_HW, 0x3000);
            for (uint mirror = 0xC00000; mirror < 0xE00000; mirror += 0x80000)
                MapRegion(mirror, 0x10000, -1, RAM_TYPE_VDP);
            for (uint mirror = 0xE00000; mirror < 0x1000000; mirror += RAM.SIZE_MAIN_RAM)
                MapRegion(mirror, RAM.SIZE_MAIN_RAM, MAIN_RAM, RAM_TYPE_RAM);
        }

        private void Initialize_Z80_Table()
        {
            for (uint mirror = 0; mirror < 0x4000; mirror += RAM.SIZE_Z80_RAM)
                MapRegion(mirror, RAM.SIZE_Z80_RAM, Z80_RAM, RAM_TYPE_RAM);
            MapRegion(0x4000, 0x4000, -1, RAM_TYPE_Z80_HW);
            MapRegion(0x8000, 0x8000, -1, RAM_TYPE_M68000_BANK);
        }

        public void InitializeCartridge()
        {
            pointers[CARTRIDGE_ROM] = cartridge.ROMPointer;
            MapRegion(0, Cartridge.SIZE_ROM, CARTRIDGE_ROM, cartridge.BankedROM ? RAM_TYPE_CARTRIDGE : RAM_TYPE_ROM);
            if (cartridge.SRAMSize != 0)
            {
                uint first = cartridge.SRAMStart >> 12;
                uint last = cartridge.SRAMEnd >> 12;
                for (uint page = first; page <= last; page++)
                    table[page].ramType = RAM_TYPE_CARTRIDGE;
            }
        }
    }
}
