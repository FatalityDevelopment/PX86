using PX86.GCEmulator.HWController;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int HW_Read_DSP(ushort address, out ushort value)
        {
            value = 0;
            switch (address)
            {
                case 0xFFD3: return DSPInterface.ReadAccelerator(true, out value);
                case 0xFFDD: return DSPInterface.ReadAccelerator(false, out value);
                case 0xFFA0: case 0xFFA1: case 0xFFA2: case 0xFFA3:
                case 0xFFA4: case 0xFFA5: case 0xFFA6: case 0xFFA7:
                case 0xFFA8: case 0xFFA9: case 0xFFAA: case 0xFFAB:
                case 0xFFAC: case 0xFFAD: case 0xFFAE: case 0xFFAF:
                case 0xFFD1: case 0xFFD2: case 0xFFD4: case 0xFFD5:
                case 0xFFD6: case 0xFFD7: case 0xFFD8: case 0xFFD9:
                case 0xFFDA: case 0xFFDB: case 0xFFDC: case 0xFFDE:
                case 0xFFDF: case 0xFFEF:
                case 0xFFC9: case 0xFFCB: case 0xFFCD: case 0xFFCE: case 0xFFCF:
                    value = RAM.DSP_HW_REGS[address & 255];
                    return 0;
                case 0xFFFC:
                    value = (ushort)(RAM.HW_REGS[DSPInterface.MAIL_TO_CPU] >> 16);
                    return 0;
                case 0xFFFD:
                    value = (ushort)RAM.HW_REGS[DSPInterface.MAIL_TO_CPU];
                    return 0;
                case 0xFFFE:
                    value = (ushort)(RAM.HW_REGS[DSPInterface.MAIL_TO_DSP] >> 16);
                    return 0;
                case 0xFFFF:
                    value = (ushort)RAM.HW_REGS[DSPInterface.MAIL_TO_DSP];
                    RAM.HW_REGS[DSPInterface.MAIL_TO_DSP] &= 0x7FFFFFFF;
                    return 0;
            }
            dsp!.LastError = $"Unimplemented DSP hardware read: 0x{address:X4}.";
            return DSP.DSP.HardwareUnavailable;
        }

        public int HW_Read_GEKKO(uint pAddr, int bits, out uint value)
        {
            if (SystemMetrics.Enabled)
            {
                SystemMetrics.GekkoMmioReads++;
                if ((pAddr >> 24) is >= 8 and <= 11) SystemMetrics.GekkoEfbReads++;
            }

            value = 0;
            if ((pAddr & 0xFC000000u) == 0x08000000u)
            {
                int result = PE.ReadEfb(pAddr, bits, out value);
                if (result == Processor.HardwareUnavailable) cpu.LastError = PE.LastError;
                return result;
            }

            if (bits is not (16 or 32)) goto Unavailable;

            // The TLB has already selected the hardware backing. Ordinary
            // registers are read directly from RAM.HW_REGS; only live registers
            // need device work. No bus, device-dispatch or storage wrappers.
            switch (pAddr & ~3u)
            {
                case 0x0000:
                    CP.ReadStatus();
                    goto case 0x0004;

                case 0x0020: case 0x0024: case 0x0028: case 0x002C:
                case 0x0030: case 0x0034: case 0x0038: case 0x003C:
                {
                    uint word = RAM.HW_REGS[pAddr >> 2];
                    value = bits == 32 ? (word << 16) | (word >> 16) :
                        (word >> ((pAddr & 2) == 0 ? 0 : 16)) & 0xFFFF;
                    return 0;
                }

                case 0x1010: case 0x1014:
                    PE.BoundingBoxEnabled = 0;
                    goto case 0x1000;

                case 0x6404: case 0x6408: case 0x6410: case 0x6414:
                case 0x641C: case 0x6420: case 0x6428: case 0x642C:
                    if (bits != 32) break;
                    value = SI.ReadInput((int)(pAddr - 0x6400) / 12, (int)(pAddr - 0x6400) % 12 / 4);
                    return 0;

                // DSP interface: halfword mailboxes have read side effects.
                // For a word read, the upper port is read before the lower one.
                case 0x5000: case 0x5004: case 0x5008:
                case 0x5010: case 0x5014: case 0x5018:
                case 0x5020: case 0x5024: case 0x5028:
                case 0x5030: case 0x5034: case 0x5038:
                {
                    uint word = RAM.HW_REGS[pAddr >> 2];
                    uint high = word >> 16;
                    uint low = word & 0xFFFF;
                    switch (pAddr & ~3u)
                    {
                        case 0x5008: case 0x5010: case 0x5014: case 0x5018:
                        case 0x5034: high = 0; break;
                        case 0x5038:
                            high = 0;
                            low = DSPInterface.AudioBlocks == 0 ? 0 : DSPInterface.AudioBlocks - 1;
                            break;
                    }
                    value = bits == 32 ? (high << 16) | low : ((pAddr & 2) == 0 ? high : low);
                    if ((pAddr == 0x5006 && bits == 16) || (pAddr == 0x5004 && bits == 32))
                        RAM.HW_REGS[DSPInterface.MAIL_TO_CPU] &= 0x7FFFFFFF;
                    return 0;
                }

                // Only these windows expose 32-bit registers.
                case 0x6000: case 0x6004: case 0x6008: case 0x600C:
                case 0x6010: case 0x6014: case 0x6018: case 0x601C:
                case 0x6020: case 0x6024:
                case 0x6400: case 0x640C: case 0x6418: case 0x6424:
                case 0x6430: case 0x6434: case 0x6438: case 0x643C:
                case >= 0x6480 and <= 0x64FC:
                case 0x6800: case 0x6804: case 0x6808: case 0x680C:
                case 0x6810: case 0x6814: case 0x6818: case 0x681C:
                case 0x6820: case 0x6824: case 0x6828: case 0x682C:
                case 0x6830: case 0x6834: case 0x6838:
                case 0x6C00: case 0x6C04: case 0x6C08: case 0x6C0C:
                    if (bits != 32) break;
                    value = RAM.HW_REGS[pAddr >> 2];
                    return 0;

                // Plain register storage (both halfword and word accesses).
                case 0x0004: case 0x0008:
                case 0x0040: case 0x0044: case 0x0048: case 0x004C:
                case 0x0050: case 0x0054: case 0x0058: case 0x0060: case 0x0064:
                case 0x1000: case 0x1004: case 0x1008: case 0x100C:
                case 0x1018: case 0x101C: case 0x1020: case 0x1024:
                case 0x1028: case 0x102C:
                case >= 0x2000 and <= 0x2074:
                case 0x3000: case 0x3004: case 0x300C: case 0x3010:
                case 0x3014: case 0x3024: case 0x302C: case 0x3030:
                case 0x4000: case 0x4004: case 0x4008: case 0x400C:
                case 0x4010: case 0x401C: case 0x4020: case 0x4024:
                case >= 0x4030 and <= 0x4058:
                    value = bits == 32 ? RAM.HW_REGS[pAddr >> 2] :
                        (RAM.HW_REGS[pAddr >> 2] >> ((pAddr & 2) == 0 ? 16 : 0)) & 0xFFFF;
                    return 0;
            }

        Unavailable:
            cpu.LastError = $"Unimplemented Gekko hardware read: 0x{0x0C000000u + pAddr:X8}, {bits} bits.";
            return Processor.HardwareUnavailable;
        }
    }
}
