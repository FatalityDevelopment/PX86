using PX86.GCEmulator.HWController;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator.Memory
{
    public unsafe partial class TLB
    {
        public int HW_Write_DSP(ushort address, ushort value)
        {
            switch (address)
            {
                case 0xFFA0: case 0xFFA1: case 0xFFA2: case 0xFFA3:
                case 0xFFA4: case 0xFFA5: case 0xFFA6: case 0xFFA7:
                case 0xFFA8: case 0xFFA9: case 0xFFAA: case 0xFFAB:
                case 0xFFAC: case 0xFFAD: case 0xFFAE: case 0xFFAF:
                case 0xFFD1: case 0xFFD2: case 0xFFD5: case 0xFFD7:
                case 0xFFD9: case 0xFFDB: case 0xFFDE: case 0xFFDF:
                    RAM.DSP_HW_REGS[address & 255] = value;
                    return 0;
                case 0xFFD4: case 0xFFD6:
                    RAM.DSP_HW_REGS[address & 255] = (ushort)(value & 0x3FFF);
                    return 0;
                case 0xFFD8:
                    RAM.DSP_HW_REGS[DSPInterface.ACCAH] = (ushort)(value & 0xBFFF);
                    return 0;
                case 0xFFDA:
                    RAM.DSP_HW_REGS[DSPInterface.PRED_SCALE] = (ushort)(value & 0x7F);
                    return 0;
                case 0xFFDC:
                    RAM.DSP_HW_REGS[DSPInterface.YN2] = value;
                    DSPInterface.AcceleratorStopped = 0;
                    return 0;
                case 0xFFD3:
                    DSPInterface.WriteAccelerator(value);
                    return 0;
                case 0xFFEF:
                    RAM.DSP_HW_REGS[DSPInterface.AMDM] = (ushort)(value & 1);
                    return 0;
                case 0xFFFC:
                    RAM.HW_REGS[DSPInterface.MAIL_TO_CPU] =
                        (RAM.HW_REGS[DSPInterface.MAIL_TO_CPU] & 0xFFFF) | ((uint)(value & 0x7FFF) << 16);
                    return 0;
                case 0xFFFD:
                    RAM.HW_REGS[DSPInterface.MAIL_TO_CPU] =
                        (RAM.HW_REGS[DSPInterface.MAIL_TO_CPU] & 0xFFFF0000) | value | 0x80000000;
                    return 0;
                case 0xFFFB:
                    if ((value & 1) != 0)
                    {
                        RAM.HW_REGS[DSPInterface.CONTROL] |= 0x80;
                        if ((RAM.HW_REGS[DSPInterface.CONTROL] & 0x100) != 0)
                            PI.SetInterrupt(PI.IRQ.DSP);
                    }
                    return 0;
                case 0xFFC9:
                    RAM.DSP_HW_REGS[DSPInterface.DSCR] = (ushort)((RAM.DSP_HW_REGS[DSPInterface.DSCR] & 4) | (value & 3));
                    return 0;
                case 0xFFCB:
                    RAM.DSP_HW_REGS[DSPInterface.DSBL] = (ushort)(value & 0xFFFC);
                    return DSPInterface.TransferDSP();
                case 0xFFCD:
                    RAM.DSP_HW_REGS[DSPInterface.DSPA] = value;
                    return 0;
                case 0xFFCE:
                    RAM.DSP_HW_REGS[DSPInterface.DSMAH] = (ushort)(value & 0x03FF);
                    return 0;
                case 0xFFCF:
                    RAM.DSP_HW_REGS[DSPInterface.DSMAL] = (ushort)(value & 0xFFFC);
                    return 0;
            }
            dsp!.LastError = $"Unimplemented DSP hardware write: 0x{address:X4}.";
            return DSP.DSP.HardwareUnavailable;
        }

        public int HW_Write_GEKKO(uint pAddr, int bits, uint value)
        {
            // CP and PI registers (FIFO pointers, watermarks, control, the
            // interrupt latch) decide the native burst commits; the write
            // gather port itself does not. The count is taken again from the
            // new register state, so later FIFO bursts stay native.
            if (pAddr >= 0x80 && (pAddr & ~0xFFu) != 0x3000) return WriteGekkoRegister(pAddr, bits, value);
            HWController.CP.DisableFastBursts();
            int result = WriteGekkoRegister(pAddr, bits, value);
            if (result >= 0) HWController.CP.ComputeFastBursts();
            return result;
        }

        private int WriteGekkoRegister(uint pAddr, int bits, uint value)
        {
            if (SystemMetrics.Enabled)
            {
                SystemMetrics.GekkoMmioWrites++;
                if ((pAddr >> 24) is >= 8 and <= 11) SystemMetrics.GekkoEfbWrites++;
                if ((pAddr & ~3u) is >= 0x8000 and <= 0x801C)
                    SystemMetrics.GekkoFifoBytes += (uint)(bits >> 3);
            }

            if ((pAddr & 0xFC000000u) == 0x08000000u)
            {
                int result = PE.WriteEfb(pAddr, bits, value);
                if (result < 0) cpu.LastError = PE.LastError;
                return result;
            }

            // The TLB already selected hardware. Dispatch only actual register
            // side effects here; plain storage is written directly to HW_REGS.
            // Width selects the number of physical 16-bit register ports.
            switch (pAddr & ~3u)
            {
                case 0x8000: case 0x8004: case 0x8008: case 0x800C:
                case 0x8010: case 0x8014: case 0x8018: case 0x801C:
                    if (bits is not (8 or 16 or 32)) break;
                    int fifoResult = CP.WriteFifo(value, bits);
                    if (fifoResult < 0) cpu.LastError = CP.LastError;
                    return fifoResult;

                case 0x0020: case 0x0024: case 0x0028: case 0x002C:
                case 0x0030: case 0x0034: case 0x0038: case 0x003C:
                    if (bits is not (16 or 32)) break;
                    int shift = (pAddr & 2) == 0 ? 0 : 16;
                    uint word = bits == 32 ? (value << 16) | (value >> 16) :
                        (RAM.HW_REGS[pAddr >> 2] & ~(0xFFFFu << shift)) | ((value & 0xFFFF) << shift);
                    RAM.HW_REGS[pAddr >> 2] = word & 0x03FFFFE0;
                    CP.ReadStatus();
                    return 0;

                // Pixel-engine token, bounding box and counters are read-only.
                case 0x100C: case 0x1010: case 0x1014: case 0x1018:
                case 0x101C: case 0x1020: case 0x1024: case 0x1028: case 0x102C:
                    if (bits is not (16 or 32)) break;
                    return 0;

                // The following controllers expose native 32-bit registers.
                case 0x6400: case 0x640C: case 0x6418: case 0x6424:
                    if (bits != 32) break;
                    SI.WriteOutput((int)(pAddr - 0x6400) / 12, value);
                    return 0;
                case 0x6404: case 0x6408: case 0x6410: case 0x6414:
                case 0x641C: case 0x6420: case 0x6428: case 0x642C:
                    if (bits != 32) break;
                    return 0;
                case 0x6430:
                    if (bits != 32) break;
                    // SIPOLL.X is measured from VI sync. Software can update
                    // the channel/rate mask without restarting the scanline
                    // counter; restarting on every write could starve polling.
                    RAM.HW_REGS[SI.POLL] = value & 0x03FFFFFF;
                    if (SystemMetrics.Enabled) SystemMetrics.SiPollWrites++;
                    return 0;
                case 0x6434:
                    if (bits != 32) break;
                    SI.WriteControl(value);
                    return 0;
                case 0x6438:
                    if (bits != 32) break;
                    SI.WriteStatus(value);
                    return 0;
                case 0x643C:
                    if (bits != 32) break;
                    RAM.HW_REGS[SI.CLOCK] = value & 1;
                    return 0;
                case >= 0x6480 and <= 0x64FC:
                    if (bits != 32) break;
                    RAM.HW_REGS[pAddr >> 2] = value;
                    return 0;

                case 0x6C00:
                    if (bits != 32) break;
                    return AI.WriteControl(value);
                case 0x6C04:
                    if (bits != 32) break;
                    RAM.HW_REGS[AI.VOLUME] = value & 0xFFFF;
                    return 0;
                case 0x6C08:
                    if (bits != 32) break;
                    RAM.HW_REGS[AI.SAMPLE_COUNT] = value;
                    AI.SampleCycles = 0;
                    return 0;
                case 0x6C0C:
                    if (bits != 32) break;
                    RAM.HW_REGS[AI.INTERRUPT_TIMING] = value;
                    return 0;

                case 0x6800: case 0x6814: case 0x6828:
                    if (bits != 32) break;
                    EXI.WriteStatus((int)(pAddr - 0x6800) / 20, value);
                    return 0;
                case 0x6804: case 0x6818: case 0x682C:
                case 0x6808: case 0x681C: case 0x6830:
                    if (bits != 32) break;
                    RAM.HW_REGS[pAddr >> 2] = value & 0x03FFFFE0;
                    return 0;
                case 0x680C: case 0x6820: case 0x6834:
                    if (bits != 32) break;
                    EXI.StartTransfer((int)(pAddr - 0x680C) / 20, value);
                    return 0;
                case 0x6810: case 0x6824: case 0x6838:
                    if (bits != 32) break;
                    RAM.HW_REGS[pAddr >> 2] = value;
                    return 0;

                case 0x6000:
                    if (bits != 32) break;
                    DI.WriteStatus(value);
                    return 0;
                case 0x6004:
                    if (bits != 32) break;
                    DI.WriteCover(value);
                    return 0;
                case 0x6008: case 0x600C: case 0x6010: case 0x6020:
                    if (bits != 32) break;
                    RAM.HW_REGS[pAddr >> 2] = value;
                    return 0;
                case 0x6014:
                    if (bits != 32) break;
                    RAM.HW_REGS[DI.DMA_ADDRESS] = value & 0x03FFFFE0;
                    return 0;
                case 0x6018:
                    if (bits != 32) break;
                    RAM.HW_REGS[DI.DMA_LENGTH] = value & 0x03FFFFE0;
                    return 0;
                case 0x601C:
                    if (bits != 32) break;
                    DI.StartCommand(value);
                    return 0;
                case 0x6024:
                    if (bits != 32) break;
                    return 0;

                case 0x3000:
                    if (bits != 32) break;
                    PI.WriteStatus(value);
                    return 0;
                case 0x3004:
                    if (bits != 32) break;
                    PI.WriteMask(value);
                    return 0;
                case PI.FIFO_RESET:
                    if (bits != 32) break;
                    if ((value & 1) != 0) CP.Abort();
                    return 0;
                case 0x3024:
                    if (bits != 32) break;
                    PI.WriteReset(value);
                    return 0;
                case 0x302C:
                    if (bits != 32) break;
                    return 0;
                case 0x3030:
                    // Undocumented Flipper PI register written by the IPL during
                    // init; no known side effect. Kept as plain storage.
                    if (bits != 32) break;
                    RAM.HW_REGS[pAddr >> 2] = value;
                    return 0;
                case 0x300C: case 0x3010: case 0x3014:
                    if (bits != 32) break;
                    RAM.HW_REGS[pAddr >> 2] = value & 0x03FFFFE0;
                    return 0;

                // Halfword-port controllers. A word store reaches upper then
                // lower ports in order, including both sets of side effects.
                case 0x0000: case 0x0004: case 0x0008:
                case 0x1000: case 0x1004: case 0x1008:
                case >= 0x2000 and <= 0x2074:
                case 0x4000: case 0x4004: case 0x4008: case 0x400C:
                case 0x4010: case 0x401C: case 0x4020: case 0x4024:
                case >= 0x4030 and <= 0x4058:
                case 0x5000: case 0x5004: case 0x5008:
                case 0x5010: case 0x5014: case 0x5018:
                case 0x5020: case 0x5024: case 0x5028:
                case 0x5030: case 0x5034: case 0x5038:
                    if (bits is not (16 or 32)) break;
                    for (int i = 0; i < (bits == 32 ? 2 : 1); i++)
                    {
                        uint port = pAddr + (uint)(i * 2);
                        uint half = bits == 16 ? value & 0xFFFF : (i == 0 ? value >> 16 : value & 0xFFFF);
                        int lane = (port & 2) == 0 ? 16 : 0;

                        switch (port)
                        {
                            // Command processor
                            case 0x0000: case 0x0008: continue;
                            case 0x0002:
                                RAM.HW_REGS[CP.STATUS_CONTROL] = (RAM.HW_REGS[CP.STATUS_CONTROL] & 0xFFFF0000) | (half & 63);
                                CP.ReadStatus();
                                continue;
                            case 0x0004:
                                RAM.HW_REGS[CP.STATUS_CONTROL] &= ~((half & 3) << 16);
                                if ((half & 4) != 0) Array.Clear(RAM.HW_REGS, 0x40 / 4, 0x1C / 4);
                                CP.ReadStatus();
                                continue;
                            case 0x0006: RAM.HW_REGS[CP.CLEAR_PERF] = half & 7; continue;
                            case 0x000A: RAM.HW_REGS[0x08 / 4] = half & 255; continue;

                            // Pixel engine
                            case 0x100A: PE.WriteControl((ushort)half); continue;

                            // Video interface
                            case 0x2002: VI.WriteControl((ushort)half); continue;
                            case 0x202C: case 0x202E: case 0x2040: case 0x2042:
                            case 0x2044: case 0x2046: case 0x206E:
                                continue;
                            case 0x2030: case 0x2032: case 0x2034: case 0x2036:
                            case 0x2038: case 0x203A: case 0x203C: case 0x203E:
                            {
                                uint current = RAM.HW_REGS[port >> 2];
                                uint updated = (current & ~(0xFFFFu << lane)) | (half << lane);
                                VI.WriteInterrupt((int)(port - 0x2030) / 4, updated);
                                continue;
                            }
                            case 0x206C:
                            {
                                uint current = RAM.HW_REGS[port >> 2];
                                uint updated = (current & ~(0xFFFFu << lane)) | (half << lane);
                                RAM.HW_REGS[port >> 2] = (updated & 0xFFFF) | ((half & 1) << 16);
                                continue;
                            }

                            // Memory interface
                            case 0x401C: case 0x401E:
                                MI.WriteInterrupt(half << lane, 0xFFFFu << lane);
                                continue;
                            case 0x4012: case 0x4022: case 0x4024: case 0x4026: case 0x4030:
                                continue;
                            case 0x4032: case 0x4034: case 0x4036: case 0x4038:
                            case 0x403A: case 0x403C: case 0x403E: case 0x4040:
                            case 0x4042: case 0x4044: case 0x4046: case 0x4048:
                            case 0x404A: case 0x404C: case 0x404E: case 0x4050:
                            case 0x4052: case 0x4054: case 0x4056: case 0x4058:
                                uint high = 0x4032 + ((port - 0x4032) / 4) * 4;
                                RAM.HW_REGS[high >> 2] &= 0xFFFF0000;
                                RAM.HW_REGS[(high + 2) >> 2] &= 0x0000FFFF;
                                continue;
                            case 0x4010: half &= 0xFF; goto default;
                            case 0x405A: half &= 0x7FF; goto default;

                            // DSP interface (CPU-side mail, ARAM and audio DMA)
                            case 0x5000:
                                RAM.HW_REGS[DSPInterface.MAIL_TO_DSP] = (RAM.HW_REGS[DSPInterface.MAIL_TO_DSP] & 0xFFFF) | ((half & 0x7FFF) << 16);
                                continue;
                            case 0x5002:
                                RAM.HW_REGS[DSPInterface.MAIL_TO_DSP] = (RAM.HW_REGS[DSPInterface.MAIL_TO_DSP] & 0xFFFF0000) | half | 0x80000000;
                                continue;
                            case 0x5004: case 0x5006: case 0x5008:
                            case 0x5010: case 0x5014: case 0x5018:
                            case 0x5034: case 0x5038: case 0x503A:
                            case 0x5016:
                                continue;
                            case 0x500A: DSPInterface.WriteControl((ushort)half); continue;
                            case 0x5012: RAM.HW_REGS[DSPInterface.AR_INFO] = half & 0x7F; continue;
                            case 0x501A: RAM.HW_REGS[DSPInterface.AR_REFRESH] = half & 0x07FF; continue;
                            case 0x5020: case 0x5024: case 0x5030:
                                RAM.HW_REGS[port >> 2] = (RAM.HW_REGS[port >> 2] & 0xFFFF) | ((half & 0x03FF) << 16);
                                continue;
                            case 0x5022: case 0x5026: case 0x5032:
                                RAM.HW_REGS[port >> 2] = (RAM.HW_REGS[port >> 2] & 0xFFFF0000) | (half & 0xFFE0);
                                continue;
                            case 0x5028:
                                RAM.HW_REGS[DSPInterface.AR_COUNT] = (RAM.HW_REGS[DSPInterface.AR_COUNT] & 0xFFFF) | ((half & 0x83FF) << 16);
                                continue;
                            case 0x5036:
                                int audioResult = DSPInterface.WriteAudioControl((ushort)half);
                                if (audioResult != 0) return audioResult;
                                continue;
                            case 0x502A:
                                RAM.HW_REGS[DSPInterface.AR_COUNT] = (RAM.HW_REGS[DSPInterface.AR_COUNT] & 0xFFFF0000) | (half & 0xFFE0);
                                int arResult = DSPInterface.TransferARAM();
                                if (arResult != 0) return arResult;
                                continue;

                            default:
                                // All remaining valid halfword ports are stored
                                // registers, not device operations.
                                RAM.HW_REGS[port >> 2] =
                                    (RAM.HW_REGS[port >> 2] & ~(0xFFFFu << lane)) | (half << lane);
                                continue;
                        }
                    }
                    return 0;
            }

            cpu.LastError = $"Unimplemented Gekko hardware write: 0x{0x0C000000u + pAddr:X8}, {bits} bits.";
            return Processor.HardwareUnavailable;
        }
    }
}
