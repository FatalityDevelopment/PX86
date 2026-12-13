namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Wifi
    {
        public void Advance(int cycles)
        {
            if (!powered) return;
            if (bbCycles > 0 && (bbCycles -= cycles) <= 0)
            {
                int index = bbCommand & 0xFF;
                if ((bbCommand >> 12) == 6)
                    registers[0x15C / 2] = index < baseband.Length ? baseband[index] : (ushort)0;
                else if ((bbCommand >> 12) == 5 && index < baseband.Length && BasebandWritable(index))
                    baseband[index] = (byte)registers[0x15A / 2];
            }
            if (rfCycles > 0 && (rfCycles -= cycles) <= 0)
            {
                if (rfType == 3)
                {
                    int index = (int)((rfCommand >> 8) & 0x3F);
                    if ((rfCommand & 0x80000) != 0) rf[index] = rfCommand & 0xFF;
                    else registers[0x17C / 2] = (ushort)((rfCommand & 0xFF00) | rf[index]);
                }
                else
                {
                    int index = (int)((rfCommand >> 18) & 0x1F);
                    if ((rfCommand & 0x800000) != 0)
                    {
                        registers[0x17C / 2] = (ushort)rf[index];
                        registers[0x17E / 2] = (ushort)((rfCommand >> 16 & 0xFC) | (rf[index] >> 16));
                    }
                    else rf[index] = rfCommand & 0x3FFFF;
                }
            }
            if ((registers[0x36 / 2] & 1) != 0) return;
            clockRemainder += (long)cycles * 1000000;
            while (clockRemainder >= 33513982)
            {
                clockRemainder -= 33513982;
                if ((registers[0xE8 / 2] & 1) != 0)
                {
                    counter++;
                    if ((registers[0xEA / 2] & 1) != 0 && (counter & ~1023UL) == (compare & ~1023UL) && (counter & 1023) == 0)
                        SetIRQ(14);
                }
                if ((registers[0xEE / 2] & 1) != 0 && registers[0x118 / 2] != 0) registers[0x118 / 2]--;
                if (registers[0x10C / 2] != 0) registers[0x10C / 2]--;
            }
        }

        private static bool BasebandWritable(int index) => index != 0 && index != 0x27 && index != 0x4D && index != 0x64 && index != 0x66 &&
            (index < 0x0D || index > 0x12) && (index < 0x16 || index > 0x1A) && (index < 0x5D || index > 0x61);
    }
}
