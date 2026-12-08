using System.Numerics;
using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.GTE
{
    public unsafe partial class GTE
    {
        public uint* Data;
        public uint* Control;
        private GCHandle registerHandle;

        public uint ReadData(int reg)
        {
            switch (reg)
            {
                case 15:
                    return Data[14];
                case 28:
                case 29:
                    return (uint)(Math.Clamp((short)Data[9] >> 7, 0, 31) |
                                  Math.Clamp((short)Data[10] >> 7, 0, 31) << 5 |
                                  Math.Clamp((short)Data[11] >> 7, 0, 31) << 10);
                default:
                    return Data[reg];
            }
        }

        public void WriteData(int reg, uint value)
        {
            switch (reg)
            {
                case 1:
                case 3:
                case 5:
                case 8:
                case 9:
                case 10:
                case 11:
                    value = unchecked((uint)(short)value);
                    break;
                case 7:
                case 16:
                case 17:
                case 18:
                case 19:
                    value &= 0xFFFF;
                    break;
                case 15:
                    Data[12] = Data[13];
                    Data[13] = Data[14];
                    Data[14] = value;
                    return;
                case 28:
                    Data[9] = (value & 31) << 7;
                    Data[10] = ((value >> 5) & 31) << 7;
                    Data[11] = ((value >> 10) & 31) << 7;
                    return;
                case 29:
                case 31:
                    return;
                case 30:
                    Data[31] = (uint)BitOperations.LeadingZeroCount((value & 0x80000000) != 0 ? ~value : value);
                    break;
            }
            Data[reg] = value;
        }

        public void WriteControl(int reg, uint value)
        {
            switch (reg)
            {
                case 4:
                case 12:
                case 20:
                case 26:
                case 27:
                case 29:
                case 30:
                    value = unchecked((uint)(short)value);
                    break;
                case 31:
                    value &= 0x7FFFF000;
                    if ((value & 0x7F87E000) != 0)
                        value |= 0x80000000;
                    break;
            }
            Control[reg] = value;
        }
    }
}
