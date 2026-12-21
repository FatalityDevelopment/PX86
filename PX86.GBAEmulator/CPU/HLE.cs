using System.Numerics;
using PX86.GBAEmulator.Memory;

namespace PX86.GBAEmulator.CPU
{
    public unsafe partial class CPU
    {
        // These BIOS services are entered by SWI, not by decoding arbitrary ROM branches.
        // Real BIOS mode keeps executing the actual exception vectors and BIOS instructions.
        private int ExecuteHLE(ref ARM7TDMI.ICacheEntry instruction)
        {
            int function = instruction.Mode == 0 ? (int)((instruction.Raw32 >> 16) & 255) : (int)(instruction.Raw32 & 255);

            switch (function)
            {
                case 0x00: // SoftReset
                return SoftResetHLE();

                case 0x01: // RegisterRamReset
                uint flags = GPr[0].u32;
                if ((flags & 1) != 0)
                    new Span<byte>(RAM.EWRAM, RAM.SIZE_EWRAM).Clear();
                if ((flags & 2) != 0)
                    new Span<byte>(RAM.IWRAM, RAM.SIZE_IWRAM - 0x200).Clear();
                if ((flags & 4) != 0)
                    new Span<byte>(RAM.Palette, RAM.SIZE_Palette).Clear();
                if ((flags & 8) != 0)
                    new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).Clear();
                if ((flags & 16) != 0)
                    new Span<byte>(RAM.OAM, RAM.SIZE_OAM).Clear();
                if ((flags & 0x20) != 0)
                    Array.Clear(bus.Registers, 0x120, 0x40);
                if ((flags & 0x40) != 0)
                    bus.apu.Reset();
                if ((flags & 0x80) != 0)
                {
                    bus.cpuio.Reset();
                    bus.dmac.Reset();
                    bus.timers.Reset();
                    bus.ppu.ResetRegisters();
                }
                return 0;

                case 0x02: // Halt
                runState->Halted = true;
                return 0;

                case 0x03: // Stop
                runState->Stopped = true;
                return 0;

                case 0x04: // IntrWait
                return IntrWaitHLE(GPr[1].u32, GPr[0].u32 != 0);

                case 0x05: // VBlankIntrWait
                return IntrWaitHLE(1, true);

                case 0x06: // Div
                return DivideHLE((int)GPr[0].u32, (int)GPr[1].u32);

                case 0x07: // DivArm (denominator is R0)
                return DivideHLE((int)GPr[1].u32, (int)GPr[0].u32);

                case 0x08: // Sqrt
                GPr[0].u32 = (uint)Math.Sqrt(GPr[0].u32);
                return 0;

                case 0x0b: // CpuSet
                case 0x0c: // CpuFastSet
                return CopyMemoryHLE(function == 0x0c);

                case 0x0e: // BgAffineSet
                return BackgroundAffineHLE();

                case 0x0f: // ObjAffineSet
                return ObjectAffineHLE();

                case 0x11: // LZ77UnCompWRAM
                return DecompressLZ77(false);

                case 0x12: // LZ77UnCompVRAM
                return DecompressLZ77(true);

                case 0x14: // RLUnCompWRAM
                return DecompressRLE(false);

                case 0x15: // RLUnCompVRAM
                return DecompressRLE(true);

                case 0x0d: // BIOS checksum
                GPr[0].u32 = 0xBAAE187F;
                return 0;

                default:
                LastError = $"GBA HLE BIOS SWI 0x{function:X2} is not implemented at PC 0x{runState->Address:X8}.";
                return HardwareUnavailable;
            }
        }

        private int SoftResetHLE()
        {
            bool startInRAM = RAM.IWRAM[0x7ffa] != 0;
            new Span<byte>(RAM.IWRAM + 0x7e00, 0x200).Clear();
            SetStatus(0x13);
            GPr[SP].u32 = 0x03007fe0;
            SetStatus(0x12);
            GPr[SP].u32 = 0x03007fa0;
            SetStatus(0x1f);
            GPr[SP].u32 = 0x03007f00;
            hleWaitMask = 0;
            hleIRQActive = false;
            runState->Halted = false;
            runState->Stopped = false;
            runState->Address = (startInRAM ? 0x02000000u : 0x08000000u) & ((*CPSR & T) != 0 ? ~1u : ~3u);
            runState->Sequential = false;
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
            return 0;
        }

