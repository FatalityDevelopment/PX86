namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Firmware
    {
        public byte[] Data = [];
        private byte[] firmware256 = [], firmware512 = [];

        internal void Load(System.IO.Stream stream)
        {
            SelectSize((int)stream.Length);
            stream.ReadExactly(Data);
        }

        private void SelectSize(int size)
        {
            if (size == 0x40000)
            {
                if (firmware256.Length == 0) firmware256 = new byte[0x40000];
                Data = firmware256;
            }
            else
            {
                if (firmware512.Length == 0) firmware512 = new byte[0x80000];
                Data = firmware512;
            }
        }
        public bool IsLite => Data.Length > 0x1D && Data[0x1D] != 0xFF && (Data[0x1D] & 0x20) != 0;
        private byte command;
        private int position;
        private uint address;
        private bool writeEnable;
        private bool poweredDown;
        private int busyCycles;
        private readonly byte[] page = new byte[0x100];

        public void Reset()
        {
            command = 0;
            position = 0;
            address = 0;
            writeEnable = false;
            poweredDown = false;
            busyCycles = 0;
        }

        public void Advance(int cycles)
        {
            if (busyCycles > 0) busyCycles = Math.Max(0, busyCycles - cycles);
        }

        public void Deselect()
        {
            if (position != 0)
            {
                switch (command)
                {
                    case 0x06: writeEnable = true; break;
                    case 0x04: writeEnable = false; break;
                    case 0xB9: poweredDown = true; break;
                    case 0xAB: poweredDown = false; break;
                    case 0x02: case 0x0A:
                        if (position > 4 && writeEnable)
                        {
                            int start = (int)(address & (uint)(Data.Length - 1) & ~0xFFu);
                            if (start >= 0x10000)
                            {
                                Array.Copy(page, 0, Data, start, page.Length);
                                busyCycles = command == 0x02 ? 40217 : 368654;
                            }
                            writeEnable = false;
                        }
                        break;
                    case 0xDB: case 0xD8:
                        if (position == 4 && writeEnable)
                        {
                            int length = command == 0xDB ? 0x100 : 0x10000;
                            int start = (int)(address & (uint)(Data.Length - 1)) & ~(length - 1);
                            if (start >= 0x10000)
                            {
                                Array.Fill(Data, (byte)0xFF, start, length);
                                busyCycles = command == 0xDB ? 335140 : 33513982;
                            }
                            writeEnable = false;
                        }
                        break;
                }
            }
            command = 0;
            position = 0;
            address = 0;
        }
    }
}
