namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Touchscreen
    {
        public void ResetCalibration(byte[] firmware)
        {
            Release();
            // Default physical calibration if no valid settings block is present.
            adcX1 = adcY1 = 0;
            adcX2 = 4080;
            adcY2 = 3056;
            screenX1 = screenY1 = 1;
            screenX2 = 255;
            screenY2 = 191;
            if (firmware.Length < 0x22) return;

            fixed (byte* data = firmware)
            {
                int first = *(ushort*)(data + 0x20) * 8;
                int second = first + 0x100;
                if (second > firmware.Length - 0x100) return;
                bool validFirst = ValidCalibration(data + first);
                bool validSecond = ValidCalibration(data + second);
                if (!validFirst && !validSecond) return;
                byte* settings = data + first;
                if (!validFirst || (validSecond &&
                    (((*(ushort*)(data + second + 0x70) - *(ushort*)(settings + 0x70)) & 0x7F) == 1)))
                    settings = data + second;

                adcX1 = *(ushort*)(settings + 0x58);
                adcY1 = *(ushort*)(settings + 0x5A);
                screenX1 = settings[0x5C];
                screenY1 = settings[0x5D];
                adcX2 = *(ushort*)(settings + 0x5E);
                adcY2 = *(ushort*)(settings + 0x60);
                screenX2 = settings[0x62];
                screenY2 = settings[0x63];
            }
        }

        private static bool ValidCalibration(byte* settings)
        {
            if (*(ushort*)(settings + 0x70) > 0x7F ||
                settings[0x5C] == settings[0x62] || settings[0x5D] == settings[0x63] ||
                *(ushort*)(settings + 0x58) > 0xFFF || *(ushort*)(settings + 0x5A) > 0xFFF ||
                *(ushort*)(settings + 0x5E) > 0xFFF || *(ushort*)(settings + 0x60) > 0xFFF ||
                *(ushort*)(settings + 0x58) == *(ushort*)(settings + 0x5E) ||
                *(ushort*)(settings + 0x5A) == *(ushort*)(settings + 0x60)) return false;
            int crc = 0xFFFF;
            for (int n = 0; n < 0x70; n++)
            {
                crc ^= settings[n];
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xA001 : 0);
            }
            return crc == *(ushort*)(settings + 0x72);
        }

        public void SetContact(int x, int y)
        {
            contact = Sample(x, y);
            hostX = x;
            hostY = y;
        }

        // A screen pixel as the ADC sample the firmware's calibration reads back as it (stored
        // pixels are 1-based), with the contact bit.
        private int Sample(int x, int y)
        {
            int adcX = adcX1 + (x + 1 - screenX1) * (adcX2 - adcX1) / (screenX2 - screenX1);
            int adcY = adcY1 + (y + 1 - screenY1) * (adcY2 - adcY1) / (screenY2 - screenY1);
            return 0x01000000 | Math.Clamp(adcX, 0, 0xFFF) | (Math.Clamp(adcY, 0, 0xFFF) << 12);
        }

        public void Release()
        {
            contact = 0;
        }

        // A contact a debugger holds (CDP Input) in place of the host's: a pixel, or released.
        internal void Inject(bool held, bool pressed, int x, int y)
        {
            injectedX = x;
            injectedY = y;
            injectedContact = pressed ? Sample(x, y) : 0;
            injected = held;
        }

        // What the panel reads now: the debugger's contact while it holds one.
        internal int CurrentSample => injected ? injectedContact : contact;
        internal (bool Pressed, int X, int Y) CurrentContact => injected
            ? (injectedContact != 0, injectedX, injectedY) : (contact != 0, hostX, hostY);
    }
}
