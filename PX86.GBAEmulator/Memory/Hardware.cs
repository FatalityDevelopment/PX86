using MainCPU = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator.Memory
{
    public sealed unsafe partial class Bus
    {
        private uint ReadHardware(uint address, int bits)
        {
            int offset = (int)(address & 0xffffff);
            uint value = 0;
            int width = bits >> 3;

            for (int i = 0; i < width; i++)
            {
                int current = offset + i;
                byte data;

                if (current >= 0x400)
                {
                    data = (byte)(OpenBus >> ((current & 3) * 8));
                }
                else if (current is 0x128 or 0x129)
                {
                    data = ReadSerialControlByte(current);
                }
                else if (current is 0x130 or 0x131)
                {
                    data = (byte)((~controllers.Live & 0x3ff) >> ((current & 1) * 8));
                }
                else if (current >= 0x90 && current <= 0x9f)
                {
                    data = apu.ReadWave(current - 0x90);
                }
                else if (current >= 0x100 && current < 0x110 && (current & 3) < 2)
                {
                    data = (byte)(timers.Counter[(current - 0x100) / 4] >> ((current & 1) * 8));
                }
                else if (current is 0x200 or 0x201)
                {
                    data = (byte)(cpuio.IE >> ((current & 1) * 8));
                }
                else if (current is 0x202 or 0x203)
                {
                    data = (byte)(cpuio.IF >> ((current & 1) * 8));
                }
                else if (current is 0x204 or 0x205)
                {
                    data = (byte)(cpuio.WAITCNT >> ((current & 1) * 8));
                }
                else if (current == 0x208)
                {
                    data = (byte)(cpuio.IME ? 1 : 0);
                }
                else
                {
                    // Read masks belong to the register bus; write-only ports
                    // expose the current bus lane rather than their backing storage.
                    int mask = current switch
                    {
                        0x00 or 0x01 or 0x04 or 0x05 or 0x06 or 0x08 or 0x0A or 0x0C or 0x0E => 0xFF,
                        0x02 => 1,
                        0x03 or 0x07 => 0,
                        0x09 or 0x0B => 0xDF,
                        0x0D or 0x0F => 0xFF,
                        >= 0x48 and <= 0x4B => 0x3F,
                        0x50 => 0xFF,
                        0x51 => 0x3F,
                        0x52 or 0x53 => 0x1F,
                        0x60 => 0x7F,
                        0x62 or 0x68 => 0xC0,
                        0x63 or 0x69 or 0x79 or 0x7C or 0x80 or 0x81 or 0x83 => 0xFF,
                        0x65 or 0x6D or 0x75 or 0x7D => 0x40,
                        0x70 or 0x73 => 0xE0,
                        0x82 => 0x0F,
                        0x84 => 0x8F,
                        0x88 => 0xFE,
                        0x89 => 0xC3,
                        0x61 or 0x64 or 0x66 or 0x67 or 0x6C or 0x6E or 0x6F or 0x71 or 0x72 or 0x74
                            or 0x76 or 0x77 or 0x78 or 0x7A or 0x7B or 0x7E or 0x7F or 0x85 or 0x86 or 0x87 => 0,
                        0xBA or 0xC6 or 0xD2 => 0xE0,
                        0xBB or 0xC7 or 0xD3 => 0xF7,
                        0xDE => 0xE0,
                        0xDF => 0xFF,
                        0xB8 or 0xB9 or 0xC4 or 0xC5 or 0xD0 or 0xD1 or 0xDC or 0xDD => 0,
                        0x102 => 0xC3,
                        0x106 or 0x10A or 0x10E => 0xC7,
                        0x103 or 0x107 or 0x10B or 0x10F or 0x209 or 0x20A or 0x20B => 0,
                        >= 0x120 and <= 0x12B => 0xFF,
                        0x132 => 0xFF,
                        0x133 => 0xC3,
                        0x134 or 0x135 or 0x140 or 0x141 or 0x150 or 0x151 or 0x152 or 0x153
                            or 0x154 or 0x155 or 0x156 or 0x157 or 0x158 or 0x159 => 0xFF,
                        0x300 => 1,
                        _ => -1
                    };
                    data = mask < 0 ? (byte)(OpenBus >> ((current & 3) * 8)) : (byte)(Registers[current] & mask);
                }

                value |= (uint)data << (i * 8);
            }

            return value;
        }

        private void WriteHardware(MainCPU cpu, uint address, uint value, int bits)
        {
            int offset = (int)(address & 0xffffff);
            for (int i = 0; i < bits / 8; i++)
            {
                int current = offset + i;
                if (current >= 0x400 || current is (6 or 7 or 0x130 or 0x131))
                    continue;

                byte data = (byte)(value >> (i * 8));
                byte previous = Registers[current];

                if (current >= 0x60 && current <= 0xa7)
                    apu.ClockOscillators();

                if (current == 4)
                    data = (byte)((data & 0xf8) | (previous & 7));

                if (current is 0x202 or 0x203)
                {
                    cpuio.IF &= (ushort)~(data << ((current & 1) * 8));
                    continue;
                }

                Registers[current] = data;
                if ((current >= 0x82 && current <= 0x84) || (current >= 0x100 && current < 0x110))
                    soundEventClock = -1;
                if (current is 0x200 or 0x201)
                    cpuio.IE = (ushort)(ReadRegister16(0x200) & 0x3fff);

                if (current is 0x204 or 0x205)
                {
                    cpuio.WAITCNT = (ushort)(ReadRegister16(0x204) & 0x7fff);
                    UpdateWaitStates();
                }

                if (current == 0x208)
                    cpuio.IME = (data & 1) != 0;

                if (current == 0x301)
                {
                    cpu.runState->Stopped = (data & 128) != 0;
                    cpu.runState->Halted = !cpu.runState->Stopped;
                }

                if (current >= 0x100 && current < 0x110)
                    timers.Write(current, data, previous);

                if (current >= 0xb0 && current < 0xe0 && (current - 0xb0) % 12 == 11)
                    dmac.Control(cpu, (current - 0xb0) / 12, previous);

                if (current >= 0x60 && current <= 0xa7)
                    apu.Write(current, data);

                if (current >= 0x28 && current <= 0x3f)
                    ppu.WriteReference(current);

                if (current is 0x132 or 0x133)
                    controllers.CheckIRQ();
            }
            // SIOCNT is a 16-bit register. A halfword write must update both
            // bytes before START is interpreted, or multiplayer mode can be
            // decoded using the previous high byte.
            if (offset <= 0x128 && offset + bits / 8 > 0x128)
                SerialControlWritten(0x128);
        }

        public ushort ReadRegister16(int offset)
        {
            return (ushort)(Registers[offset] | Registers[offset + 1] << 8);
        }

        public uint ReadRegister32(int offset)
        {
            return (uint)(ReadRegister16(offset) | ReadRegister16(offset + 2) << 16);
        }
    }
}
