using System;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class RTC
    {
        private int clockCycles;
        private int tick;
        private bool previousIRQ;
        private const int ClockRate = 33513982;

        public void Advance(int cycles, CPUIO cpuio)
        {
            // Sample the oscillator at 32 Hz for the low-frequency outputs.
            clockCycles += cycles * 32;
            if (clockCycles < ClockRate) return;
            clockCycles -= ClockRate;
            tick = (tick + 1) & 31;
            int mode = status2 & 15;
            DateTime time = DateTime.Now + offset;
            bool irq1 = false, irq2 = false;
            switch (mode)
            {
                case 1: case 5:
                    for (int i = 0; i < 5; i++)
                        if ((alarm1[2] & (1 << i)) != 0 && (tick & (16 >> i)) == 0) irq1 = true;
                    break;
                case 2: case 6: irq1 = time.Second == 0 && tick == 0; break;
                case 3: irq1 = time.Second < 30; break;
                case 4: irq1 = time.Second == 0 && AlarmMatches(time, alarm1); break;
                case 7: irq1 = time.Second == 0 && tick == 0; break;
            }
            if ((status2 & 0x40) != 0) irq2 = time.Second == 0 && AlarmMatches(time, alarm2);
            bool irq = irq1 || irq2;
            if (irq && !previousIRQ)
            {
                if (irq1) status1 |= 0x10;
                if (irq2) status1 |= 0x20;
                cpuio.Request(7);
            }
            previousIRQ = irq;
        }

        private bool AlarmMatches(DateTime time, byte[] alarm)
        {
            int day = ((int)time.DayOfWeek + weekdayOffset + 7) % 7;
            int hour = (status1 & 2) != 0 ? time.Hour : time.Hour % 12;
            int encodedHour = BCD(hour) | (time.Hour >= 12 ? 0x40 : 0);
            return ((alarm[0] & 0x80) == 0 || (alarm[0] & 7) == day) &&
                ((alarm[1] & 0x80) == 0 || (alarm[1] & 0x7F) == encodedHour) &&
                ((alarm[2] & 0x80) == 0 || (alarm[2] & 0x7F) == BCD(time.Minute));
        }
    }
}
