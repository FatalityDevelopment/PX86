using PX86;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // SCI (channel 1) and SCIF (channel 2). Nothing is attached to either port:
    // transmitted bytes complete immediately and are echoed to the console log.
    public sealed unsafe partial class Serial
    {
        public static Serial instance = null!;
        private readonly HWController hw;

        public Serial(HWController HW)
        {
            hw = HW;
            instance = this;
        }

        private byte scsmr1, scbrr1, sctdr1, scscmr1, scsptr1;
        internal byte scscr1, scssr1;
        private ushort scsmr2, scfcr2, scsptr2, sclsr2;
        internal ushort scscr2, scfsr2;
        private byte scbrr2;
        private readonly System.Text.StringBuilder serialLine = new(256);

        public void Reset()
        {
            scsmr1 = scscr1 = sctdr1 = scscmr1 = scsptr1 = 0;
            scbrr1 = 0xFF;
            scssr1 = 0x84;
            scsmr2 = scscr2 = scfcr2 = scsptr2 = sclsr2 = 0;
            scbrr2 = 0xFF;
            scfsr2 = 0x0060;
            serialLine.Clear();
        }

        private void SerialOut(byte b)
        {
            if (b == '\n' || serialLine.Length >= 240)
            {
                ConsoleOutput.PrintLine(ConsoleColor.DarkCyan, "[DC SCIF] " + serialLine);
                serialLine.Clear();
            }
            else if (b != '\r')
                serialLine.Append((char)b);
        }


        public int ReadSCI(uint address, int bits, out uint value)
        {
            value = 0;
            if (bits != 8) return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
            switch (address)
            {
                case 0xFFE00000: value = scsmr1; return 0;
                case 0xFFE00004: value = scbrr1; return 0;
                case 0xFFE00008: value = scscr1; return 0;
                case 0xFFE0000C: value = sctdr1; return 0;
                case 0xFFE00010: value = scssr1; return 0;
                case 0xFFE00014: value = 0; return 0;
                case 0xFFE00018: value = scscmr1; return 0;
                case 0xFFE0001C: value = scsptr1; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int WriteSCI(uint address, int bits, uint value)
        {
            if (bits != 8) return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
            byte v = (byte)value;
            switch (address)
            {
                case 0xFFE00000: scsmr1 = v; return 0;
                case 0xFFE00004: scbrr1 = v; return 0;
                case 0xFFE00008: scscr1 = v; hw.intc.CheckInterrupt(); return 0;
                case 0xFFE0000C: sctdr1 = v; return 0;
                case 0xFFE00010:
                    // Clearing TDRE sends SCTDR1; the line is idle, so it completes at once.
                    if ((scssr1 & 0x80) != 0 && (v & 0x80) == 0 && (scscr1 & 0x20) != 0)
                        SerialOut(sctdr1);
                    scssr1 = (byte)((scssr1 & v & 0xF8) | 0x84 | (v & 1));
                    hw.intc.CheckInterrupt();
                    return 0;
                case 0xFFE00018: scscmr1 = (byte)(v & 0x0F); return 0;
                case 0xFFE0001C: scsptr1 = v; return 0;
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }

        public int ReadSCIF(uint address, int bits, out uint value)
        {
            value = 0;
            switch (address)
            {
                case 0xFFE80000 when bits == 16: value = scsmr2; return 0;
                case 0xFFE80004 when bits == 8: value = scbrr2; return 0;
                case 0xFFE80008 when bits == 16: value = scscr2; return 0;
                case 0xFFE80010 when bits == 16: value = scfsr2; return 0;
                case 0xFFE80014 when bits == 8: value = 0; return 0;
                case 0xFFE80018 when bits == 16: value = scfcr2; return 0;
                case 0xFFE8001C when bits == 16: value = 0; return 0; // TX and RX FIFOs empty
                case 0xFFE80020 when bits == 16: value = scsptr2; return 0;
                case 0xFFE80024 when bits == 16: value = sclsr2; return 0;
            }
            return hw.Fail($"SH4 on-chip read {address:X8} ({bits}-bit) is not implemented.");
        }

        public int WriteSCIF(uint address, int bits, uint value)
        {
            switch (address)
            {
                case 0xFFE80000 when bits == 16: scsmr2 = (ushort)(value & 0x7B); return 0;
                case 0xFFE80004 when bits == 8: scbrr2 = (byte)value; return 0;
                case 0xFFE80008 when bits == 16:
                    // Receive enables are kept; nothing is connected to the receiver.
                    scscr2 = (ushort)(value & 0xFA);
                    hw.intc.CheckInterrupt();
                    return 0;
                case 0xFFE8000C when bits == 8:
                    if ((scscr2 & 0x20) != 0) SerialOut((byte)value);
                    return 0;
                case 0xFFE80010 when bits == 16:
                    // Flags clear on 0 after being read as 1; TDFE/TEND re-assert (FIFO drained).
                    scfsr2 = (ushort)((scfsr2 & value & 0x9F) | 0x60);
                    hw.intc.CheckInterrupt();
                    return 0;
                case 0xFFE80018 when bits == 16: scfcr2 = (ushort)(value & 0x7FF); return 0;
                case 0xFFE80020 when bits == 16: scsptr2 = (ushort)(value & 0xF3); return 0;
                case 0xFFE80024 when bits == 16: sclsr2 = (ushort)(sclsr2 & value & 1); return 0;
            }
            return hw.Fail($"SH4 on-chip write {address:X8} ({bits}-bit) is not implemented.");
        }
        }
}
