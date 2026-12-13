namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Firmware
    {
        public int Transfer(byte input, out byte output)
        {
            output = 0;
            if (Data.Length == 0) return -2;
            if (position == 0)
            {
                if (poweredDown && input != 0xAB || busyCycles != 0 && input != 0x05)
                {
                    // The flash does not decode new instructions in these states.
                    command = 0;
                    position = 1;
                    output = 0xFF;
                    return 0;
                }
                switch (input)
                {
                    case 0x03: case 0x0B: case 0x05: case 0x9F:
                    case 0x04: case 0x06: case 0x02: case 0x0A:
                    case 0xDB: case 0xD8: case 0xB9: case 0xAB:
                        break;
                    default: return -2;
                }
                command = input;
                position = 1;
                return 0;
            }

            switch (command)
            {
                case 0: output = 0xFF; break;
                case 0x03: case 0x0B:
                    if (position <= 3) address = (address << 8) | input;
                    else if (command == 0x03 || position > 4)
                    {
                        output = Data[address & (uint)(Data.Length - 1)];
                        address++;
                    }
                    break;
                case 0x05:
                    output = (byte)((writeEnable ? 2 : 0) | (busyCycles != 0 ? 1 : 0));
                    break;
                case 0x9F:
                    output = position switch
                    {
                        1 => 0x20,
                        2 => Data.Length == 0x80000 ? (byte)0x80 : IsLite ? (byte)0x50 : (byte)0x40,
                        3 => Data.Length == 0x80000 ? (byte)0x13 : (byte)0x12,
                        _ => 0xFF
                    };
                    break;
                case 0x02: case 0x0A:
                    if (position <= 3)
                    {
                        address = (address << 8) | input;
                        if (position == 3 && writeEnable)
                        {
                            int start = (int)(address & (uint)(Data.Length - 1) & ~0xFFu);
                            Array.Copy(Data, start, page, 0, page.Length);
                        }
                    }
                    else if (writeEnable)
                    {
                        int offset = (int)(address & 0xFF);
                        page[offset] = command == 0x02 ? (byte)(page[offset] & input) : input;
                        address = (address & ~0xFFu) | ((address + 1) & 0xFF);
                    }
                    break;
                case 0xDB: case 0xD8:
                    if (position <= 3) address = (address << 8) | input;
                    break;
                case 0x04: case 0x06: case 0xB9: case 0xAB:
                    // Single-byte instructions take effect on chip deselect.
                    break;
            }
            position++;
            return 0;
        }
    }
}
