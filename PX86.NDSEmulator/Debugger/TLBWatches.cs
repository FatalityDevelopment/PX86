using PX86.NDSEmulator.Debugger;

namespace PX86.NDSEmulator.Memory
{
    // The memory watches' side of a CPU's maps (Debugger/MemoryWatches.cs): which pages are
    // RAM_TYPE_DBGWATCH, and the tests of the accesses that reach those pages.
    public unsafe partial class TLB
    {
        // Pages [start, end) of the data maps (ARM9: read, write and DMA maps; the ARM7's one
        // map) take back their own types and, with mark, a page mapping watched bytes is marked.
        // Instruction fetches (the ARM9's fetch map) are never marked.
        internal void MarkWatches(int start, int end, bool mark)
        {
            mark &= MemoryWatches.Active;
            if (cpu == 0)
            {
                MarkTable(table, start, end, 1, mark);
                MarkTable(writeTable, start, end, 2, mark);
                MarkTable(dmaTable, start, end, 3, mark);
            }
            else MarkTable(table, start, end, 3, mark);
        }

        private void MarkTable(MapEntry[] map, int start, int end, int bits, bool mark)
        {
            for (int page = start; page < end; page++)
            {
                ref MapEntry entry = ref map[page];
                int type = entry.ramType;
                if (type == RAM_TYPE_DBGWATCH) entry.ramType = type = entry.watchType;
                if (!mark || type is not (RAM_TYPE_CACHED or RAM_TYPE_ROM or RAM_TYPE_VIDEO or RAM_TYPE_VIDEO_OVERLAP or RAM_TYPE_VIDEO_FIXED))
                    continue;
                uint pAddr = ((uint)page << 12) - entry.vBase;
                int watched = 0;
                if (type == RAM_TYPE_VIDEO_OVERLAP)
                {
                    for (int bank = 0; bank < 9; bank++)
                    {
                        byte* p = videoPages[entry.region + bank];
                        if (p != null) watched |= MemoryWatches.PageBits(p + pAddr - RAM.MainRAM, 0x1000);
                    }
                }
                else if (entry.mem8 != null)
                    watched = type == RAM_TYPE_VIDEO_FIXED
                        ? MemoryWatches.PageBits(entry.mem8 - RAM.MainRAM, 0x800)
                        : MemoryWatches.PageBits(entry.mem8 + pAddr - RAM.MainRAM, 0x1000);
                if ((watched & bits) == 0) continue;
                entry.watchType = type;
                entry.ramType = RAM_TYPE_DBGWATCH;
            }
        }

        // The block offset of the first watched byte the access [aligned, aligned+bytes) of a
        // marked page touches, or -1.
        private long WatchedByte(ref MapEntry entry, uint aligned, int bytes, bool write)
        {
            uint pAddr = aligned - entry.vBase;
            int type = entry.watchType;
            if (type == RAM_TYPE_VIDEO_OVERLAP)
            {
                for (int bank = 0; bank < 9; bank++)
                {
                    byte* p = videoPages[entry.region + bank];
                    if (p == null) continue;
                    long at = MemoryWatches.Test(p + pAddr, bytes, write);
                    if (at >= 0) return at;
                }
                return -1;
            }
            if (entry.mem8 == null) return -1;
            return MemoryWatches.Test(entry.mem8 + (type == RAM_TYPE_VIDEO_FIXED ? pAddr & 0x7FF : pAddr), bytes, write);
        }

        // A CPU's (or, with DeviceAccess, the sound channels') access of a marked page: the CPU
        // stops before it on a watched byte; otherwise it is made by the page's own type.
        private int WatchedRead(ref MapEntry entry, uint address, uint aligned, int bits, out uint value)
        {
            long at = WatchedByte(ref entry, aligned, bits >> 3, false);
            entry.ramType = entry.watchType;
            if (at >= 0)
            {
                // The memory's own bytes: a misaligned load turns them.
                TLB_Read(aligned, bits, out uint held);
                int stop = MemoryWatches.Stop(at, at & -(bits >> 3), bits >> 3, false, DeviceAccess ? -1 : cpu, held);
                if (stop != 0) { entry.ramType = RAM_TYPE_DBGWATCH; value = 0; return stop; }
            }
            int result = TLB_Read(address, bits, out value);
            entry.ramType = RAM_TYPE_DBGWATCH;
            return result;
        }

        private int WatchedWrite(ref MapEntry entry, uint address, uint aligned, int bits, uint value)
        {
            long at = WatchedByte(ref entry, aligned, bits >> 3, true);
            if (at >= 0)
            {
                int stop = MemoryWatches.Stop(at, at & -(bits >> 3), bits >> 3, true, DeviceAccess ? -1 : cpu, value);
                if (stop != 0) return stop;
            }
            entry.ramType = entry.watchType;
            int result = TLB_Write(address, bits, value);
            entry.ramType = RAM_TYPE_DBGWATCH;
            return result;
        }

