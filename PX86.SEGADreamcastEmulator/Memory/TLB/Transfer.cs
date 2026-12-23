using CPU = PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public unsafe partial class TLB
    {
        // Root-bus transfers (DMA channels, store queues): physical addresses, whole words.
        // Memory is copied a page run at a time; the PVR takes whole bursts. Anything else goes
        // word by word through the bus decoder.
        // Bytes up to the next boundary a run stops at: every region ends on 64 KB, a watched page on 4 KB.
        private uint RunSize(uint address) => Watching || Debugger.MemoryWatches.Active ? 0x1000u - (address & 0xFFFu) : 0x10000u - (address & 0xFFFFu);

        public int Transfer(uint source, uint destination, uint bytes)
        {
            while (bytes != 0)
            {
                uint at = 0xA0000000u | source;
                uint run = Math.Min(bytes, RunSize(source));
                ref MapEntry from = ref physical[at >> 12];
                int result;
                if (from.ramType is RAM_TYPE_RAM or RAM_TYPE_ROM && ((source | run) & 3) == 0)
                    result = WriteBlock(destination, from.mem8 + (at - from.vBase), run);
                else
                {
                    run = Math.Min(bytes, 4u);
                    result = Bus_Read(at, 32, out uint word);
                    if (result >= 0) result = Bus_Write(0xA0000000u | destination, 32, word);
                }
                if (result < 0) return result;
                source += run;
                destination += run;
                bytes -= run;
            }
            return 0;
        }

        // Words from host memory to the root bus.
        public int WriteBlock(uint destination, byte* data, uint bytes)
        {
            while (bytes != 0)
            {
                uint at = 0xA0000000u | destination;
                uint run = Math.Min(bytes, RunSize(destination));
                ref MapEntry entry = ref physical[at >> 12];
                uint physicalAddress = at & 0x1FFFFFFFu;
                int result = 0;
                if ((destination & 3) != 0)
                    result = WriteWords(at, (uint*)data, run);
                else if (entry.ramType == RAM_TYPE_RAM)
                {
                    uint offset = at - entry.vBase;
                    byte* target = entry.mem8 + offset;
                    // A copy onto itself further on repeats what it has already written.
                    if (target > data && target < data + run)
                        result = WriteWords(at, (uint*)data, run);
                    else
                    {
                        if (entry.region == REGION_MAIN_RAM)
                            for (uint page = offset >> 12; page <= (offset + run - 1) >> 12; page++)
                                if (codePages[page] != 0)
                                {
                                    uint first = Math.Max(offset, page << 12), end = Math.Min(offset + run, (page + 1) << 12);
                                    hw.sh4.InvalidateCacheRange(REGION_MAIN_RAM, first, (int)(end - first));
                                }
                        else if (entry.region == REGION_AICA_RAM)
                            hw.arm7.InvalidateCacheRange(offset, run);
                        Buffer.MemoryCopy(data, target, run, run);
                    }
                }
                else if (entry.ramType == RAM_TYPE_HW && physicalAddress - 0x04000000u < 0x04000000u)
                    hw.pvr.WriteVRAMBlock(physicalAddress, (uint*)data, run);
                else if (entry.ramType == RAM_TYPE_HW && physicalAddress - 0x10000000u < 0x04000000u)
                    result = hw.pvr.WriteTABlock(physicalAddress, (uint*)data, run);
                else
                    result = WriteWords(at, (uint*)data, run);
                if (result < 0) return result;
                data += run;
                destination += run;
                bytes -= run;
            }
            return 0;
        }

        private int WriteWords(uint address, uint* data, uint bytes)
        {
            for (uint n = 0; n < bytes; n += 4)
            {
                int result = Bus_Write(address + n, 32, data[n >> 2]);
                if (result < 0) return result;
            }
            return 0;
        }
    }
}
