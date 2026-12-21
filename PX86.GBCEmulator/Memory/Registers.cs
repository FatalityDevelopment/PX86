namespace PX86.GBCEmulator.Memory
{
    public sealed unsafe partial class Bus
    {
        private byte ReadRegister(int offset)
        {
            if (offset >= 0x10 && offset <= 0x3F)
                return apu.Read(offset);
            return offset switch
            {
                0 => controllers.Read(),
                1 => Registers[1],
                2 => (byte)(Registers[2] | (ColorMode ? 0x7C : 0x7E)),
                4 => (byte)(timers.Divider >> 8),
                5 or 6 => Registers[offset],
                7 => (byte)(Registers[7] | 0xF8),
                0x0F => (byte)(InterruptFlags | 0xE0),
                0x40 => Registers[offset],
                0x41 => (byte)(0x80 | (Registers[0x41] & 0x78) | (ppu.Line == Registers[0x45] ? 4 : 0) | ppu.Mode),
                0x42 or 0x43 or 0x45 or 0x46 or 0x47 or 0x48 or 0x49 or 0x4A or 0x4B => Registers[offset],
                0x44 => (byte)ppu.Line,
                0x4D => ColorMode ? (byte)(0x7E | (DoubleSpeed ? 0x80 : 0) | Registers[offset]) : (byte)0xFF,
                0x4F => ColorMode ? (byte)(0xFE | Registers[offset]) : (byte)0xFF,
                0x55 => ColorMode ? dmac.ReadHDMA() : (byte)0xFF,
                0x56 => ColorMode ? (byte)(0x3C | Registers[0x56] |
                    ((Registers[0x56] & 0xC0) == 0xC0 && InfraredInput ? 0 : 2)) : (byte)0xFF,
                0x68 or 0x6A => ColorMode ? (byte)(Registers[offset] | 0x40) : (byte)0xFF,
                0x69 or 0x6B => ColorMode && ppu.Mode != 3 ? ram.Palette[(offset == 0x69 ? 0 : 64) + (Registers[offset - 1] & 63)] : (byte)0xFF,
                0x6C => ColorMode ? (byte)(Registers[offset] | 0xFE) : (byte)0xFF,
                0x70 => ColorMode ? (byte)(Registers[offset] | 0xF8) : (byte)0xFF,
                0x72 or 0x73 or 0x74 => ColorMode ? Registers[offset] : (byte)0xFF,
                0x75 => ColorMode ? (byte)(Registers[offset] | 0x8F) : (byte)0xFF,
                0x76 or 0x77 => ColorMode ? apu.Read(offset) : (byte)0xFF,
                _ => 0xFF
            };
        }

        private void WriteRegister(int offset, byte value)
        {
            if (offset >= 0x10 && offset <= 0x3F)
            {
                apu.Write(offset, value);
                return;
            }
            if (ppu.Mode == 3 && offset is 0x40 or 0x42 or 0x43 or 0x47 or 0x48 or 0x49 or 0x4A or 0x4B or 0x6C)
                ppu.RecordLine(ppu.Line);
            switch (offset)
            {
                case 0:
                    Registers[0] = (byte)(value & 0x30);
                    controllers.CheckEdge();
                    break;
                case 1: Registers[1] = value; break;
                case 2:
                    if (serialAwaitReply && Link.Mode == GameLink.LinkMode.GameLink && Link.Connected)
                        Link.CancelGB(serialRequestId);
                    Registers[2] = (byte)(value & (ColorMode ? 0x83 : 0x81));
                    serialClock = serialBits = 0;
                    serialOutgoing = Registers[1];
                    serialPeerByte = 0xFF;
                    serialAwaitReply = serialExternalPending = false;
                    serialExternalRemaining = 0;
                    if ((Registers[2] & 0x81) == 0x81 && Link.Mode == GameLink.LinkMode.GameLink && Link.Connected)
                    {
                        serialAwaitReply = true;
                        serialRequestId = Link.SendGB(serialOutgoing, ColorMode && (Registers[2] & 2) != 0);
                    }
                    break;
                case 4: timers.WriteDIV(); break;
                case 5: timers.WriteTIMA(value); break;
                case 6: timers.WriteTMA(value); break;
                case 7: timers.WriteTAC(value); break;
                case 0x0F: InterruptFlags = (byte)(value & 31); break;
                case 0x40:
                    bool enabled = (Registers[0x40] & 0x80) != 0;
                    Registers[offset] = value;
                    if (enabled != ((value & 0x80) != 0))
                        ppu.SetLCDEnabled((value & 0x80) != 0);
                    break;
                case 0x41:
                    Registers[offset] = (byte)(value & 0x78);
                    ppu.UpdateSTAT();
                    break;
                case 0x44: break;
                case 0x45:
                    Registers[offset] = value;
                    ppu.UpdateSTAT();
                    break;
                case 0x46:
                    Registers[offset] = value;
                    dmac.StartOAM(value);
                    break;
                case 0x42: case 0x43: case 0x47: case 0x48: case 0x49: case 0x4A: case 0x4B:
                    Registers[offset] = value;
                    break;
                case 0x50:
                    if (BIOSMapped && value != 0)
                    {
                        BIOSMapped = false;
                        ColorMode = ColorHardware && cartridge.ColorSupported;
                    }
                    break;
                case 0x4D: if (ColorMode) Registers[offset] = (byte)(value & 1); break;
                case 0x4F: if (ColorMode) Registers[offset] = (byte)(value & 1); break;
                case 0x51: case 0x52: case 0x53: case 0x54:
                    if (ColorMode) Registers[offset] = value;
                    break;
                case 0x55: if (ColorMode) dmac.StartHDMA(value); break;
                case 0x56:
                    if (!ColorMode) break;
                    bool previousLED = (Registers[offset] & 1) != 0;
                    Registers[offset] = (byte)(value & 0xC1);
                    if (previousLED != ((value & 1) != 0)) InfraredOutput?.Invoke((value & 1) != 0);
                    break;
                case 0x68: case 0x6A:
                    if (ColorMode) Registers[offset] = (byte)(value & 0xBF);
                    break;
                case 0x69: case 0x6B:
                    if (!ColorMode) break;
                    int index = (offset == 0x69 ? 0 : 64) + (Registers[offset - 1] & 63);
                    if (ppu.Mode != 3)
                    {
                        ram.Palette[index] = value;
                        ppu.RecordWrite(0x40A0 + index, value);
                    }
                    if ((Registers[offset - 1] & 0x80) != 0)
                        Registers[offset - 1] = (byte)(0x80 | ((Registers[offset - 1] + 1) & 63));
                    break;
                case 0x6C: if (ColorMode) Registers[offset] = (byte)(value & 1); break;
                case 0x70: if (ColorMode) Registers[offset] = (byte)(value & 7); break;
                case 0x72: case 0x73: case 0x74:
                    if (ColorMode) Registers[offset] = value;
                    break;
                case 0x75: if (ColorMode) Registers[offset] = (byte)(value & 0x70); break;
            }
        }
    }
}
