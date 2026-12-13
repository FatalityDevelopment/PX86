namespace PX86.XBOXEmulator.HWController
{
    // MCPX MC146818-compatible clock. The clock is provisioned once with a virtual console-era date;
    // after reset its oscillator advances only from emulated CPU clocks.
    public sealed partial class RTC
    {
        private readonly PIC pic;
        private readonly byte[] cmos = new byte[256];
        private ulong remainder;
        private uint oscillator;
        private byte index, statusA, statusB, statusC;
        private bool seeded;
        internal bool Dirty { get; private set; }
        internal uint ClockWrites { get; private set; }
        private int year, month, day, weekday, hour, minute, second;
        public bool NMIMasked;
        public RTC(PIC controller) { pic = controller; }
        internal string ReadDebugState() => $"RTC {year:D4}-{month:D2}-{day:D2} {hour:D2}:{minute:D2}:{second:D2} writes={ClockWrites} dirty={Dirty} A={statusA:X2} B={statusB:X2} C={statusC:X2} oscillator={oscillator} NMI masked={NMIMasked}";
        public void Reset()
        {
            if (!seeded) SeedClock();
            index = statusC = 0; NMIMasked = false;
            statusB &= 0x8F;
            pic.SetIRQ(8, false);
        }

        // The default is an initial guest clock, not a restriction on hardware
        // dates. Original dashboards can reject present-day host calendar years.
        private static DateTime InitialClock(DateTime host) =>
            host.Year >= 2020 ? new DateTime(2005, host.Month,
                Math.Min(host.Day, DateTime.DaysInMonth(2005, host.Month)),
                host.Hour, host.Minute, host.Second, DateTimeKind.Utc) : host;

        private void SeedClock()
        {
            DateTime now = InitialClock(DateTime.UtcNow);
            year = now.Year; month = now.Month; day = now.Day; weekday = (int)now.DayOfWeek + 1;
            hour = now.Hour; minute = now.Minute; second = now.Second;
            statusA = 0x26; statusB = 2; oscillator = 0; remainder = 0;
            // Provision a valid battery-backed CMOS for a new virtual console.
            // The Xbox kernel checks this alternating pattern, not only RTC D.VRT.
            for (int i = 0x10; i < 0x70; i++) cmos[i] = (byte)((i & 1) == 0 ? 0x55 : 0xAA);
            for (int i = 0x80; i < 0x100; i++) cmos[i] = (byte)((i & 1) == 0 ? 0x55 : 0xAA);
            seeded = true; Dirty = true; ClockWrites = 0;
        }
        private byte Encode(int value) => (byte)((statusB & 4) != 0 ? value : (value / 10 << 4) | value % 10);
        private int Decode(byte value) => (statusB & 4) != 0 ? value : (value >> 4) * 10 + (value & 15);
        private bool ValidYearField(byte value) => (statusB & 4) != 0 ? value <= 99 : (value >> 4) <= 9 && (value & 15) <= 9;
        private byte Hour() => (statusB & 2) != 0 ? Encode(hour) : (byte)(Encode(hour % 12 == 0 ? 12 : hour % 12) | (hour >= 12 ? 128 : 0));
        public void Advance(int cycles)
        {
            if ((statusA & 0x70) != 0x20) return;
            ulong clocks = remainder + (ulong)(uint)cycles * 98304;
            uint ticks = (uint)(clocks / 2200000000UL);
            remainder = clocks % 2200000000UL;
            if (ticks == 0) return;
            bool previousIRQ = (statusC & 0x80) != 0;
            uint next = oscillator + ticks;
            int rate = statusA & 15;
            if (rate != 0)
            {
                if (rate < 3) rate += 7;
                uint interval = 1u << (rate - 1);
                if (next / interval != oscillator / interval) statusC |= 0x40;
            }
            while (next >= 32768)
            {
                next -= 32768;
                if ((statusB & 128) != 0) continue;
                if (++second == 60)
                {
                    second = 0;
                    if (++minute == 60)
                    {
                        minute = 0;
                        if (++hour == 24)
                        {
                            hour = 0; weekday = weekday % 7 + 1;
                            if (++day > DateTime.DaysInMonth(year, month))
                            {
                                day = 1;
                                if (++month == 13) { month = 1; year = year == 9999 ? 1 : year + 1; }
                            }
                        }
                    }
                }
                statusC |= 0x10;
                if (((cmos[1] & 0xC0) == 0xC0 || cmos[1] == Encode(second)) &&
                    ((cmos[3] & 0xC0) == 0xC0 || cmos[3] == Encode(minute)) &&
                    ((cmos[5] & 0xC0) == 0xC0 || cmos[5] == Hour())) statusC |= 0x20;
            }
            oscillator = next;
            bool irq = (statusC & statusB & 0x70) != 0;
            statusC = (byte)((statusC & 0x70) | (irq ? 0x80 : 0));
            if (irq != previousIRQ) pic.SetIRQ(8, irq);
        }
        public int Read(ushort port, int width, out uint value)
        {
            value = 0;
            if (width != 8) return -2;
            switch (port)
            {
                case 0x70: case 0x72: value = 0xFF; return 0; // write-only index ports
                case 0x71: case 0x73:
                    switch (index)
                    {
                        case 0: value = Encode(second); return 0;
                        case 2: value = Encode(minute); return 0;
                        case 4: value = Hour(); return 0;
                        case 6: value = Encode(weekday); return 0;
                        case 7: value = Encode(day); return 0;
                        case 8: value = Encode(month); return 0;
                        case 9: value = Encode(year % 100); return 0;
                        case 0x7F: value = Encode(year / 100); return 0;
                        case 0xA: value = (uint)(statusA | ((statusB & 128) == 0 && (statusA & 0x70) == 0x20 && oscillator >= 32760 ? 128 : 0)); return 0;
                        case 0xB: value = statusB; return 0;
                        case 0xC: value = statusC; statusC = 0; statusC = (byte)((statusC & 0x70) | ((statusC & statusB & 0x70) != 0 ? 0x80 : 0)); pic.SetIRQ(8, (statusC & 0x80) != 0); return 0;
                        case 0xD: value = 0x80; return 0;
                        default: value = cmos[index]; return 0;
                    }
                default: return -2;
            }
        }
        public int Write(ushort port, int width, uint value)
        {
            if (width != 8) return -2;
            byte data = (byte)value;
            switch (port)
            {
                case 0x70: NMIMasked = (data & 128) != 0; index = (byte)(data & 127); return 0;
                // MCPX extended index is the full address, not a separate
                // upper-bank selector. Both data ports use the same latch.
                case 0x72: index = data; return 0;
                case 0x71: case 0x73:
                    if (index is 0 or 2 or 4 or 6 or 7 or 8 or 9 or 0x7F) { Dirty = true; ClockWrites++; }
                    switch (index)
                    {
                        case 0: second = Math.Min(Decode(data), 59); return 0;
                        case 2: minute = Math.Min(Decode(data), 59); return 0;
                        case 4: hour = (statusB & 2) != 0 ? Math.Min(Decode(data), 23) : Decode((byte)(data & 127)) % 12 + ((data & 128) != 0 ? 12 : 0); return 0;
                        case 6: weekday = Math.Clamp(Decode(data), 1, 7); return 0;
                        case 7: day = Math.Clamp(Decode(data), 1, (statusB & 128) != 0 ? 31 : DateTime.DaysInMonth(year, month)); return 0;
                        case 8: month = Math.Clamp(Decode(data), 1, 12); if ((statusB & 128) == 0) day = Math.Min(day, DateTime.DaysInMonth(year, month)); return 0;
                        case 9: if (!ValidYearField(data)) return 0; year = Math.Max(1, year / 100 * 100 + Decode(data)); if ((statusB & 128) == 0) day = Math.Min(day, DateTime.DaysInMonth(year, month)); return 0;
                        case 0x7F: if (!ValidYearField(data)) return 0; year = Math.Max(1, Decode(data) * 100 + year % 100); if ((statusB & 128) == 0) day = Math.Min(day, DateTime.DaysInMonth(year, month)); return 0;
                        case 0xA:
                            if (statusA != (data & 127)) Dirty = true;
                            statusA = (byte)(data & 127);
                            if ((statusA & 0x70) is 0x60 or 0x70) oscillator = 0;
                            return 0;
                        case 0xB: if (statusB != data) Dirty = true; statusB = data; if ((statusB & 128) == 0) day = Math.Min(day, DateTime.DaysInMonth(year, month)); statusC = (byte)((statusC & 0x70) | ((statusC & statusB & 0x70) != 0 ? 0x80 : 0)); pic.SetIRQ(8, (statusC & 0x80) != 0); return 0;
                        case 0xC: case 0xD: return 0; // read-only
                        default: if (cmos[index] != data) { cmos[index] = data; Dirty = true; } return 0;
                    }
                default: return -2;
            }
        }
    }
}
