using CPU = PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public unsafe partial class TLB
    {
        // Physical (29-bit) device decode.
        private int HW_Read(uint address, int bits, out uint value)
        {
            if (address >= 0x04000000u)
            {
                if (address < 0x08000000u) return hw.pvr.ReadVRAM(address, bits, out value);
                // Area 4 (TA FIFO, texture paths) is write-only; reads see an idle bus.
                if (address >= 0x10000000u && address < 0x14000000u) { value = 0; return 0; }
                // Reserved part of area 7: no device responds, the bus reads 0.
                if (address >= 0x1C000000u && address < 0x1F000000u) { value = 0; return 0; }
                // TA FIFO / direct texture path is write only.
                value = 0;
                return CPU.HardwareUnavailable;
            }
            switch (address >> 16)
            {
                case 0x005F:
                {
                    uint offset = address & 0xFFFFu;
                    if (offset >= 0x8000u) return hw.pvr.Read(address, bits, out value);
                    switch (offset >> 8)
                    {
                        case 0x68: case 0x69: return hw.holly.ReadSB(address, bits, out value);
                        case 0x6C: return hw.maple.Read(address, bits, out value);
                        case 0x70: return hw.gdrom.Read(address, bits, out value);
                        case 0x74: return hw.holly.ReadG1(address, bits, out value);
                        case 0x78: return hw.holly.ReadG2(address, bits, out value);
                        case 0x7C: return hw.holly.ReadPVRIF(address, bits, out value);
                    }
                    break;
                }
                case 0x0060:
                    return hw.modem.Read(address, bits, out value);
                case 0x0070:
                    return hw.aica.Read(address, bits, out value);
                case 0x0071:
                    return hw.aica.ReadRTC(address, bits, out value);
            }
            // G2 external device area (expansion port): nothing is fitted, the bus reads 0.
            if (address >= 0x01000000u && address < 0x02000000u)
            {
                value = 0;
                return 0;
            }
            value = 0;
            return CPU.HardwareUnavailable;
        }

        // SH4 modules in P4 (and their area 7 physical image).
        private int HW_OnChip_Read(uint address, int bits, out uint value)
        {
            value = 0;
            if (address < 0xE4000000u)
            {
                // The store queues.
                if (bits == 32)
                {
                    value = hw.ccn.storeQueues[(address >> 2) & 15];
                    return 0;
                }
                return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            }
            if (address < 0xF8000000u)
                return hw.ccn.ReadArray(address, bits, out value);
            switch (address >> 16)
            {
                case 0xFF00: return hw.ccn.Read(address, bits, out value);
                case 0xFF10: return hw.ccn.ReadPerformanceCounter(address, bits, out value);
                case 0xFF20: return hw.ubc.Read(address, bits, out value);
                case 0xFF80: return hw.bsc.Read(address, bits, out value);
                case 0xFFA0: return hw.dmac.Read(address, bits, out value);
                case 0xFFC0: return hw.cpg.Read(address, bits, out value);
                case 0xFFC8: return hw.rtc.Read(address, bits, out value);
                case 0xFFD0: return hw.intc.Read(address, bits, out value);
                case 0xFFD8: return hw.timers.Read(address, bits, out value);
                case 0xFFE0: return hw.serial.ReadSCI(address, bits, out value);
                case 0xFFE8: return hw.serial.ReadSCIF(address, bits, out value);
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }
    }
}
