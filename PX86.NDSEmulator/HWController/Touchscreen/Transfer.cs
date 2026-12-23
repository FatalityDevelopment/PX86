namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Touchscreen
    {
        public byte Transfer(byte input)
        {
            byte output = position switch { 1 => (byte)(result >> 5), 2 => (byte)(result << 3), _ => (byte)0 };
            if (position != 0) position = position == 2 ? 0 : 2;
            if ((input & 0x80) != 0)
            {
                int sample = CurrentSample;
                bool pressed = (sample & 0x01000000) != 0;
                result = ((input >> 4) & 7) switch
                {
                    0 => 0x2A0,
                    1 => pressed ? (ushort)((sample >> 12) & 0xFFF) : (ushort)0xFFF,
                    2 => 0,
                    3 => pressed ? (ushort)0x600 : (ushort)0,
                    4 => pressed ? (ushort)0xA00 : (ushort)0xFFF,
                    5 => pressed ? (ushort)(sample & 0xFFF) : (ushort)0,
                    6 => IsLite && (input & 4) == 0 ? (ushort)0xFFF : (ushort)(Microphone & 0xFFF),
                    _ => 0x380
                };
                if ((input & 8) != 0) result &= 0xFF0;
                PenIRQEnabled = IsLite ? (input & 3) != 3 : (input & 1) == 0;
                position = 1;
            }
            return output;
        }
    }
}
