using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        private unsafe sealed partial class NoBios
        {
            private int IntrWait()
            {
                uint mask = cpu.GPr[1].u32;
                bool clear = cpu.GPr[0].u32 != 0;
                if (mask == 0 || (mask & ~0x3fffu) != 0)
                {
                    cpu.LastError = $"GBA HLE IntrWait: invalid interrupt mask 0x{mask:X8}.";
                    return HardwareUnavailable;
                }

                if (clear)
                {
                    ushort previous = (ushort)(RAM.IWRAM[0x7ff8] | (RAM.IWRAM[0x7ff9] << 8));
                    previous &= (ushort)~mask;
                    RAM.IWRAM[0x7ff8] = (byte)previous;
                    RAM.IWRAM[0x7ff9] = (byte)(previous >> 8);
                }

                cpu.bus.cpuio.IME = true;
                WaitMask = (ushort)mask;
                WaitCompleted();
                return 0;
            }

            private int VBlankIntrWait()
            {
                uint mask = 1u;
                bool clear = true;
                if (mask == 0 || (mask & ~0x3fffu) != 0)
                {
                    cpu.LastError = $"GBA HLE IntrWait: invalid interrupt mask 0x{mask:X8}.";
                    return HardwareUnavailable;
                }

                if (clear)
                {
                    ushort previous = (ushort)(RAM.IWRAM[0x7ff8] | (RAM.IWRAM[0x7ff9] << 8));
                    previous &= (ushort)~mask;
                    RAM.IWRAM[0x7ff8] = (byte)previous;
                    RAM.IWRAM[0x7ff9] = (byte)(previous >> 8);
                }

                cpu.bus.cpuio.IME = true;
                WaitMask = (ushort)mask;
                WaitCompleted();
                return 0;
            }

            private int Div()
            {
                int numerator = (int)cpu.GPr[0].u32;
                int denominator = (int)cpu.GPr[1].u32;
                if (denominator == 0)
                {
                    cpu.GPr[0].u32 = numerator < 0 ? 0x80000000u : 0x7FFFFFFFu;
                    cpu.GPr[1].u32 = (uint)numerator;
                    cpu.GPr[3].u32 = cpu.GPr[0].u32;
                    return 0;
                }

                long quotient = (long)numerator / denominator;
                cpu.GPr[0].u32 = (uint)quotient;
                cpu.GPr[1].u32 = (uint)((long)numerator % denominator);
                cpu.GPr[3].u32 = (uint)Math.Abs(quotient);
                return 0;
            }

            private int DivArm()
            {
                int numerator = (int)cpu.GPr[1].u32;
                int denominator = (int)cpu.GPr[0].u32;
                if (denominator == 0)
                {
                    cpu.GPr[0].u32 = numerator < 0 ? 0x80000000u : 0x7FFFFFFFu;
                    cpu.GPr[1].u32 = (uint)numerator;
                    cpu.GPr[3].u32 = cpu.GPr[0].u32;
                    return 0;
                }

                long quotient = (long)numerator / denominator;
                cpu.GPr[0].u32 = (uint)quotient;
                cpu.GPr[1].u32 = (uint)((long)numerator % denominator);
                cpu.GPr[3].u32 = (uint)Math.Abs(quotient);
                return 0;
            }

            private int CpuSet()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                uint flags = cpu.GPr[2].u32;
                bool fill = (flags & 0x01000000) != 0;
                int width = (flags & 0x04000000) != 0 ? 32 : 16;
                uint count = flags & 0x1fffffu;
                source &= width == 32 ? ~3u : ~1u;
                destination &= width == 32 ? ~3u : ~1u;
                uint fillValue = 0;
                if (fill && count != 0)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, width);
                    fillValue = cpu.GPr[DATA].u32;
                }

                for (uint i = 0; i < count; i++)
                {
                    if (fill)
                    {
                        cpu.GPr[DATA].u32 = fillValue;
                    }
                    else
                    {
                        cpu.bus.Read_CPU(cpu, source + i * (uint)(width / 8), DATA, width, i != 0);
                    }

                    cpu.bus.Write_CPU(cpu, destination + i * (uint)(width / 8), DATA, width, i != 0);
                }

                return 0;
            }

            private int CpuFastSet()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                uint flags = cpu.GPr[2].u32;
                bool fill = (flags & 0x01000000) != 0;
                int width = 32;
                uint count = flags & 0x1fffffu;
                count = (count + 7) & ~7u;
                source &= width == 32 ? ~3u : ~1u;
                destination &= width == 32 ? ~3u : ~1u;
                uint fillValue = 0;
                if (fill && count != 0)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, width);
                    fillValue = cpu.GPr[DATA].u32;
                }

                for (uint i = 0; i < count; i++)
                {
                    if (fill)
                    {
                        cpu.GPr[DATA].u32 = fillValue;
                    }
                    else
                    {
                        cpu.bus.Read_CPU(cpu, source + i * (uint)(width / 8), DATA, width, i != 0);
                    }

                    cpu.bus.Write_CPU(cpu, destination + i * (uint)(width / 8), DATA, width, i != 0);
                }

                return 0;
            }

            private int LZ77UnCompWram()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint header = cpu.GPr[DATA].u32;
                source += 4;
                if ((header & 255) != 0x10 || (header >> 8) > 0x200000)
                {
                    cpu.LastError = "GBA HLE LZ77: invalid compression header.";
                    return HardwareUnavailable;
                }

                uint length = header >> 8;
                uint position = 0;
                while (position < length)
                {
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    uint flags = cpu.GPr[DATA].u32;
                    for (int bit = 7; bit >= 0 && position < length; bit--)
                    {
                        if ((flags & (1u << bit)) == 0)
                        {
                            cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                            cpu.bus.Write_CPU(cpu, destination + position, DATA, 8);
                            position++;
                            continue;
                        }

                        cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                        uint token = cpu.GPr[DATA].u32 << 8;
                        cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                        token |= cpu.GPr[DATA].u32;
                        int count = (int)(token >> 12) + 3;
                        uint distance = (token & 0xfff) + 1;
                        if (distance > position)
                        {
                            cpu.LastError = "GBA HLE LZ77: back-reference outside decoded output.";
                            return HardwareUnavailable;
                        }

                        while (count-- > 0 && position < length)
                        {
                            uint prior = position - distance;
                            cpu.bus.Read_CPU(cpu, destination + prior, DATA, 8);
                            cpu.bus.Write_CPU(cpu, destination + position, DATA, 8);
                            position++;
                        }
                    }
                }

                return 0;
            }

            private int LZ77UnCompVram()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint header = cpu.GPr[DATA].u32;
                source += 4;
                if ((header & 255) != 0x10 || (header >> 8) > 0x200000)
                {
                    cpu.LastError = "GBA HLE LZ77: invalid compression header.";
                    return HardwareUnavailable;
                }

                uint length = header >> 8;
                uint position = 0;
                ushort pending = 0;
                while (position < length)
                {
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    uint flags = cpu.GPr[DATA].u32;
                    for (int bit = 7; bit >= 0 && position < length; bit--)
                    {
                        if ((flags & (1u << bit)) == 0)
                        {
                            cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                            byte outputByte = (byte)cpu.GPr[DATA].u32;
                            if ((position & 1) == 0)
                            {
                                pending = outputByte;
                            }
                            else
                            {
                                cpu.GPr[DATA].u32 = (uint)(pending | (outputByte << 8));
                                cpu.bus.Write_CPU(cpu, destination + (position & ~1u), DATA, 16);
                            }

                            position++;
                            continue;
                        }

                        cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                        uint token = cpu.GPr[DATA].u32 << 8;
                        cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                        token |= cpu.GPr[DATA].u32;
                        int count = (int)(token >> 12) + 3;
                        uint distance = (token & 0xfff) + 1;
                        if (distance > position)
                        {
                            cpu.LastError = "GBA HLE LZ77: back-reference outside decoded output.";
                            return HardwareUnavailable;
                        }

                        while (count-- > 0 && position < length)
                        {
                            uint prior = position - distance;
                            byte value;
                            if ((position & 1) != 0 && prior == position - 1)
                            {
                                value = (byte)pending;
                            }
                            else
                            {
                                cpu.bus.Read_CPU(cpu, destination + prior, DATA, 8);
                                value = (byte)cpu.GPr[DATA].u32;
                            }

                            if ((position & 1) == 0)
                            {
                                pending = value;
                            }
                            else
                            {
                                cpu.GPr[DATA].u32 = (uint)(pending | (value << 8));
                                cpu.bus.Write_CPU(cpu, destination + (position & ~1u), DATA, 16);
                            }

                            position++;
                        }
                    }
                }

                if ((position & 1) != 0)
                {
                    cpu.GPr[DATA].u32 = pending;
                    cpu.bus.Write_CPU(cpu, destination + (position & ~1u), DATA, 16);
                }

                return 0;
            }

            private int RLUnCompWram()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint header = cpu.GPr[DATA].u32;
                source += 4;
                if ((header & 255) != 0x30 || (header >> 8) > 0x200000)
                {
                    cpu.LastError = "GBA HLE RLE: invalid compression header.";
                    return HardwareUnavailable;
                }

                uint length = header >> 8;
                uint position = 0;
                while (position < length)
                {
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    uint control = cpu.GPr[DATA].u32;
                    int count = (int)(control & 0x7f) + ((control & 0x80) != 0 ? 3 : 1);
                    if ((control & 0x80) != 0)
                    {
                        cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                        byte value = (byte)cpu.GPr[DATA].u32;
                        for (int i = 0; i < count && position < length; i++)
                        {
                            cpu.GPr[DATA].u32 = value;
                            cpu.bus.Write_CPU(cpu, destination + position, DATA, 8);
                            position++;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < count && position < length; i++)
                        {
                            cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                            cpu.bus.Write_CPU(cpu, destination + position, DATA, 8);
                            position++;
                        }
                    }
                }

                return 0;
            }

            private int RLUnCompVram()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint header = cpu.GPr[DATA].u32;
                source += 4;
                if ((header & 255) != 0x30 || (header >> 8) > 0x200000)
                {
                    cpu.LastError = "GBA HLE RLE: invalid compression header.";
                    return HardwareUnavailable;
                }

                uint length = header >> 8;
                uint position = 0;
                ushort pending = 0;
                while (position < length)
                {
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    uint control = cpu.GPr[DATA].u32;
                    int count = (int)(control & 0x7f) + ((control & 0x80) != 0 ? 3 : 1);
                    if ((control & 0x80) != 0)
                    {
                        cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                        byte value = (byte)cpu.GPr[DATA].u32;
                        for (int i = 0; i < count && position < length; i++)
                        {
                            byte outputByte = value;
                            if ((position & 1) == 0)
                            {
                                pending = outputByte;
                            }
                            else
                            {
                                cpu.GPr[DATA].u32 = (uint)(pending | (outputByte << 8));
                                cpu.bus.Write_CPU(cpu, destination + (position & ~1u), DATA, 16);
                            }

                            position++;
                        }
                    }
                    else
                    {
                        for (int i = 0; i < count && position < length; i++)
                        {
                            cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                            byte outputByte2 = (byte)cpu.GPr[DATA].u32;
                            if ((position & 1) == 0)
                            {
                                pending = outputByte2;
                            }
                            else
                            {
                                cpu.GPr[DATA].u32 = (uint)(pending | (outputByte2 << 8));
                                cpu.bus.Write_CPU(cpu, destination + (position & ~1u), DATA, 16);
                            }

                            position++;
                        }
                    }
                }

                if ((position & 1) != 0)
                {
                    cpu.GPr[DATA].u32 = pending;
                    cpu.bus.Write_CPU(cpu, destination + (position & ~1u), DATA, 16);
                }

                return 0;
            }

            private int RegisterRamReset()
            {
                uint flags = cpu.GPr[0].u32;
                cpu.GPr[DATA].u32 = 0x80;
                cpu.bus.Write_CPU(cpu, 0x04000000, DATA, 16);
                if ((flags & 1) != 0)
                {
                    Array.Clear(RAM.EWRAM);
                }

                if ((flags & 2) != 0)
                {
                    Array.Clear(RAM.IWRAM, 0, RAM.IWRAM.Length - 0x200);
                }

                if ((flags & 4) != 0)
                {
                    Array.Clear(RAM.Palette);
                }

                if ((flags & 8) != 0)
                {
                    Array.Clear(RAM.VRAM);
                }

                if ((flags & 16) != 0)
                {
                    Array.Clear(RAM.OAM);
                }

                if ((flags & 0x20) != 0)
                {
                    Array.Clear(cpu.bus.Registers, 0x120, 0x40);
                }

                if ((flags & 0x40) != 0)
                {
                    cpu.bus.apu.Reset();
                }

                if ((flags & 0x80) != 0)
                {
                    cpu.bus.cpuio.Reset();
                    cpu.bus.dmac.Reset();
                    cpu.bus.timers.Reset();
                    cpu.bus.ppu.ResetRegisters();
                }

                return 0;
            }

            private int Halt()
            {
                cpu.runState->Halted = true;
                return 0;
            }

            private int Stop()
            {
                cpu.runState->Stopped = true;
                return 0;
            }

            private int Sqrt()
            {
                cpu.GPr[0].u32 = (uint)Math.Sqrt(cpu.GPr[0].u32);
                return 0;
            }

            private int GetBiosChecksum()
            {
                cpu.GPr[0].u32 = 0xBAAE187F;
                return 0;
            }

            private int SoftReset()
            {
                bool startInRAM = RAM.IWRAM[0x7ffa] != 0;
                Array.Clear(RAM.IWRAM, 0x7e00, 0x200);
                cpu.SetStatus(0x13);
                cpu.GPr[SP].u32 = 0x03007fe0;
                cpu.SetStatus(0x12);
                cpu.GPr[SP].u32 = 0x03007fa0;
                cpu.SetStatus(0x1f);
                cpu.GPr[SP].u32 = 0x03007f00;
                WaitMask = 0;
                IRQActive = false;
                cpu.runState->Halted = false;
                cpu.runState->Stopped = false;
                cpu.runState->Address = (startInRAM ? 0x02000000u : 0x08000000u) & ((*cpu.CPSR & T) != 0 ? ~1u : ~3u);
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, (*cpu.CPSR & T) != 0 ? 16 : 32, true);
                return 0;
            }

            private int BgAffineSet()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                uint count = cpu.GPr[2].u32;
                for (uint index = 0; index < count; index++)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 32);
                    int originX = (int)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 4, DATA, 32);
                    int originY = (int)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 8, DATA, 16);
                    int screenX = (short)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 10, DATA, 16);
                    int screenY = (short)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 12, DATA, 16);
                    int scaleX = (short)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 14, DATA, 16);
                    int scaleY = (short)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 16, DATA, 16);
                    int angle = (int)(cpu.GPr[DATA].u32 >> 8);
                    int sine = (int)(Math.Sin(((angle) & 255) * (Math.PI / 128)) * 16384);
                    int cosine = (int)(Math.Sin(((angle + 64) & 255) * (Math.PI / 128)) * 16384);
                    int pa = scaleX * cosine >> 14;
                    int pb = -(scaleX * sine >> 14);
                    int pc = scaleY * sine >> 14;
                    int pd = scaleY * cosine >> 14;
                    cpu.GPr[DATA].u32 = (uint)pa;
                    cpu.bus.Write_CPU(cpu, destination, DATA, 16);
                    cpu.GPr[DATA].u32 = (uint)pb;
                    cpu.bus.Write_CPU(cpu, destination + 2, DATA, 16);
                    cpu.GPr[DATA].u32 = (uint)pc;
                    cpu.bus.Write_CPU(cpu, destination + 4, DATA, 16);
                    cpu.GPr[DATA].u32 = (uint)pd;
                    cpu.bus.Write_CPU(cpu, destination + 6, DATA, 16);
                    cpu.GPr[DATA].u32 = (uint)(originX - pa * screenX - pb * screenY);
                    cpu.bus.Write_CPU(cpu, destination + 8, DATA, 32);
                    cpu.GPr[DATA].u32 = (uint)(originY - pc * screenX - pd * screenY);
                    cpu.bus.Write_CPU(cpu, destination + 12, DATA, 32);
                    source += 20;
                    destination += 16;
                }

                return 0;
            }

            private int ObjAffineSet()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                uint count = cpu.GPr[2].u32;
                uint stride = cpu.GPr[3].u32;
                for (uint index = 0; index < count; index++)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 16);
                    int scaleX = (short)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 2, DATA, 16);
                    int scaleY = (short)cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, source + 4, DATA, 16);
                    int angle = (int)(cpu.GPr[DATA].u32 >> 8);
                    int sine = (int)(Math.Sin(((angle) & 255) * (Math.PI / 128)) * 16384);
                    int cosine = (int)(Math.Sin(((angle + 64) & 255) * (Math.PI / 128)) * 16384);
                    cpu.GPr[DATA].u32 = (uint)(scaleX * cosine >> 14);
                    cpu.bus.Write_CPU(cpu, destination, DATA, 16);
                    cpu.GPr[DATA].u32 = (uint)-(scaleX * sine >> 14);
                    cpu.bus.Write_CPU(cpu, destination + stride, DATA, 16);
                    cpu.GPr[DATA].u32 = (uint)(scaleY * sine >> 14);
                    cpu.bus.Write_CPU(cpu, destination + stride * 2, DATA, 16);
                    cpu.GPr[DATA].u32 = (uint)(scaleY * cosine >> 14);
                    cpu.bus.Write_CPU(cpu, destination + stride * 3, DATA, 16);
                    source += 8;
                    destination += stride * 4;
                }

                return 0;
            }

            // BIOS SWI 09: exact Q14 polynomial used by the firmware, with 32-bit wraparound.
            private int ArcTan()
            {
                int x = (int)cpu.GPr[0].u32;
                int squared = unchecked(x * x);
                int t = -(squared >> 14);
                int result = 169;
                result = unchecked((result * t >> 14) + 912);
                result = unchecked((result * t >> 14) + 2332);
                result = unchecked((result * t >> 14) + 4022);
                result = unchecked((result * t >> 14) + 5802);
                result = unchecked((result * t >> 14) + 8321);
                result = unchecked((result * t >> 14) + 13905);
                result = unchecked((result * t >> 14) + 41721);
                cpu.GPr[0].u32 = (uint)unchecked(result * x >> 16);
                return 0;
            }

            // BIOS SWI 0A: octant selection with the firmware's Q14 atan approximation.
            private int ArcTan2()
            {
                int x = (int)cpu.GPr[0].u32;
                int y = (int)cpu.GPr[1].u32;
                if (y == 0)
                {
                    cpu.GPr[0].u32 = x >= 0 ? 0u : 0x8000u;
                    return 0;
                }

                if (x == 0)
                {
                    cpu.GPr[0].u32 = y >= 0 ? 0x4000u : 0xC000u;
                    return 0;
                }

                int ratio;
                int offset;
                bool subtract;
                if (x >= 0 && y > 0)
                {
                    if (x >= y)
                    {
                        ratio = unchecked(y << 14) / x;
                        offset = 0;
                        subtract = false;
                    }
                    else
                    {
                        ratio = unchecked(x << 14) / y;
                        offset = 0x4000;
                        subtract = true;
                    }
                }
                else
                {
                    if (x < 0 && y > 0)
                    {
                        if (-(long)x < y)
                        {
                            ratio = unchecked(x << 14) / y;
                            offset = 0x4000;
                            subtract = true;
                        }
                        else
                        {
                            ratio = unchecked(y << 14) / x;
                            offset = 0x8000;
                            subtract = false;
                        }
                    }
                    else
                    {
                        if (x < 0)
                        {
                            if (-(long)x > -(long)y)
                            {
                                ratio = unchecked(y << 14) / x;
                                offset = 0x8000;
                                subtract = false;
                            }
                            else
                            {
                                ratio = unchecked(x << 14) / y;
                                offset = 0xC000;
                                subtract = true;
                            }
                        }
                        else
                        {
                            if (x <= -(long)y)
                            {
                                ratio = unchecked(x << 14) / y;
                                offset = 0xC000;
                                subtract = true;
                            }
                            else
                            {
                                ratio = unchecked(y << 14) / x;
                                offset = 0x10000;
                                subtract = false;
                            }
                        }
                    }
                }

                int t = -(unchecked(ratio * ratio) >> 14);
                int polynomial = 169;
                polynomial = unchecked((polynomial * t >> 14) + 912);
                polynomial = unchecked((polynomial * t >> 14) + 2332);
                polynomial = unchecked((polynomial * t >> 14) + 4022);
                polynomial = unchecked((polynomial * t >> 14) + 5802);
                polynomial = unchecked((polynomial * t >> 14) + 8321);
                polynomial = unchecked((polynomial * t >> 14) + 13905);
                polynomial = unchecked((polynomial * t >> 14) + 41721);
                int angle = unchecked(polynomial * ratio >> 16);
                cpu.GPr[0].u32 = (uint)((subtract ? offset - angle : offset + angle) & 0xFFFF);
                return 0;
            }

            // BIOS SWI 10: expand packed source units into 32-bit destination words.
            private int BitUnPack()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                uint info = cpu.GPr[2].u32;
                cpu.bus.Read_CPU(cpu, info, DATA, 16);
                int length = (int)cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, info + 2, DATA, 8);
                int inputBits = (int)cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, info + 3, DATA, 8);
                int outputBits = (int)cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, info + 4, DATA, 32);
                uint flags = cpu.GPr[DATA].u32;
                uint offset = flags & 0x7FFFFFFF;
                bool applyOffsetToZero = (flags & 0x80000000) != 0;
                if (source < 0x02000000 || (inputBits != 1 && inputBits != 2 && inputBits != 4 && inputBits != 8) || (outputBits != 1 && outputBits != 2 && outputBits != 4 && outputBits != 8 && outputBits != 16 && outputBits != 32))
                {
                    cpu.LastError = "GBA BIOS BitUnPack: invalid source or packing widths.";
                    return HardwareUnavailable;
                }

                uint inputMask = (1u << inputBits) - 1;
                uint output = 0;
                int outputPosition = 0;
                for (int i = 0; i < length; i++)
                {
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    uint sourceByte = cpu.GPr[DATA].u32;
                    for (int bit = 0; bit < 8; bit += inputBits)
                    {
                        uint value = (sourceByte >> bit) & inputMask;
                        if (value != 0 || applyOffsetToZero)
                        {
                            value = unchecked(value + offset);
                        }

                        output |= value << outputPosition;
                        outputPosition += outputBits;
                        if (outputPosition >= 32)
                        {
                            cpu.GPr[DATA].u32 = output;
                            cpu.bus.Write_CPU(cpu, destination, DATA, 32);
                            destination += 4;
                            output = 0;
                            outputPosition = 0;
                        }
                    }
                }

                cpu.GPr[0].u32 = source;
                cpu.GPr[1].u32 = destination;
                return 0;
            }

            // BIOS SWI 13: Huffman tree traversal, MSB-first coded words.
            private int HuffUnComp()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint header = cpu.GPr[DATA].u32;
                int symbolBits = (int)(header & 15);
                uint length = header >> 8;
                if (source < 0x02000000 || (symbolBits != 4 && symbolBits != 8) || length > 0x200000)
                {
                    cpu.LastError = "GBA BIOS HuffUnComp: invalid source or compression header.";
                    return HardwareUnavailable;
                }

                cpu.bus.Read_CPU(cpu, source + 4, DATA, 8);
                uint treeLength = (cpu.GPr[DATA].u32 + 1) * 2;
                uint root = source + 5;
                uint bitsAddress = source + 4 + treeLength;
                uint bitWord = 0;
                int bitsLeft = 0;
                int symbolsPerWord = 32 / symbolBits;
                int symbols = 0;
                uint output = 0;
                uint written = 0;
                uint node = root;
                uint treeEnd = source + 4 + treeLength;
                while (written < length)
                {
                    if (bitsLeft == 0)
                    {
                        cpu.bus.Read_CPU(cpu, bitsAddress, DATA, 32);
                        bitWord = cpu.GPr[DATA].u32;
                        bitsAddress += 4;
                        bitsLeft = 32;
                    }

                    int bit = (int)(bitWord >> 31);
                    bitWord <<= 1;
                    bitsLeft--;
                    cpu.bus.Read_CPU(cpu, node, DATA, 8);
                    uint entry = cpu.GPr[DATA].u32;
                    uint next = (node & ~1u) + ((entry & 63) + 1) * 2 + (uint)bit;
                    if (next >= treeEnd)
                    {
                        cpu.LastError = "GBA BIOS HuffUnComp: tree node exceeds tree table.";
                        return HardwareUnavailable;
                    }

                    bool leaf = (entry & (bit == 0 ? 0x80u : 0x40u)) != 0;
                    if (!leaf)
                    {
                        node = next;
                        continue;
                    }

                    cpu.bus.Read_CPU(cpu, next, DATA, 8);
                    uint symbol = cpu.GPr[DATA].u32 & ((1u << symbolBits) - 1);
                    output = (output >> symbolBits) | (symbol << (32 - symbolBits));
                    if (++symbols == symbolsPerWord)
                    {
                        cpu.GPr[DATA].u32 = output;
                        cpu.bus.Write_CPU(cpu, destination, DATA, 32);
                        destination += 4;
                        written += 4;
                        output = 0;
                        symbols = 0;
                    }

                    node = root;
                }

                return 0;
            }

            // BIOS SWI 16: reconstruct byte differences in ordinary writable RAM.
            private int Diff8bitUnFilterWram()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint length = cpu.GPr[DATA].u32 >> 8;
                source += 4;
                if (length > 0x200000 || source < 0x02000000)
                {
                    cpu.LastError = "GBA BIOS Diff8bitUnFilterWram: invalid input.";
                    return HardwareUnavailable;
                }

                byte previous = 0;
                for (uint i = 0; i < length; i++)
                {
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    previous = unchecked((byte)(previous + cpu.GPr[DATA].u32));
                    uint writeAddress = destination++;
                    cpu.GPr[DATA].u32 = previous;
                    cpu.bus.Write_CPU(cpu, writeAddress, DATA, 8);
                }

                return 0;
            }

            // BIOS SWI 17: VRAM variant writes 16-bit pairs.
            private int Diff8bitUnFilterVram()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint length = cpu.GPr[DATA].u32 >> 8;
                source += 4;
                if (length > 0x200000 || source < 0x02000000)
                {
                    cpu.LastError = "GBA BIOS Diff8bitUnFilterVram: invalid input.";
                    return HardwareUnavailable;
                }

                byte previous = 0;
                for (uint i = 0; i + 1 < length; i += 2)
                {
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    previous = unchecked((byte)(previous + cpu.GPr[DATA].u32));
                    ushort result = previous;
                    cpu.bus.Read_CPU(cpu, source++, DATA, 8);
                    previous = unchecked((byte)(previous + cpu.GPr[DATA].u32));
                    result |= (ushort)(previous << 8);
                    cpu.GPr[DATA].u32 = result;
                    cpu.bus.Write_CPU(cpu, destination, DATA, 16);
                    destination += 2;
                }

                return 0;
            }

            // BIOS SWI 18: inverse delta coding on 16-bit words.
            private int Diff16bitUnFilter()
            {
                uint source = cpu.GPr[0].u32;
                uint destination = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 32);
                uint length = cpu.GPr[DATA].u32 >> 8;
                source += 4;
                if (length > 0x200000 || source < 0x02000000)
                {
                    cpu.LastError = "GBA BIOS Diff16bitUnFilter: invalid input.";
                    return HardwareUnavailable;
                }

                ushort previous = 0;
                for (uint i = 0; i + 1 < length; i += 2)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 16);
                    previous = unchecked((ushort)(previous + cpu.GPr[DATA].u32));
                    cpu.GPr[DATA].u32 = previous;
                    cpu.bus.Write_CPU(cpu, destination, DATA, 16);
                    source += 2;
                    destination += 2;
                }

                return 0;
            }

            // BIOS SWI 19: SOUND_BIAS (0x04000088), stepped to avoid amplitude discontinuity.
            private int SoundBias()
            {
                uint desired = cpu.GPr[0].u32 == 0 ? 0u : 0x200u;
                cpu.bus.Read_CPU(cpu, 0x04000088, DATA, 16);
                uint current = cpu.GPr[DATA].u32 & 0x3FF;
                while (current != desired)
                {
                    current = current < desired ? current + 1 : current - 1;
                    cpu.GPr[DATA].u32 = current;
                    cpu.bus.Write_CPU(cpu, 0x04000088, DATA, 16);
                }

                return 0;
            }

            // BIOS SWI 1A: establish the firmware's RAM sound-driver state and FIFO DMA.
            private int SoundDriverInit()
            {
                uint area = cpu.GPr[0].u32;
                if (area < 0x02000000 || area >= 0x04000000 || (area & 3) != 0)
                {
                    cpu.LastError = "GBA BIOS SoundDriverInit: invalid sound work-area pointer.";
                    return HardwareUnavailable;
                }

                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, 0x040000C6, DATA, 16);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, 0x040000D2, DATA, 16);
                cpu.GPr[DATA].u32 = 0x008F;
                cpu.bus.Write_CPU(cpu, 0x04000084, DATA, 16);
                cpu.GPr[DATA].u32 = 0xA90E;
                cpu.bus.Write_CPU(cpu, 0x04000082, DATA, 16);
                cpu.bus.Read_CPU(cpu, 0x04000089, DATA, 8);
                cpu.GPr[DATA].u32 = (cpu.GPr[DATA].u32 & 0x3F) | 0x40;
                cpu.bus.Write_CPU(cpu, 0x04000089, DATA, 8);
                cpu.GPr[DATA].u32 = area + 0x350;
                cpu.bus.Write_CPU(cpu, 0x040000BC, DATA, 32);
                cpu.GPr[DATA].u32 = 0x040000A0;
                cpu.bus.Write_CPU(cpu, 0x040000C0, DATA, 32);
                cpu.GPr[DATA].u32 = area + 0x980;
                cpu.bus.Write_CPU(cpu, 0x040000C8, DATA, 32);
                cpu.GPr[DATA].u32 = 0x040000A4;
                cpu.bus.Write_CPU(cpu, 0x040000CC, DATA, 32);
                cpu.GPr[DATA].u32 = area;
                cpu.bus.Write_CPU(cpu, 0x03007FF0, DATA, 32);
                for (uint i = 0; i < 0xFB0; i += 4)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, area + i, DATA, 32);
                }

                cpu.GPr[DATA].u32 = 8;
                cpu.bus.Write_CPU(cpu, area + 0x06, DATA, 8);
                cpu.GPr[DATA].u32 = 15;
                cpu.bus.Write_CPU(cpu, area + 0x07, DATA, 8);
                cpu.GPr[DATA].u32 = 0x1709;
                cpu.bus.Write_CPU(cpu, area + 0x28, DATA, 32);
                cpu.GPr[DATA].u32 = 0x1709;
                cpu.bus.Write_CPU(cpu, area + 0x2C, DATA, 32);
                cpu.GPr[DATA].u32 = 0x1709;
                cpu.bus.Write_CPU(cpu, area + 0x30, DATA, 32);
                cpu.GPr[DATA].u32 = 0x3738;
                cpu.bus.Write_CPU(cpu, area + 0x34, DATA, 32);
                cpu.GPr[DATA].u32 = 0x2425;
                cpu.bus.Write_CPU(cpu, area + 0x38, DATA, 32);
                cpu.GPr[DATA].u32 = 0x1709;
                cpu.bus.Write_CPU(cpu, area + 0x3C, DATA, 32);
                cpu.GPr[0].u32 = 4u << 16;
                int result = SoundDriverFrequency();
                if (result < 0)
                {
                    return result;
                }

                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                cpu.GPr[0].u32 = 0x68736D53;
                return 0;
            }

            // BIOS 170A, also exposed through SoundGetJumpList entry 1E.
            private int SoundDriverFrequency()
            {
                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                uint rate = (cpu.GPr[0].u32 >> 16) & 15;
                if (rate < 1 || rate > 12)
                {
                    cpu.LastError = $"GBA BIOS SoundDriverFrequency: invalid rate {rate}.";
                    return HardwareUnavailable;
                }

                ReadOnlySpan<ushort> samplesPerFrame = [96, 132, 176, 224, 264, 304, 352, 448, 528, 608, 672, 704];
                uint samples = samplesPerFrame[(int)rate - 1];
                uint frequency = (samples * 597275u + 5000u) / 10000u;
                cpu.GPr[DATA].u32 = rate;
                cpu.bus.Write_CPU(cpu, area + 0x08, DATA, 8);
                cpu.GPr[DATA].u32 = samples;
                cpu.bus.Write_CPU(cpu, area + 0x10, DATA, 32);
                cpu.GPr[DATA].u32 = 0x630u / samples;
                cpu.bus.Write_CPU(cpu, area + 0x0B, DATA, 8);
                cpu.GPr[DATA].u32 = frequency;
                cpu.bus.Write_CPU(cpu, area + 0x14, DATA, 32);
                cpu.GPr[DATA].u32 = (16777216u / frequency + 1u) >> 1;
                cpu.bus.Write_CPU(cpu, area + 0x18, DATA, 32);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, 0x04000102, DATA, 16);
                cpu.GPr[DATA].u32 = 0x10000u - 280896u / samples;
                cpu.bus.Write_CPU(cpu, 0x04000100, DATA, 16);
                SoundDriverVSyncOn();
                // The firmware starts Timer 0 on the next entry to scanline 159.
                while (true)
                {
                    cpu.bus.Read_CPU(cpu, 0x04000006, DATA, 8);
                    if (!(cpu.GPr[DATA].u32 == 159))
                        break;
                    cpu.bus.Advance(cpu);
                }

                while (true)
                {
                    cpu.bus.Read_CPU(cpu, 0x04000006, DATA, 8);
                    if (!(cpu.GPr[DATA].u32 != 159))
                        break;
                    cpu.bus.Advance(cpu);
                }

                cpu.GPr[DATA].u32 = 0x80;
                cpu.bus.Write_CPU(cpu, 0x04000102, DATA, 16);
                cpu.GPr[0].u32 = 0x80;
                return 0;
            }

            // BIOS SWI 1B: update the PCM driver's mode and sample clock.
            private int SoundDriverMode()
            {
                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                if (area == 0)
                {
                    return 0;
                }
                else
                {
                    cpu.bus.Read_CPU(cpu, area, DATA, 32);
                    if (cpu.GPr[DATA].u32 != 0x68736D53)
                    {
                        return 0;
                    }
                }

                uint mode = cpu.GPr[0].u32;
                cpu.GPr[DATA].u32 = 0x68736D54;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                if ((mode & 0xFF) != 0)
                {
                    cpu.GPr[DATA].u32 = mode & 0x7F;
                    cpu.bus.Write_CPU(cpu, area + 0x05, DATA, 8);
                }

                uint channels = (mode >> 8) & 15;
                if (channels != 0)
                {
                    cpu.GPr[DATA].u32 = channels;
                    cpu.bus.Write_CPU(cpu, area + 0x06, DATA, 8);
                    for (uint i = 0; i < 12; i++)
                    {
                        cpu.GPr[DATA].u32 = 0;
                        cpu.bus.Write_CPU(cpu, area + 0x50 + i * 0x40, DATA, 8);
                    }
                }

                uint volume = (mode >> 12) & 15;
                if (volume != 0)
                {
                    cpu.GPr[DATA].u32 = volume;
                    cpu.bus.Write_CPU(cpu, area + 0x07, DATA, 8);
                }

                uint resolution = (mode >> 20) & 3;
                if ((mode & 0xB00000) != 0)
                {
                    cpu.bus.Read_CPU(cpu, 0x04000088, DATA, 16);
                    uint bias = cpu.GPr[DATA].u32;
                    cpu.GPr[DATA].u32 = (bias & ~0xC000u) | (resolution << 14);
                    cpu.bus.Write_CPU(cpu, 0x04000088, DATA, 16);
                }

                if ((mode & 0xF0000) != 0)
                {
                    SoundDriverVSyncOff();
                    cpu.GPr[0].u32 = mode;
                    int result = SoundDriverFrequency();
                    if (result < 0)
                    {
                        return result;
                    }
                }

                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                return 0;
            }

            // BIOS SWI 1C: update the driver callbacks and mix one frame of signed PCM.
            private int SoundDriverMain()
            {
                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, area, DATA, 32);
                if (cpu.GPr[DATA].u32 != 0x68736D53)
                {
                    return 0;
                }

                cpu.GPr[DATA].u32 = 0x68736D54;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                for (uint slot = 0x20; slot <= 0x28; slot += 8)
                {
                    cpu.bus.Read_CPU(cpu, area + slot, DATA, 32);
                    uint callback = cpu.GPr[DATA].u32;
                    if ((slot == 0x20 && callback == 0) || (callback & ~1u) == 0x1708)
                    {
                        continue;
                    }

                    uint position = cpu.runState->Address;
                    uint status = *cpu.CPSR;
                    uint link = cpu.GPr[LR].u32;
                    bool sequential = cpu.runState->Sequential;
                    uint resume = slot == 0x20 ? 0x1DF0u : 0x1DF8u;
                    if (slot == 0x20)
                    {
                        cpu.bus.Read_CPU(cpu, area + 0x24, DATA, 32);
                        cpu.GPr[0].u32 = cpu.GPr[DATA].u32;
                    }
                    else
                    {
                        cpu.GPr[0].u32 = area;
                    }

                    cpu.GPr[LR].u32 = resume | 1;
                    *cpu.CPSR = (status & ~T) | ((callback & 1) != 0 ? T : 0);
                    cpu.runState->Address = callback & ((callback & 1) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    while (cpu.runState->Address != resume)
                    {
                        long result = cpu.RunX(1, resume);
                        if (result < 0)
                        {
                            return (int)result;
                        }
                    }

                    cpu.GPr[LR].u32 = link;
                    cpu.SetStatus(status);
                    cpu.runState->Address = position;
                    cpu.runState->Sequential = sequential;
                }

                cpu.bus.Read_CPU(cpu, area + 0x10, DATA, 32);
                uint samples = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, area + 4, DATA, 8);
                uint counter = cpu.GPr[DATA].u32;
                uint output = area + 0x350;
                if (counter > 1)
                {
                    cpu.bus.Read_CPU(cpu, area + 0x0B, DATA, 8);
                    output += (cpu.GPr[DATA].u32 - counter + 1) * samples;
                }

                cpu.bus.Read_CPU(cpu, area + 5, DATA, 8);
                uint reverb = cpu.GPr[DATA].u32;
                uint nextOutput = counter == 2 ? area + 0x350 : output + samples;
                for (uint index = 0; index < samples; index++)
                {
                    int sample = 0;
                    if (reverb != 0)
                    {
                        cpu.bus.Read_CPU(cpu, output + index, DATA, 8);
                        uint currentLeft = cpu.GPr[DATA].u32;
                        cpu.bus.Read_CPU(cpu, output + index + 0x630, DATA, 8);
                        uint currentRight = cpu.GPr[DATA].u32;
                        cpu.bus.Read_CPU(cpu, nextOutput + index, DATA, 8);
                        uint nextLeft = cpu.GPr[DATA].u32;
                        cpu.bus.Read_CPU(cpu, nextOutput + index + 0x630, DATA, 8);
                        int sum = (sbyte)currentLeft + (sbyte)currentRight + (sbyte)nextLeft + (sbyte)cpu.GPr[DATA].u32;
                        sample = sum * (int)reverb >> 9;
                        if ((sample & 0x80) != 0)
                        {
                            sample++;
                        }
                    }

                    cpu.GPr[DATA].u32 = (byte)sample;
                    cpu.bus.Write_CPU(cpu, output + index, DATA, 8);
                    cpu.GPr[DATA].u32 = (byte)sample;
                    cpu.bus.Write_CPU(cpu, output + index + 0x630, DATA, 8);
                }

                cpu.bus.Read_CPU(cpu, area + 0x14, DATA, 32);
                uint frequency = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, area + 0x18, DATA, 32);
                uint reciprocal = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, area + 6, DATA, 8);
                uint channels = cpu.GPr[DATA].u32;
                for (uint index = 0; index < channels; index++)
                {
                    uint channel = area + 0x50 + index * 0x40;
                    cpu.bus.Read_CPU(cpu, channel, DATA, 8);
                    uint state = cpu.GPr[DATA].u32;
                    if ((state & 0xC7) == 0)
                    {
                        continue;
                    }

                    cpu.bus.Read_CPU(cpu, channel + 0x24, DATA, 32);
                    uint wave = cpu.GPr[DATA].u32;
                    uint envelope;
                    if ((state & 0x80) != 0)
                    {
                        if ((state & 0x40) != 0)
                        {
                            cpu.GPr[DATA].u32 = 0;
                            cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                            continue;
                        }

                        state = 3;
                        cpu.bus.Read_CPU(cpu, wave + 3, DATA, 8);
                        if ((cpu.GPr[DATA].u32 & 0xC0) != 0)
                        {
                            state |= 0x10;
                        }

                        cpu.GPr[DATA].u32 = state;
                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                        cpu.GPr[DATA].u32 = wave + 0x10;
                        cpu.bus.Write_CPU(cpu, channel + 0x28, DATA, 32);
                        cpu.bus.Read_CPU(cpu, wave + 0x0C, DATA, 32);
                        cpu.bus.Write_CPU(cpu, channel + 0x18, DATA, 32);
                        cpu.GPr[DATA].u32 = 0;
                        cpu.bus.Write_CPU(cpu, channel + 0x1C, DATA, 32);
                        cpu.bus.Read_CPU(cpu, channel + 4, DATA, 8);
                        envelope = cpu.GPr[DATA].u32;
                    }
                    else
                    {
                        cpu.bus.Read_CPU(cpu, channel + 9, DATA, 8);
                        envelope = cpu.GPr[DATA].u32;
                        if ((state & 4) != 0)
                        {
                            cpu.bus.Read_CPU(cpu, channel + 0x0D, DATA, 8);
                            uint tail = cpu.GPr[DATA].u32;
                            cpu.GPr[DATA].u32 = tail - 1;
                            cpu.bus.Write_CPU(cpu, channel + 0x0D, DATA, 8);
                            if (tail <= 1)
                            {
                                cpu.GPr[DATA].u32 = 0;
                                cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                                continue;
                            }
                        }
                        else
                        {
                            if ((state & 0x40) != 0)
                            {
                                cpu.bus.Read_CPU(cpu, channel + 7, DATA, 8);
                                envelope = envelope * cpu.GPr[DATA].u32 >> 8;
                                cpu.bus.Read_CPU(cpu, channel + 0x0C, DATA, 8);
                                uint floor = cpu.GPr[DATA].u32;
                                if (envelope <= floor)
                                {
                                    envelope = floor;
                                    if (floor == 0)
                                    {
                                        cpu.GPr[DATA].u32 = 0;
                                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                                        continue;
                                    }

                                    state |= 4;
                                    cpu.GPr[DATA].u32 = state;
                                    cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                                }
                            }
                            else
                            {
                                if ((state & 3) == 2)
                                {
                                    cpu.bus.Read_CPU(cpu, channel + 5, DATA, 8);
                                    envelope = envelope * cpu.GPr[DATA].u32 >> 8;
                                    cpu.bus.Read_CPU(cpu, channel + 6, DATA, 8);
                                    uint sustain = cpu.GPr[DATA].u32;
                                    if (envelope <= sustain)
                                    {
                                        envelope = sustain;
                                        if (sustain == 0)
                                        {
                                            cpu.bus.Read_CPU(cpu, channel + 0x0C, DATA, 8);
                                            envelope = cpu.GPr[DATA].u32;
                                            if (envelope == 0)
                                            {
                                                cpu.GPr[DATA].u32 = 0;
                                                cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                                                continue;
                                            }

                                            state |= 4;
                                        }
                                        else
                                        {
                                            state--;
                                        }

                                        cpu.GPr[DATA].u32 = state;
                                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                                    }
                                }
                                else
                                {
                                    if ((state & 3) == 3)
                                    {
                                        cpu.bus.Read_CPU(cpu, channel + 4, DATA, 8);
                                        envelope += cpu.GPr[DATA].u32;
                                    }
                                }
                            }
                        }
                    }

                    if ((state & 3) == 3 && envelope >= 255)
                    {
                        envelope = 255;
                        cpu.GPr[DATA].u32 = --state;
                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                    }

                    cpu.GPr[DATA].u32 = envelope;
                    cpu.bus.Write_CPU(cpu, channel + 9, DATA, 8);
                    cpu.bus.Read_CPU(cpu, area + 7, DATA, 8);
                    uint gain = envelope * (cpu.GPr[DATA].u32 + 1) >> 4;
                    cpu.bus.Read_CPU(cpu, channel + 2, DATA, 8);
                    uint left = (gain * cpu.GPr[DATA].u32 >> 8) & 255;
                    cpu.bus.Read_CPU(cpu, channel + 3, DATA, 8);
                    uint right = (gain * cpu.GPr[DATA].u32 >> 8) & 255;
                    cpu.GPr[DATA].u32 = left;
                    cpu.bus.Write_CPU(cpu, channel + 0x0A, DATA, 8);
                    cpu.GPr[DATA].u32 = right;
                    cpu.bus.Write_CPU(cpu, channel + 0x0B, DATA, 8);
                    cpu.bus.Read_CPU(cpu, wave + 8, DATA, 32);
                    uint loop = wave + 0x10 + cpu.GPr[DATA].u32;
                    uint loopLength;
                    if ((state & 0x10) != 0)
                    {
                        cpu.bus.Read_CPU(cpu, wave + 0x0C, DATA, 32);
                        uint sampleLength2 = cpu.GPr[DATA].u32;
                        cpu.bus.Read_CPU(cpu, wave + 8, DATA, 32);
                        loopLength = sampleLength2 - cpu.GPr[DATA].u32;
                    }
                    else
                    {
                        loopLength = 0;
                    }

                    cpu.bus.Read_CPU(cpu, channel + 0x18, DATA, 32);
                    uint remaining = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, channel + 0x28, DATA, 32);
                    uint source = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, channel + 0x1C, DATA, 32);
                    uint phase = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, channel + 0x20, DATA, 32);
                    uint step = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, channel + 1, DATA, 8);
                    bool fixedRate = (cpu.GPr[DATA].u32 & 8) != 0;
                    bool finished = false;
                    for (uint sampleIndex = 0; sampleIndex < samples; sampleIndex++)
                    {
                        if (!fixedRate)
                        {
                            while (phase >= frequency)
                            {
                                if (--remaining == 0)
                                {
                                    remaining = loopLength;
                                    if (remaining == 0)
                                    {
                                        finished = true;
                                        break;
                                    }

                                    source = loop;
                                }
                                else
                                {
                                    source++;
                                }

                                phase -= frequency;
                            }

                            if (finished)
                            {
                                break;
                            }
                        }

                        cpu.bus.Read_CPU(cpu, source, DATA, 8);
                        int sample = (sbyte)cpu.GPr[DATA].u32;
                        if (!fixedRate)
                        {
                            cpu.bus.Read_CPU(cpu, source + 1, DATA, 8);
                            int delta = (sbyte)cpu.GPr[DATA].u32 - sample;
                            int interpolation = unchecked((int)((uint)delta * phase * reciprocal));
                            sample += interpolation >> 23;
                        }

                        uint destination = output + sampleIndex;
                        cpu.bus.Read_CPU(cpu, destination, DATA, 8);
                        cpu.GPr[DATA].u32 = (uint)((int)cpu.GPr[DATA].u32 + (sample * (int)left >> 8));
                        cpu.bus.Write_CPU(cpu, destination, DATA, 8);
                        cpu.bus.Read_CPU(cpu, destination + 0x630, DATA, 8);
                        cpu.GPr[DATA].u32 = (uint)((int)cpu.GPr[DATA].u32 + (sample * (int)right >> 8));
                        cpu.bus.Write_CPU(cpu, destination + 0x630, DATA, 8);
                        if (fixedRate)
                        {
                            source++;
                            if (--remaining == 0)
                            {
                                remaining = loopLength;
                                if (remaining == 0)
                                {
                                    finished = true;
                                    break;
                                }

                                source = loop;
                            }
                        }
                        else
                        {
                            phase += step;
                        }
                    }

                    if (finished)
                    {
                        cpu.GPr[DATA].u32 = 0;
                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                    }
                    else
                    {
                        if (!fixedRate)
                        {
                            cpu.GPr[DATA].u32 = phase;
                            cpu.bus.Write_CPU(cpu, channel + 0x1C, DATA, 32);
                        }

                        cpu.GPr[DATA].u32 = remaining;
                        cpu.bus.Write_CPU(cpu, channel + 0x18, DATA, 32);
                        cpu.GPr[DATA].u32 = source;
                        cpu.bus.Write_CPU(cpu, channel + 0x28, DATA, 32);
                    }
                }

                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                return 0;
            }

            // BIOS SWI 1D: restart sound-FIFO DMA on the driver's frame boundary.
            private int SoundDriverVSync()
            {
                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                if (area == 0)
                {
                    return 0;
                }
                else
                {
                    cpu.bus.Read_CPU(cpu, area, DATA, 32);
                    if (cpu.GPr[DATA].u32 != 0x68736D53)
                    {
                        return 0;
                    }
                }

                cpu.bus.Read_CPU(cpu, area + 0x04, DATA, 8);
                uint counter = cpu.GPr[DATA].u32;
                if (counter > 1)
                {
                    cpu.GPr[DATA].u32 = counter - 1;
                    cpu.bus.Write_CPU(cpu, area + 0x04, DATA, 8);
                    return 0;
                }

                cpu.bus.Read_CPU(cpu, area + 0x0B, DATA, 8);
                cpu.bus.Write_CPU(cpu, area + 0x04, DATA, 8);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, 0x040000C6, DATA, 16);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, 0x040000D2, DATA, 16);
                cpu.GPr[DATA].u32 = 0xB600;
                cpu.bus.Write_CPU(cpu, 0x040000C6, DATA, 16);
                cpu.GPr[DATA].u32 = 0xB600;
                cpu.bus.Write_CPU(cpu, 0x040000D2, DATA, 16);
                return 0;
            }

            // BIOS SWI 1E: silence the twelve PCM voices and the four PSG voices.
            private int SoundChannelClear()
            {
                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                if (area == 0)
                {
                    return 0;
                }
                else
                {
                    cpu.bus.Read_CPU(cpu, area, DATA, 32);
                    if (cpu.GPr[DATA].u32 != 0x68736D53)
                    {
                        return 0;
                    }
                }

                cpu.GPr[DATA].u32 = 0x68736D54;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                for (uint channel = 0; channel < 12; channel++)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, area + 0x50 + channel * 0x40, DATA, 8);
                }

                cpu.bus.Read_CPU(cpu, area + 0x1C, DATA, 32);
                uint psg = cpu.GPr[DATA].u32;
                if (psg != 0)
                {
                    for (uint channel = 1; channel <= 4; channel++)
                    {
                        cpu.bus.Read_CPU(cpu, area + 0x2C, DATA, 32);
                        uint callback = cpu.GPr[DATA].u32;
                        cpu.GPr[0].u32 = channel;
                        if ((callback & ~1u) == 0x1708)
                        {
                            continue;
                        }

                        uint position = cpu.runState->Address;
                        uint status = *cpu.CPSR;
                        uint link = cpu.GPr[LR].u32;
                        bool sequential = cpu.runState->Sequential;
                        cpu.GPr[LR].u32 = 0x185B;
                        *cpu.CPSR = (status & ~T) | ((callback & 1) != 0 ? T : 0);
                        cpu.runState->Address = callback & ((callback & 1) != 0 ? ~1u : ~3u);
                        cpu.runState->Sequential = false;
                        while (cpu.runState->Address != 0x185A)
                        {
                            long result = cpu.RunX(1, 0x185A);
                            if (result < 0)
                            {
                                return (int)result;
                            }
                        }

                        cpu.GPr[LR].u32 = link;
                        cpu.SetStatus(status);
                        cpu.runState->Address = position;
                        cpu.runState->Sequential = sequential;
                    }

                    // The firmware's final store is after the fourth 0x40-byte stride.
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, psg + 0x100, DATA, 8);
                }

                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                return 0;
            }

            // BIOS SWI 1F: MIDI note and fine tuning to fixed-point sample frequency.
            private int MidiKey2Freq()
            {
                uint source = cpu.GPr[0].u32;
                int key = (int)cpu.GPr[1].u32;
                uint fine = cpu.GPr[2].u32 & 255;
                if (key > 178)
                {
                    key = 178;
                    fine = 255;
                }

                if (key < 0)
                {
                    key = 0;
                }

                ReadOnlySpan<uint> ratios = [0x80000000, 0x879C7C97, 0x8FACD61E, 0x9837F052, 0xA14517CC, 0xAADC0848, 0xB504F334, 0xBFC886BB, 0xCB2FF52A, 0xD744FCCB, 0xE411F03A, 0xF1A1BF39];
                uint first = ratios[key % 12] >> Math.Max(0, 14 - key / 12);
                int next = key + 1;
                uint second = ratios[next % 12] >> Math.Max(0, 14 - next / 12);
                ulong interpolated = first + ((ulong)(second - first) * fine >> 8);
                cpu.bus.Read_CPU(cpu, source + 4, DATA, 32);
                ulong baseFrequency = cpu.GPr[DATA].u32;
                cpu.GPr[0].u32 = (uint)((interpolated * baseFrequency) >> 32);
                return 0;
            }

            // BIOS SWI 20: register a player and its track storage with the sound driver.
            private int MusicPlayerOpen()
            {
                uint player = cpu.GPr[0].u32;
                uint tracks = cpu.GPr[1].u32;
                int count = (int)cpu.GPr[2].u32;
                if (count < 1)
                {
                    return 0;
                }

                count = Math.Min(count, 16);
                for (uint offset = 0; offset < 0x40; offset += 4)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, player + offset, DATA, 32);
                }

                cpu.GPr[DATA].u32 = tracks;
                cpu.bus.Write_CPU(cpu, player + 0x2C, DATA, 32);
                cpu.GPr[DATA].u32 = (uint)count;
                cpu.bus.Write_CPU(cpu, player + 0x08, DATA, 8);
                cpu.GPr[DATA].u32 = 0x80000000;
                cpu.bus.Write_CPU(cpu, player + 0x04, DATA, 32);
                for (int index = 0; index < count; index++)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, tracks + (uint)index * 0x50, DATA, 8);
                }

                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, area, DATA, 32);
                if (cpu.GPr[DATA].u32 != 0x68736D53)
                {
                    return 0;
                }

                cpu.GPr[DATA].u32 = 0x68736D54;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                cpu.bus.Read_CPU(cpu, area + 0x20, DATA, 32);
                uint previous = cpu.GPr[DATA].u32;
                if (previous != 0)
                {
                    cpu.GPr[DATA].u32 = previous;
                    cpu.bus.Write_CPU(cpu, player + 0x38, DATA, 32);
                    cpu.bus.Read_CPU(cpu, area + 0x24, DATA, 32);
                    cpu.bus.Write_CPU(cpu, player + 0x3C, DATA, 32);
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, area + 0x20, DATA, 32);
                }

                cpu.GPr[DATA].u32 = player;
                cpu.bus.Write_CPU(cpu, area + 0x24, DATA, 32);
                cpu.GPr[DATA].u32 = 0x2149;
                cpu.bus.Write_CPU(cpu, area + 0x20, DATA, 32);
                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                return 0;
            }

            // BIOS SWI 21: start the song and reset the player's tempo and tracks.
            private int MusicPlayerStart()
            {
                uint player = cpu.GPr[0].u32;
                uint song = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, player + 0x34, DATA, 32);
                if (cpu.GPr[DATA].u32 != 0x68736D53)
                {
                    return 0;
                }

                cpu.GPr[DATA].u32 = 0x68736D54;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, player + 4, DATA, 32);
                cpu.GPr[DATA].u32 = song;
                cpu.bus.Write_CPU(cpu, player, DATA, 32);
                cpu.bus.Read_CPU(cpu, song + 4, DATA, 32);
                cpu.bus.Write_CPU(cpu, player + 0x30, DATA, 32);
                cpu.bus.Read_CPU(cpu, song + 2, DATA, 8);
                cpu.bus.Write_CPU(cpu, player + 9, DATA, 8);
                cpu.GPr[DATA].u32 = 150;
                cpu.bus.Write_CPU(cpu, player + 0x1C, DATA, 16);
                cpu.GPr[DATA].u32 = 150;
                cpu.bus.Write_CPU(cpu, player + 0x20, DATA, 16);
                cpu.GPr[DATA].u32 = 256;
                cpu.bus.Write_CPU(cpu, player + 0x1E, DATA, 16);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, player + 0x22, DATA, 16);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, player + 0x24, DATA, 16);
                cpu.bus.Read_CPU(cpu, player + 0x2C, DATA, 32);
                uint tracks = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, player + 8, DATA, 8);
                uint count = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, song, DATA, 8);
                uint songCount = cpu.GPr[DATA].u32;
                for (uint index = 0; index < count; index++)
                {
                    uint track = tracks + index * 0x50;
                    cpu.GPr[0].u32 = player;
                    cpu.GPr[1].u32 = track;
                    int result = MusicPlayerTrackStop();
                    if (result < 0)
                    {
                        return result;
                    }

                    cpu.GPr[DATA].u32 = index < songCount ? 0xC0u : 0u;
                    cpu.bus.Write_CPU(cpu, track, DATA, 8);
                    if (index < songCount)
                    {
                        cpu.bus.Read_CPU(cpu, song + 8 + index * 4, DATA, 32);
                        cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                    }
                }

                cpu.bus.Read_CPU(cpu, song + 3, DATA, 8);
                uint reverb = cpu.GPr[DATA].u32;
                if ((reverb & 0x80) != 0)
                {
                    cpu.GPr[0].u32 = reverb;
                    SoundDriverMode();
                }

                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                cpu.GPr[0].u32 = 0x68736D53;
                return 0;
            }

            // BIOS SWI 22: pause sequencing and stop the player's active channels.
            private int MusicPlayerStop()
            {
                uint player = cpu.GPr[0].u32;
                cpu.bus.Read_CPU(cpu, player + 0x34, DATA, 32);
                if (cpu.GPr[DATA].u32 != 0x68736D53)
                {
                    return 0;
                }

                cpu.GPr[DATA].u32 = 0x68736D54;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                cpu.bus.Read_CPU(cpu, player + 4, DATA, 32);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 0x80000000;
                cpu.bus.Write_CPU(cpu, player + 4, DATA, 32);
                cpu.bus.Read_CPU(cpu, player + 0x2C, DATA, 32);
                uint tracks = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, player + 8, DATA, 8);
                uint count = cpu.GPr[DATA].u32;
                for (uint index = 0; index < count; index++)
                {
                    cpu.GPr[0].u32 = player;
                    cpu.GPr[1].u32 = tracks + index * 0x50;
                    int result = MusicPlayerTrackStop();
                    if (result < 0)
                    {
                        return result;
                    }
                }

                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                return 0;
            }

            // BIOS 23E6: stop channels, including the PSG callback installed by the cartridge.
            private int MusicPlayerTrackStop()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                if ((cpu.GPr[DATA].u32 & 0x80) == 0)
                {
                    return 0;
                }

                cpu.bus.Read_CPU(cpu, track + 0x20, DATA, 32);
                uint channel = cpu.GPr[DATA].u32;
                while (channel != 0)
                {
                    cpu.bus.Read_CPU(cpu, channel, DATA, 8);
                    if (cpu.GPr[DATA].u32 != 0)
                    {
                        cpu.bus.Read_CPU(cpu, channel + 1, DATA, 8);
                        uint type = cpu.GPr[DATA].u32 & 7;
                        if (type != 0)
                        {
                            cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                            uint area = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, area + 0x2C, DATA, 32);
                            uint callback = cpu.GPr[DATA].u32;
                            cpu.GPr[0].u32 = type;
                            if ((callback & ~1u) != 0x1708)
                            {
                                uint position = cpu.runState->Address;
                                uint status = *cpu.CPSR;
                                uint link = cpu.GPr[LR].u32;
                                bool sequential = cpu.runState->Sequential;
                                // 2412 is the firmware's return point after this callback.
                                cpu.GPr[LR].u32 = 0x2413;
                                *cpu.CPSR = (status & ~T) | ((callback & 1) != 0 ? T : 0);
                                cpu.runState->Address = callback & ((callback & 1) != 0 ? ~1u : ~3u);
                                cpu.runState->Sequential = false;
                                while (cpu.runState->Address != 0x2412)
                                {
                                    long result = cpu.RunX(1, 0x2412);
                                    if (result < 0)
                                    {
                                        return (int)result;
                                    }
                                }

                                cpu.GPr[LR].u32 = link;
                                cpu.SetStatus(status);
                                cpu.runState->Address = position;
                                cpu.runState->Sequential = sequential;
                            }
                        }

                        cpu.GPr[DATA].u32 = 0;
                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                        cpu.GPr[DATA].u32 = 0;
                        cpu.bus.Write_CPU(cpu, channel + 0x2C, DATA, 32);
                    }

                    cpu.bus.Read_CPU(cpu, channel + 0x34, DATA, 32);
                    channel = cpu.GPr[DATA].u32;
                }

                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, track + 0x20, DATA, 32);
                return 0;
            }

            // BIOS 1534: advance the fade envelope once per player update.
            private int MusicPlayerFade()
            {
                uint player = cpu.GPr[0].u32;
                cpu.bus.Read_CPU(cpu, player + 0x24, DATA, 16);
                uint interval = cpu.GPr[DATA].u32;
                if (interval == 0)
                {
                    return 0;
                }

                cpu.bus.Read_CPU(cpu, player + 0x26, DATA, 16);
                ushort counter = (ushort)(cpu.GPr[DATA].u32 - 1);
                cpu.GPr[DATA].u32 = counter;
                cpu.bus.Write_CPU(cpu, player + 0x26, DATA, 16);
                if (counter != 0)
                {
                    return 0;
                }

                cpu.bus.Read_CPU(cpu, player + 0x28, DATA, 16);
                short volume = (short)(cpu.GPr[DATA].u32 - 16);
                cpu.GPr[DATA].u32 = (ushort)volume;
                cpu.bus.Write_CPU(cpu, player + 0x28, DATA, 16);
                if (volume > 0)
                {
                    cpu.GPr[DATA].u32 = interval;
                    cpu.bus.Write_CPU(cpu, player + 0x26, DATA, 16);
                }

                cpu.bus.Read_CPU(cpu, player + 0x2C, DATA, 32);
                uint tracks = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, player + 8, DATA, 8);
                uint count = cpu.GPr[DATA].u32;
                for (uint index = 0; index < count; index++)
                {
                    uint track = tracks + index * 0x50;
                    if (volume <= 0)
                    {
                        cpu.GPr[0].u32 = player;
                        cpu.GPr[1].u32 = track;
                        int result = MusicPlayerTrackStop();
                        if (result < 0)
                        {
                            return result;
                        }

                        cpu.GPr[DATA].u32 = 0;
                        cpu.bus.Write_CPU(cpu, track, DATA, 8);
                    }
                    else
                    {
                        cpu.bus.Read_CPU(cpu, track, DATA, 8);
                        uint flags = cpu.GPr[DATA].u32;
                        if ((flags & 0x80) == 0)
                        {
                            continue;
                        }

                        cpu.GPr[DATA].u32 = (uint)volume >> 2;
                        cpu.bus.Write_CPU(cpu, track + 0x13, DATA, 8);
                        cpu.GPr[DATA].u32 = flags | 3;
                        cpu.bus.Write_CPU(cpu, track, DATA, 8);
                    }
                }

                return 0;
            }

            // BIOS SWI 23: resume without resetting the sequence or active channels.
            private int MusicPlayerContinue()
            {
                uint player = cpu.GPr[0].u32;
                cpu.GPr[1].u32 = 0x68736D53;
                cpu.bus.Read_CPU(cpu, player + 0x34, DATA, 32);
                cpu.GPr[2].u32 = cpu.GPr[DATA].u32;
                if (cpu.GPr[2].u32 == 0x68736D53)
                {
                    cpu.bus.Read_CPU(cpu, player + 4, DATA, 32);
                    cpu.GPr[2].u32 = cpu.GPr[DATA].u32 & 0x7FFFFFFF;
                    cpu.GPr[DATA].u32 = 0x68736D53;
                    cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                    cpu.GPr[DATA].u32 = cpu.GPr[2].u32;
                    cpu.bus.Write_CPU(cpu, player + 4, DATA, 32);
                }

                return 0;
            }

            // BIOS SWI 24: set the fade interval and reset its envelope.
            private int MusicPlayerFadeOut()
            {
                uint player = cpu.GPr[0].u32;
                cpu.GPr[2].u32 = 0x68736D53;
                cpu.bus.Read_CPU(cpu, player + 0x34, DATA, 32);
                if (cpu.GPr[DATA].u32 != 0x68736D53)
                {
                    return 0;
                }

                cpu.GPr[DATA].u32 = cpu.GPr[1].u32;
                cpu.bus.Write_CPU(cpu, player + 0x26, DATA, 16);
                cpu.GPr[DATA].u32 = cpu.GPr[1].u32;
                cpu.bus.Write_CPU(cpu, player + 0x24, DATA, 16);
                cpu.GPr[1].u32 = 256;
                cpu.GPr[DATA].u32 = 256;
                cpu.bus.Write_CPU(cpu, player + 0x28, DATA, 16);
                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                return 0;
            }

            // BIOS 23B0: clear the 64-byte player work area.
            private int MusicPlayerClear()
            {
                uint player = cpu.GPr[0].u32;
                for (uint offset = 0; offset < 0x40; offset += 4)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, player + offset, DATA, 32);
                }

                cpu.GPr[0].u32 = player + 0x40;
                cpu.GPr[1].u32 = cpu.GPr[2].u32 = cpu.GPr[3].u32 = 0;
                cpu.GPr[12].u32 = cpu.GPr[4].u32;
                return 0;
            }

            // BIOS 23C6: unlink a channel from its owning track.
            private int MusicPlayerUnlink()
            {
                uint channel = cpu.GPr[0].u32;
                cpu.bus.Read_CPU(cpu, channel + 0x2C, DATA, 32);
                uint track = cpu.GPr[DATA].u32;
                cpu.GPr[2].u32 = track;
                if (track == 0)
                {
                    return 0;
                }

                cpu.bus.Read_CPU(cpu, channel + 0x30, DATA, 32);
                uint previous = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, channel + 0x34, DATA, 32);
                uint next = cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = next;
                cpu.bus.Write_CPU(cpu, previous != 0 ? previous + 0x34 : track + 0x20, DATA, 32);
                if (next != 0)
                {
                    cpu.GPr[DATA].u32 = previous;
                    cpu.bus.Write_CPU(cpu, next + 0x30, DATA, 32);
                }

                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, channel + 0x2C, DATA, 32);
                cpu.GPr[1].u32 = next;
                cpu.GPr[2].u32 = previous;
                cpu.GPr[3].u32 = 0;
                return 0;
            }

            // BIOS 1708: default callback installed until the cartridge supplies its PSG driver.
            private int SoundDriverDummy()
            {
                return 0;
            }

            // BIOS SWI 2A: publish the firmware's callable entry addresses, not its code.
            private int SoundGetJumpList()
            {
                ReadOnlySpan<uint> entries = SoundJumpEntries;
                uint destination = cpu.GPr[0].u32;
                foreach (uint entry in entries)
                {
                    cpu.GPr[DATA].u32 = entry;
                    cpu.bus.Write_CPU(cpu, destination, DATA, 32);
                    destination += 4;
                }

                cpu.GPr[0].u32 = destination;
                cpu.GPr[1].u32 = 0;
                cpu.GPr[2].u32 = 0x37C8;
                cpu.GPr[3].u32 = entries[^1];
                cpu.GPr[12].u32 = cpu.GPr[LR].u32;
                return 0;
            }

            // BIOS 274A: sequence command Priority.
            private int MusicPriority()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 0u;
                cpu.bus.Write_CPU(cpu, track + 0x1D, DATA, 8);
                return 0;
            }

            // BIOS 2768: sequence command KeyShift.
            private int MusicKeyShift()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 0u;
                cpu.bus.Write_CPU(cpu, track + 0x0A, DATA, 8);
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 12u;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 27A8: sequence command Volume.
            private int MusicVolume()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 0u;
                cpu.bus.Write_CPU(cpu, track + 0x12, DATA, 8);
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 3u;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 27BA: sequence command Pan.
            private int MusicPan()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 64u;
                cpu.bus.Write_CPU(cpu, track + 0x14, DATA, 8);
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 3u;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 27CE: sequence command Bend.
            private int MusicBend()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 64u;
                cpu.bus.Write_CPU(cpu, track + 0x0E, DATA, 8);
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 12u;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 27E2: sequence command BendRange.
            private int MusicBendRange()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 0u;
                cpu.bus.Write_CPU(cpu, track + 0x0F, DATA, 8);
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 12u;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 27F4: sequence command LfoSpeed.
            private int MusicLfoSpeed()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 0u;
                cpu.bus.Write_CPU(cpu, track + 0x19, DATA, 8);
                if (value == 0)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, track + 0x16, DATA, 8);
                }

                return 0;
            }

            // BIOS 2804: sequence command LfoDelay.
            private int MusicLfoDelay()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 0u;
                cpu.bus.Write_CPU(cpu, track + 0x1B, DATA, 8);
                return 0;
            }

            // BIOS 280E: sequence command ModDepth.
            private int MusicModDepth()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 0u;
                cpu.bus.Write_CPU(cpu, track + 0x17, DATA, 8);
                if (value == 0)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, track + 0x16, DATA, 8);
                }

                return 0;
            }

            // BIOS 2836: sequence command Tune.
            private int MusicTune()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = value - 64u;
                cpu.bus.Write_CPU(cpu, track + 0x0C, DATA, 8);
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 12u;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 2148: advance the player's tracks at their configured tempo.
            private int MusicPlayerMain()
            {
                uint player = cpu.GPr[0].u32;
                cpu.bus.Read_CPU(cpu, player + 0x34, DATA, 32);
                if (cpu.GPr[DATA].u32 != 0x68736D53)
                {
                    return 0;
                }

                cpu.GPr[DATA].u32 = 0x68736D54;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                cpu.bus.Read_CPU(cpu, player + 0x38, DATA, 32);
                uint next = cpu.GPr[DATA].u32;
                if (next != 0)
                {
                    uint position = cpu.runState->Address;
                    uint status = *cpu.CPSR;
                    uint link = cpu.GPr[LR].u32;
                    bool sequential = cpu.runState->Sequential;
                    cpu.bus.Read_CPU(cpu, player + 0x3C, DATA, 32);
                    cpu.GPr[0].u32 = cpu.GPr[DATA].u32;
                    cpu.GPr[LR].u32 = 0x2171;
                    *cpu.CPSR = (status & ~T) | ((next & 1) != 0 ? T : 0);
                    cpu.runState->Address = next & ((next & 1) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    while (cpu.runState->Address != 0x2170)
                    {
                        long result = cpu.RunX(1, 0x2170);
                        if (result < 0)
                        {
                            return (int)result;
                        }
                    }

                    cpu.GPr[LR].u32 = link;
                    cpu.SetStatus(status);
                    cpu.runState->Address = position;
                    cpu.runState->Sequential = sequential;
                }

                cpu.bus.Read_CPU(cpu, player + 4, DATA, 32);
                if ((cpu.GPr[DATA].u32 & 0x80000000) != 0)
                {
                    cpu.GPr[DATA].u32 = 0x68736D53;
                    cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                    return 0;
                }

                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                cpu.GPr[0].u32 = player;
                int fade = MusicPlayerFade();
                if (fade < 0)
                {
                    return fade;
                }

                cpu.bus.Read_CPU(cpu, player + 0x22, DATA, 16);
                uint tempoCounter = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, player + 0x20, DATA, 16);
                uint tempo = tempoCounter + cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = tempo;
                cpu.bus.Write_CPU(cpu, player + 0x22, DATA, 16);
                cpu.bus.Read_CPU(cpu, player + 0x2C, DATA, 32);
                uint tracks = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, player + 8, DATA, 8);
                uint count = cpu.GPr[DATA].u32;
                while (tempo >= 150)
                {
                    uint active = 0;
                    for (uint index = 0; index < count; index++)
                    {
                        uint track = tracks + index * 0x50;
                        cpu.bus.Read_CPU(cpu, track, DATA, 8);
                        if ((cpu.GPr[DATA].u32 & 0x80) == 0)
                        {
                            continue;
                        }

                        active |= 1u << (int)index;
                        cpu.bus.Read_CPU(cpu, track + 0x20, DATA, 32);
                        uint channel = cpu.GPr[DATA].u32;
                        while (channel != 0)
                        {
                            cpu.bus.Read_CPU(cpu, channel, DATA, 8);
                            uint state = cpu.GPr[DATA].u32;
                            if ((state & 0xC7) == 0)
                            {
                                cpu.GPr[0].u32 = channel;
                                MusicPlayerUnlink();
                            }
                            else
                            {
                                cpu.bus.Read_CPU(cpu, channel + 0x10, DATA, 8);
                                uint gate = cpu.GPr[DATA].u32;
                                if (gate != 0)
                                {
                                    cpu.GPr[DATA].u32 = --gate;
                                    cpu.bus.Write_CPU(cpu, channel + 0x10, DATA, 8);
                                    if (gate == 0)
                                    {
                                        cpu.GPr[DATA].u32 = state | 0x40;
                                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                                    }
                                }
                            }

                            cpu.bus.Read_CPU(cpu, channel + 0x34, DATA, 32);
                            channel = cpu.GPr[DATA].u32;
                        }

                        cpu.bus.Read_CPU(cpu, track, DATA, 8);
                        if ((cpu.GPr[DATA].u32 & 0x40) != 0)
                        {
                            cpu.GPr[0].u32 = track;
                            MusicPlayerClear();
                            cpu.GPr[DATA].u32 = 0x80;
                            cpu.bus.Write_CPU(cpu, track, DATA, 8);
                            cpu.GPr[DATA].u32 = 2;
                            cpu.bus.Write_CPU(cpu, track + 0x0F, DATA, 8);
                            cpu.GPr[DATA].u32 = 0x40;
                            cpu.bus.Write_CPU(cpu, track + 0x13, DATA, 8);
                            cpu.GPr[DATA].u32 = 0x16;
                            cpu.bus.Write_CPU(cpu, track + 0x19, DATA, 8);
                            cpu.GPr[DATA].u32 = 1;
                            cpu.bus.Write_CPU(cpu, track + 0x24, DATA, 8);
                        }

                        while (true)
                        {
                            cpu.bus.Read_CPU(cpu, track + 1, DATA, 8);
                            if (!(cpu.GPr[DATA].u32 == 0))
                                break;
                            cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                            uint source = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, source, DATA, 8);
                            uint command = cpu.GPr[DATA].u32;
                            if (command < 0x80)
                            {
                                cpu.bus.Read_CPU(cpu, track + 7, DATA, 8);
                                command = cpu.GPr[DATA].u32;
                            }
                            else
                            {
                                cpu.GPr[DATA].u32 = source + 1;
                                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                                if (command >= 0xBD)
                                {
                                    cpu.GPr[DATA].u32 = command;
                                    cpu.bus.Write_CPU(cpu, track + 7, DATA, 8);
                                }
                            }

                            if (command >= 0x80 && command <= 0xB0)
                            {
                                cpu.GPr[DATA].u32 = MusicLengths[(int)command - 0x80];
                                cpu.bus.Write_CPU(cpu, track + 1, DATA, 8);
                                continue;
                            }

                            uint callback;
                            uint resume;
                            if (command >= 0xCF)
                            {
                                cpu.bus.Read_CPU(cpu, area + 0x38, DATA, 32);
                                callback = cpu.GPr[DATA].u32;
                                cpu.GPr[0].u32 = command - 0xCF;
                                cpu.GPr[1].u32 = player;
                                cpu.GPr[2].u32 = track;
                                resume = 0x2224;
                            }
                            else
                            {
                                if (command >= 0xB1)
                                {
                                    uint slot = command - 0xB1;
                                    cpu.GPr[DATA].u32 = slot;
                                    cpu.bus.Write_CPU(cpu, player + 0x0A, DATA, 8);
                                    cpu.bus.Read_CPU(cpu, area + 0x34, DATA, 32);
                                    uint table = cpu.GPr[DATA].u32;
                                    if (table == 0x3738)
                                    {
                                        callback = SoundJumpEntries[(int)slot];
                                    }
                                    else
                                    {
                                        cpu.bus.Read_CPU(cpu, table + slot * 4, DATA, 32);
                                        callback = cpu.GPr[DATA].u32;
                                    }

                                    cpu.GPr[0].u32 = player;
                                    cpu.GPr[1].u32 = track;
                                    resume = 0x2242;
                                }
                                else
                                {
                                    cpu.LastError = $"GBA BIOS music track has invalid running status 0x{command:X2}.";
                                    return HardwareUnavailable;
                                }
                            }

                            uint position = cpu.runState->Address;
                            uint status = *cpu.CPSR;
                            uint link = cpu.GPr[LR].u32;
                            bool sequential = cpu.runState->Sequential;
                            cpu.GPr[LR].u32 = resume | 1;
                            *cpu.CPSR = (status & ~T) | ((callback & 1) != 0 ? T : 0);
                            cpu.runState->Address = callback & ((callback & 1) != 0 ? ~1u : ~3u);
                            cpu.runState->Sequential = false;
                            while (cpu.runState->Address != resume)
                            {
                                long result = cpu.RunX(1, resume);
                                if (result < 0)
                                {
                                    return (int)result;
                                }
                            }

                            cpu.GPr[LR].u32 = link;
                            cpu.SetStatus(status);
                            cpu.runState->Address = position;
                            cpu.runState->Sequential = sequential;
                            cpu.bus.Read_CPU(cpu, track, DATA, 8);
                            if (cpu.GPr[DATA].u32 == 0)
                            {
                                break;
                            }
                        }

                        cpu.bus.Read_CPU(cpu, track, DATA, 8);
                        if (cpu.GPr[DATA].u32 == 0)
                        {
                            continue;
                        }

                        cpu.bus.Read_CPU(cpu, track + 1, DATA, 8);
                        cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 - 1;
                        cpu.bus.Write_CPU(cpu, track + 1, DATA, 8);
                        cpu.bus.Read_CPU(cpu, track + 0x19, DATA, 8);
                        uint speed = cpu.GPr[DATA].u32;
                        cpu.bus.Read_CPU(cpu, track + 0x17, DATA, 8);
                        uint depth = cpu.GPr[DATA].u32;
                        if (speed == 0 || depth == 0)
                        {
                            continue;
                        }

                        cpu.bus.Read_CPU(cpu, track + 0x1C, DATA, 8);
                        uint delay = cpu.GPr[DATA].u32;
                        if (delay != 0)
                        {
                            cpu.GPr[DATA].u32 = delay - 1;
                            cpu.bus.Write_CPU(cpu, track + 0x1C, DATA, 8);
                            continue;
                        }

                        cpu.bus.Read_CPU(cpu, track + 0x1A, DATA, 8);
                        uint phase = cpu.GPr[DATA].u32 + speed;
                        cpu.GPr[DATA].u32 = phase;
                        cpu.bus.Write_CPU(cpu, track + 0x1A, DATA, 8);
                        int triangle = (sbyte)(phase - 0x40) < 0 ? (sbyte)phase : 0x80 - (int)phase;
                        byte modulation = (byte)(triangle * (int)depth >> 6);
                        cpu.bus.Read_CPU(cpu, track + 0x16, DATA, 8);
                        if (modulation != cpu.GPr[DATA].u32)
                        {
                            cpu.GPr[DATA].u32 = modulation;
                            cpu.bus.Write_CPU(cpu, track + 0x16, DATA, 8);
                            cpu.bus.Read_CPU(cpu, track, DATA, 8);
                            uint flags = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, track + 0x18, DATA, 8);
                            flags |= cpu.GPr[DATA].u32 == 0 ? 12u : 3u;
                            cpu.GPr[DATA].u32 = flags;
                            cpu.bus.Write_CPU(cpu, track, DATA, 8);
                        }
                    }

                    if (active == 0)
                    {
                        cpu.GPr[DATA].u32 = 0x80000000;
                        cpu.bus.Write_CPU(cpu, player + 4, DATA, 32);
                        cpu.GPr[DATA].u32 = 0x68736D53;
                        cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                        return 0;
                    }

                    cpu.GPr[DATA].u32 = active;
                    cpu.bus.Write_CPU(cpu, player + 4, DATA, 32);
                    cpu.bus.Read_CPU(cpu, player + 0x22, DATA, 16);
                    tempo = cpu.GPr[DATA].u32 - 150;
                    cpu.GPr[DATA].u32 = tempo;
                    cpu.bus.Write_CPU(cpu, player + 0x22, DATA, 16);
                }

                for (uint index = 0; index < count; index++)
                {
                    uint track = tracks + index * 0x50;
                    cpu.bus.Read_CPU(cpu, track, DATA, 8);
                    uint flags = cpu.GPr[DATA].u32;
                    if ((flags & 0x80) == 0 || (flags & 15) == 0)
                    {
                        continue;
                    }

                    cpu.GPr[0].u32 = player;
                    cpu.GPr[1].u32 = track;
                    int update = MusicPlayerTrackVolume();
                    if (update < 0)
                    {
                        return update;
                    }

                    cpu.bus.Read_CPU(cpu, track, DATA, 8);
                    flags = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x20, DATA, 32);
                    uint channel = cpu.GPr[DATA].u32;
                    while (channel != 0)
                    {
                        cpu.bus.Read_CPU(cpu, channel, DATA, 8);
                        if ((cpu.GPr[DATA].u32 & 0xC7) == 0)
                        {
                            cpu.GPr[0].u32 = channel;
                            MusicPlayerUnlink();
                            cpu.bus.Read_CPU(cpu, channel + 0x34, DATA, 32);
                            channel = cpu.GPr[DATA].u32;
                            continue;
                        }

                        cpu.bus.Read_CPU(cpu, channel + 1, DATA, 8);
                        uint type = cpu.GPr[DATA].u32 & 7;
                        if ((flags & 3) != 0)
                        {
                            cpu.bus.Read_CPU(cpu, channel + 0x12, DATA, 8);
                            uint velocity = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, track + 0x10, DATA, 8);
                            cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 * velocity >> 7;
                            cpu.bus.Write_CPU(cpu, channel + 2, DATA, 8);
                            cpu.bus.Read_CPU(cpu, track + 0x11, DATA, 8);
                            cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 * velocity >> 7;
                            cpu.bus.Write_CPU(cpu, channel + 3, DATA, 8);
                            if (type != 0)
                            {
                                cpu.bus.Read_CPU(cpu, channel + 0x1D, DATA, 8);
                                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 1;
                                cpu.bus.Write_CPU(cpu, channel + 0x1D, DATA, 8);
                            }
                        }

                        if ((flags & 12) != 0)
                        {
                            cpu.bus.Read_CPU(cpu, channel + 8, DATA, 8);
                            uint channelKey = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, track + 8, DATA, 8);
                            cpu.GPr[1].u32 = (uint)Math.Max(0, (int)channelKey + (sbyte)cpu.GPr[DATA].u32);
                            cpu.bus.Read_CPU(cpu, track + 9, DATA, 8);
                            cpu.GPr[2].u32 = cpu.GPr[DATA].u32;
                            if (type == 0)
                            {
                                cpu.bus.Read_CPU(cpu, channel + 0x24, DATA, 32);
                                cpu.GPr[0].u32 = cpu.GPr[DATA].u32;
                                MidiKey2Freq();
                            }
                            else
                            {
                                cpu.bus.Read_CPU(cpu, area + 0x30, DATA, 32);
                                uint callback = cpu.GPr[DATA].u32;
                                uint position = cpu.runState->Address;
                                uint status = *cpu.CPSR;
                                uint link = cpu.GPr[LR].u32;
                                bool sequential = cpu.runState->Sequential;
                                cpu.GPr[0].u32 = type;
                                cpu.GPr[LR].u32 = 0x2361;
                                *cpu.CPSR = (status & ~T) | ((callback & 1) != 0 ? T : 0);
                                cpu.runState->Address = callback & ((callback & 1) != 0 ? ~1u : ~3u);
                                cpu.runState->Sequential = false;
                                while (cpu.runState->Address != 0x2360)
                                {
                                    long result = cpu.RunX(1, 0x2360);
                                    if (result < 0)
                                    {
                                        return (int)result;
                                    }
                                }

                                cpu.GPr[LR].u32 = link;
                                cpu.SetStatus(status);
                                cpu.runState->Address = position;
                                cpu.runState->Sequential = sequential;
                                cpu.bus.Read_CPU(cpu, channel + 0x1D, DATA, 8);
                                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 2;
                                cpu.bus.Write_CPU(cpu, channel + 0x1D, DATA, 8);
                            }

                            cpu.GPr[DATA].u32 = cpu.GPr[0].u32;
                            cpu.bus.Write_CPU(cpu, channel + 0x20, DATA, 32);
                        }

                        cpu.bus.Read_CPU(cpu, channel + 0x34, DATA, 32);
                        channel = cpu.GPr[DATA].u32;
                    }

                    cpu.bus.Read_CPU(cpu, track, DATA, 8);
                    cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 & 0xF0;
                    cpu.bus.Write_CPU(cpu, track, DATA, 8);
                }

                cpu.GPr[DATA].u32 = 0x68736D53;
                cpu.bus.Write_CPU(cpu, player + 0x34, DATA, 32);
                return 0;
            }

            // BIOS 159C: calculate the track's stereo gains and fixed-point pitch.
            private int MusicPlayerTrackVolume()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                uint flags = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, track + 0x18, DATA, 8);
                uint modulation = cpu.GPr[DATA].u32;
                if ((flags & 1) != 0)
                {
                    cpu.bus.Read_CPU(cpu, track + 0x12, DATA, 8);
                    uint trackVolume = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x13, DATA, 8);
                    int volume = (int)(trackVolume * cpu.GPr[DATA].u32 >> 5);
                    if (modulation == 1)
                    {
                        cpu.bus.Read_CPU(cpu, track + 0x16, DATA, 8);
                        volume += (sbyte)cpu.GPr[DATA].u32;
                    }

                    cpu.bus.Read_CPU(cpu, track + 0x14, DATA, 8);
                    uint trackPan = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x15, DATA, 8);
                    int pan = (sbyte)trackPan * 2 + (sbyte)cpu.GPr[DATA].u32;
                    if (modulation == 2)
                    {
                        cpu.bus.Read_CPU(cpu, track + 0x16, DATA, 8);
                        pan += (sbyte)cpu.GPr[DATA].u32;
                    }

                    pan = Math.Clamp(pan, -128, 127);
                    cpu.GPr[DATA].u32 = (byte)((pan + 128) * volume >> 8);
                    cpu.bus.Write_CPU(cpu, track + 0x10, DATA, 8);
                    cpu.GPr[DATA].u32 = (byte)((127 - pan) * volume >> 8);
                    cpu.bus.Write_CPU(cpu, track + 0x11, DATA, 8);
                }

                if ((flags & 4) != 0)
                {
                    cpu.bus.Read_CPU(cpu, track + 0x0E, DATA, 8);
                    uint pitchBend = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x0F, DATA, 8);
                    uint bendRange = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x0C, DATA, 8);
                    uint fineTune = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x0A, DATA, 8);
                    uint keyShift = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x0B, DATA, 8);
                    uint additionalKeyShift = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, track + 0x0D, DATA, 8);
                    int pitch = (sbyte)pitchBend * (int)bendRange * 4 + (sbyte)fineTune * 4 + (sbyte)keyShift * 256 + (sbyte)additionalKeyShift * 256 + (int)cpu.GPr[DATA].u32;
                    if (modulation == 0)
                    {
                        cpu.bus.Read_CPU(cpu, track + 0x16, DATA, 8);
                        pitch += (sbyte)cpu.GPr[DATA].u32 * 16;
                    }

                    cpu.GPr[DATA].u32 = (uint)(pitch >> 8);
                    cpu.bus.Write_CPU(cpu, track + 8, DATA, 8);
                    cpu.GPr[DATA].u32 = (uint)pitch;
                    cpu.bus.Write_CPU(cpu, track + 9, DATA, 8);
                }

                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, area + 0x3C, DATA, 32);
                uint callback = cpu.GPr[DATA].u32;
                if ((callback & ~1u) != 0x1708)
                {
                    uint position = cpu.runState->Address;
                    uint status = *cpu.CPSR;
                    uint link = cpu.GPr[LR].u32;
                    bool sequential = cpu.runState->Sequential;
                    cpu.GPr[1].u32 = track;
                    cpu.GPr[LR].u32 = 0x1653;
                    *cpu.CPSR = (status & ~T) | ((callback & 1) != 0 ? T : 0);
                    cpu.runState->Address = callback & ((callback & 1) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    while (cpu.runState->Address != 0x1652)
                    {
                        long result = cpu.RunX(1, 0x1652);
                        if (result < 0)
                        {
                            return (int)result;
                        }
                    }

                    cpu.GPr[LR].u32 = link;
                    cpu.SetStatus(status);
                    cpu.runState->Address = position;
                    cpu.runState->Sequential = sequential;
                }

                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 & ~5u;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 2424: decode a note's optional operands and allocate its voice.
            private int MusicNote()
            {
                uint duration = cpu.GPr[0].u32;
                uint player = cpu.GPr[1].u32;
                uint track = cpu.GPr[2].u32;
                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = MusicLengths[(int)duration];
                cpu.bus.Write_CPU(cpu, track + 4, DATA, 8);
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint sequence = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, sequence, DATA, 8);
                uint operand = cpu.GPr[DATA].u32;
                if (operand < 0x80)
                {
                    cpu.GPr[DATA].u32 = operand;
                    cpu.bus.Write_CPU(cpu, track + 5, DATA, 8);
                    cpu.bus.Read_CPU(cpu, ++sequence, DATA, 8);
                    operand = cpu.GPr[DATA].u32;
                    if (operand < 0x80)
                    {
                        cpu.GPr[DATA].u32 = operand;
                        cpu.bus.Write_CPU(cpu, track + 6, DATA, 8);
                        cpu.bus.Read_CPU(cpu, ++sequence, DATA, 8);
                        operand = cpu.GPr[DATA].u32;
                        if (operand < 0x80)
                        {
                            cpu.bus.Read_CPU(cpu, track + 4, DATA, 8);
                            cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 + operand;
                            cpu.bus.Write_CPU(cpu, track + 4, DATA, 8);
                            sequence++;
                        }
                    }

                    cpu.GPr[DATA].u32 = sequence;
                    cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                }

                uint voice = track + 0x24;
                cpu.bus.Read_CPU(cpu, voice, DATA, 8);
                uint kind = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, track + 5, DATA, 8);
                uint key = cpu.GPr[DATA].u32;
                if ((kind & 0xC0) != 0)
                {
                    uint voiceIndex;
                    if ((kind & 0x40) != 0)
                    {
                        cpu.bus.Read_CPU(cpu, track + 0x2C, DATA, 32);
                        uint keyMap = cpu.GPr[DATA].u32;
                        cpu.bus.Read_CPU(cpu, keyMap + key, DATA, 8);
                        voiceIndex = cpu.GPr[DATA].u32;
                    }
                    else
                    {
                        voiceIndex = key;
                    }

                    cpu.bus.Read_CPU(cpu, track + 0x28, DATA, 32);
                    voice = cpu.GPr[DATA].u32 + voiceIndex * 12;
                    cpu.bus.Read_CPU(cpu, voice, DATA, 8);
                    if ((cpu.GPr[DATA].u32 & 0xC0) != 0)
                    {
                        return 0;
                    }

                    if ((kind & 0x80) != 0)
                    {
                        cpu.bus.Read_CPU(cpu, voice + 3, DATA, 8);
                        uint pan = cpu.GPr[DATA].u32;
                        if ((pan & 0x80) != 0)
                        {
                            cpu.GPr[DATA].u32 = (pan - 0xC0) * 2;
                            cpu.bus.Write_CPU(cpu, track + 0x15, DATA, 8);
                            cpu.bus.Read_CPU(cpu, track, DATA, 8);
                            cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 3;
                            cpu.bus.Write_CPU(cpu, track, DATA, 8);
                        }

                        cpu.bus.Read_CPU(cpu, voice + 1, DATA, 8);
                        key = cpu.GPr[DATA].u32;
                    }
                }

                cpu.bus.Read_CPU(cpu, player + 9, DATA, 8);
                uint playerPriority = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, track + 0x1D, DATA, 8);
                uint priority = Math.Min(255u, playerPriority + cpu.GPr[DATA].u32);
                cpu.bus.Read_CPU(cpu, voice, DATA, 8);
                uint type = cpu.GPr[DATA].u32 & 7;
                uint channel = 0;
                if (type != 0)
                {
                    cpu.bus.Read_CPU(cpu, area + 0x1C, DATA, 32);
                    uint psg = cpu.GPr[DATA].u32;
                    if (psg == 0)
                    {
                        return 0;
                    }

                    channel = psg + (type - 1) * 0x40;
                    cpu.bus.Read_CPU(cpu, channel, DATA, 8);
                    uint state = cpu.GPr[DATA].u32;
                    if ((state & 0xC7) != 0 && (state & 0x40) == 0)
                    {
                        cpu.bus.Read_CPU(cpu, channel + 0x13, DATA, 8);
                        uint previousPriority = cpu.GPr[DATA].u32;
                        if (previousPriority > priority)
                        {
                            return 0;
                        }
                        else if (previousPriority == priority)
                        {
                            cpu.bus.Read_CPU(cpu, channel + 0x2C, DATA, 32);
                            if (cpu.GPr[DATA].u32 < track)
                            {
                                return 0;
                            }
                        }
                    }
                }
                else
                {
                    uint lowestPriority = priority;
                    uint latestTrack = track;
                    bool released = false;
                    cpu.bus.Read_CPU(cpu, area + 6, DATA, 8);
                    uint count = cpu.GPr[DATA].u32;
                    for (uint index = 0; index < count; index++)
                    {
                        uint candidate = area + 0x50 + index * 0x40;
                        cpu.bus.Read_CPU(cpu, candidate, DATA, 8);
                        uint state = cpu.GPr[DATA].u32;
                        if ((state & 0xC7) == 0)
                        {
                            channel = candidate;
                            break;
                        }

                        cpu.bus.Read_CPU(cpu, candidate + 0x13, DATA, 8);
                        uint candidatePriority = cpu.GPr[DATA].u32;
                        cpu.bus.Read_CPU(cpu, candidate + 0x2C, DATA, 32);
                        uint owner = cpu.GPr[DATA].u32;
                        if ((state & 0x40) != 0 && !released)
                        {
                            released = true;
                            lowestPriority = candidatePriority;
                            latestTrack = owner;
                            channel = candidate;
                        }
                        else
                        {
                            if (!released || (state & 0x40) != 0)
                            {
                                if (candidatePriority < lowestPriority || (candidatePriority == lowestPriority && owner >= latestTrack))
                                {
                                    lowestPriority = candidatePriority;
                                    latestTrack = owner;
                                    channel = candidate;
                                }
                            }
                        }
                    }

                    if (channel == 0)
                    {
                        return 0;
                    }
                }

                cpu.GPr[0].u32 = channel;
                MusicPlayerUnlink();
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, channel + 0x30, DATA, 32);
                cpu.bus.Read_CPU(cpu, track + 0x20, DATA, 32);
                uint head = cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = head;
                cpu.bus.Write_CPU(cpu, channel + 0x34, DATA, 32);
                if (head != 0)
                {
                    cpu.GPr[DATA].u32 = channel;
                    cpu.bus.Write_CPU(cpu, head + 0x30, DATA, 32);
                }

                cpu.GPr[DATA].u32 = channel;
                cpu.bus.Write_CPU(cpu, track + 0x20, DATA, 32);
                cpu.GPr[DATA].u32 = track;
                cpu.bus.Write_CPU(cpu, channel + 0x2C, DATA, 32);
                cpu.bus.Read_CPU(cpu, track + 0x1B, DATA, 8);
                uint delay = cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = delay;
                cpu.bus.Write_CPU(cpu, track + 0x1C, DATA, 8);
                if (delay != 0)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, track + 0x1A, DATA, 8);
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, track + 0x16, DATA, 8);
                }

                cpu.GPr[0].u32 = player;
                cpu.GPr[1].u32 = track;
                int update = MusicPlayerTrackVolume();
                if (update < 0)
                {
                    return update;
                }

                cpu.bus.Read_CPU(cpu, track + 4, DATA, 32);
                cpu.bus.Write_CPU(cpu, channel + 0x10, DATA, 32);
                cpu.GPr[DATA].u32 = priority;
                cpu.bus.Write_CPU(cpu, channel + 0x13, DATA, 8);
                cpu.GPr[DATA].u32 = key;
                cpu.bus.Write_CPU(cpu, channel + 8, DATA, 8);
                cpu.bus.Read_CPU(cpu, voice, DATA, 8);
                cpu.bus.Write_CPU(cpu, channel + 1, DATA, 8);
                cpu.bus.Read_CPU(cpu, voice + 4, DATA, 32);
                uint wave = cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = wave;
                cpu.bus.Write_CPU(cpu, channel + 0x24, DATA, 32);
                cpu.bus.Read_CPU(cpu, voice + 8, DATA, 32);
                cpu.bus.Write_CPU(cpu, channel + 4, DATA, 32);
                cpu.bus.Read_CPU(cpu, track + 0x1E, DATA, 16);
                cpu.bus.Write_CPU(cpu, channel + 0x0C, DATA, 16);
                cpu.bus.Read_CPU(cpu, channel + 0x12, DATA, 8);
                uint velocity = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, track + 0x10, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 * velocity >> 7;
                cpu.bus.Write_CPU(cpu, channel + 2, DATA, 8);
                cpu.bus.Read_CPU(cpu, track + 0x11, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 * velocity >> 7;
                cpu.bus.Write_CPU(cpu, channel + 3, DATA, 8);
                cpu.bus.Read_CPU(cpu, track + 8, DATA, 8);
                uint pitch = (uint)Math.Max(0, (int)key + (sbyte)cpu.GPr[DATA].u32);
                cpu.GPr[1].u32 = pitch;
                cpu.bus.Read_CPU(cpu, track + 9, DATA, 8);
                cpu.GPr[2].u32 = cpu.GPr[DATA].u32;
                if (type == 0)
                {
                    cpu.GPr[0].u32 = wave;
                    MidiKey2Freq();
                }
                else
                {
                    cpu.bus.Read_CPU(cpu, voice + 2, DATA, 8);
                    cpu.bus.Write_CPU(cpu, channel + 0x1E, DATA, 8);
                    cpu.bus.Read_CPU(cpu, voice + 3, DATA, 8);
                    uint sweep = cpu.GPr[DATA].u32;
                    if ((sweep & 0x80) == 0)
                    {
                        cpu.GPr[DATA].u32 = sweep;
                        cpu.bus.Write_CPU(cpu, channel + 0x1F, DATA, 8);
                    }

                    cpu.bus.Read_CPU(cpu, area + 0x30, DATA, 32);
                    uint callback = cpu.GPr[DATA].u32;
                    cpu.GPr[0].u32 = type;
                    uint position = cpu.runState->Address;
                    uint status = *cpu.CPSR;
                    uint link = cpu.GPr[LR].u32;
                    bool sequential = cpu.runState->Sequential;
                    cpu.GPr[LR].u32 = 0x25F5;
                    *cpu.CPSR = (status & ~T) | ((callback & 1) != 0 ? T : 0);
                    cpu.runState->Address = callback & ((callback & 1) != 0 ? ~1u : ~3u);
                    cpu.runState->Sequential = false;
                    while (cpu.runState->Address != 0x25F4)
                    {
                        long result = cpu.RunX(1, 0x25F4);
                        if (result < 0)
                        {
                            return (int)result;
                        }
                    }

                    cpu.GPr[LR].u32 = link;
                    cpu.SetStatus(status);
                    cpu.runState->Address = position;
                    cpu.runState->Sequential = sequential;
                }

                cpu.GPr[DATA].u32 = cpu.GPr[0].u32;
                cpu.bus.Write_CPU(cpu, channel + 0x20, DATA, 32);
                cpu.GPr[DATA].u32 = 0x80;
                cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                cpu.bus.Read_CPU(cpu, track, DATA, 8);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 & 0xF0;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 2664: release and unlink the track's voices, then end the track.
            private int MusicEnd()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x20, DATA, 32);
                uint channel = cpu.GPr[DATA].u32;
                while (channel != 0)
                {
                    cpu.bus.Read_CPU(cpu, channel, DATA, 8);
                    uint state = cpu.GPr[DATA].u32;
                    if ((state & 0xC7) != 0)
                    {
                        cpu.GPr[DATA].u32 = state | 0x40;
                        cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                    }

                    cpu.GPr[0].u32 = channel;
                    MusicPlayerUnlink();
                    cpu.bus.Read_CPU(cpu, channel + 0x34, DATA, 32);
                    channel = cpu.GPr[DATA].u32;
                }

                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, track, DATA, 8);
                return 0;
            }

            // BIOS 26CE: jump to the unaligned little-endian sequence address.
            private int MusicGoto()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, source + 3, DATA, 8);
                uint addressHighByte = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, source + 2, DATA, 8);
                uint addressMiddleByte = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, source + 1, DATA, 8);
                uint target = addressHighByte << 24 | addressMiddleByte << 16 | cpu.GPr[DATA].u32 << 8;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    target |= cpu.GPr[DATA].u32;
                }

                cpu.GPr[DATA].u32 = target;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                return 0;
            }

            // BIOS 26EE: three-deep pattern return stack.
            private int MusicPattern()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 2, DATA, 8);
                uint depth = cpu.GPr[DATA].u32;
                if (depth >= 3)
                {
                    return MusicEnd();
                }

                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 + 4;
                cpu.bus.Write_CPU(cpu, track + 0x44 + depth * 4, DATA, 32);
                cpu.GPr[DATA].u32 = depth + 1;
                cpu.bus.Write_CPU(cpu, track + 2, DATA, 8);
                return MusicGoto();
            }

            // BIOS 2708: return from the current pattern when the stack is nonempty.
            private int MusicPatternEnd()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 2, DATA, 8);
                uint depth = cpu.GPr[DATA].u32;
                if (depth != 0)
                {
                    cpu.GPr[DATA].u32 = --depth;
                    cpu.bus.Write_CPU(cpu, track + 2, DATA, 8);
                    cpu.bus.Read_CPU(cpu, track + 0x44 + depth * 4, DATA, 32);
                    cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                }

                return 0;
            }

            // BIOS 271C: repeat zero means an unconditional branch.
            private int MusicRepeat()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 8);
                uint limit = cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                if (limit == 0)
                {
                    return MusicGoto();
                }

                cpu.bus.Read_CPU(cpu, track + 3, DATA, 8);
                uint count = cpu.GPr[DATA].u32 + 1;
                cpu.GPr[DATA].u32 = count;
                cpu.bus.Write_CPU(cpu, track + 3, DATA, 8);
                if (source < 0x02000000)
                {
                    limit = 0;
                }

                if (count < limit)
                {
                    return MusicGoto();
                }

                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, track + 3, DATA, 8);
                cpu.GPr[DATA].u32 = source + 5;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                return 0;
            }

            // BIOS 2754: apply the player's tempo multiplier.
            private int MusicTempo()
            {
                uint player = cpu.GPr[0].u32;
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint tempo;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    tempo = cpu.GPr[DATA].u32 * 2;
                }
                else
                {
                    tempo = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.GPr[DATA].u32 = tempo;
                cpu.bus.Write_CPU(cpu, player + 0x1C, DATA, 16);
                cpu.bus.Read_CPU(cpu, player + 0x1E, DATA, 16);
                cpu.GPr[DATA].u32 = tempo * cpu.GPr[DATA].u32 >> 8;
                cpu.bus.Write_CPU(cpu, player + 0x20, DATA, 16);
                return 0;
            }

            // BIOS 277A: copy the selected twelve-byte voice definition into the track.
            private int MusicVoice()
            {
                uint player = cpu.GPr[0].u32;
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, player + 0x30, DATA, 32);
                uint voiceGroup = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 8);
                uint voice = voiceGroup + cpu.GPr[DATA].u32 * 12;
                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                for (uint offset = 0; offset < 12; offset += 4)
                {
                    if (voice >= 0x02000000)
                    {
                        cpu.bus.Read_CPU(cpu, voice + offset, DATA, 32);
                    }
                    else
                    {
                        cpu.GPr[DATA].u32 = 0;
                    }

                    cpu.bus.Write_CPU(cpu, track + 0x24 + offset, DATA, 32);
                }

                return 0;
            }

            // BIOS 281E: change the modulation target and invalidate volume and pitch.
            private int MusicModType()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                uint value;
                if (source >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source, DATA, 8);
                    value = cpu.GPr[DATA].u32;
                }
                else
                {
                    value = 0;
                }

                cpu.GPr[DATA].u32 = source + 1;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                cpu.bus.Read_CPU(cpu, track + 0x18, DATA, 8);
                if (value != cpu.GPr[DATA].u32)
                {
                    cpu.GPr[DATA].u32 = value;
                    cpu.bus.Write_CPU(cpu, track + 0x18, DATA, 8);
                    cpu.bus.Read_CPU(cpu, track, DATA, 8);
                    cpu.GPr[DATA].u32 = cpu.GPr[DATA].u32 | 15;
                    cpu.bus.Write_CPU(cpu, track, DATA, 8);
                }

                return 0;
            }

            // BIOS 284A: write a sequence byte to the selected sound I/O register.
            private int MusicPort()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 8);
                uint address = 0x04000060 + cpu.GPr[DATA].u32;
                cpu.GPr[DATA].u32 = source + 2;
                cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                if (source + 1 >= 0x02000000)
                {
                    cpu.bus.Read_CPU(cpu, source + 1, DATA, 8);
                }
                else
                {
                    cpu.GPr[DATA].u32 = 0;
                }

                cpu.bus.Write_CPU(cpu, address, DATA, 8);
                return 0;
            }

            // BIOS 2628: release the first active voice matching the tie key.
            private int MusicEndTie()
            {
                uint track = cpu.GPr[1].u32;
                cpu.bus.Read_CPU(cpu, track + 0x40, DATA, 32);
                uint source = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, source, DATA, 8);
                uint key = cpu.GPr[DATA].u32;
                if (key < 0x80)
                {
                    cpu.GPr[DATA].u32 = key;
                    cpu.bus.Write_CPU(cpu, track + 5, DATA, 8);
                    cpu.GPr[DATA].u32 = source + 1;
                    cpu.bus.Write_CPU(cpu, track + 0x40, DATA, 32);
                }
                else
                {
                    cpu.bus.Read_CPU(cpu, track + 5, DATA, 8);
                    key = cpu.GPr[DATA].u32;
                }

                cpu.bus.Read_CPU(cpu, track + 0x20, DATA, 32);
                uint channel = cpu.GPr[DATA].u32;
                while (channel != 0)
                {
                    cpu.bus.Read_CPU(cpu, channel, DATA, 8);
                    uint state = cpu.GPr[DATA].u32;
                    if ((state & 0x83) != 0)
                    {
                        cpu.bus.Read_CPU(cpu, channel + 0x11, DATA, 8);
                        if (cpu.GPr[DATA].u32 == key)
                        {
                            cpu.GPr[DATA].u32 = state | 0x40;
                            cpu.bus.Write_CPU(cpu, channel, DATA, 8);
                            break;
                        }
                    }

                    cpu.bus.Read_CPU(cpu, channel + 0x34, DATA, 32);
                    channel = cpu.GPr[DATA].u32;
                }

                return 0;
            }

            // BIOS SWI 25: transmit the prepared client image through the serial registers.
            private int MultiBoot()
            {
                uint parameters = cpu.GPr[0].u32;
                uint mode = cpu.GPr[1].u32;
                uint result = 1;
                uint serialControl = 0;
                uint clients = 0;
                uint source = 0;
                uint length = 0;
                bool valid = (parameters & 0x0E000000) != 0 && ((parameters + 255) & 0x0E000000) != 0 && ((parameters >> 20) & 0xE8) == 0x20 && (int)mode <= 2;
                if (valid)
                {
                    serialControl = mode == 1 ? 0u : (0x1089u | mode);
                    cpu.GPr[DATA].u32 = serialControl;
                    cpu.bus.Write_CPU(cpu, parameters + 0x3A, DATA, 16);
                    cpu.bus.Read_CPU(cpu, parameters + 0x20, DATA, 32);
                    source = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, parameters + 0x24, DATA, 32);
                    length = (cpu.GPr[DATA].u32 - source) & 0x3FFF8;
                    cpu.GPr[DATA].u32 = source;
                    cpu.bus.Write_CPU(cpu, parameters + 0x10, DATA, 32);
                    cpu.GPr[DATA].u32 = length;
                    cpu.bus.Write_CPU(cpu, parameters + 0x0C, DATA, 32);
                    valid = length != 0 && (source & 0x0E000000) != 0 && ((source + length) & 0x0E000000) != 0;
                }

                if (valid)
                {
                    cpu.bus.Read_CPU(cpu, 0x040000BA, DATA, 16);
                    uint dma0Control = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, 0x040000C6, DATA, 16);
                    uint dma1Control = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, 0x040000D2, DATA, 16);
                    uint dma2Control = cpu.GPr[DATA].u32;
                    cpu.bus.Read_CPU(cpu, 0x040000DE, DATA, 16);
                    uint dma = dma0Control | dma1Control | dma2Control | cpu.GPr[DATA].u32;
                    valid = (dma & 0x8000) == 0;
                }

                if (valid)
                {
                    cpu.bus.Read_CPU(cpu, parameters + 0x1E, DATA, 8);
                    clients = (cpu.GPr[DATA].u32 >> 1) & 7;
                    cpu.bus.Read_CPU(cpu, 0x04000120, DATA, 16);
                    uint seed = cpu.GPr[DATA].u32;
                    if (serialControl != 0)
                    {
                        clients &= 1;
                        cpu.bus.Read_CPU(cpu, parameters + 0x14, DATA, 8);
                        seed = cpu.GPr[DATA].u32;
                    }

                    cpu.GPr[DATA].u32 = clients;
                    cpu.bus.Write_CPU(cpu, parameters + 8, DATA, 8);
                    cpu.GPr[DATA].u32 = seed;
                    cpu.bus.Write_CPU(cpu, parameters + 4, DATA, 8);
                    cpu.GPr[DATA].u32 = serialControl == 0 ? 0xA517u : 0xC37Bu;
                    cpu.bus.Write_CPU(cpu, parameters + 0x3E, DATA, 16);
                    cpu.GPr[DATA].u32 = serialControl == 0 ? 0xFFF8u : 0xC387u;
                    cpu.bus.Write_CPU(cpu, parameters + 0x38, DATA, 16);
                    cpu.GPr[DATA].u32 = serialControl == 0 ? 0x6465646Fu : 0x43202F2Fu;
                    cpu.bus.Write_CPU(cpu, parameters + 0x40, DATA, 32);
                    cpu.bus.Read_CPU(cpu, parameters + 0x18, DATA, 32);
                    cpu.bus.Write_CPU(cpu, parameters, DATA, 32);
                    cpu.bus.Read_CPU(cpu, parameters + 0x1C, DATA, 8);
                    cpu.bus.Write_CPU(cpu, parameters, DATA, 8);
                    for (int client = 0; client < 3; client++)
                    {
                        if ((clients & (1u << client)) != 0)
                        {
                            cpu.bus.Read_CPU(cpu, 0x04000123 + (uint)client * 2, DATA, 8);
                            if (cpu.GPr[DATA].u32 != 0x73)
                            {
                                valid = false;
                            }
                        }
                    }
                }

                if (valid)
                {
                    uint end = source + length;
                    cpu.GPr[DATA].u32 = end;
                    cpu.bus.Write_CPU(cpu, parameters + 0x0C, DATA, 32);
                    uint data = (length >> 2) - 0x34;
                    uint address = source;
                    uint encrypted = 0;
                    uint phase = 2;
                    bool firstTransfer = true;
                    bool waitingForReady = false;
                    bool checkingCrc = false;
                    cpu.runState->Count += 0x3FFF7 * 3;
                    cpu.bus.Advance(cpu);
                    while (valid)
                    {
                        // Each transfer uses the same delay and registers as BIOS 2AA6.
                        cpu.runState->Count += 150 * 3;
                        cpu.bus.Advance(cpu);
                        cpu.GPr[DATA].u32 = data;
                        cpu.bus.Write_CPU(cpu, 0x04000120, DATA, 32);
                        cpu.GPr[DATA].u32 = data;
                        cpu.bus.Write_CPU(cpu, 0x0400012A, DATA, 16);
                        cpu.GPr[DATA].u32 = serialControl == 0 ? 0x2083u : serialControl;
                        cpu.bus.Write_CPU(cpu, 0x04000128, DATA, 16);
                        while (true)
                        {
                            cpu.bus.Read_CPU(cpu, 0x04000128, DATA, 16);
                            if (!((cpu.GPr[DATA].u32 & 0x80) != 0))
                                break;
                            cpu.bus.Advance(cpu);
                        }

                        if (firstTransfer)
                        {
                            firstTransfer = false;
                            cpu.bus.Read_CPU(cpu, 0x04000122, DATA, 16);
                            cpu.bus.Write_CPU(cpu, parameters + 5, DATA, 8);
                            if (serialControl == 0)
                            {
                                cpu.bus.Read_CPU(cpu, 0x04000124, DATA, 16);
                            }
                            else
                            {
                                cpu.GPr[DATA].u32 = 255;
                            }

                            cpu.bus.Write_CPU(cpu, parameters + 6, DATA, 8);
                            if (serialControl == 0)
                            {
                                cpu.bus.Read_CPU(cpu, 0x04000126, DATA, 16);
                            }
                            else
                            {
                                cpu.GPr[DATA].u32 = 255;
                            }

                            cpu.bus.Write_CPU(cpu, parameters + 7, DATA, 8);
                        }
                        else
                        {
                            if (checkingCrc)
                            {
                                for (int client = 0; client < 3; client++)
                                {
                                    if ((clients & (1u << client)) != 0)
                                    {
                                        cpu.bus.Read_CPU(cpu, 0x04000122 + (uint)client * 2, DATA, 16);
                                        if (cpu.GPr[DATA].u32 != data)
                                        {
                                            valid = false;
                                        }
                                    }
                                }

                                if (valid)
                                {
                                    result = 0;
                                }

                                break;
                            }
                            else
                            {
                                if (waitingForReady)
                                {
                                    bool ready = true;
                                    for (int client = 0; client < 3; client++)
                                    {
                                        if ((clients & (1u << client)) == 0)
                                        {
                                            continue;
                                        }

                                        cpu.bus.Read_CPU(cpu, 0x04000122 + (uint)client * 2, DATA, 16);
                                        uint response = cpu.GPr[DATA].u32;
                                        if (response == 0x75)
                                        {
                                            continue;
                                        }

                                        if (data != 0x65 || response != 0x74)
                                        {
                                            valid = false;
                                        }

                                        ready = false;
                                    }

                                    if (!valid)
                                    {
                                        break;
                                    }

                                    if (data == 0x66)
                                    {
                                        cpu.bus.Read_CPU(cpu, parameters + 0x38, DATA, 16);
                                        uint crc = cpu.GPr[DATA].u32;
                                        cpu.bus.Read_CPU(cpu, parameters + 4, DATA, 32);
                                        uint word = cpu.GPr[DATA].u32;
                                        cpu.bus.Read_CPU(cpu, parameters + 0x3E, DATA, 16);
                                        uint polynomial = cpu.GPr[DATA].u32;
                                        for (int bit = 0; bit < 32; bit++)
                                        {
                                            uint carry = (crc ^ word) & 1;
                                            crc >>= 1;
                                            if (carry != 0)
                                            {
                                                crc ^= polynomial;
                                            }

                                            word >>= 1;
                                        }

                                        data = crc;
                                        checkingCrc = true;
                                    }
                                    else
                                    {
                                        if (ready)
                                        {
                                            data = 0x66;
                                        }
                                    }

                                    continue;
                                }
                                else
                                {
                                    uint acknowledged = (address - source + 0x020000C0) & 0xFFFF;
                                    for (int client = 0; client < 3; client++)
                                    {
                                        if ((clients & (1u << client)) != 0)
                                        {
                                            cpu.bus.Read_CPU(cpu, 0x04000122 + (uint)client * 2, DATA, 16);
                                            if (cpu.GPr[DATA].u32 != acknowledged)
                                            {
                                                valid = false;
                                            }
                                        }
                                    }

                                    if (!valid)
                                    {
                                        break;
                                    }

                                    if (phase == 1)
                                    {
                                        waitingForReady = true;
                                        data = 0x65;
                                        continue;
                                    }

                                    address += serialControl == 0 ? 2u : 4u;
                                    if (address == end)
                                    {
                                        data = 0x65;
                                        phase--;
                                        continue;
                                    }
                                }
                            }
                        }

                        if (((address - source) & 2) == 0)
                        {
                            cpu.bus.Read_CPU(cpu, address, DATA, 32);
                            uint word = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, parameters + 0x38, DATA, 16);
                            uint crc = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, parameters + 0x3E, DATA, 16);
                            uint polynomial = cpu.GPr[DATA].u32;
                            for (int bit = 0; bit < 32; bit++)
                            {
                                uint carry = (crc ^ word) & 1;
                                crc >>= 1;
                                if (carry != 0)
                                {
                                    crc ^= polynomial;
                                }

                                word >>= 1;
                            }

                            cpu.GPr[DATA].u32 = crc;
                            cpu.bus.Write_CPU(cpu, parameters + 0x38, DATA, 16);
                            cpu.bus.Read_CPU(cpu, parameters, DATA, 32);
                            uint random = unchecked(cpu.GPr[DATA].u32 * 0x6F646573 + 1);
                            cpu.GPr[DATA].u32 = random;
                            cpu.bus.Write_CPU(cpu, parameters, DATA, 32);
                            cpu.bus.Read_CPU(cpu, address, DATA, 32);
                            uint addressValue2 = cpu.GPr[DATA].u32;
                            cpu.bus.Read_CPU(cpu, parameters + 0x40, DATA, 32);
                            encrypted = addressValue2 ^ random ^ unchecked(0u - (address - source + 0x020000C0)) ^ cpu.GPr[DATA].u32;
                            cpu.GPr[DATA].u32 = encrypted >> 16;
                            cpu.bus.Write_CPU(cpu, parameters + 0x3C, DATA, 16);
                            data = encrypted;
                        }
                        else
                        {
                            data = encrypted >> 16;
                        }
                    }
                }

                cpu.GPr[DATA].u32 = result;
                cpu.bus.Write_CPU(cpu, parameters + 0x38, DATA, 32);
                cpu.GPr[DATA].u32 = result;
                cpu.bus.Write_CPU(cpu, parameters + 0x3C, DATA, 32);
                cpu.GPr[DATA].u32 = result;
                cpu.bus.Write_CPU(cpu, parameters + 0x40, DATA, 32);
                for (uint offset = 0; offset < 0x14; offset += 4)
                {
                    cpu.GPr[DATA].u32 = result;
                    cpu.bus.Write_CPU(cpu, parameters + offset, DATA, 32);
                }

                cpu.GPr[0].u32 = result;
                return 0;
            }

            // BIOS SWI 26: power-on state and cartridge handoff, without a firmware image.
            private int HardReset()
            {
                cpu.bus.Reset();
                Array.Clear(RAM.CPU_REGISTERS);
                cpu.SetStatus(0x13);
                cpu.GPr[SP].u32 = 0x03007FE0;
                cpu.SetStatus(0x12);
                cpu.GPr[SP].u32 = 0x03007FA0;
                cpu.SetStatus(0x1F);
                cpu.GPr[SP].u32 = 0x03007F00;
                cpu.runState->Halted = false;
                cpu.runState->Stopped = false;
                cpu.runState->Address = 0x08000000;
                cpu.runState->Sequential = false;
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, 32, false);
                cpu.runState->Count += cpu.bus.AccessCycles(cpu.runState->Address, 32, true);
                WaitMask = 0;
                IRQActive = false;
                return 0;
            }

            // BIOS SWI 27: write the requested power-state byte to HALTCNT.
            private int CustomHalt()
            {
                uint value = cpu.GPr[2].u32 & 255;
                cpu.GPr[DATA].u32 = value;
                cpu.bus.Write_CPU(cpu, 0x04000301, DATA, 8);
                cpu.runState->Stopped = (value & 0x80) != 0;
                cpu.runState->Halted = (value & 0x80) == 0;
                return 0;
            }

            // BIOS SWI 28: disable FIFO DMA while preserving the mixer state.
            private int SoundDriverVSyncOff()
            {
                cpu.bus.Read_CPU(cpu, 0x03007FF0, DATA, 32);
                uint area = cpu.GPr[DATA].u32;
                cpu.bus.Read_CPU(cpu, area, DATA, 32);
                uint signature = cpu.GPr[DATA].u32;
                if (signature < 0x68736D53 || signature > 0x68736D54)
                {
                    return 0;
                }

                cpu.GPr[DATA].u32 = signature + 1;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, 0x040000C6, DATA, 16);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, 0x040000D2, DATA, 16);
                cpu.GPr[DATA].u32 = 0;
                cpu.bus.Write_CPU(cpu, area + 0x04, DATA, 8);
                for (uint offset = 0x350; offset < 0xFB0; offset += 4)
                {
                    cpu.GPr[DATA].u32 = 0;
                    cpu.bus.Write_CPU(cpu, area + offset, DATA, 32);
                }

                cpu.GPr[DATA].u32 = signature;
                cpu.bus.Write_CPU(cpu, area, DATA, 32);
                return 0;
            }

            // BIOS SWI 29: restart FIFO DMA after sound-driver suspension.
            private int SoundDriverVSyncOn()
            {
                cpu.GPr[DATA].u32 = 0xB600;
                cpu.bus.Write_CPU(cpu, 0x040000C6, DATA, 16);
                cpu.GPr[DATA].u32 = 0xB600;
                cpu.bus.Write_CPU(cpu, 0x040000D2, DATA, 16);
                return 0;
            }
        }
    }
}