        private int DivideHLE(int numerator, int denominator)
        {
            if (denominator == 0)
            {
                GPr[0].u32 = numerator < 0 ? 0x80000000u : 0x7FFFFFFFu;
                GPr[1].u32 = (uint)numerator;
                GPr[3].u32 = GPr[0].u32;
                return 0;
            }

            long quotient = (long)numerator / denominator;
            GPr[0].u32 = (uint)quotient;
            GPr[1].u32 = (uint)(numerator % denominator);
            GPr[3].u32 = (uint)Math.Abs(quotient);
            return 0;
        }

        private int CopyMemoryHLE(bool fast)
        {
            uint source = GPr[0].u32;
            uint destination = GPr[1].u32;
            uint flags = GPr[2].u32;
            bool fill = (flags & 0x01000000) != 0;
            int width = fast || (flags & 0x04000000) != 0 ? 32 : 16;
            uint count = flags & 0x1fffffu;
            if (fast)
                count = (count + 7) & ~7u;

            source &= width == 32 ? ~3u : ~1u;
            destination &= width == 32 ? ~3u : ~1u;
            uint fillValue = 0;
            if (fill && count != 0)
            {
                bus.Read_CPU(this, source, DATA, width);
                fillValue = GPr[DATA].u32;
            }

            for (uint i = 0; i < count; i++)
            {
                if (fill)
                    GPr[DATA].u32 = fillValue;
                else
                    bus.Read_CPU(this, source + i * (uint)(width / 8), DATA, width, i != 0);

                bus.Write_CPU(this, destination + i * (uint)(width / 8), DATA, width, i != 0);
            }

            return 0;
        }

        private uint HLERead(uint address, int bits)
        {
            bus.Read_CPU(this, address, DATA, bits);
            return GPr[DATA].u32;
        }

        private void HLEWrite(uint address, uint value, int bits)
        {
            GPr[DATA].u32 = value;
            bus.Write_CPU(this, address, DATA, bits);
        }

        // VRAM decompression writes packed halfwords, unlike normal WRAM byte writes.
        private void HLEWriteOutput(uint destination, uint position, byte value, bool vram, ref ushort pending)
        {
            if (!vram)
            {
                HLEWrite(destination + position, value, 8);
                return;
            }

            if ((position & 1) == 0)
                pending = value;
            else
                HLEWrite(destination + (position & ~1u), (uint)(pending | (value << 8)), 16);
        }

        private int DecompressLZ77(bool vram)
        {
            uint source = GPr[0].u32;
            uint destination = GPr[1].u32;
            uint header = HLERead(source, 32);
            source += 4;

            if ((header & 255) != 0x10 || (header >> 8) > 0x200000)
            {
                LastError = "GBA HLE LZ77: invalid compression header.";
                return HardwareUnavailable;
            }

            uint length = header >> 8;
            uint position = 0;
            ushort pending = 0;

            while (position < length)
            {
                uint flags = HLERead(source++, 8);
                for (int bit = 7; bit >= 0 && position < length; bit--)
                {
                    if ((flags & (1u << bit)) == 0)
                    {
                        HLEWriteOutput(destination, position++, (byte)HLERead(source++, 8), vram, ref pending);
                        continue;
                    }

                    uint token = HLERead(source++, 8) << 8;
                    token |= HLERead(source++, 8);
                    int count = (int)(token >> 12) + 3;
                    uint distance = (token & 0xfff) + 1;
                    if (distance > position)
                    {
                        LastError = "GBA HLE LZ77: back-reference outside decoded output.";
                        return HardwareUnavailable;
                    }

                    while (count-- > 0 && position < length)
                    {
                        uint prior = position - distance;
                        byte value = vram && (position & 1) != 0 && prior == position - 1
                                        ? (byte)pending
                                        : (byte)HLERead(destination + prior, 8);
                        HLEWriteOutput(destination, position++, value, vram, ref pending);
                    }
                }
            }

            if (vram && (position & 1) != 0)
                HLEWrite(destination + (position & ~1u), pending, 16);
            return 0;
        }

