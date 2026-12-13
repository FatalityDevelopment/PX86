namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class SMBus
    {
        internal byte status, control;
        internal bool IRQ => (control & 0x10) != 0 && (status & 0x37) != 0;
        private byte address, command;
        private ushort data;
        private int remaining;
        private byte activeAddress, activeCommand, activeControl;
        private ushort activeData;
        public byte AuxControl;
        public uint CompletedTransfers, FailedTransfers;
        // Only failed transfers are recorded. Successful bus traffic remains unchanged.
        internal readonly Dictionary<uint, uint> FailedCommands = new();
        public byte LastAddress, LastCommand, LastStatus;
        public ushort LastData;
        public byte Revision = 0xB2;
        // CX25871 register state and CLKO clock generation. Analog DAC synthesis is not modeled.
        private readonly byte[] encoder = new byte[256];
        internal uint EncoderClockRevision { get; private set; }

        // CLKO/CPU clock ratio. The retail board feeds 13.5 MHz to the
        // Conexant; 13.5 MHz / (2200 MHz / 3) = 81 / 4400.
        internal bool EncoderClock(out ulong numerator, out ulong denominator)
        {
            numerator = denominator = 0;
            uint control = encoder[0xA0], clock = encoder[0x3A];
            // Output disabled, external input selected, or PLL referenced to
            // CLKI: no independently generated encoder clock is available.
            if ((encoder[0xC4] & 1) == 0 || (control & 0x80) != 0 && (control & 0x40) == 0 ||
                (clock & 2) != 0 && (control & 0x40) == 0) return false;
            ulong crystal = 81;
            if ((control & 0x40) != 0)
            {
                numerator = crystal;
                denominator = 4400;
            }
            else
            {
                uint coefficient = ((control & 0x3F) << 16) | ((uint)encoder[0x9E] << 8) | encoder[0x9C];
                if (coefficient == 0) return false;
                numerator = crystal * coefficient;
                denominator = 4400UL * 65536 * ((clock & 4) != 0 ? 10UL : 6UL);
            }
            if ((clock & 8) != 0) denominator *= 2;
            return true;
        }

        private void WriteEncoder(byte register, byte value)
        {
            if (encoder[register] == value) return;
            encoder[register] = value;
            if (register is 0x3A or 0x9C or 0x9E or 0xA0 or 0xC4) EncoderClockRevision++;
        }
        private readonly PIC pic;
        public readonly SMC smc;
        public SMBus(PIC controller, LPC lpc) { pic = controller; smc = new SMC(lpc); }
        public readonly byte[] EEPROM = new byte[256];
        public bool EEPROMReady, EEPROMDirty;
        internal uint EEPROMWrites;
        internal string ReadDebugState() =>
            $"SMBus EEPROMReady={EEPROMReady} status={status:X2} control={control:X2} remaining={remaining} last={LastAddress:X2}/{LastCommand:X2}/{LastData:X4}/{LastStatus:X2} " +
            $"watchdogPassed={smc.WatchdogPassed} resetOnEject={smc.ResetOnEject} EEPROMDirty={EEPROMDirty} writes={EEPROMWrites}\nSMBus failures (address/command/control:count): " +
            string.Join(" ", FailedCommands.OrderBy(p => p.Key).Select(p => $"{p.Key >> 16:X2}/{(p.Key >> 8) & 255:X2}/{p.Key & 255:X2}:{p.Value}"));
        public void Reset(bool cold = true)
        {
            status = control = address = command = AuxControl = 0;
            activeAddress = activeCommand = activeControl = 0;
            data = activeData = 0; remaining = 0;
            CompletedTransfers = FailedTransfers = EEPROMWrites = 0;
            FailedCommands.Clear();
            LastAddress = LastCommand = LastStatus = 0; LastData = 0;
            smc.Reset(Revision, cold);
            Array.Clear(encoder); EncoderClockRevision++;
            pic.SetInterrupt(PIC.IRQ.SMBus, false);
        }
        public void Advance(int cycles)
        {
            switch (remaining)
            {
                case 0: smc.Advance(cycles); return;
                case int pending when pending > cycles:
                    remaining -= cycles; smc.Advance(cycles); return;
            }
            int elapsed = remaining;
            remaining = 0;
            smc.Advance(elapsed);
            status &= 0xF7;
            // A transfer addresses a device, not a firmware PC. Only byte/word
            // data transfers to implemented device registers are supported.
            switch (activeAddress)
            {
                case 0x8A:
                    WriteEncoder(activeCommand, (byte)activeData);
                    if ((activeControl & 7) == 3) WriteEncoder((byte)(activeCommand + 1), (byte)(activeData >> 8));
                    break;
                case 0x8B:
                    data = encoder[activeCommand];
                    if ((activeControl & 7) == 3) data |= (ushort)(encoder[(byte)(activeCommand + 1)] << 8);
                    break;
                case 0x20 when (activeControl & 7) == 2:
                    if (smc.Write(activeCommand, (byte)activeData) < 0) status |= 4;
                    break;
                case 0x21 when (activeControl & 7) == 2:
                    if (smc.Read(activeCommand, out byte smcData) < 0) status |= 4;
                    data = smcData;
                    break;
                case 0xA8 when EEPROMReady:
                    EEPROM[activeCommand] = (byte)activeData;
                    if ((activeControl & 7) == 3) EEPROM[(byte)((activeCommand & 0xF8) | ((activeCommand + 1) & 7))] = (byte)(activeData >> 8);
                    EEPROMDirty = true; EEPROMWrites++;
                    break;
                case 0xA9 when EEPROMReady:
                    data = EEPROM[activeCommand];
                    if ((activeControl & 7) == 3) data |= (ushort)(EEPROM[(byte)(activeCommand + 1)] << 8);
                    break;
                default: status |= 4; break; // no implemented target/protocol
            }
            if ((status & 4) == 0) { status |= 0x10; CompletedTransfers++; }
            else
            {
                FailedTransfers++;
                uint key = ((uint)activeAddress << 16) | ((uint)activeCommand << 8) | activeControl;
                FailedCommands[key] = FailedCommands.GetValueOrDefault(key) + 1;
            }
            LastAddress = activeAddress; LastCommand = activeCommand;
            LastData = (activeAddress & 1) != 0 ? data : activeData;
            LastStatus = status;
            pic.SetInterrupt(PIC.IRQ.SMBus, IRQ);
            smc.Advance(cycles - elapsed);
        }
        public int Read(uint offset, int width, out uint value)
        {
            value = 0;
            switch (offset)
            {
                case 0 when width is 8 or 16: value = status; return 0;
                case 2 when width == 8: value = control; return 0;
                case 4 when width == 8: value = address; return 0;
                case 6 when width == 8: value = (byte)data; return 0;
                case 6 when width == 16: value = data; return 0;
                case 7 when width == 8: value = (uint)(data >> 8); return 0;
                case 8 when width == 8: value = command; return 0;
                default: return -2;
            }
        }
        public int Write(uint offset, int width, uint value)
        {
            switch (offset)
            {
                case 0 when width is 8 or 16: status &= (byte)~(value & 0x37); pic.SetInterrupt(PIC.IRQ.SMBus, IRQ); return 0;
                case 2 when width == 8:
                    control = (byte)(value & 0x17);
                    if ((value & 0x20) != 0) { remaining = 0; status = (byte)((status & ~8) | 1); pic.SetInterrupt(PIC.IRQ.SMBus, IRQ); return 0; }
                    if ((value & 8) == 0) { pic.SetInterrupt(PIC.IRQ.SMBus, IRQ); return 0; }
                    if (remaining != 0) { status |= 2; pic.SetInterrupt(PIC.IRQ.SMBus, IRQ); return 0; }
                    if ((control & 7) is not (2 or 3)) { status |= 4; pic.SetInterrupt(PIC.IRQ.SMBus, IRQ); return 0; }
                    activeAddress = address; activeCommand = command; activeData = data; activeControl = control;
                    // Approximate standard-mode 100 kHz transfer, 27/36 bus clocks.
                    remaining = (control & 7) == 2 ? 198000 : 264000;
                    status = (byte)((status & ~0x37) | 8); pic.SetInterrupt(PIC.IRQ.SMBus, IRQ); return 0;
                case 4 when width == 8: address = (byte)value; return 0;
                case 6 when width == 8: data = (ushort)((data & 0xFF00) | (value & 255)); return 0;
                case 6 when width == 16: data = (ushort)value; return 0;
                case 7 when width == 8: data = (ushort)((data & 255) | ((value & 255) << 8)); return 0;
                case 8 when width == 8: command = (byte)value; return 0;
                default: return -2;
            }
        }
    }
}
