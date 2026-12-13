namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Backup
    {
        // DS headers identify the cartridge, not its save chip. Resolve all
        // four characters, including region. No filesystem or executable scan.
        internal static string Identify(ReadOnlySpan<byte> rom)
        {
            if (rom.Length < 0x200) return string.Empty;
            int a = CodeDigit(rom[0x0C]);
            int b = CodeDigit(rom[0x0D]);
            int c = CodeDigit(rom[0x0E]);
            int d = CodeDigit(rom[0x0F]);
            if ((a | b | c | d) < 0) return string.Empty;

            int prefix = a * 36 + b;
            int suffix = c * 36 + d;
            ReadOnlySpan<ushort> offsets = BackupIndexOffsets;
            ReadOnlySpan<ushort> records = BackupIndexRecords;
            int low = offsets[prefix], high = offsets[prefix + 1] - 1;
            while (low <= high)
            {
                int mid = (low + high) >> 1;
                int record = records[mid];
                int key = record >> 4;
                if (key < suffix) low = mid + 1;
                else if (key > suffix) high = mid - 1;
                else return (record & 15) switch
                {
                    1 => "None",
                    2 => "EEPROM 512 B",
                    3 => "EEPROM 8 KiB",
                    4 => "EEPROM 64 KiB",
                    5 => "EEPROM 128 KiB",
                    6 => "FLASH 256 KiB",
                    7 => "FLASH 512 KiB",
                    8 => "FLASH 1 MiB",
                    9 => "NAND 8 MiB",
                    10 => "NAND 16 MiB",
                    11 => "NAND 64 MiB",
                    12 => "Unsupported",
                    _ => string.Empty
                };
            }
            return string.Empty;
        }

        private static int CodeDigit(byte value) => value switch
        {
            >= (byte)'0' and <= (byte)'9' => value - '0',
            >= (byte)'A' and <= (byte)'Z' => value - 'A' + 10,
            _ => -1
        };
    }
}
