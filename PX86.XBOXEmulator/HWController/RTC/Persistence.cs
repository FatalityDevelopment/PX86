using System.Buffers.Binary;

namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class RTC
    {
        // Battery-backed RTC/CMOS, separate from the serial EEPROM. The
        // timestamp advances while powered off; active oscillator timing
        // stays entirely driven by the existing emulated clock.
        internal int Load(string path, out string error)
        {
            error = string.Empty;
            try
            {
                if (!File.Exists(path)) { Array.Clear(cmos); SeedClock(); return 0; }
                byte[] data = File.ReadAllBytes(path);
                bool legacy = data.Length == 280 && data.AsSpan(0, 4).SequenceEqual("RTC1"u8);
                bool previous = data.Length == 280 && data.AsSpan(0, 4).SequenceEqual("RTC2"u8);
                if (data.Length != 280 || !legacy && !previous && !data.AsSpan(0, 4).SequenceEqual("RTC3"u8))
                { error = "Xbox RTC state invalid: " + path; return -2; }
                long saved = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(4));
                long host = BinaryPrimitives.ReadInt64LittleEndian(data.AsSpan(12));
                if (saved < 0 || saved > DateTime.MaxValue.Ticks || host < 0 || host > DateTime.MaxValue.Ticks)
                { error = "Xbox RTC timestamp invalid: " + path; return -2; }
                long elapsed = (data[20] & 0x70) == 0x20 && (data[21] & 0x80) == 0
                    ? Math.Max(0, DateTime.UtcNow.Ticks - host) : 0;
                DateTime time = new(saved + Math.Min(elapsed, DateTime.MaxValue.Ticks - saved), DateTimeKind.Utc);
                // Migrate a prior host-seeded date once. Do not change a clock
                // with a materially different guest date; the legacy repair
                // below covers only the two observed corrupt years.
                bool migrate = legacy && time.Year >= 2020 &&
                    Math.Abs(saved - host) <= TimeSpan.TicksPerDay;
                // Repair old serialized state once. The old port mapping could
                // misroute CMOS accesses into calendar registers. The reported
                // 2055 and saturated 9999 dates are outside the console-era
                // clock range; only repair them on migration, never in RTC3.
                if ((legacy || previous) && (time.Year == 9999 || time.Year == 2055))
                { time = InitialClock(DateTime.UtcNow); migrate = true; }
                else if (migrate) time = InitialClock(time);
                year = time.Year; month = time.Month; day = time.Day;
                int savedWeekday = migrate ? 0 : data[22];
                long days = time.Ticks / TimeSpan.TicksPerDay - saved / TimeSpan.TicksPerDay;
                weekday = savedWeekday is >= 1 and <= 7 ? (int)((savedWeekday - 1 + days) % 7) + 1 : (int)time.DayOfWeek + 1;
                hour = time.Hour; minute = time.Minute; second = time.Second;
                data.AsSpan(24, 256).CopyTo(cmos);
                // RTC1/RTC2 never provisioned the Xbox CMOS validity bytes.
                // Repair those reserved validity ranges once, not on each reset.
                // Preserve all remaining CMOS, including the alarm registers.
                if (legacy || previous)
                {
                    for (int i = 0x10; i < 0x70; i++) cmos[i] = (byte)((i & 1) == 0 ? 0x55 : 0xAA);
                    for (int i = 0x80; i < 0x100; i++) cmos[i] = (byte)((i & 1) == 0 ? 0x55 : 0xAA);
                }
                statusA = (byte)(data[20] & 0x7F); statusB = (byte)(data[21] & 0x0F);
                // Old saves could capture an interrupted SET transaction or a
                // stopped divider. A cold boot must not remain frozen there.
                bool stopped = (statusA & 0x70) != 0x20;
                if (stopped) statusA = (byte)(0x20 | (statusA & 15));
                oscillator = 0; remainder = 0; seeded = true;
                Dirty = migrate || legacy || previous || stopped || (data[21] & 0x80) != 0; ClockWrites = 0;
                return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            { error = "Xbox RTC load failed: " + failure.Message; return -2; }
        }
        internal int Save(string path, out string error)
        {
            error = string.Empty;
            // Do not replace a valid battery-backed date with a partially
            // programmed calendar while the guest holds SET asserted.
            if ((statusB & 128) != 0) return 0;
            try
            {
                byte[] data = new byte[280];
                "RTC3"u8.CopyTo(data);
                DateTime time = new(year, month, day, hour, minute, second, DateTimeKind.Utc);
                BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(4), time.Ticks);
                BinaryPrimitives.WriteInt64LittleEndian(data.AsSpan(12), DateTime.UtcNow.Ticks);
                data[20] = statusA; data[21] = statusB; data[22] = (byte)weekday;
                cmos.CopyTo(data, 24);
                string temporary = path + ".tmp";
                using (FileStream file = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                { file.Write(data); file.Flush(true); }
                File.Move(temporary, path, true);
                Dirty = false;
                return 0;
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            { error = "Xbox RTC save failed: " + failure.Message; return -2; }
        }
    }
}
