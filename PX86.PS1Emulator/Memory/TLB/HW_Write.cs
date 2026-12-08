using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.Memory
{
    public unsafe partial class TLB
    {
        public bool FastBootPending;

        public int HW_Write(uint pAddr, byte* mem8, ushort* mem16, uint* mem32, int bits, uint value)
        {
            // Writes to the unpopulated timer-register region have no effect.
            if (pAddr is >= 0x012C and <= 0x013F && bits is 8 or 16 or 32)
                return 0;

            switch (bits)
            {
                case 8:
                {
                    byte data = (byte)value;

                    switch (pAddr)
                    {
                        // Expansion Region 2: no peripheral connected (except POST).
                        case >= 0x1000 and <= 0x1040:
                        case >= 0x1042 and <= 0x107F:
                        // Expansion Regions 1 and 3: no external ROM/RAM connected.
                        case >= 0x1F000000u and <= 0x1F7FFFFFu:
                        case >= 0x1FA00000u and <= 0x1FBFFFFFu:
                            return 0;

                        // Expansion Region 2: POST (write-only external boot status display)
                        case 0x1041:
                            mem8[pAddr] = data;
                            if (FastBootPending && data == 0x07)
                            {
                                FastBootPending = false;
                                return Processor.FastBootReturn;
                            }
                            return 0;

                        // SIO transmit FIFO
                        case 0x0040:
                        case 0x0050:
                            hw.sio.Write(pAddr, data);
                            return 0;

                        // Memory control
                        case <= 0x0023:
                        case 0x0060:
                        case 0x0061:
                        case 0x0062:
                        case 0x0063:
                        // DMA BCR
                        case >= 0x0084 and <= 0x0087:
                        case >= 0x0094 and <= 0x0097:
                        case >= 0x00A4 and <= 0x00A7:
                        case >= 0x00B4 and <= 0x00B7:
                        case >= 0x00C4 and <= 0x00C7:
                        case >= 0x00D4 and <= 0x00D7:
                        case >= 0x00E4 and <= 0x00E7:
                            mem8[pAddr] = data;
                            return 0;

                        // DPCR: channel enable can start a pending manual transfer.
                        case >= 0x00F0 and <= 0x00F3:
                            return hw.dmac.Write(0x00F0, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFu << ((int)(pAddr & 3) * 8));

                        // I_STAT: acknowledge pending interrupts
                        case >= 0x0070 and <= 0x0073:
                            mem8[pAddr] &= (byte)(data & (0x7FFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // I_MASK: interrupt enable
                        case >= 0x0074 and <= 0x0077:
                            mem8[pAddr] = (byte)(data & (0x7FFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // DMA MADR: 24-bit base address
                        case >= 0x0080 and <= 0x0083:
                        case >= 0x0090 and <= 0x0093:
                        case >= 0x00A0 and <= 0x00A3:
                        case >= 0x00B0 and <= 0x00B3:
                        case >= 0x00C0 and <= 0x00C3:
                        case >= 0x00D0 and <= 0x00D3:
                        case >= 0x00E0 and <= 0x00E3:
                            mem8[pAddr] = (byte)(data & (0xFFFFFFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // DMA CHCR and its mirrors
                        case >= 0x0088 and <= 0x008F:
                        case >= 0x0098 and <= 0x009F:
                        case >= 0x00A8 and <= 0x00AF:
                        case >= 0x00B8 and <= 0x00BF:
                        case >= 0x00C8 and <= 0x00CF:
                        case >= 0x00D8 and <= 0x00DF:
                        case >= 0x00E8 and <= 0x00EF:
                            return hw.dmac.Write(pAddr & ~7u, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFu << ((int)(pAddr & 3) * 8));

                        // DICR: DMA interrupt control and acknowledgment
                        case >= 0x00F4 and <= 0x00F7:
                            return hw.dmac.Write(pAddr & ~3u, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFu << ((int)(pAddr & 3) * 8));

                        // Timer count / target: 16-bit registers
                        case >= 0x0100 and <= 0x0103:
                        case >= 0x0108 and <= 0x010B:
                        case >= 0x0110 and <= 0x0113:
                        case >= 0x0118 and <= 0x011B:
                        case >= 0x0120 and <= 0x0123:
                        case >= 0x0128 and <= 0x012B:
                            mem8[pAddr] = (byte)(data & (0xFFFFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // Timer mode: reset counter and interrupt state
                        case >= 0x0104 and <= 0x0107:
                        case >= 0x0114 and <= 0x0117:
                        case >= 0x0124 and <= 0x0127:
                            hw.timers.Write(pAddr & ~3u, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFu << ((int)(pAddr & 3) * 8));
                            return 0;

                        // CD-ROM byte ports
                        case >= 0x0800 and <= 0x0803:
                        {
                            int result = hw.cdrom.Write((int)(pAddr & 3), data);
                            if (result < 0)
                                hw.LastError = hw.cdrom.LastError;
                            return result;
                        }
                    }
                    break;
                }

                case 16:
                {
                    ushort data = (ushort)value;

                    switch (pAddr)
                    {
                        // Expansion Regions 1 and 3: no external ROM/RAM connected.
                        case >= 0x1F000000u and <= 0x1F7FFFFFu:
                        case >= 0x1FA00000u and <= 0x1FBFFFFFu:
                            return 0;

                        // SIO transmit FIFO
                        case 0x0040:
                        case 0x0050:
                            hw.sio.Write(pAddr, (byte)data);
                            return 0;

                        // SIO control
                        case 0x004A:
                        case 0x005A:
                            hw.sio.WriteControl(pAddr, data);
                            return 0;

                        // SIO mode / baud
                        case 0x0048:
                        case 0x004E:
                        case 0x0058:
                        case 0x005C:
                        case 0x005E:
                            mem16[pAddr >> 1] = data;
                            return 0;

                        // SPU register side effects
                        case >= 0x0C0E and <= 0x0D7E when (pAddr & 15) == 14:
                        case 0x0DA4:
                        case 0x0D88:
                        case 0x0D8A:
                        case 0x0D8C:
                        case 0x0D8E:
                        case 0x0D9C:
                        case 0x0D9E:
                        case 0x0DA2:
                        case 0x0DA6:
                        case 0x0DA8:
                        case 0x0DAA:
                        case 0x0DAE:
                            hw.spu.Write(pAddr, data, mem16);
                            return 0;

                        // SPU register backing
                        case >= 0x0C00 and <= 0x0E7E:
                            mem16[pAddr >> 1] = data;
                            return 0;

                        // Memory control
                        case <= 0x0022:
                        case 0x0060:
                        case 0x0062:
                        // DMA BCR
                        case 0x0084:
                        case 0x0086:
                        case 0x0094:
                        case 0x0096:
                        case 0x00A4:
                        case 0x00A6:
                        case 0x00B4:
                        case 0x00B6:
                        case 0x00C4:
                        case 0x00C6:
                        case 0x00D4:
                        case 0x00D6:
                        case 0x00E4:
                        case 0x00E6:
                            mem16[pAddr >> 1] = data;
                            return 0;

                        // DPCR
                        case 0x00F0:
                        case 0x00F2:
                            return hw.dmac.Write(0x00F0, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFFFu << ((int)(pAddr & 3) * 8));

                        // I_STAT: acknowledge pending interrupts
                        case 0x0070:
                        case 0x0072:
                            mem16[pAddr >> 1] &= (ushort)(data & (0x7FFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // I_MASK: interrupt enable
                        case 0x0074:
                        case 0x0076:
                            mem16[pAddr >> 1] = (ushort)(data & (0x7FFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // DMA MADR: 24-bit base address
                        case 0x0080:
                        case 0x0082:
                        case 0x0090:
                        case 0x0092:
                        case 0x00A0:
                        case 0x00A2:
                        case 0x00B0:
                        case 0x00B2:
                        case 0x00C0:
                        case 0x00C2:
                        case 0x00D0:
                        case 0x00D2:
                        case 0x00E0:
                        case 0x00E2:
                            mem16[pAddr >> 1] = (ushort)(data & (0xFFFFFFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // DMA CHCR and its mirrors
                        case 0x0088:
                        case 0x008A:
                        case 0x0098:
                        case 0x009A:
                        case 0x00A8:
                        case 0x00AA:
                        case 0x00B8:
                        case 0x00BA:
                        case 0x00C8:
                        case 0x00CA:
                        case 0x00D8:
                        case 0x00DA:
                        case 0x00E8:
                        case 0x00EA:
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
                            return hw.dmac.Write(pAddr & ~7u, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFFFu << ((int)(pAddr & 3) * 8));

                        // DICR: DMA interrupt control and acknowledgment
                        case 0x00F4:
                        case 0x00F6:
                            return hw.dmac.Write(pAddr & ~3u, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFFFu << ((int)(pAddr & 3) * 8));

                        // Timer count / target: 16-bit registers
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
                            mem16[pAddr >> 1] = (ushort)(data & (0xFFFFu >> ((int)(pAddr & 3) * 8)));
                            return 0;

                        // Timer mode: reset counter and interrupt state
                        case 0x0104:
                        case 0x0106:
                        case 0x0114:
                        case 0x0116:
                        case 0x0124:
                        case 0x0126:
                            hw.timers.Write(pAddr & ~3u, (uint)data << ((int)(pAddr & 3) * 8),
                                0xFFFFu << ((int)(pAddr & 3) * 8));
                            return 0;

                    }
                    break;
                }

                case 32:
                {
                    uint data = value;

                    switch (pAddr)
                    {
                        // Expansion Regions 1 and 3: no external ROM/RAM connected.
                        case >= 0x1F000000u and <= 0x1F7FFFFFu:
                        case >= 0x1FA00000u and <= 0x1FBFFFFFu:
                            return 0;

                        // SIO transmit FIFO
                        case 0x0040:
                        case 0x0050:
                            hw.sio.Write(pAddr, (byte)data);
                            return 0;

                        // SIO mode / control
                        case 0x0048:
                        case 0x0058:
                            mem16[pAddr >> 1] = (ushort)data;
                            hw.sio.WriteControl(pAddr + 2, (ushort)(data >> 16));
                            return 0;

                        case 0x004C:
                        case 0x005C:
                            mem32[pAddr >> 2] = data;
                            return 0;

                        // MDEC command / control
                        case 0x0820:
                            hw.mdec.Write(data);
                            return 0;
                        case 0x0824:
                            hw.mdec.WriteControl(data);
                            return 0;

                        // SPU register pairs with side effects
                        case 0x0D88:
                        case 0x0D8C:
                        case 0x0D9C:
                        case 0x0DA8:
                            hw.spu.Write(pAddr, (ushort)data, mem16);
                            hw.spu.Write(pAddr + 2, (ushort)(data >> 16), mem16);
                            return 0;

                        case 0x0DA0:
                        case 0x0DA4:
                        case >= 0x0C0C and <= 0x0D7C when (pAddr & 15) == 12:
                            hw.spu.Write(pAddr, (ushort)data, mem16);
                            hw.spu.Write(pAddr + 2, (ushort)(data >> 16), mem16);
                            return 0;

                        case 0x0DAC:
                            mem16[pAddr >> 1] = (ushort)data;
                            return 0;

                        // SPU register backing
                        case >= 0x0C00 and <= 0x0E7C:
                            mem32[pAddr >> 2] = data;
                            return 0;

                        // Memory control
                        case <= 0x0020:
                        case 0x0060:
                        // DMA BCR
                        case 0x0084:
                        case 0x0094:
                        case 0x00A4:
                        case 0x00B4:
                        case 0x00C4:
                        case 0x00D4:
                        case 0x00E4:
                            mem32[pAddr >> 2] = data;
                            return 0;

                        // DPCR
                        case 0x00F0:
                            return hw.dmac.Write(pAddr, data, 0xFFFFFFFFu);

                        // I_STAT: acknowledge pending interrupts
                        case 0x0070:
                            mem32[pAddr >> 2] &= data & 0x7FFu;
                            return 0;

                        // I_MASK: interrupt enable
                        case 0x0074:
                            mem32[pAddr >> 2] = data & 0x7FFu;
                            return 0;

                        // DMA MADR: 24-bit base address
                        case 0x0080:
                        case 0x0090:
                        case 0x00A0:
                        case 0x00B0:
                        case 0x00C0:
                        case 0x00D0:
                        case 0x00E0:
                            mem32[pAddr >> 2] = data & 0xFFFFFFu;
                            return 0;

                        // DMA CHCR and its mirrors
                        case 0x0088:
                        case 0x0098:
                        case 0x00A8:
                        case 0x00B8:
                        case 0x00C8:
                        case 0x00D8:
                        case 0x00E8:
                        case 0x008C:
                        case 0x009C:
                        case 0x00AC:
                        case 0x00BC:
                        case 0x00CC:
                        case 0x00DC:
                        case 0x00EC:
                            return hw.dmac.Write(pAddr & ~4u, data, 0xFFFFFFFFu);

                        // DICR: DMA interrupt control and acknowledgment
                        case 0x00F4:
                            return hw.dmac.Write(pAddr, data, 0xFFFFFFFFu);

                        // Timer count / target: 16-bit registers
                        case 0x0100:
                        case 0x0108:
                        case 0x0110:
                        case 0x0118:
                        case 0x0120:
                        case 0x0128:
                            mem32[pAddr >> 2] = data & 0xFFFFu;
                            return 0;

                        // Timer mode: reset counter and interrupt state
                        case 0x0104:
                        case 0x0114:
                        case 0x0124:
                            hw.timers.Write(pAddr, data, 0xFFFFFFFFu);
                            return 0;

                        // GP0 / GP1
                        case 0x0810:
                        case 0x0814:
                        {
                            int result = hw.gpu.Write(pAddr, data);
                            if (result < 0)
                            {
                                hw.LastError = hw.gpu.LastError;
                                return result;
                            }
                            // GP1 reset, command-buffer reset, or direction change may
                            // release DREQ for a transfer which is already armed.
                            if (pAddr == 0x0814 && (data >> 24) is 0u or 1u or 4u)
                            {
                                result = hw.dmac.GPURequest();
                                if (result < 0)
                                    hw.LastError = hw.dmac.LastError;
                            }
                            return result;
                        }
                    }
                    break;
                }

            }

            hw.LastError = $"Unimplemented PS1 hardware write {0x1F801000u + pAddr:X8} ({bits} bits, value {value:X8}).";
            return Processor.NotImplementedYet;
        }
    }
}
