namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        private ulong hostX, hostY, cardX, cardY;
        private bool key2Active;

        private static ulong ReverseSeed(ulong value)
        {
            ulong result = 0;
            for (int i = 0; i < 39; i++) result = (result << 1) | ((value >> i) & 1);
            return result;
        }

        private static byte Key2Byte(ref ulong x, ref ulong y)
        {
            const ulong mask = (1UL << 39) - 1;
            ulong a = ((x >> 5) ^ (x >> 17) ^ (x >> 18) ^ (x >> 31)) & 255;
            ulong b = ((y >> 5) ^ (y >> 23) ^ (y >> 18) ^ (y >> 31)) & 255;
            x = ((x << 8) | a) & mask;
            y = ((y << 8) | b) & mask;
            return (byte)(a ^ b);
        }

        public void ApplySeed(ulong x, ulong y)
        {
            hostX = ReverseSeed(x);
            hostY = ReverseSeed(y);
        }

        private void ResetKEY2()
        {
            hostX = cardX = ReverseSeed(0x58C56DE0E8);
            hostY = cardY = ReverseSeed(0x5C879B9B05);
            key2Active = false;
        }

        private void ActivateKEY2(uint hi, uint lo)
        {
            uint random = ((hi & 0xFFF) << 12) | (lo >> 20);
            ulong seedByte = (0xD5998F17B15A4DE8UL >> ((ROM[0x13] & 7) * 8)) & 255;
            cardX = ReverseSeed(((ulong)random << 15) + 0x6000 + seedByte);
            cardY = ReverseSeed(0x5C879B9B05);
            key2Active = true;
        }

        private uint ReceiveKEY2(uint value)
        {
            if (!key2Active) return value;
            uint result = 0;
            for (int i = 0; i < 32; i += 8)
            {
                byte data = (byte)(value >> i);
                data ^= Key2Byte(ref cardX, ref cardY);
                if ((ROMControl & 0x2000) != 0) data ^= Key2Byte(ref hostX, ref hostY);
                result |= (uint)data << i;
            }
            return result;
        }
    }
}
