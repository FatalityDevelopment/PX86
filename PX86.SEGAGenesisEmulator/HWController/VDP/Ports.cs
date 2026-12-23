using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        public int ReadHV(out ushort value)
        {
            int vertical = line + (lineCycles >= HorizontalInterruptCycle ? 1 : 0);
            if (vertical == (pal ? 313 : 262))
                vertical = 0;
            if (!pal && vertical >= 235)
                vertical -= 6;
            else if (pal && VisibleLines == 224 && vertical >= 259)
                vertical -= 57;
            else if (pal && VisibleLines == 240 && vertical >= 267)
                vertical -= 57;
            bool h40 = (Registers[12] & 1) != 0;
            int horizontal;
            if (h40)
            {
                // The H40 counter is discontinuous in the sync interval.
                if (lineCycles < 0xB6 * 16 + 8)
                    horizontal = lineCycles / 16;
                else if (lineCycles < 0xB6 * 16 + 16)
                    horizontal = 0xE4;
                else
                    horizontal = 0xE5 + (lineCycles - (0xB6 * 16 + 16)) * 27 /
                        (ScanlineCycles - (0xB6 * 16 + 16));
            }
            else
            {
                horizontal = lineCycles / 20;
                if (horizontal > 0x93)
                    horizontal += 0x55;
            }
            if ((Registers[12] & 2) != 0)
            {
                if ((Registers[12] & 4) != 0)
                    vertical <<= 1;
                vertical = (vertical & 0xFE) | ((vertical >> 8) & 1);
            }
            value = (Registers[0] & 2) != 0 ? latchedHV : (ushort)((vertical << 8) | (horizontal & 255));
            return 0;
        }

        public int ReadControl(out ushort value)
        {
            commandPending = false;
            value = status;
            bool h40 = (Registers[12] & 1) != 0;
            if (lineCycles >= (h40 ? 0xB3 * 16 : 0x93 * 20) ||
                lineCycles < (h40 ? 0x06 * 16 : 0x05 * 20))
                value |= 4;
            else
                value &= 0xFFFB;
            if ((Registers[1] & 0x40) == 0)
                value |= 8;
            status &= 0xFF9F;
            return 0;
        }

        public int WriteControl(ushort value)
        {
            if (!commandPending)
            {
                if ((value & 0xC000) == 0x8000)
                {
                    int register = (value >> 8) & 0x1F;
                    if (register < 0x18)
                    {
                        if (register == 0 && (Registers[0] & 2) == 0 && (value & 2) != 0)
                            ReadHV(out latchedHV);
                        Registers[register] = (byte)value;
                        WriteGPU(0x100D0 + register, (byte)value);
                        if (register == 1 || register == 12)
                            UpdateNextEvent();
                    }
                    code = 0;
                    dmaRemaining = 0;
                    dmaCycles = 0;
                    dmaWaiting = false;
                    status &= 0xFFFD;
                    UpdateNextEvent();
                    return 0;
                }
                address = (ushort)((address & 0xC000) | (value & 0x3FFF));
                code = (byte)((code & 0x3C) | (value >> 14));
                commandPending = true;
                return 0;
            }

            address = (ushort)((address & 0x3FFF) | ((value & 3) << 14));
            code = (byte)((code & 3) | ((value >> 2) & 0x3C));
            commandPending = false;
            if ((code & 0x20) != 0 && (Registers[1] & 0x10) != 0)
            {
                StartDMA();
                UpdateNextEvent();
            }
            else
            {
                // A replacement non-DMA command must not retain the previous
                // transfer's address increment or busy state.
                code &= 0x1F;
                dmaRemaining = 0;
                dmaCycles = 0;
                dmaWaiting = false;
                status &= 0xFFFD;
                UpdateNextEvent();
            }
            if ((code & 0x0F) == 0)
            {
                if (Debugger.MemoryWatches.VideoActive)
                    Debugger.MemoryWatches.Test(Debugger.MemoryWatches.VRAM, (uint)(address & 0xFFFE), 2, false);
                byte* vram = RAM.VRAM;
                readBuffer = (ushort)((vram[address & 0xFFFE] << 8) | vram[address | 1]);
                address += Registers[15];
            }
            return 0;
        }

        public int ReadData(out ushort value)
        {
            commandPending = false;
            value = 0;
            byte* vram = RAM.VRAM, cram = RAM.CRAM, vsram = RAM.VSRAM;
            if (Debugger.MemoryWatches.VideoActive)
                Debugger.MemoryWatches.TestPort(code, address, false, 0);
            switch (code & 0x0F)
            {
                case 0:
                    value = readBuffer;
                    readBuffer = (ushort)((vram[address & 0xFFFE] << 8) | vram[address | 1]);
                    break;
                case 0x0C:
                    value = (ushort)((readBuffer & 0xFF00) | vram[address ^ 1]);
                    break;
                case 4:
                    int offset = address & 0x7E;
                    if (offset >= RAM.SIZE_VSRAM)
                        offset = 0;
                    value = (ushort)((vsram[offset] << 8) | vsram[offset + 1]);
                    break;
                case 8:
                    value = (ushort)((cram[address & 0x7E] << 8) | cram[(address & 0x7E) + 1]);
                    break;
                default:
                    return -2;
            }
            address += Registers[15];
            return 0;
        }

        public int WriteData(ushort value)
        {
            commandPending = false;
            if (dmaWaiting)
            {
                dmaWaiting = false;
                dmaFill = value;
            }
            byte* vram = RAM.VRAM, cram = RAM.CRAM, vsram = RAM.VSRAM;
            if (Debugger.MemoryWatches.VideoActive)
                Debugger.MemoryWatches.TestPort(code, address, true, value);
            switch (code & 0x0F)
            {
                case 1:
                    vram[address] = (byte)(value >> 8);
                    vram[address ^ 1] = (byte)value;
                    WriteGPU(address, (byte)(value >> 8));
                    WriteGPU(address ^ 1, (byte)value);
                    WriteSpriteAttribute(address, (byte)(value >> 8));
                    WriteSpriteAttribute(address ^ 1, (byte)value);
                    break;
                case 3:
                    value &= 0x0EEE;
                    cram[address & 0x7E] = (byte)(value >> 8);
                    cram[(address & 0x7E) + 1] = (byte)value;
                    WriteGPU(0x10000 + (address & 0x7E), (byte)(value >> 8));
                    WriteGPU(0x10001 + (address & 0x7E), (byte)value);
                    break;
                case 5:
                    // The VSRAM address decoder has 64 word positions,
                    // of which only the first 40 are populated. Writes to
                    // the remaining positions do not modify RAM.
                    if ((address & 0x7E) >= RAM.SIZE_VSRAM)
                        break;
                    value &= 0x07FF;
                    vsram[address & 0x7E] = (byte)(value >> 8);
                    vsram[(address & 0x7E) + 1] = (byte)value;
                    WriteGPU(0x10080 + (address & 0x7E), (byte)(value >> 8));
                    WriteGPU(0x10081 + (address & 0x7E), (byte)value);
                    break;
                case 0:
                case 4:
                case 8:
                case 0x0C:
                    // Data written in read mode does not change VDP RAM.
                    // The data-port access still advances the address.
                    break;
                default:
                    return -2;
            }
            address += Registers[15];
            return 0;
        }
    }
}
