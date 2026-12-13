using PX86.NDSEmulator.Memory;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class Wifi
    {
        // 16-bit peripheral bus. RAM and register aliases are decoded inside the device.
        public int Read(uint address, int bits, out uint value)
        {
            value = 0;
            if (!powered) return 0;
            switch (bits)
            {
                case 8: value = (uint)(ReadHalf(address & ~1u) >> ((int)(address & 1) * 8)) & 0xFF; return 0;
                case 16: value = ReadHalf(address); return 0;
                case 32: value = ReadHalf(address) | ((uint)ReadHalf(address + 2) << 16); return 0;
                default: return -2;
            }
        }

        public int Write(uint address, int bits, uint value)
        {
            if (!powered || bits == 8) return 0;
            if (bits != 16 && bits != 32) return -2;
            int result = WriteHalf(address, (ushort)value);
            if (result < 0 || bits == 16) return result;
            return WriteHalf(address + 2, (ushort)(value >> 16));
        }

        private ushort ReadHalf(uint address)
        {
            uint region = address & 0x7000;
            if (region == 0x4000 || region == 0x5000)
            {
                fixed (byte* ram = RAM.WifiRAM) return *(ushort*)(ram + (address & 0x1FFE));
            }
            if (region == 0x2000 || region == 0x3000) return 0xFFFF;
            uint port = address & 0xFFE;
            switch (port)
            {
                case 0x44:
                    if (region == 0) random = (ushort)(((random >> 1) | (((random ^ (random >> 1)) & 1) << 10)) & 0x7FF);
                    return random;
                case 0x60:
                    ushort word;
                    fixed (byte* ram = RAM.WifiRAM) word = *(ushort*)(ram + (registers[0x58 / 2] & 0x1FFE));
                    if (region == 0)
                    {
                        int next = (registers[0x58 / 2] + 2) & 0x1FFE;
                        if (next == (registers[0x62 / 2] & 0x1FFE)) next = (next + registers[0x64 / 2] * 2) & 0x1FFE;
                        if (next == (registers[0x52 / 2] & 0x1FFE)) next = registers[0x50 / 2] & 0x1FFE;
                        registers[0x58 / 2] = (ushort)next;
                        if (registers[0x5C / 2] != 0 && --registers[0x5C / 2] == 0) SetIRQ(9);
                    }
                    return word;
                case >= 0xF0 and <= 0xF6: return (ushort)(compare >> ((int)(port - 0xF0) * 8));
                case >= 0xF8 and <= 0xFE: return (ushort)(counter >> ((int)(port - 0xF8) * 8));
                case 0x15E: return bbCycles > 0 ? (ushort)1 : (ushort)0;
                case 0x180: return rfCycles > 0 ? (ushort)1 : (ushort)0;
                case 0x178: return registers[0x17C / 2];
                case 0x70: case 0x78: case 0xAC: case 0xAE: case 0xB4: case 0x158: case 0x21C: return 0;
                default:
                    if (WritableMask(port) != 0 || ReadOnly(port)) return registers[port >> 1];
                    if (!lite) return 0xFFFF;
                    if (port == 0x188 || port >= 0x2D8 && port <= 0x2E6) return 0;
                    fixed (byte* ram = RAM.WifiRAM) return *(ushort*)(ram + (registers[0x58 / 2] & 0x1FFE));
            }
        }

        private int WriteHalf(uint address, ushort value)
        {
            uint region = address & 0x7000;
            if (region == 0x4000 || region == 0x5000)
            {
                fixed (byte* ram = RAM.WifiRAM) *(ushort*)(ram + (address & 0x1FFE)) = value;
                return 0;
            }
            if (region == 0x2000 || region == 0x3000) return 0;
            uint port = address & 0xFFE;
            if (region != 0)
            {
                // Passive register mirrors do not perform FIFO/serial/IRQ actions.
                ushort passiveMask = WritableMask(port);
                registers[port >> 1] = (ushort)((registers[port >> 1] & ~passiveMask) | (value & passiveMask));
                return 0;
            }
            switch (port)
            {
                case 0x10: registers[0x10 / 2] &= (ushort)~value; UpdateIRQ(); return 0;
                case 0x12: registers[0x12 / 2] = (ushort)(value & 0xFBFF); UpdateIRQ(); return 0;
                case 0x21C: registers[0x10 / 2] |= (ushort)(value & 0xFBFF); UpdateIRQ(); return 0;
                case 0x04:
                    registers[2] = (ushort)(value & 1);
                    if ((value & 0x4000) != 0) { registers[0xB0 / 2] = 0; registers[0xB6 / 2] = 0; }
                    return 0;
                case 0x30:
                    if ((value & 1) != 0) registers[0x54 / 2] = registers[0x56 / 2];
                    if ((value & 0x80) != 0) { registers[0x98 / 2] = registers[0x94 / 2]; registers[0x94 / 2] = 0; }
                    registers[0x30 / 2] = (ushort)(value & 0xFF0E); return 0;
                case 0x36:
                    registers[0x36 / 2] = (ushort)(value & 1);
                    if ((value & 1) != 0) SetRadioPower(false);
                    return 0;
                case 0x3C:
                    if ((value & 2) != 0 && registers[0x36 / 2] == 0 && (registers[2] & 1) != 0) SetRadioPower(true);
                    return 0;
                case 0x40:
                    registers[0x40 / 2] = (ushort)(value & 0x8001);
                    if ((value & 0x8000) != 0) SetRadioPower((value & 1) == 0);
                    return 0;
                case 0x70:
                    int addressInRam = registers[0x68 / 2] & 0x1FFE;
                    fixed (byte* ram = RAM.WifiRAM) *(ushort*)(ram + addressInRam) = value;
                    int next = (addressInRam + 2) & 0x1FFE;
                    if (next == (registers[0x74 / 2] & 0x1FFE)) next = (next + registers[0x76 / 2] * 2) & 0x1FFE;
                    registers[0x68 / 2] = (ushort)next;
                    if (registers[0x6C / 2] != 0 && --registers[0x6C / 2] == 0) SetIRQ(8);
                    return 0;
                case 0xAC: registers[0xB0 / 2] &= (ushort)~value; return 0;
                case 0xAE:
                    registers[0xB0 / 2] |= (ushort)(value & 0xF);
                    // Packet transmission is not implemented. Do not fabricate success.
                    if ((registers[0x3C / 2] & 0x200) == 0 && ((registers[0xA0 / 2] | registers[0xA4 / 2] | registers[0xA8 / 2] | registers[0x90 / 2]) & 0x8000) != 0 && (value & 0xF) != 0) return -2;
                    return 0;
                case 0xB4:
                    if ((value & 1) != 0) registers[0xA0 / 2] = 0;
                    if ((value & 2) != 0) registers[0xA4 / 2] = 0;
                    if ((value & 4) != 0) registers[0xA8 / 2] = 0;
                    return 0;
                case >= 0xF0 and <= 0xF6:
                    int compareShift = (int)(port - 0xF0) * 8;
                    compare = (compare & ~(0xFFFFUL << compareShift)) | ((ulong)value << compareShift); return 0;
                case >= 0xF8 and <= 0xFE:
                    int countShift = (int)(port - 0xF8) * 8;
                    counter = (counter & ~(0xFFFFUL << countShift)) | ((ulong)value << countShift); return 0;
                case 0x158:
                    if ((registers[0x168 / 2] & 0x8000) == 0)
                    { bbCommand = value; bbCycles = 64; }
                    return 0;
                case 0x17E:
                    registers[0x17E / 2] = value;
                    rfCommand = ((uint)value << 16) | registers[0x17C / 2];
                    rfCycles = 64;
                    return 0;
                default:
                    ushort mask = WritableMask(port);
                    registers[port >> 1] = (ushort)((registers[port >> 1] & ~mask) | (value & mask));
                    return 0;
            }
        }

        private static bool ReadOnly(uint port) => port is 0 or 0x04 or 0x10 or 0x12 or 0x30 or 0x34 or 0x36 or 0x3C or 0x40 or 0x54 or 0x98 or 0xB0 or 0xB6 or 0xB8 or 0x15C or 0x19C or 0x1A8 or 0x1AC or 0x1C4 or 0x210 or 0x214 or 0x24C or 0x24E or 0x250 or 0x264 or 0x268 or 0x270 or 0x2A2 or 0x2A4 or 0x2C4 or 0x2C8 or 0x2CC;

        // Only defined ports have backing register state; unused offsets are not RAM.
        private static ushort WritableMask(uint port) => port switch
        {
            0x06 => 0x003F, 0x38 => 7, 0x48 => 3,
            0x50 or 0x52 or 0x56 or 0x58 or 0x62 or 0x68 or 0x74 => 0x1FFE,
            0x5C or 0x64 or 0x6C or 0x76 => 0x0FFF,
            0xE8 or 0xEA or 0xEE => 1,
            0x15A => 0xFF, 0x160 => 0x4100, 0x168 => 0x800F, 0x184 => 0x413F,
            0x194 => 7, 0x198 => 15,
            0x08 or 0x0A or 0x18 or 0x1A or 0x1C or 0x20 or 0x22 or 0x24 or 0x28 or 0x2A or 0x2C or 0x2E or 0x32 or
            0x5A or 0x80 or 0x84 or 0x88 or 0x8C or 0x8E or 0x90 or 0x94 or 0x9C or 0xA0 or 0xA4 or 0xA8 or 0xBC or 0xC0 or 0xC4 or
            0xD0 or 0xD4 or 0xD8 or 0xDA or 0xE0 or 0xEC or 0x10C or 0x110 or 0x118 or 0x11C or
            0x120 or 0x122 or 0x124 or 0x128 or 0x130 or 0x132 or 0x134 or 0x140 or 0x142 or 0x144 or 0x146 or 0x148 or 0x14A or 0x14C or 0x150 or 0x154 or
            0x16A or 0x170 or 0x172 or 0x174 or 0x176 or 0x17C or 0x17E or 0x190 or 0x1A0 or 0x1A2 or 0x1A4 or 0x1AA or 0x1AE or
            >= 0x1B0 and <= 0x1BE or 0x1C0 or >= 0x1D0 and <= 0x1DE or
            0x1F0 or 0x220 or 0x224 or 0x230 or 0x234 or 0x238 or 0x244 or 0x248 or 0x278 or 0x290 or 0x2A0 or 0x2B4 or 0x2C0 or >= 0x2F0 and <= 0x2F6 => 0xFFFF,
            _ => 0
        };
    }
}
