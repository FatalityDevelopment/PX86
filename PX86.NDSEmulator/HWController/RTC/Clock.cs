using System;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class RTC
    {
        private static byte BCD(int n) => (byte)(((n / 10) << 4) | (n % 10));
        private static int Decimal(byte n) => (n >> 4) * 10 + (n & 15);

        private void ReadClock()
        {
            DateTime time = DateTime.Now + offset;
            int index = 0;
            if (register == 2)
            {
                transfer[0] = BCD(time.Year % 100);
                transfer[1] = BCD(time.Month);
                transfer[2] = BCD(time.Day);
                transfer[3] = (byte)(((int)time.DayOfWeek + weekdayOffset + 7) % 7);
                index = 4;
            }
            int hour = (status1 & 2) != 0 ? time.Hour : time.Hour % 12;
            transfer[index] = (byte)(BCD(hour) | (time.Hour >= 12 ? 0x40 : 0));
            transfer[index + 1] = BCD(time.Minute);
            transfer[index + 2] = BCD(time.Second);
        }

        private void SetClock()
        {
            DateTime now = DateTime.Now;
            DateTime old = now + offset;
            int year = old.Year, month = old.Month, day = old.Day;
            int index = 0;
            if (register == 2)
            {
                year = 2000 + Decimal(transfer[0]);
                month = Decimal((byte)(transfer[1] & 31));
                day = Decimal((byte)(transfer[2] & 63));
                index = 4;
            }
            int hour = Decimal((byte)(transfer[index] & 63));
            if ((status1 & 2) == 0) hour = hour % 12 + ((transfer[index] & 0x40) != 0 ? 12 : 0);
            int minute = Decimal((byte)(transfer[index + 1] & 127));
            int second = Decimal((byte)(transfer[index + 2] & 127));
            if (year > 2099 || month < 1 || month > 12 || day < 1 || day > DateTime.DaysInMonth(year, month) || hour > 23 || minute > 59 || second > 59) return;
            DateTime time = new(year, month, day, hour, minute, second);
            offset = time - now;
            if (register == 2) weekdayOffset = (transfer[3] & 7) % 7 - (int)time.DayOfWeek;
        }
    }
}
