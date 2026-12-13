namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Firmware
    {
        internal unsafe void CopyBootSettings(byte* setup)
        {
            fixed (byte* data = Data)
            {
                int first = *(ushort*)(data + 0x20) * 8;
                *(uint*)(setup + 0x68) = (uint)first;
                *(ushort*)(setup + 0x74) = *(ushort*)(data + 0x26);
                bool valid = first <= Data.Length - 0x200;
                if (valid)
                {
                    byte* a = data + first;
                    byte* b = a + 0x100;
                    bool firstValid = ValidSettings(a), secondValid = ValidSettings(b);
                    valid = firstValid || secondValid;
                    if (valid)
                    {
                        byte* settings = !firstValid || (secondValid && ((*(ushort*)(b + 0x70) - *(ushort*)(a + 0x70)) & 0x7F) == 1) ? b : a;
                        Buffer.MemoryCopy(settings, setup + 0x480, 0x70, 0x70);
                    }
                }
                *(uint*)(setup + 0x64) = valid ? 0u : 1u;
            }
        }

        private static unsafe bool ValidSettings(byte* data)
        {
            if (*(ushort*)data != 5 || *(ushort*)(data + 0x70) > 0x7F) return false;
            uint crc = 0xFFFF;
            for (int i = 0; i < 0x70; i++)
            {
                crc ^= data[i];
                for (int bit = 0; bit < 8; bit++) crc = (crc >> 1) ^ ((crc & 1) != 0 ? 0xA001u : 0);
            }
            return crc == *(ushort*)(data + 0x72);
        }
    }
}