        // A DMA beat on a marked page (a device access: the hit stops the console at the slice's end).
        private uint WatchedDMARead(ref MapEntry entry, uint address, uint offset, int bytes)
        {
            long at = WatchedByte(ref entry, address, bytes, false);
            int type = entry.watchType;
            uint value;
            if (type is RAM_TYPE_CACHED or RAM_TYPE_ROM)
                value = bytes == 4 ? *(uint*)(entry.mem8 + offset) : *(ushort*)(entry.mem8 + offset);
            else
            {
                entry.ramType = type;
                value = ReadVideo(ref entry, offset, bytes * 8);
                entry.ramType = RAM_TYPE_DBGWATCH;
            }
            if (at >= 0) MemoryWatches.Stop(at, at & -bytes, bytes, false, -1, value);
            return value;
        }

        private void WatchedDMAWrite(ref MapEntry entry, uint address, uint offset, int bytes, uint value)
        {
            long at = WatchedByte(ref entry, address, bytes, true);
            if (at >= 0) MemoryWatches.Stop(at, at & -bytes, bytes, true, -1, value);
            int type = entry.watchType;
            if (type == RAM_TYPE_CACHED)
            {
                if (bytes == 4) *(uint*)(entry.mem8 + offset) = value;
                else *(ushort*)(entry.mem8 + offset) = (ushort)value;
                InvalidateDMARange(entry.region, offset, bytes);
            }
            else if (type is RAM_TYPE_VIDEO or RAM_TYPE_VIDEO_OVERLAP or RAM_TYPE_VIDEO_FIXED)
            {
                entry.ramType = type;
                WriteVideo(ref entry, offset, bytes * 8, value);
                entry.ramType = RAM_TYPE_DBGWATCH;
            }
        }

        // Where a CPU's data access of an address goes: the block offset of its memory (the first
        // VRAM bank of an overlapped page) or, io set, the offset in the ARM9's I/O page.
        internal bool Locate(uint address, bool write, out long offset, out bool io)
        {
            ref MapEntry entry = ref (write ? writeTable : table)[address >> 12];
            int type = entry.ramType == RAM_TYPE_DBGWATCH ? entry.watchType : entry.ramType;
            uint pAddr = address - entry.vBase;
            offset = pAddr;
            io = type == RAM_TYPE_ARM9_HW;
            if (io) return pAddr < RAM.SIZE_ARM9_HW_REGS;
            byte* memory = entry.mem8;
            if (type == RAM_TYPE_VIDEO_OVERLAP)
            {
                memory = null;
                for (int bank = 0; bank < 9 && memory == null; bank++) memory = videoPages[entry.region + bank];
            }
            else if (type == RAM_TYPE_VIDEO_FIXED) pAddr &= 0x7FF;
            else if (type is not (RAM_TYPE_CACHED or RAM_TYPE_VIDEO) && (write || type != RAM_TYPE_ROM)) return false;
            if (memory == null) return false;
            offset = memory + pAddr - RAM.MainRAM;
            return (ulong)offset < MemoryWatches.Span;
        }

        // The block offsets the byte at a CPU address maps now (every VRAM bank of an overlapped
        // page), and how many bytes from it map the same way; 0 where no memory is mapped.
        internal int WatchHosts(uint address, System.Span<long> offsets, out uint run)
        {
            run = 0x1000 - (address & 0xFFF);
            ref MapEntry entry = ref table[address >> 12];
            if (entry.ramType is not (RAM_TYPE_CACHED or RAM_TYPE_ROM or RAM_TYPE_VIDEO or RAM_TYPE_VIDEO_OVERLAP or RAM_TYPE_VIDEO_FIXED or RAM_TYPE_DBGWATCH))
                entry = ref writeTable[address >> 12];
            int type = entry.ramType == RAM_TYPE_DBGWATCH ? entry.watchType : entry.ramType;
            uint pAddr = address - entry.vBase;
            switch (type)
            {
                case RAM_TYPE_VIDEO_OVERLAP:
                    int count = 0;
                    for (int bank = 0; bank < 9; bank++)
                        if (videoPages[entry.region + bank] != null)
                            offsets[count++] = videoPages[entry.region + bank] + pAddr - RAM.MainRAM;
                    return count;
                case RAM_TYPE_VIDEO_FIXED:
                    if (entry.mem8 == null) return 0;
                    run = 0x800 - (pAddr & 0x7FF);
                    offsets[0] = entry.mem8 + (pAddr & 0x7FF) - RAM.MainRAM;
                    return 1;
                case RAM_TYPE_CACHED: case RAM_TYPE_ROM: case RAM_TYPE_VIDEO:
                    if (entry.mem8 == null) return 0;
                    offsets[0] = entry.mem8 + pAddr - RAM.MainRAM;
                    return (ulong)offsets[0] < MemoryWatches.Span ? 1 : 0;
                default:
                    return 0;
            }
        }
    }
}
