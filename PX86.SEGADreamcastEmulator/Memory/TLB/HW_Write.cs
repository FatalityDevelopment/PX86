using CPU = PX86.SEGADreamcastEmulator.SH4.SH4;

namespace PX86.SEGADreamcastEmulator.Memory
{
    public unsafe partial class TLB
    {
        private int HW_Write(uint address, int bits, uint value)
        {
            if (address >= 0x04000000u)
            {
                if (address < 0x08000000u) return hw.pvr.WriteVRAM(address, bits, value);
                if (address >= 0x10000000u && address < 0x14000000u) return hw.pvr.WriteTA(address, bits, value);
                // Reserved part of area 7: no device responds, the write is lost.
                if (address >= 0x1C000000u && address < 0x1F000000u) return 0;
                return CPU.HardwareUnavailable;
            }
            switch (address >> 16)
            {
                case 0x005F:
                {
                    uint offset = address & 0xFFFFu;
                    if (offset >= 0x8000u) return hw.pvr.Write(address, bits, value);
                    switch (offset >> 8)
                    {
                        case 0x68: case 0x69: return hw.holly.WriteSB(address, bits, value);
                        case 0x6C: return hw.maple.Write(address, bits, value);
                        case 0x70: return hw.gdrom.Write(address, bits, value);
                        case 0x74: return hw.holly.WriteG1(address, bits, value);
                        case 0x78: return hw.holly.WriteG2(address, bits, value);
                        case 0x7C: return hw.holly.WritePVRIF(address, bits, value);
                    }
                    break;
                }
                case 0x0060:
                    return hw.modem.Write(address, bits, value);
                case 0x0070:
                    return hw.aica.Write(address, bits, value);
                case 0x0071:
                    return hw.aica.WriteRTC(address, bits, value);
            }
            // G2 external device area (expansion port): nothing is fitted, writes are lost.
            if (address >= 0x01000000u && address < 0x02000000u)
                return 0;
            return CPU.HardwareUnavailable;
        }

        // SH4 modules in P4 (and their area 7 physical image).
        private int HW_OnChip_Write(uint address, int bits, uint value)
        {
            if (address < 0xE4000000u)
            {
                // The store queues.
                if (bits == 32)
                {
                    hw.ccn.storeQueues[(address >> 2) & 15] = value;
                    return 0;
                }
                return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            }
            if (address < 0xF8000000u)
                return hw.ccn.WriteArray(address, bits, value);
            switch (address >> 16)
            {
                case 0xFF00: return hw.ccn.Write(address, bits, value);
                case 0xFF10: return 0;   // the counters are read-only
                case 0xFF20: return hw.ubc.Write(address, bits, value);
                case 0xFF80:
                case 0xFF90:
                case 0xFF94: return hw.bsc.Write(address, bits, value);
                case 0xFFA0: return hw.dmac.Write(address, bits, value);
                case 0xFFC0: return hw.cpg.Write(address, bits, value);
                case 0xFFC8: return hw.rtc.Write(address, bits, value);
                case 0xFFD0: return hw.intc.Write(address, bits, value);
                case 0xFFD8: return hw.timers.Write(address, bits, value);
                case 0xFFE0: return hw.serial.WriteSCI(address, bits, value);
                case 0xFFE8: return hw.serial.WriteSCIF(address, bits, value);
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }
    }
}
