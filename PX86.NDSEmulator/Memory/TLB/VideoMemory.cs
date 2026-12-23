using System;

namespace PX86.NDSEmulator.Memory
{
    public unsafe partial class TLB
    {
        // One physical backing allocation contains all nine VRAM banks. CPU
        // page mappings change on VRAMCNT writes, never on ordinary accesses.
        // A page the ARM7 maps to one bank is ordinary memory it can execute:
        // RAM_TYPE_CACHED, region VRAM, offsets from bank C.
        private static readonly int[] BankOffset = [0, 0x20000, 0x40000, 0x60000, 0x80000, 0x90000, 0x94000, 0x98000, 0xA0000];
        private static readonly int[] BankSize = [0x20000, 0x20000, 0x20000, 0x20000, 0x10000, 0x4000, 0x4000, 0x8000, 0x4000];
        private static readonly int[] BankRegister = [0x240, 0x241, 0x242, 0x243, 0x244, 0x245, 0x246, 0x248, 0x249];
        private readonly byte*[] videoPages = new byte*[0x1000 * 9];

        private void InitializeVideoMemory()
        {
            if (cpu == 0)
            {
                for (uint address = 0x05000000; address < 0x06000000; address += 0x1000)
                    MapRegion(address, 0x1000, PALETTE, RAM_TYPE_VIDEO_FIXED);
                for (uint address = 0x07000000; address < 0x08000000; address += 0x1000)
                    MapRegion(address, 0x1000, OAM, RAM_TYPE_VIDEO_FIXED);
            }
            MapVRAMBanks();
        }

        private void MapVRAMBanks(MapEntry[]? mapping = null)
        {
            mapping ??= table;
            Array.Clear(videoPages);
            for (uint page = 0x6000; page < 0x7000; page++)
            {
                ref MapEntry entry = ref mapping[page];
                entry = default;
                entry.ramType = RAM_TYPE_VIDEO;
                entry.vBase = page << 12;
                entry.region = (int)(page - 0x6000) * 9;
            }
            for (int bank = 0; bank < 9; bank++)
            {
                int control = pointers[ARM9_HW][BankRegister[bank]];
                if ((control & 0x80) == 0) continue;
                int mst = control & 7, ofs = (control >> 3) & 3;
                uint start = 0, period = 0, end = 0;
                if (cpu == 1)
                {
                    if (bank is not (2 or 3) || mst != 2) continue;
                    start = 0x06000000u + (uint)((ofs & 1) * 0x20000);
                    period = 0x40000;
                    end = 0x07000000;
                }
                else if (mst == 0)
                {
                    start = 0x06800000u + (uint)BankOffset[bank];
                    period = 0x100000;
                    end = 0x07000000;
                }
                else
                {
                    switch (bank)
                    {
                        case 0: case 1: case 2: case 3:
                            if (mst == 1)
                            {
                                start = 0x06000000u + (uint)(ofs * 0x20000);
                                period = 0x80000; end = 0x06200000;
                            }
                            else if (mst == 2 && bank < 2)
                            {
                                start = 0x06400000u + (uint)((ofs & 1) * 0x20000);
                                period = 0x40000; end = 0x06600000;
                            }
                            else if (mst == 4 && bank == 2)
                            {
                                start = 0x06200000; period = 0x20000; end = 0x06400000;
                            }
                            else if (mst == 4 && bank == 3)
                            {
                                start = 0x06600000; period = 0x20000; end = 0x06800000;
                            }
                            break;
                        case 4: case 5: case 6:
                            uint offset = bank == 4 ? 0u : (uint)((ofs & 1) * 0x4000 + (ofs & 2) * 0x8000);
                            if (mst == 1) { start = 0x06000000 + offset; period = 0x80000; end = 0x06200000; }
                            if (mst == 2) { start = 0x06400000 + offset; period = 0x40000; end = 0x06600000; }
                            break;
                        case 7:
                            if (mst == 1) { start = 0x06200000; period = 0x20000; end = 0x06400000; }
                            break;
                        case 8:
                            if (mst == 1) { start = 0x06208000; period = 0x20000; end = 0x06400000; }
                            if (mst == 2) { start = 0x06600000; period = 0x20000; end = 0x06800000; }
                            break;
                    }
                }
                if (start == 0) continue; // texture/palette-only mappings have no CPU aperture
                for (uint mirror = start; mirror < end; mirror += period)
                {
                    for (int offset = 0; offset < BankSize[bank]; offset += 0x1000)
                    {
                        uint page = (mirror + (uint)offset) >> 12;
                        ref MapEntry entry = ref mapping[page];
                        byte* pointer = pointers[VRAM] + BankOffset[bank] + offset;
                        int banks = (int)(page - 0x6000) * 9;
                        videoPages[banks + bank] = pointer;
                        if (entry.mem8 == null && entry.ramType == RAM_TYPE_VIDEO)
                        {
                            entry.mem8 = pointer;
                            if (cpu == 0) continue;
                            entry.mem8 = pointers[VRAM] + RAM.ARM7_VRAM_OFFSET;
                            entry.vBase = (page << 12) - (uint)(pointer - entry.mem8);
                            entry.ramType = RAM_TYPE_CACHED;
                            entry.region = VRAM;
                        }
                        else
                        {
                            entry.vBase = page << 12;
                            entry.region = banks;
                            entry.ramType = RAM_TYPE_VIDEO_OVERLAP;
                            entry.mem8 = null;
                        }
                    }
                }
            }
        }

