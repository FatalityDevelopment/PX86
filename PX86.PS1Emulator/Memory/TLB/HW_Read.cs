using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Memory
{
    public unsafe partial class TLB
    {
        public int HW_Read(uint pAddr, byte* mem8, ushort* mem16, uint* mem32, int bits, out uint value)
        {
            // Unpopulated timer registers are decoded by the bus, not a fourth timer.
            // With instruction caching enabled the low byte of the unused 130h slot
            // reflects the address; the remaining bytes are zero.
            if (pAddr is >= 0x012C and <= 0x013F && bits is 8 or 9 or 16 or 17 or 32)
            {
                value = pAddr == 0x0130 ? 0x30u : 0u;
                return 0;
            }

            switch (bits)
            {
                case 8:
                case 9:
                {
                    switch (pAddr)
                    {
                        // Expansion Region 2: unpopulated 8-bit ports.
                        case >= 0x1000 and <= 0x107F:
                        // Expansion Regions 1 and 3: no external ROM/RAM connected.
                        case >= 0x1F000000u and <= 0x1F7FFFFFu:
                        case >= 0x1FA00000u and <= 0x1FBFFFFFu:
                            value = bits == 8 ? 0xFFFFFFFFu : 0xFFu;
                            return 0;

                        //------------------------------------------------------------------- SIO receive FIFO
                        case 0x0040:
                        case 0x0050:
                        {
                            byte data = (byte)hw.sio.Read(pAddr, bits);
                            value = bits == 8 ? unchecked((uint)(sbyte)data) : data;
                            return 0;
                        }

                        //------------------------------------------------------------------- CD-ROM byte ports
                        case >= 0x0800 and <= 0x0803:
                        {
                            byte data = hw.cdrom.Read((int)(pAddr & 3));
                            value = bits == 8 ? unchecked((uint)(sbyte)data) : data;
                            return 0;
                        }

                        //------------------------------------------------------------------- Timer mode: clear reached flags on read
                        case >= 0x0104 and <= 0x0107:
                        case >= 0x0114 and <= 0x0117:
                        case >= 0x0124 and <= 0x0127:
                        {
                            byte data = (byte)(hw.timers.Read(pAddr & ~3u) >> ((int)(pAddr & 3) * 8));
                            value = bits == 8 ? unchecked((uint)(sbyte)data) : data;
                            return 0;
                        }

                        //------------------------------------------------------------------- DMA channel control mirrors
                        case >= 0x008C and <= 0x008F:
                        case >= 0x009C and <= 0x009F:
                        case >= 0x00AC and <= 0x00AF:
                        case >= 0x00BC and <= 0x00BF:
                        case >= 0x00CC and <= 0x00CF:
                        case >= 0x00DC and <= 0x00DF:
                        case >= 0x00EC and <= 0x00EF:
                            pAddr -= 4;
                            value = bits == 8 ? unchecked((uint)(sbyte)mem8[pAddr]) : mem8[pAddr];
                            return 0;

                        //------------------------------------------------------------------- Ordinary register backing
                        // Memory control
                        case >= 0x0000 and <= 0x0003:
                        case >= 0x0004 and <= 0x0007:
                        case >= 0x0008 and <= 0x000B:
                        case >= 0x000C and <= 0x000F:
                        case >= 0x0010 and <= 0x0013:
                        case >= 0x0014 and <= 0x0017:
                        case >= 0x0018 and <= 0x001B:
                        case >= 0x001C and <= 0x001F:
                        case >= 0x0020 and <= 0x0023:
                        case >= 0x0060 and <= 0x0063:
                        // SIO status / mode / baud
                        case >= 0x0044 and <= 0x0047:
                        case >= 0x0048 and <= 0x004B:
                        case >= 0x004C and <= 0x004F:
                        case >= 0x0054 and <= 0x0057:
                        case >= 0x0058 and <= 0x005B:
                        case >= 0x005C and <= 0x005F:
                        // Interrupt controller
                        case >= 0x0070 and <= 0x0073:
                        case >= 0x0074 and <= 0x0077:
                        // DMA registers
                        case >= 0x0080 and <= 0x0083:
                        case >= 0x0084 and <= 0x0087:
                        case >= 0x0088 and <= 0x008B:
                        case >= 0x0090 and <= 0x0093:
                        case >= 0x0094 and <= 0x0097:
                        case >= 0x0098 and <= 0x009B:
                        case >= 0x00A0 and <= 0x00A3:
                        case >= 0x00A4 and <= 0x00A7:
                        case >= 0x00A8 and <= 0x00AB:
                        case >= 0x00B0 and <= 0x00B3:
                        case >= 0x00B4 and <= 0x00B7:
                        case >= 0x00B8 and <= 0x00BB:
                        case >= 0x00C0 and <= 0x00C3:
                        case >= 0x00C4 and <= 0x00C7:
                        case >= 0x00C8 and <= 0x00CB:
                        case >= 0x00D0 and <= 0x00D3:
                        case >= 0x00D4 and <= 0x00D7:
                        case >= 0x00D8 and <= 0x00DB:
                        case >= 0x00E0 and <= 0x00E3:
                        case >= 0x00E4 and <= 0x00E7:
                        case >= 0x00E8 and <= 0x00EB:
                        case >= 0x00F0 and <= 0x00F3:
                        case >= 0x00F4 and <= 0x00F7:
                        // Timer count / target
                        case >= 0x0100 and <= 0x0103:
                        case >= 0x0108 and <= 0x010B:
                        case >= 0x0110 and <= 0x0113:
                        case >= 0x0118 and <= 0x011B:
                        case >= 0x0120 and <= 0x0123:
                        case >= 0x0128 and <= 0x012B:
                        // SPU register backing
                        case >= 0x0C00 and <= 0x0E7F:
                            value = bits == 8 ? unchecked((uint)(sbyte)mem8[pAddr]) : mem8[pAddr];
                            return 0;
                    }
                    break;
                }

                case 16:
                case 17:
                {
                    switch (pAddr)
                    {
                        // Expansion Regions 1 and 3: no external ROM/RAM connected.
                        case >= 0x1F000000u and <= 0x1F7FFFFFu:
                        case >= 0x1FA00000u and <= 0x1FBFFFFFu:
                            value = bits == 16 ? 0xFFFFFFFFu : 0xFFFFu;
                            return 0;

                        //------------------------------------------------------------------- SIO receive FIFO
                        case 0x0040:
                        case 0x0050:
                        {
                            ushort data = (ushort)hw.sio.Read(pAddr, bits);
                            value = bits == 16 ? unchecked((uint)(short)data) : data;
                            return 0;
                        }

                        //------------------------------------------------------------------- CD-ROM data FIFO (8-bit bus, two bytes)
                        case 0x0802:
                        {
                            uint data = hw.cdrom.Read(2);
                            data |= (uint)hw.cdrom.Read(2) << 8;
                            value = bits == 16 ? unchecked((uint)(short)data) : data;
                            return 0;
                        }

                        //------------------------------------------------------------------- Timer mode: clear reached flags on read
                        case 0x0104:
                        case 0x0106:
                        case 0x0114:
                        case 0x0116:
                        case 0x0124:
                        case 0x0126:
                        {
                            ushort data = (ushort)(hw.timers.Read(pAddr & ~3u) >> ((int)(pAddr & 2) * 8));
                            value = bits == 16 ? unchecked((uint)(short)data) : data;
                            return 0;
                        }

                        //------------------------------------------------------------------- DMA channel control mirrors
                        case 0x008C:
                        case 0x008E:
                        case 0x009C:
                        case 0x009E:
                        case 0x00AC:
                        case 0x00AE:
                        case 0x00BC:
                        case 0x00BE:
                        case 0x00CC:
                        case 0x00CE:
                        case 0x00DC:
                        case 0x00DE:
                        case 0x00EC:
                        case 0x00EE:
                            pAddr -= 4;
                            value = bits == 16 ? unchecked((uint)(short)mem16[pAddr >> 1]) : mem16[pAddr >> 1];
                            return 0;

                        //------------------------------------------------------------------- Ordinary register backing
                        // Memory control
                        case 0x0000:
                        case 0x0002:
                        case 0x0004:
                        case 0x0006:
                        case 0x0008:
                        case 0x000A:
                        case 0x000C:
                        case 0x000E:
                        case 0x0010:
                        case 0x0012:
                        case 0x0014:
                        case 0x0016:
                        case 0x0018:
                        case 0x001A:
                        case 0x001C:
                        case 0x001E:
                        case 0x0020:
                        case 0x0022:
                        case 0x0060:
                        case 0x0062:
                        // SIO status / mode / baud
                        case 0x0044:
                        case 0x0046:
                        case 0x0048:
                        case 0x004A:
                        case 0x004C:
                        case 0x004E:
                        case 0x0054:
                        case 0x0056:
                        case 0x0058:
                        case 0x005A:
                        case 0x005C:
                        case 0x005E:
                        // Interrupt controller
                        case 0x0070:
                        case 0x0072:
                        case 0x0074:
                        case 0x0076:
                        // DMA registers
                        case 0x0080:
                        case 0x0082:
                        case 0x0084:
                        case 0x0086:
                        case 0x0088:
                        case 0x008A:
                        case 0x0090:
                        case 0x0092:
                        case 0x0094:
                        case 0x0096:
                        case 0x0098:
                        case 0x009A:
                        case 0x00A0:
                        case 0x00A2:
                        case 0x00A4:
                        case 0x00A6:
                        case 0x00A8:
                        case 0x00AA:
                        case 0x00B0:
                        case 0x00B2:
                        case 0x00B4:
                        case 0x00B6:
                        case 0x00B8:
                        case 0x00BA:
                        case 0x00C0:
                        case 0x00C2:
                        case 0x00C4:
                        case 0x00C6:
                        case 0x00C8:
                        case 0x00CA:
                        case 0x00D0:
                        case 0x00D2:
                        case 0x00D4:
                        case 0x00D6:
                        case 0x00D8:
                        case 0x00DA:
                        case 0x00E0:
                        case 0x00E2:
                        case 0x00E4:
                        case 0x00E6:
                        case 0x00E8:
                        case 0x00EA:
                        case 0x00F0:
                        case 0x00F2:
                        case 0x00F4:
                        case 0x00F6:
                        // Timer count / target
                        case 0x0100:
                        case 0x0102:
                        case 0x0108:
                        case 0x010A:
                        case 0x0110:
                        case 0x0112:
                        case 0x0118:
                        case 0x011A:
                        case 0x0120:
                        case 0x0122:
                        case 0x0128:
                        case 0x012A:
                        // SPU register backing
                        case >= 0x0C00 and <= 0x0E7E:
                            value = bits == 16 ? unchecked((uint)(short)mem16[pAddr >> 1]) : mem16[pAddr >> 1];
                            return 0;
                    }
                    break;
                }

                case 32:
                {
                    switch (pAddr)
                    {
                        // Expansion Regions 1 and 3: no external ROM/RAM connected.
                        case >= 0x1F000000u and <= 0x1F7FFFFFu:
                        case >= 0x1FA00000u and <= 0x1FBFFFFFu:
                            value = 0xFFFFFFFFu;
                            return 0;

                        //------------------------------------------------------------------- SIO receive FIFO
                        case 0x0040:
                        case 0x0050:
                            value = hw.sio.Read(pAddr, bits);
                            return 0;

                        //------------------------------------------------------------------- GPU and MDEC
                        case 0x0810:
                        case 0x0814:
                        {
                            int result = hw.gpu.Read(pAddr, out value);
                            if (result < 0)
                            {
                                hw.LastError = hw.gpu.LastError;
                                return result;
                            }
                            // The final VRAM read releases the GPU input stage.
                            if (pAddr == 0x0810 && hw.gpu.DMAWriteReady &&
                                (RAM.HW_REGS[0xA8 >> 2] & 0x01000001u) == 0x01000001u)
                            {
                                result = hw.dmac.GPURequest();
                                if (result < 0) hw.LastError = hw.dmac.LastError;
                            }
                            return result;
                        }

                        case 0x0820:
                            value = hw.mdec.Read();
                            return 0;

                        case 0x0824:
                            value = hw.mdec.Status;
                            return 0;

                        //------------------------------------------------------------------- Timer mode: clear reached flags on read
                        case 0x0104:
                        case 0x0114:
                        case 0x0124:
                        {
                            value = hw.timers.Read(pAddr);
                            return 0;
                        }

                        //------------------------------------------------------------------- DMA channel control mirrors
                        case 0x008C:
                        case 0x009C:
                        case 0x00AC:
                        case 0x00BC:
                        case 0x00CC:
                        case 0x00DC:
                        case 0x00EC:
                            pAddr -= 4;
                            value = mem32[pAddr >> 2];
                            return 0;

                        //------------------------------------------------------------------- Ordinary register backing
                        // Memory control
                        case 0x0000:
                        case 0x0004:
                        case 0x0008:
                        case 0x000C:
                        case 0x0010:
                        case 0x0014:
                        case 0x0018:
                        case 0x001C:
                        case 0x0020:
                        case 0x0060:
                        // SIO status / mode / baud
                        case 0x0044:
                        case 0x0048:
                        case 0x004C:
                        case 0x0054:
                        case 0x0058:
                        case 0x005C:
                        // Interrupt controller
                        case 0x0070:
                        case 0x0074:
                        // DMA registers
                        case 0x0080:
                        case 0x0084:
                        case 0x0088:
                        case 0x0090:
                        case 0x0094:
                        case 0x0098:
                        case 0x00A0:
                        case 0x00A4:
                        case 0x00A8:
                        case 0x00B0:
                        case 0x00B4:
                        case 0x00B8:
                        case 0x00C0:
                        case 0x00C4:
                        case 0x00C8:
                        case 0x00D0:
                        case 0x00D4:
                        case 0x00D8:
                        case 0x00E0:
                        case 0x00E4:
                        case 0x00E8:
                        case 0x00F0:
                        case 0x00F4:
                        // Timer count / target
                        case 0x0100:
                        case 0x0108:
                        case 0x0110:
                        case 0x0118:
                        case 0x0120:
                        case 0x0128:
                        // SPU register backing
                        case >= 0x0C00 and <= 0x0E7C:
                            value = mem32[pAddr >> 2];
                            return 0;
                    }
                    break;
                }

            }

            value = 0;
            hw.LastError = $"Unimplemented PS1 hardware read {0x1F801000u + pAddr:X8} ({bits} bits).";
            return Processor.NotImplementedYet;
        }
    }
}
