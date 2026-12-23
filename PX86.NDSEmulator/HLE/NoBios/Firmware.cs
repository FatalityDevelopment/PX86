namespace PX86.NDSEmulator.HLE.NoBios
{
    // The replacement for the firmware flash: the user's settings (which games read for the
    // language, the name and the touch screen's calibration) and the wireless block, generated
    // with neutral values. There is no program in it.
    internal static class FirmwareImage
    {
        internal const int Size = 0x40000;
        private const int Settings = 0x3FE00, Wireless = 0x2A, WirelessLength = 0x138, AccessPoints = 0x3FA00;

        internal static byte[] Create()
        {
            byte[] data = new byte[Size];
            Array.Fill(data, (byte)0xFF);
            Span<byte> header = data.AsSpan(0, 0x200);
            header.Clear();
            header[0x1D] = 0xFF;                                // the original console
            Half(header, 0x20, Settings / 8);

            Half(header, Wireless + 2, WirelessLength);
            // A locally administered address, so it is no manufacturer's.
            ((ReadOnlySpan<byte>)[0x02, 0x50, 0x58, 0x38, 0x36, 0x01]).CopyTo(header[0x36..]);
            Half(header, 0x3C, 0x3FFE);                         // channels 1-13
            Half(header, 0x3E, 0xFFFF);
            header[0x40] = 2;                                   // the radio chip: 12 registers of 24 bits
            header[0x41] = 24;
            header[0x42] = 12;
            header[0x43] = 1;
            Half(header, Wireless, Crc(header.Slice(Wireless + 2, WirelessLength), 0));

            for (int point = 0; point < 3; point++)
            {
                Span<byte> entry = data.AsSpan(AccessPoints + point * 0x100, 0x100);
                entry.Clear();
                entry[0xE7] = 0xFF;                             // not configured
                Half(entry, 0xFE, Crc(entry[..0xFE], 0));
            }

            Span<byte> settings = data.AsSpan(Settings, 0x100);
            settings[..0x74].Clear();
            Half(settings, 0x00, 5);                            // layout version
            settings[0x02] = 11;                                // colour
            settings[0x03] = 1;                                 // birthday
            settings[0x04] = 1;
            const string name = "PX86";
            for (int i = 0; i < name.Length; i++) Half(settings, 0x06 + i * 2, name[i]);
            Half(settings, 0x1A, name.Length);
            // Two calibration points: samples, then their pixels. 16 samples a pixel.
            Half(settings, 0x58, 32 * 16);
            Half(settings, 0x5A, 32 * 16);
            settings[0x5C] = settings[0x5D] = 33;
            Half(settings, 0x5E, 224 * 16);
            Half(settings, 0x60, 160 * 16);
            settings[0x62] = 225;
            settings[0x63] = 161;
            Half(settings, 0x64, 0xFC31);                       // English, backlight up, all set up
            Half(settings, 0x72, Crc(settings[..0x70], 0xFFFF));
            settings.CopyTo(data.AsSpan(Settings + 0x100));
            return data;
        }

        private static void Half(Span<byte> data, int offset, int value) =>
            BitConverter.TryWriteBytes(data[offset..], (ushort)value);

        private static int Crc(ReadOnlySpan<byte> data, int crc)
        {
            foreach (byte value in data)
            {
                crc ^= value;
                for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0);
            }
            return crc;
        }
    }
}