        public void CopyDisplayMappings(int* destination)
        {
            // GPU address space: BG A (512 KiB), BG B (128 KiB),
            // OBJ A (256 KiB), OBJ B (128 KiB). Up to nine banks overlap.
            for (int page = 0; page < 256; page++)
            {
                uint virtualPage = page < 128 ? 0x6000u + (uint)page :
                    page < 160 ? 0x6200u + (uint)(page - 128) :
                    page < 224 ? 0x6400u + (uint)(page - 160) : 0x6600u + (uint)(page - 224);
                int start = (int)(virtualPage - 0x6000) * 9;
                int count = 0;
                for (int bank = 0; bank < 9; bank++)
                {
                    byte* address = videoPages[start + bank];
                    if (address != null)
                        destination[page * 9 + count++] = (int)(address - pointers[VRAM]);
                }
                while (count < 9) destination[page * 9 + count++] = -1;
            }
        }

        private uint ReadVideo(ref MapEntry entry, uint offset, int bits)
        {
            uint value = 0;
            if (entry.ramType == RAM_TYPE_VIDEO_FIXED) offset &= 0x7FF;
            if (entry.ramType != RAM_TYPE_VIDEO_OVERLAP)
            {
                byte* p = entry.mem8;
                if (p == null) return 0;
                return bits switch { 8 => p[offset], 16 => *(ushort*)(p + offset), 32 => *(uint*)(p + offset), _ => 0 };
            }
            for (int bank = 0; bank < 9; bank++)
            {
                byte* p = videoPages[entry.region + bank];
                if (p == null) continue;
                value |= bits switch { 8 => p[offset], 16 => *(ushort*)(p + offset), 32 => *(uint*)(p + offset), _ => 0 };
            }
            return value;
        }

        private void WriteVideo(ref MapEntry entry, uint offset, int bits, uint value)
        {
            if (bits == 8 && cpu == 0) return;
            if (entry.ramType == RAM_TYPE_VIDEO_FIXED) offset &= 0x7FF;
            if (entry.ramType != RAM_TYPE_VIDEO_OVERLAP)
            {
                byte* p = entry.mem8;
                if (p == null) return;
                switch (bits)
                {
                    case 8: p[offset] = (byte)value; break;
                    case 16: *(ushort*)(p + offset) = (ushort)value; break;
                    case 32: *(uint*)(p + offset) = value; break;
                }
                return;
            }
            for (int bank = 0; bank < 9; bank++)
            {
                byte* p = videoPages[entry.region + bank];
                if (p == null) continue;
                switch (bits)
                {
                    case 8: p[offset] = (byte)value; break;
                    case 16: *(ushort*)(p + offset) = (ushort)value; break;
                    case 32: *(uint*)(p + offset) = value; break;
                }
            }
        }
    }
}
