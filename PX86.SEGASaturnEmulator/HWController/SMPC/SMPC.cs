using PX86.Input;
using SH2Processor = PX86.SEGASaturnEmulator.SH2.SH2;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed unsafe partial class SMPC
    {
        private readonly HWController hw;
        private readonly byte[] IREG = new byte[7];
        private readonly byte[] commandParameters = new byte[7];
        private readonly byte[] OREG = new byte[32];
        private readonly byte[] SMEM = new byte[4];
        private byte SF, SR, COMREG;
        internal byte Command => COMREG;
        internal byte StatusFlag => SF;
        internal byte StatusRegister => SR;
        private byte PDR1, PDR2, DDR1, DDR2, IOSEL, EXLE;
        private int remaining;
        private bool peripheralContinuation, peripheralPending, peripheralWaitVBlank;
        private bool peripheralWindowOpen;
        private byte previousAcquisitionMode = 0xFF;
        private uint peripheralTimeouts;
        private uint commandsIssued, commandsCompleted, statusReports, padReports;
        private uint outputReadMask, lastOutputReadMask, outputReads, statusReads, lastOutputReader;
        internal string ReadMetrics => $"SMPC READ OREG={outputReads} SR={statusReads} MASK={outputReadMask:X8}/{lastOutputReadMask:X8} PC={lastOutputReader:X8}";
        internal string CommandMetrics => $"SMPC IO CMD={commandsIssued}/{commandsCompleted} STATUS={statusReports} PAD={padReports} IREG={IREG[0]:X2}/{IREG[1]:X2}/{IREG[2]:X2} OREG10={OREG[10]:X2} OREG31={OREG[31]:X2} PARAM={Convert.ToHexString(commandParameters.AsSpan(0, 3))} STATUSDATA={Convert.ToHexString(OREG.AsSpan(0, 16))} REM={remaining} WAIT={(peripheralWaitVBlank ? 1 : 0)} CONT={(peripheralContinuation ? 1 : 0)} WINDOW={(peripheralWindowOpen ? 1 : 0)} TIMEOUT={peripheralTimeouts} {keyboard.InputMetrics} LIVE={Volatile.Read(ref buttons):X4} REPORT={Volatile.Read(ref lastPadState):X4}";
        private byte continueBit;
        private ushort buttons;
        private ushort lastPadState = 0xFFFF;
        public readonly Keyboard keyboard;
        public void SetPadButtons(ushort pressed) => Volatile.Write(ref buttons, (ushort)(pressed & 0xFFF8));

        // Host pads in the two controller ports (Controllers input mode).
        internal static readonly ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.SEGASaturn.Console, PX86.Menus.ConsoleSettings.SEGASaturn.Pad);
        // Pad bits for each layout control, in SEGASaturn.Pad order.
        private static readonly uint[] PadBits =
            [0x400, 0x100, 0x200, 0x40, 0x20, 0x10, 0x8, 0x80, 0x800, 0x1000, 0x2000, 0x4000, 0x8000];

        // Buttons a debugger holds (CDP Input), as pad bits: InjectedMask overrides them with
        // InjectedPressed.
        internal readonly int[] InjectedMask = new int[2], InjectedPressed = new int[2];

        // A port's pressed buttons; the keyboard drives port 1 in keyboard mode.
        internal bool PortConnected(int port) => Pads.Active ? Pads.Connected(port) : port == 0;
        internal ushort PortButtons(int port)
        {
            int pressed = Pads.Active ? (int)Pads.Buttons(port, PadBits) : port == 0 ? Volatile.Read(ref buttons) : 0;
            int mask = Volatile.Read(ref InjectedMask[port]);
            return (ushort)((pressed & ~mask) | (Volatile.Read(ref InjectedPressed[port]) & mask));
        }

        // TH and TR select one of four nibbles on the standard digital pad. Lines not
        // driven by the SH2 are pulled high; TL is high for this pad. No pad: all high.
        private int DirectPins(int port, byte data, byte direction)
        {
            Pads.Poll();
            if (!PortConnected(port)) return 0x7F;
            int select = (data | ~direction) & 0x60;
            int state = ~PortButtons(port) & 0xFFFF;
            int nibble = select switch
            {
                0x60 => ((state >> 0) & 8) | 4,
                0x20 => (state >> 12) & 15,
                0x40 => (state >> 8) & 15,
                _ => (state >> 4) & 15
            };
            return 0x70 | nibble;
        }

        private void ReportPad()
        {
            keyboard.SampleHostButtons();
            Pads.Poll();
            Array.Fill(OREG, (byte)0xFF);
            ushort state = (ushort)~PortButtons(0);
            Volatile.Write(ref lastPadState, state);
            int offset = 0;
            for (int port = 0; port < 2; port++)
            {
                if ((commandParameters[1] & (port == 0 ? 0x30 : 0xC0)) == (port == 0 ? 0x30 : 0xC0)) continue;
                if (!PortConnected(port)) { OREG[offset++] = 0xF0; continue; }
                ushort report = port == 0 ? state : (ushort)~PortButtons(port);
                OREG[offset++] = 0xF1;
                OREG[offset++] = 0x02;
                OREG[offset++] = (byte)(report >> 8);
                OREG[offset++] = (byte)report;
            }
            OREG[31] = 0x10;
            // Bit 7 marks peripheral results, PDL marks the first packet,
            // and NPE (bit 5) is clear because all data fits in this packet.
            SR = (byte)(0xC0 | (commandParameters[1] >> 4));
            padReports++;
            previousAcquisitionMode = (byte)(commandParameters[1] & 0xF2);
            peripheralContinuation = false;
            peripheralWindowOpen = false;
        }
        private bool resetDisabled = true;
        private bool clockSet;
        private TimeSpan clockOffset;
        public bool SlaveEnabled { get; private set; }
        public bool SoundEnabled { get; private set; }
        public bool SystemResetPending => COMREG == 0x0D && remaining > 0;
        // Fast boot: the kernel's first SNDON ends firmware initialization;
        // the boot animation program has not run yet. Host-owned, not saved.
        internal bool FastBootPending;
        public byte AreaCode = 4;
        public string Error { get; private set; } = string.Empty;

        public SMPC(HWController hardware) { hw = hardware; keyboard = new Keyboard(this); }

        public void Reset(bool systemReset = false)
        {
            Array.Clear(IREG);
            Array.Clear(OREG);
            Array.Clear(commandParameters);
            SF = SR = COMREG = 0;
            PDR1 = PDR2 = 0x7F;
            DDR1 = DDR2 = IOSEL = EXLE = 0;
            // SYSRES does not cold-reset the SMPC or erase its RTC/SMEM.
            if (systemReset) OREG[31] = 0x0D;
            remaining = 0;
            peripheralContinuation = peripheralPending = peripheralWaitVBlank = false;
            peripheralWindowOpen = false;
            previousAcquisitionMode = 0xFF;
            peripheralTimeouts = 0;
            commandsIssued = commandsCompleted = statusReports = padReports = 0;
            Volatile.Write(ref lastPadState, (ushort)0xFFFF);
            outputReadMask = lastOutputReadMask = outputReads = statusReads = lastOutputReader = 0;
            continueBit = 0;
            resetDisabled = true;
            SlaveEnabled = false;
            SoundEnabled = false;
            Error = string.Empty;
        }

        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            uint offset = address & 0x7Fu;
            if (bits == 16 && (offset & 1) == 0)
                offset++;
            else if (bits != 8) return -2;
            if ((offset & 1) == 0) return 0;
            if (offset >= 0x21 && offset <= 0x5F)
            {
                uint index = (offset - 0x21) >> 1;
                value = OREG[index];
                outputReadMask |= 1u << (int)index;
                outputReads++;
                lastOutputReader = hw.sh2Master.Position;
            }
            else if (offset == 0x61)
            {
                value = SR;
                statusReads++;
            }
            else if (offset == 0x63)
            {
                value = SF;
            }
            else if (offset == 0x75)
            {
                // TH and TR select one of four nibbles on the standard digital pad.
                // Lines not driven by the SH2 are pulled high. TL is high for this pad.
                int pins = (IOSEL & 1) != 0 ? DirectPins(0, PDR1, DDR1) : 0x7F;
                value = (uint)((PDR1 & DDR1) | (pins & ~DDR1)) & 0x7F;
            }
            else if (offset == 0x77)
            {
                int pins = (IOSEL & 2) != 0 ? DirectPins(1, PDR2, DDR2) : 0x7F;
                value = (uint)((PDR2 & DDR2) | (pins & ~DDR2)) & 0x7F;
            }
            else if (offset == 0x79) value = DDR1;
            else if (offset == 0x7B) value = DDR2;
            else if (offset == 0x7D) value = IOSEL;
            else if (offset == 0x7F) value = EXLE;
            else return -2;
            return 0;
        }

        public int Write(uint address, int bits, uint value)
        {
            uint offset = address & 0x7Fu;
            if (bits == 16 && (offset & 1) == 0)
                offset++;
            else if (bits != 8) return -2;
            if ((offset & 1) == 0) return 0;
            if (offset <= 0x0D)
            {
                IREG[offset >> 1] = (byte)value;
                if (offset == 1 && COMREG == 0x10)
                {
                    if ((value & 0x40) != 0)
                    {
                        bool active = peripheralContinuation || peripheralPending || peripheralWaitVBlank || remaining != 0;
                        peripheralContinuation = peripheralPending = peripheralWaitVBlank = false;
                        if (active)
                        {
                            peripheralWindowOpen = false;
                            previousAcquisitionMode = 0xFF;
                            remaining = 0;
                            // No more data remains. Preserve the type and position
                            // of the result already made available to the SH2.
                            SR &= 0xDF;
                            commandsCompleted++;
                        }
                        // A BREAK also releases SF if software set it before
                        // aborting an already-completed INTBACK. Preserve OREG/SR.
                        SF = 0;
                    }
                    else if (peripheralContinuation && (value & 0x80) != continueBit)
                    {
                        continueBit = (byte)(value & 0x80);
                        peripheralContinuation = false;
                        SF = 1;
                        // The status reply and CONT may straddle VBlankOut.
                        // Once the acquisition window is open, do not defer a
                        // valid continuation to an entirely different field.
                        if (peripheralWindowOpen)
                            StartPeripheralAcquisition();
                        else
                            peripheralWaitVBlank = true;
                    }
                }
                return 0;
            }
            if (offset == 0x63)
            {
                // SH-2 can set SF. Only SMPC completion clears it.
                if ((value & 1) != 0) SF = 1;
                return 0;
            }
            switch (offset)
            {
                case 0x75: PDR1 = (byte)(value & 0x7F); return 0;
                case 0x77: PDR2 = (byte)(value & 0x7F); return 0;
                case 0x79: DDR1 = (byte)(value & 0x7F); return 0;
                case 0x7B: DDR2 = (byte)(value & 0x7F); return 0;
                case 0x7D: IOSEL = (byte)(value & 3); return 0;
                case 0x7F: EXLE = (byte)(value & 3); return 0;
            }
            if (offset != 0x1F) return -2;
            if (remaining != 0 || peripheralContinuation || peripheralWaitVBlank)
                return 0;
            COMREG = (byte)(value & 0x1F);
            int micros = COMREG switch
            {
                0x00 or 0x02 or 0x03 or 0x06 or 0x07 or 0x0A or 0x0B or 0x18 or 0x19 or 0x1A => 30,
                0x0E or 0x0F => 110000,
                0x0D => 100000,
                0x17 => 40,
                0x16 => 70,
                0x10 => 300,
                _ => 0
            };
            if (micros == 0)
            {
                Error = $"SMPC command {COMREG:X2} (IREG0={IREG[0]:X2}, IREG1={IREG[1]:X2}) is not implemented.";
                return -2;
            }
            SF = 1;
            OREG[31] = COMREG;
            commandsIssued++;
            lastOutputReadMask = outputReadMask;
            outputReadMask = 0;
            Array.Copy(IREG, commandParameters, 7);
            int commandCycles = (int)(((long)hw.vdp2.Clock * micros + 999999) / 1000000);
            peripheralWindowOpen = false;
            if (COMREG == 0x10 && (commandParameters[1] & 8) != 0)
            {
                // The active-display window belongs to the raster, not to the
                // command. INTBACK can be issued by the VBlankOut handler after
                // that edge has already been delivered to the SMPC. Do not
                // force a whole extra field when collection still fits here.
                int transfer = (int)(((long)hw.vdp2.Clock * 300 + 999999) / 1000000);
                int status = (commandParameters[0] & 1) != 0 ? commandCycles : 0;
                peripheralWindowOpen = hw.vdp2.CyclesUntilVBlankIn > status + transfer;
                if (status == 0)
                {
                    peripheralWaitVBlank = !peripheralWindowOpen;
                }
                else remaining = commandCycles;
            }
            else remaining = commandCycles;
            continueBit = (byte)(IREG[0] & 0x80);
            if (COMREG == 0x10 && (commandParameters[0] & 1) == 0 && peripheralWindowOpen)
                StartPeripheralAcquisition();
            if (FastBootPending && COMREG == 0x06)
            {
                // The command stays issued and completes on SMPC time.
                FastBootPending = false;
                return SH2Processor.FastBootReturn;
            }
            return 0;
        }

        internal void VBlankIn()
        {
            // Only expire an acquisition whose own active-display window has
            // elapsed. A status reply still waiting for the next VBlankOut
            // has not yet had a peripheral collection window.
            if (!peripheralWindowOpen) return;
            peripheralWindowOpen = false;
            if (!peripheralContinuation && !peripheralPending && remaining == 0) return;
            peripheralContinuation = peripheralPending = peripheralWaitVBlank = false;
            remaining = 0;
            SF = 0;
            SR &= 0xDF;
            previousAcquisitionMode = 0xFF;
            peripheralTimeouts++;
            commandsCompleted++;
        }

        internal void VBlankOut()
        {
            if ((IOSEL & 1) != 0) keyboard.SampleHostButtons();
            if (COMREG != 0x10 || (commandParameters[1] & 8) == 0 ||
                (!peripheralWaitVBlank && !peripheralContinuation && remaining == 0)) return;
            // A combined INTBACK may still be producing status or waiting
            // for CONT when the raster opens the peripheral collection window.
            peripheralWindowOpen = true;
            if (peripheralWaitVBlank) StartPeripheralAcquisition();
        }

        private void StartPeripheralAcquisition()
        {
            peripheralWaitVBlank = false;
            peripheralPending = true;
            int transfer = (int)(((long)hw.vdp2.Clock * 300 + 999999) / 1000000);
            remaining = transfer;
            // OPE=0 enables collection-time optimization. The first successful
            // acquisition (or one following a mode change/timeout) establishes
            // the collection duration. Later requests complete approximately
            // 1 ms before VBlankIn, using the live raster, not host time.
            byte mode = (byte)(commandParameters[1] & 0xF2);
            if ((mode & 2) == 0 && previousAcquisitionMode == mode)
            {
                int margin = (int)((hw.vdp2.Clock + 999u) / 1000u);
                remaining = Math.Max(transfer, hw.vdp2.CyclesUntilVBlankIn - margin);
            }
        }

        public int Advance(int cycles)
        {
            if (remaining == 0) return 0;
            remaining -= cycles;
            if (remaining > 0) return 0;
            remaining = 0;
            if (peripheralPending)
            {
                peripheralPending = false;
                ReportPad();
                SF = 0;
                commandsCompleted++;
                hw.scu.RaiseInterrupt(7);
                return 0;
            }
            switch (COMREG)
            {
                case 0x00: // MSHON: master already running; complete the request.
                    break;
                case 0x0A: // NETLINKON
                case 0x0B: // NETLINKOFF: no NetLink modem is installed; the request completes.
                    break;
                case 0x0E: // CKCHG352
                case 0x0F: // CKCHG320
                    SlaveEnabled = false;
                    SoundEnabled = false;
                    hw.sh2Slave.runState->Sleeping = true;
                    hw.ChangeClock(COMREG == 0x0E);
                    hw.masterOnChip.SignalNmi();
                    break;
                case 0x18: // NMIREQ
                    hw.masterOnChip.SignalNmi();
                    break;
                case 0x02:
                    SH2Processor slave = hw.sh2Slave;
                    int result = slave.tlb.TLB_Read(0, 32, out uint pc);
                    if (result < 0) return result;
                    result = slave.tlb.TLB_Read(4, 32, out uint sp);
                    if (result < 0) return result;
                    slave.Reset(pc, sp);
                    SlaveEnabled = true;
                    break;
                case 0x03:
                    SlaveEnabled = false;
                    hw.sh2Slave.runState->Sleeping = true;
                    break;
                case 0x06:
                    if (!SoundEnabled)
                    {
                        int soundReset = hw.m68000.Reset();
                        if (soundReset < 0) return soundReset;
                        SoundEnabled = true;
                    }
                    break;
                case 0x07:
                    SoundEnabled = false;
                    break;
                case 0x0D:
                    int reset = hw.Reset(true);
                    if (reset < 0)
                        Error = "SMPC SYSRES could not read the master SH2 power-on vectors.";
                    return reset;
                case 0x16:
                    int year = FromBCD(commandParameters[0]) * 100 + FromBCD(commandParameters[1]);
                    int month = commandParameters[2] & 15;
                    int day = FromBCD(commandParameters[3]);
                    int hour = FromBCD(commandParameters[4]);
                    int minute = FromBCD(commandParameters[5]);
                    int second = FromBCD(commandParameters[6]);
                    if (year < 1 || year > 9999 || month < 1 || month > 12 || day < 1 ||
                        day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59 ||
                        hour < 0 || minute < 0 || second < 0)
                    {
                        Error = "SMPC SETTIME received an invalid RTC date.";
                        return -2;
                    }
                    clockOffset = new DateTime(year, month, day, hour, minute, second) - DateTime.Now;
                    clockSet = true;
                    retainedDirty = true;
                    break;
                case 0x17:
                    Array.Copy(commandParameters, SMEM, 4);
                    retainedDirty = true;
                    break;
                case 0x19: resetDisabled = false; break;
                case 0x1A: resetDisabled = true; break;
                case 0x10:
                    if ((commandParameters[0] & 1) == 0)
                    {
                        // Neither status nor peripheral data was asked for: there is no reply.
                        if ((commandParameters[1] & 8) == 0)
                        {
                            SF = 0;
                            commandsCompleted++;
                            return 0;
                        }
                        ReportPad();
                        break;
                    }
                    Array.Clear(OREG);
                    OREG[31] = 0x10;
                    long ticks = Math.Clamp(DateTime.Now.Ticks + clockOffset.Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks);
                    DateTime now = new DateTime(ticks);
                    OREG[0] = (byte)((resetDisabled ? 0x40 : 0) | (clockSet ? 0x80 : 0));
                    OREG[1] = BCD(now.Year / 100);
                    OREG[2] = BCD(now.Year % 100);
                    OREG[3] = (byte)(((int)now.DayOfWeek << 4) | now.Month);
                    OREG[4] = BCD(now.Day);
                    OREG[5] = BCD(now.Hour);
                    OREG[6] = BCD(now.Minute);
                    OREG[7] = BCD(now.Second);
                    OREG[8] = 0;
                    OREG[9] = AreaCode;
                    OREG[10] = (byte)(0x34 | (hw.vdp2.Clock352 ? 0x40 : 0) | (SoundEnabled ? 0 : 1));
                    statusReports++;
                    OREG[11] = 0;
                    Array.Copy(SMEM, 0, OREG, 12, 4);
                    peripheralContinuation = (commandParameters[1] & 8) != 0;
                    SR = (byte)(0x4F | (peripheralContinuation ? 0x20 : 0));
                    break;
            }
            OREG[31] = COMREG;
            SF = (byte)(COMREG == 0x10 && peripheralContinuation ? 1 : 0);
            if (SF == 0) commandsCompleted++;
            if (COMREG == 0x10)
                hw.scu.RaiseInterrupt(7);
            return 0;
        }

        private static int FromBCD(byte value)
        {
            if ((value & 15) > 9 || (value >> 4) > 9) return -100;
            return (value >> 4) * 10 + (value & 15);
        }

        private static byte BCD(int value) => (byte)(((value / 10) << 4) | value % 10);
    }
}