        private int DecompressRLE(bool vram)
        {
            uint source = GPr[0].u32;
            uint destination = GPr[1].u32;
            uint header = HLERead(source, 32);
            source += 4;
            if ((header & 255) != 0x30 || (header >> 8) > 0x200000)
            {
                LastError = "GBA HLE RLE: invalid compression header.";
                return HardwareUnavailable;
            }

            uint length = header >> 8;
            uint position = 0;
            ushort pending = 0;
            while (position < length)
            {
                uint control = HLERead(source++, 8);
                int count = (int)(control & 0x7f) + ((control & 0x80) != 0 ? 3 : 1);
                if ((control & 0x80) != 0)
                {
                    byte value = (byte)HLERead(source++, 8);
                    for (int i = 0; i < count && position < length; i++)
                        HLEWriteOutput(destination, position++, value, vram, ref pending);
                }
                else
                {
                    for (int i = 0; i < count && position < length; i++)
                        HLEWriteOutput(destination, position++, (byte)HLERead(source++, 8), vram, ref pending);
                }
            }

            if (vram && (position & 1) != 0)
                HLEWrite(destination + (position & ~1u), pending, 16);
            return 0;
        }

        private int IntrWaitHLE(uint mask, bool clear)
        {
            if (mask == 0 || (mask & ~0x3fffu) != 0)
            {
                LastError = $"GBA HLE IntrWait: invalid interrupt mask 0x{mask:X8}.";
                return HardwareUnavailable;
            }

            if (clear)
            {
                ushort previous = (ushort)(RAM.IWRAM[0x7ff8] | (RAM.IWRAM[0x7ff9] << 8));
                previous &= (ushort)~mask;
                RAM.IWRAM[0x7ff8] = (byte)previous;
                RAM.IWRAM[0x7ff9] = (byte)(previous >> 8);
            }

            bus.cpuio.IME = true;
            hleWaitMask = (ushort)mask;
            HLEWaitCompleted();
            return 0;
        }

        private bool HLEWaitCompleted()
        {
            ushort flags = (ushort)(RAM.IWRAM[0x7ff8] | (RAM.IWRAM[0x7ff9] << 8));
            if ((flags & hleWaitMask) == 0)
                return false;

            flags &= (ushort)~hleWaitMask;
            RAM.IWRAM[0x7ff8] = (byte)flags;
            RAM.IWRAM[0x7ff9] = (byte)(flags >> 8);
            hleWaitMask = 0;
            return true;
        }

        // The normal GBA IRQ dispatcher calls the cartridge's handler pointer at
        // 03007FFC and then returns via its BIOS wrapper. 0000001C is our wrapper
        // return sentinel; it must never be interpreted as a real cartridge branch.
        private int EnterHLEIRQ()
        {
            uint handler = (uint)(RAM.IWRAM[0x7ffc] | RAM.IWRAM[0x7ffd] << 8
                            | RAM.IWRAM[0x7ffe] << 16 | RAM.IWRAM[0x7fff] << 24);
            if ((handler & ~1u) == 0)
            {
                LastError = "GBA HLE IRQ: cartridge has not installed a handler at 0x03007FFC.";
                return HardwareUnavailable;
            }

            hleIRQReturn = runState->Address;
            hleIRQStatus = *CPSR;
            hleIRQSaved[0] = GPr[0].u32;
            hleIRQSaved[1] = GPr[1].u32;
            hleIRQSaved[2] = GPr[2].u32;
            hleIRQSaved[3] = GPr[3].u32;
            hleIRQSaved[4] = GPr[12].u32;

            uint oldStatus = *CPSR;
            SetStatus((oldStatus & ~(31u | T)) | 0x12u | I);
            *SPSR = oldStatus;
            GPr[LR].u32 = runState->Address + 4;
            runState->Address = 0x18;
            runState->Sequential = false;
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
            hleIRQActive = true;
            // The BIOS dispatcher supplies the I/O base to the cartridge ISR.
            // R0 was saved above and is restored when that handler returns.
            GPr[0].u32 = 0x04000000;
            GPr[LR].u32 = 0x1c;
            *CPSR = (*CPSR & ~T) | ((handler & 1) != 0 ? T : 0);
            runState->Address = (handler) & ((*CPSR & T) != 0 ? ~1u : ~3u);
            runState->Sequential = false;
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
            return 0;
        }

        private void FinishHLEIRQ()
        {
            hleIRQActive = false;
            GPr[0].u32 = hleIRQSaved[0];
            GPr[1].u32 = hleIRQSaved[1];
            GPr[2].u32 = hleIRQSaved[2];
            GPr[3].u32 = hleIRQSaved[3];
            GPr[12].u32 = hleIRQSaved[4];
            SetStatus(hleIRQStatus);
            runState->Address = (hleIRQReturn) & ((*CPSR & T) != 0 ? ~1u : ~3u);
            runState->Sequential = false;
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, false);
            runState->Count += bus.AccessCycles(runState->Address, (*CPSR & T) != 0 ? 16 : 32, true);
        }
    }
}
