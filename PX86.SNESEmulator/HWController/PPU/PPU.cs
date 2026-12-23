using PX86.SNESEmulator.Memory;

namespace PX86.SNESEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        public readonly byte[] Registers = new byte[0x34];
        public byte Brightness;
        public bool ForcedBlank = true;
        public byte BGMode;
        public byte CGAddress;
        public ushort FixedColor;
        public bool Overscan;
        internal bool PAL;
        internal bool ActiveDisplay;
        internal bool CounterLatchEnabled = true;
        internal int BeamHorizontal;
        internal int BeamVertical;
        public readonly ushort[] BGScrollX = new ushort[4];
        public readonly ushort[] BGScrollY = new ushort[4];
        public readonly ushort[] Mode7Matrix = new ushort[6];
        private byte mode7Latch;
        private byte bgOffsetLatch;
        private byte bgHorizontalLatch;

        private ushort vramAddress;
        private ushort oamAddress;
        private ushort oamPointer;
        internal int FirstSprite => (Registers[3] & 0x80) != 0 ? (oamPointer >> 2) & 127 : 0;
        private byte oamLatch;
        private bool oamHigh;
        private bool colorHigh;
        private byte colorLatch;
        private byte vmain;
        private ushort vramReadBuffer;
        private bool counterHighX;
        private bool counterHighY;
        private ushort latchedH;
        private ushort latchedV;
        private bool countersLatched;
        private bool interlaceField;
        private byte spriteOverflow;
        private byte ppu1Bus;
        private byte ppu2Bus;
        public ushort Mode7ScrollX;
        public ushort Mode7ScrollY;

        public void Reset()
        {
            System.Array.Clear(Registers);
            System.Array.Clear(BGScrollX);
            System.Array.Clear(BGScrollY);
            System.Array.Clear(Mode7Matrix);
            System.Array.Clear(Frame);
            System.Array.Clear(pixelPriority);

            Brightness = 0;
            ForcedBlank = true;
            BGMode = 0;
            CGAddress = 0;
            FixedColor = 0;
            Overscan = false;
            ActiveDisplay = false;
            CounterLatchEnabled = true;
            mode7Latch = 0;
            bgOffsetLatch = 0;
            bgHorizontalLatch = 0;
            vramAddress = 0;
            oamAddress = 0;
            oamPointer = 0;
            oamLatch = 0;
            oamHigh = false;
            colorHigh = false;
            colorLatch = 0;
            vmain = 0;
            vramReadBuffer = 0;
            counterHighX = false;
            counterHighY = false;
            latchedH = 0;
            latchedV = 0;
            countersLatched = false;
            interlaceField = false;
            spriteOverflow = 0;
            ppu1Bus = 0;
            ppu2Bus = 0;
            Mode7ScrollX = 0;
            Mode7ScrollY = 0;
            Registers[0] = 0x80;
        }

        public bool WriteRegister(ushort address, byte value)
        {
            if (address < 0x2100 || address > 0x2133)
                return false;

            Registers[address - 0x2100] = value;

            switch (address)
            {
                case 0x2100:
                    if (ForcedBlank && (value & 0x80) == 0)
                        ResetOAMAddress();

                    ForcedBlank = (value & 0x80) != 0;
                    Brightness = (byte)(value & 15);
                    break;

                case 0x2102:
                    oamAddress = (ushort)((oamAddress & 0x100) | value);
                    oamPointer = (ushort)(oamAddress << 1);
                    oamHigh = false;
                    break;

                case 0x2103:
                    oamAddress = (ushort)((oamAddress & 0xFF) | ((value & 1) << 8));
                    oamPointer = (ushort)(oamAddress << 1);
                    oamHigh = false;
                    break;

                case 0x2104:
                    if (oamPointer < 0x200)
                    {
                        if (!oamHigh)
                        {
                            oamLatch = value;
                        }
                        else
                        {
                            if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.OAM + (oamPointer & 0x1FE), 2, true, oamLatch | value << 8);
                            RAM.OAM[oamPointer & 0x1FE] = oamLatch;
                            RAM.OAM[(oamPointer & 0x1FE) + 1] = value;
                        }
                    }
                    else
                    {
                        if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.OAM + 0x200 + ((oamPointer - 0x200) & 0x1F), 1, true, value);
                        RAM.OAM[0x200 + ((oamPointer - 0x200) & 0x1F)] = value;
                    }

                    oamPointer = (ushort)((oamPointer + 1) & 0x3FF);
                    oamHigh = (oamPointer & 1) != 0;
                    break;

                case 0x2105:
                    BGMode = (byte)(value & 7);
                    break;

                case >= 0x210D and <= 0x2114:
                {
                    int layer = (address - 0x210D) >> 1;
                    if ((address & 1) != 0)
                    {
                        BGScrollX[layer] = (ushort)(((value << 8) | (bgOffsetLatch & 0xF8) | (bgHorizontalLatch & 7)) & 0x3FF);
                        bgOffsetLatch = value;
                        bgHorizontalLatch = value;
                    }
                    else
                    {
                        BGScrollY[layer] = (ushort)(((value << 8) | bgOffsetLatch) & 0x3FF);
                        bgOffsetLatch = value;
                    }

                    if (address == 0x210D || address == 0x210E)
                    {
                        ushort offset = (ushort)((mode7Latch | (value << 8)) & 0x1FFF);
                        if (address == 0x210D)
                            Mode7ScrollX = offset;
                        else
                            Mode7ScrollY = offset;
                        mode7Latch = value;
                    }

                    break;
                }

                case >= 0x211B and <= 0x2120:
                    Mode7Matrix[address - 0x211B] = (ushort)(mode7Latch | (value << 8));
                    mode7Latch = value;
                    break;

                case 0x2115:
                    vmain = value;
                    break;

                case 0x2116:
                    vramAddress = (ushort)((vramAddress & 0xFF00) | value);
                    LoadVRAMReadBuffer();
                    break;

                case 0x2117:
                    vramAddress = (ushort)((vramAddress & 0x00FF) | (value << 8));
                    LoadVRAMReadBuffer();
                    break;

                case 0x2118:
                    if (ForcedBlank || !ActiveDisplay)
                    {
                        if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.VRAM + VRAMByteAddress(false), 1, true, value);
                        RAM.VRAM[VRAMByteAddress(false)] = value;
                    }
                    if ((vmain & 0x80) == 0)
                        IncrementVRAM();
                    break;

                case 0x2119:
                    if (ForcedBlank || !ActiveDisplay)
                    {
                        if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.VRAM + VRAMByteAddress(true), 1, true, value);
                        RAM.VRAM[VRAMByteAddress(true)] = value;
                    }
                    if ((vmain & 0x80) != 0)
                        IncrementVRAM();
                    break;

                case 0x2121:
                    CGAddress = value;
                    colorHigh = false;
                    break;

                case 0x2122:
                    if (colorHigh)
                    {
                        if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.CGRAM + CGAddress * 2, 2, true, colorLatch | (value & 0x7F) << 8);
                        RAM.CGRAM[CGAddress * 2] = colorLatch;
                        RAM.CGRAM[CGAddress * 2 + 1] = (byte)(value & 0x7F);
                        CGAddress++;
                    }
                    else
                    {
                        colorLatch = value;
                    }

                    colorHigh = !colorHigh;
                    break;

                case 0x2132:
                    if ((value & 0x20) != 0)
                        FixedColor = (ushort)((FixedColor & 0x7FE0) | (value & 31));
                    if ((value & 0x40) != 0)
                        FixedColor = (ushort)((FixedColor & 0x7C1F) | ((value & 31) << 5));
                    if ((value & 0x80) != 0)
                        FixedColor = (ushort)((FixedColor & 0x03FF) | ((value & 31) << 10));
                    break;

                case 0x2133:
                    Overscan = (value & 0x04) != 0;
                    break;
            }

            return true;
        }

        public bool ReadRegister(ushort address, out byte value)
        {
            value = ppu1Bus;

            switch (address)
            {
                case 0x2104: case 0x2105: case 0x2106: case 0x2108:
                case 0x2109: case 0x210A: case 0x2114: case 0x2115:
                case 0x2116: case 0x2118: case 0x2119: case 0x211A:
                case 0x2124: case 0x2125: case 0x2126: case 0x2128:
                case 0x2129: case 0x212A:
                    return true;
                case >= 0x2134 and <= 0x2136:
                {
                    int a = (short)Mode7Matrix[0];
                    int b = (sbyte)(Mode7Matrix[1] >> 8);
                    int product = a * b;
                    value = (byte)(product >> ((address - 0x2134) * 8));
                    ppu1Bus = value;
                    return true;
                }

                case 0x2137:
                    // The CPU bus invokes LatchCounters with the current beam position.
                    return true;

                case 0x2138:
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.OAM + (oamPointer < 0x200 ? oamPointer : 0x200 + ((oamPointer - 0x200) & 0x1F)), 1, false, 0);
                    value = RAM.OAM[oamPointer < 0x200 ? oamPointer : 0x200 + ((oamPointer - 0x200) & 0x1F)];
                    oamPointer = (ushort)((oamPointer + 1) & 0x3FF);
                    oamHigh = (oamPointer & 1) != 0;
                    ppu1Bus = value;
                    return true;

                case 0x2139:
                    value = (byte)vramReadBuffer;
                    if ((vmain & 0x80) == 0)
                    {
                        LoadVRAMReadBuffer();
                        IncrementVRAM();
                    }
                    ppu1Bus = value;
                    return true;

                case 0x213A:
                    value = (byte)(vramReadBuffer >> 8);
                    if ((vmain & 0x80) != 0)
                    {
                        LoadVRAMReadBuffer();
                        IncrementVRAM();
                    }
                    ppu1Bus = value;
                    return true;

                case 0x213B:
                    if (Debugger.MemoryWatches.Active) Debugger.MemoryWatches.Port(RAM.CGRAM + CGAddress * 2 + (colorHigh ? 1 : 0), 1, false, 0);
                    value = RAM.CGRAM[CGAddress * 2 + (colorHigh ? 1 : 0)];
                    if (colorHigh)
                    {
                        value = (byte)((value & 0x7F) | (ppu2Bus & 0x80));
                        CGAddress++;
                    }
                    colorHigh = !colorHigh;
                    ppu2Bus = value;
                    return true;

                case 0x213C:
                    value = counterHighX ? (byte)((ppu2Bus & 0xFE) | ((latchedH >> 8) & 1)) : (byte)latchedH;
                    counterHighX = !counterHighX;
                    ppu2Bus = value;
                    return true;

                case 0x213D:
                    value = counterHighY ? (byte)((ppu2Bus & 0xFE) | ((latchedV >> 8) & 1)) : (byte)latchedV;
                    counterHighY = !counterHighY;
                    ppu2Bus = value;
                    return true;

                case 0x213E:
                    value = (byte)((ppu1Bus & 0x10) | spriteOverflow | 1);
                    ppu1Bus = value;
                    return true;

                case 0x213F:
                    value = (byte)((ppu2Bus & 0x20) | (PAL ? 0x10 : 0) | (interlaceField ? 0x80 : 0) | (countersLatched || !CounterLatchEnabled ? 0x40 : 0) | 3);
                    if (CounterLatchEnabled) countersLatched = false;
                    counterHighX = false;
                    counterHighY = false;
                    ppu2Bus = value;
                    return true;
            }

            return false;
        }

        public void LatchCounters(int horizontal, int vertical)
        {
            latchedH = (ushort)(horizontal & 0x1FF);
            latchedV = (ushort)(vertical & 0x1FF);
            countersLatched = true;
        }

        public void SetField(bool field)
        {
            interlaceField = field;
            spriteOverflow = 0;
        }

        public void SetSpriteOverflow(byte value)
        {
            spriteOverflow |= (byte)(value & 0xC0);
        }

        private void LoadVRAMReadBuffer()
        {
            if (!ForcedBlank && ActiveDisplay)
            {
                vramReadBuffer = 0;
                return;
            }
            if (Debugger.MemoryWatches.Active)
            {
                Debugger.MemoryWatches.Port(RAM.VRAM + VRAMByteAddress(false), 1, false, 0);
                Debugger.MemoryWatches.Port(RAM.VRAM + VRAMByteAddress(true), 1, false, 0);
            }
            vramReadBuffer = (ushort)(RAM.VRAM[VRAMByteAddress(false)] | (RAM.VRAM[VRAMByteAddress(true)] << 8));
        }

        // OAM's internal access address is restored at VBlank entry or when
        // forced blanking is switched off. OAMADD itself is not modified.
        public void ResetOAMAddress()
        {
            oamPointer = (ushort)(oamAddress << 1);
            oamHigh = false;
        }

        private int VRAMByteAddress(bool high)
        {
            int address = vramAddress;
            int mode = (vmain >> 2) & 3;

            switch (mode)
            {
                case 1:
                    address = (address & 0xFF00) | ((address & 0x1F) << 3) | ((address >> 5) & 7);
                    break;

                case 2:
                    address = (address & 0xFE00) | ((address & 0x3F) << 3) | ((address >> 6) & 7);
                    break;

                case 3:
                    address = (address & 0xFC00) | ((address & 0x7F) << 3) | ((address >> 7) & 7);
                    break;
            }

            return ((address << 1) | (high ? 1 : 0)) & 0xFFFF;
        }

        private void IncrementVRAM()
        {
            switch (vmain & 3)
            {
                case 0:
                    vramAddress++;
                    break;

                case 1:
                    vramAddress += 32;
                    break;

                default:
                    vramAddress += 128;
                    break;
            }
        }

        public ushort BackdropColor => (ushort)(RAM.CGRAM[0] | (RAM.CGRAM[1] << 8));
    }
}
