using System.Runtime.InteropServices;

namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB
    {
        private void MapRegion(uint vStart, uint size, int region, int ramType, uint pOffset = 0, MapEntry[]? mapping = null)
        {
            mapping ??= table;
            ulong vEnd = (ulong)vStart + size;
            for (ulong v = vStart; v < vEnd; v += 0x1000)
            {
                ref MapEntry entry = ref mapping[(int)(v >> 12)];
                entry.vBase = vStart - pOffset;
                entry.ramType = ramType;
                entry.region = region;
                entry.mem8 = pointers[region];
            }
        }

        private void InitializeTable()
        {
            pointers[MAIN_RAM] = RAM.MainRAM;
            pointers[SHARED_WRAM] = RAM.SharedWRAM;
            pointers[ARM7_WRAM] = RAM.ARM7_WRAM;
            pointers[ARM9_BIOS] = RAM.ARM9_BIOS;
            pointers[ARM7_BIOS] = RAM.ARM7_BIOS;
            pointers[ARM9_HW] = RAM.ARM9_HW_REGS;
            pointers[ARM7_HW] = RAM.ARM7_HW_REGS;
            pointers[ITCM] = RAM.ITCM;
            pointers[DTCM] = RAM.DTCM;
            pointers[VRAM] = RAM.VRAM;
            pointers[PALETTE] = RAM.Palette;
            pointers[OAM] = RAM.OAM;

            if (cpu == 0) Initialize_ARM9_Table();
            else Initialize_ARM7_Table();
        }

        private void Initialize_ARM9_Table()
        {
            for (uint mirror = 0x02000000; mirror < 0x03000000; mirror += RAM.SIZE_MAIN_RAM)
                MapRegion(mirror, RAM.SIZE_MAIN_RAM, MAIN_RAM, RAM_TYPE_CACHED);
            MapRegion(0xFFFF0000, RAM.SIZE_ARM9_BIOS, ARM9_BIOS, RAM_TYPE_ROM);
            // The retail NDS has no responder in the unused ARM9 I/O pages.
            // Undefined ARM9 I/O reads are zero, including DSi SCFG probes.
            // Overlay the real device pages below; their handlers retain errors
            // for unsupported operations. This also initializes the DMA map.
            Array.Fill(table, new MapEntry { ramType = RAM_TYPE_UNCONNECTED },
                0x04000000 >> 12, 0x01000000 >> 12);
            MapRegion(0x04000000, RAM.SIZE_ARM9_HW_REGS, ARM9_HW, RAM_TYPE_ARM9_HW);
            MapRegion(0x04100000, 0x1000, ARM9_HW, RAM_TYPE_ARM9_HW, 0x100000);
            Initialize_ARM9_WRAM(pointers[ARM9_HW][0x247]);
            InitializeSlot2(table);
            InitializeVideoMemory();
            Array.Copy(table, writeTable, table.Length);
            Array.Copy(table, fetchTable, table.Length);
            Array.Copy(table, dmaTable, table.Length);
            // The external DMA bus cannot select ARM9 TCM, including address zero.
            // Keep disconnected bus pages separate from unknown/unimplemented mappings.
            MapEntry disconnected = new MapEntry { ramType = RAM_TYPE_UNCONNECTED };
            Array.Fill(dmaTable, disconnected, 0, 0x02000000 >> 12);
            if (pointers[ARM9_HW][0x247] == 3)
                Array.Fill(dmaTable, disconnected, 0x03000000 >> 12, 0x01000000 >> 12);
        }

        private void Initialize_ARM7_Table()
        {
            // The ARM7 BIOS is not mirrored into the rest of the lower 32 MiB.
            // Writes to a physical bus with no selected device have no effect.
            MapEntry disconnected = new MapEntry { ramType = RAM_TYPE_UNCONNECTED };
            Array.Fill(table, disconnected, 0x00004000 >> 12, (0x02000000 - 0x00004000) >> 12);
            MapRegion(0, RAM.SIZE_ARM7_BIOS, ARM7_BIOS, RAM_TYPE_ROM);
            for (uint mirror = 0x02000000; mirror < 0x03000000; mirror += RAM.SIZE_MAIN_RAM)
                MapRegion(mirror, RAM.SIZE_MAIN_RAM, MAIN_RAM, RAM_TYPE_CACHED);
            MapRegion(0x04000000, RAM.SIZE_ARM7_HW_REGS, ARM7_HW, RAM_TYPE_ARM7_HW);
            MapRegion(0x04001000, 0x1000, ARM7_HW, RAM_TYPE_ARM7_HW, 0x1000);
            // DSi SCFG/MBK registers do not exist on the NDS. ARM7 software
            // probes this page as well, in particular SCFG_EXT at 04004008h.
            table[0x04004000 >> 12] = disconnected;
            MapRegion(0x04800000, 0x10000, ARM7_HW, RAM_TYPE_ARM7_HW, 0x800000);
            for (uint mirror = 0x03800000; mirror < 0x04000000; mirror += RAM.SIZE_ARM7_WRAM)
                MapRegion(mirror, RAM.SIZE_ARM7_WRAM, ARM7_WRAM, RAM_TYPE_CACHED);
            MapRegion(0x04100000, 0x1000, ARM7_HW, RAM_TYPE_ARM7_HW, 0x100000);
            Initialize_ARM7_WRAM(pointers[ARM7_HW][0x241]);
            InitializeSlot2(table);
            InitializeVideoMemory();
        }

        private void InitializeSlot2(MapEntry[] mapping, bool preserveTCM = false)
        {
            int owner = (pointers[ARM9_HW][0x204] >> 7) & 1;
            int romType = RAM_TYPE_SLOT2_LOW;
            int sramType = RAM_TYPE_SLOT2_LOW;
            if (cpu == owner)
            {
                byte control = pointers[cpu == 0 ? ARM9_HW : ARM7_HW][0x204];
                romType = ((control >> 2) & 3) switch
                {
                    0 => RAM_TYPE_SLOT2_ROM_SLOW,
                    3 => RAM_TYPE_SLOT2_HIGH,
                    _ => RAM_TYPE_SLOT2_ROM
                };
                sramType = RAM_TYPE_SLOT2_HIGH;
            }

            MapEntry rom = new MapEntry { ramType = romType, vBase = 0x08000000 };
            MapEntry sram = new MapEntry { ramType = sramType, vBase = 0x0A000000 };
            const int romStart = 0x08000000 >> 12;
            const int sramStart = 0x0A000000 >> 12;
            const int end = 0x0B000000 >> 12;
            if (!preserveTCM)
            {
                Array.Fill(mapping, rom, romStart, sramStart - romStart);
                Array.Fill(mapping, sram, sramStart, end - sramStart);
                return;
            }

            // ARM9 TCM may overlay the physical Slot-2 address space.
            for (int page = romStart; page < sramStart; page++)
                if (mapping[page].ramType != RAM_TYPE_CACHED) mapping[page] = rom;
            for (int page = sramStart; page < end; page++)
                if (mapping[page].ramType != RAM_TYPE_CACHED) mapping[page] = sram;
        }

        private void UpdateSlot2()
        {
            if (WatchesMarked) MarkWatches(0x08000, 0x0B000, false);
            if (cpu == 0)
            {
                InitializeSlot2(dmaTable);
                InitializeSlot2(table, true);
                InitializeSlot2(writeTable, true);
                InitializeSlot2(fetchTable, true);
            }
            else InitializeSlot2(table);
            if (WatchesMarked) MarkWatches(0x08000, 0x0B000, true);
        }

        public void ResetMappings()
        {
            Array.Clear(table);
            if (cpu == 0) Initialize_ARM9_Table();
            else Initialize_ARM7_Table();
            if (WatchesMarked) MarkWatches(0, table.Length, true);
        }

        public void MapTCM(uint control, uint dtcm, uint itcm)
        {
            Array.Clear(table);
            Initialize_ARM9_Table();
            if ((control & 0x10000) != 0)
            {
                ulong size = 512UL << (int)((dtcm >> 1) & 31);
                ulong start = (dtcm & 0xFFFFF000u) & ~(size - 1);
                for (ulong pos = start; pos < start + size; pos += RAM.SIZE_DTCM)
                {
                    uint length = (uint)Math.Min((ulong)RAM.SIZE_DTCM, start + size - pos);
                    MapRegion((uint)pos, length, DTCM, RAM_TYPE_CACHED, 0, writeTable);
                    if ((control & 0x20000) == 0)
                        MapRegion((uint)pos, length, DTCM, RAM_TYPE_CACHED);
                }
            }
            if ((control & 0x40000) != 0)
            {
                ulong size = 512UL << (int)((itcm >> 1) & 31);
                for (ulong pos = 0; pos < size; pos += RAM.SIZE_ITCM)
                {
                    uint length = (uint)Math.Min((ulong)RAM.SIZE_ITCM, size - pos);
                    MapRegion((uint)pos, length, ITCM, RAM_TYPE_CACHED, 0, writeTable);
                    if ((control & 0x80000) == 0)
                    {
                        MapRegion((uint)pos, length, ITCM, RAM_TYPE_CACHED);
                        MapRegion((uint)pos, length, ITCM, RAM_TYPE_CACHED, 0, fetchTable);
                    }
                }
            }
            if (WatchesMarked) MarkWatches(0, table.Length, true);
        }

        private void Initialize_ARM9_WRAM(byte mode, MapEntry[]? mapping = null)
        {
            mapping ??= table;
            switch (mode)
            {
                case 0:
                    for (uint mirror = 0x03000000; mirror < 0x04000000; mirror += RAM.SIZE_SHARED_WRAM)
                        MapRegion(mirror, RAM.SIZE_SHARED_WRAM, SHARED_WRAM, RAM_TYPE_CACHED, 0, mapping);
                    break;
                case 1:
                case 2:
                    uint offset = mode == 1 ? 0x4000u : 0u;
                    for (uint mirror = 0x03000000; mirror < 0x04000000; mirror += 0x4000)
                        MapRegion(mirror, 0x4000, SHARED_WRAM, RAM_TYPE_CACHED, offset, mapping);
                    break;
                case 3:
                    Array.Clear(mapping, 0x03000000 >> 12, 0x01000000 >> 12);
                    break;
            }
        }

        // Bank control changes do not change CP15, BIOS, main RAM or any other
        // address region. Rebuild only the physical aperture, then refresh the
        // separate CPU read/write/fetch maps without displacing TCM overlays.
        private void RefreshARM9BankRange(int start, int end, bool disconnectedWRAM = false)
        {
            for (int page = start; page < end; page++)
            {
                MapEntry entry = dmaTable[page];
                if (table[page].ramType != RAM_TYPE_CACHED || table[page].region is not (ITCM or DTCM)) table[page] = entry;
                if (writeTable[page].ramType != RAM_TYPE_CACHED || writeTable[page].region is not (ITCM or DTCM)) writeTable[page] = entry;
                if (fetchTable[page].ramType != RAM_TYPE_CACHED || fetchTable[page].region is not (ITCM or DTCM)) fetchTable[page] = entry;
                if (disconnectedWRAM) dmaTable[page].ramType = RAM_TYPE_UNCONNECTED;
            }
        }

        private void UpdateARM9VRAM()
        {
            if (WatchesMarked) MarkWatches(0x6000, 0x7000, false);
            MapVRAMBanks(dmaTable);
            RefreshARM9BankRange(0x6000, 0x7000);
            if (WatchesMarked) MarkWatches(0x6000, 0x7000, true);
        }

        private void UpdateARM9WRAM(byte mode)
        {
            if (WatchesMarked) MarkWatches(0x3000, 0x4000, false);
            Initialize_ARM9_WRAM(mode, dmaTable);
            RefreshARM9BankRange(0x3000, 0x4000, mode == 3);
            if (WatchesMarked) MarkWatches(0x3000, 0x4000, true);
        }

        private void Initialize_ARM7_WRAM(byte mode)
        {
            switch (mode)
            {
                case 0:
                    for (uint mirror = 0x03000000; mirror < 0x03800000; mirror += RAM.SIZE_ARM7_WRAM)
                        MapRegion(mirror, RAM.SIZE_ARM7_WRAM, ARM7_WRAM, RAM_TYPE_CACHED);
                    break;
                case 1:
                case 2:
                    uint offset = mode == 2 ? 0x4000u : 0u;
                    for (uint mirror = 0x03000000; mirror < 0x03800000; mirror += 0x4000)
                        MapRegion(mirror, 0x4000, SHARED_WRAM, RAM_TYPE_CACHED, offset);
                    break;
                case 3:
                    for (uint mirror = 0x03000000; mirror < 0x03800000; mirror += RAM.SIZE_SHARED_WRAM)
                        MapRegion(mirror, RAM.SIZE_SHARED_WRAM, SHARED_WRAM, RAM_TYPE_CACHED);
                    break;
            }
        }
    }
}
