using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac_IOP
    {
        public static void WriteDicr(uint value)
        {
            WriteDicr(value, 0xFFFFFFFFu);
        }
        public static void WriteDpcr(uint value) => IopDmacNative.WriteDpcr(value);

        public static void WriteDpcr2(uint value) => IopDmacNative.WriteDpcr2(value);

        private static void WriteDicr(uint value, uint writeMask) => IopDmacNative.WriteDicr(value, writeMask);

        // Use this from your IOP HW write path for writes to 0x1F801574.
        public static void WriteDicr2(uint value)
        {
            WriteDicr2(value, 0xFFFFFFFFu);
        }

        private static void WriteDicr2(uint value, uint writeMask) => IopDmacNative.WriteDicr2(value, writeMask);

        // Use this from your IOP HW write path for writes to 0x1F801578.
        public static void WriteDmacEnable(uint value) => IopDmacNative.WriteDmacEnable(value);

        public static uint ReadDmacEnable()
        {
            return dmacEnable;
        }

        // Use this from your IOP HW write path for writes to 0x1F80157C.
        public static void WriteDmacInten(uint value) => IopDmacNative.WriteDmacInten(value);

        public static uint ReadDmacInten()
        {
            return dmacInten;
        }

        public static void WriteRegister(uint offset, uint value)
        {
            switch (offset)
            {
                case DPCR:
                    WriteDpcr(value);
                    return;

                case DICR:
                    WriteDicr(value);
                    return;

                case DPCR2:
                    WriteDpcr2(value);
                    return;

                case DICR2:
                    WriteDicr2(value);
                    return;

                case DMACEN:
                    WriteDmacEnable(value);
                    return;

                case DMACINTEN:
                    WriteDmacInten(value);
                    return;

                default:
                    RAM.IOP_HW_REGS[offset >> 2] = value;
                    return;
            }
        }

        public static uint ReadRegister(uint offset)
        {
            return offset switch
            {
                DMACEN => dmacEnable,
                DMACINTEN => dmacInten,
                _ => RAM.IOP_HW_REGS[offset >> 2]
            };
        }

        public static void WriteRegister16(uint offset, uint pAddr, ushort value)
        {
            uint shift = (pAddr & 2u) * 8u;
            uint mask = 0xFFFFu << (int)shift;

            if (offset == DICR)
            {
                WriteDicr((uint)value << (int)shift, mask);
                return;
            }

            if (offset == DICR2)
            {
                WriteDicr2((uint)value << (int)shift, mask);
                return;
            }

            uint old = ReadRegister(offset);
            uint next = (old & ~mask) | ((uint)value << (int)shift);
            WriteRegister(offset, next);
        }

        public static void WriteRegister8(uint offset, uint pAddr, byte value)
        {
            uint shift = (pAddr & 3u) * 8u;
            uint mask = 0xFFu << (int)shift;

            if (offset == DICR)
            {
                WriteDicr((uint)value << (int)shift, mask);
                return;
            }

            if (offset == DICR2)
            {
                WriteDicr2((uint)value << (int)shift, mask);
                return;
            }

            uint old = ReadRegister(offset);
            uint next = (old & ~mask) | ((uint)value << (int)shift);
            WriteRegister(offset, next);
        }

        public static ushort ReadRegister16(uint offset, uint pAddr)
        {
            uint value = ReadRegister(offset);
            uint shift = (pAddr & 2u) * 8u;
            return (ushort)(value >> (int)shift);
        }

        public static byte ReadRegister8(uint offset, uint pAddr)
        {
            uint value = ReadRegister(offset);
            uint shift = (pAddr & 3u) * 8u;
            return (byte)(value >> (int)shift);
        }

        private static int GetDma2Channel(int channel)
        {
            return channel switch
            {
                7 => 0,
                8 => 1,
                9 => 2,
                10 => 3,
                11 => 4,
                12 => 5,
                _ => -1
            };
        }

        private static uint GetChannelBase(int channel)
        {
            switch (channel)
            {
                case 0: return 0x080;
                case 1: return 0x090;
                case 2: return 0x0A0;
                case 3: return 0x0B0;
                case 4: return 0x0C0;
                case 5: return 0x0D0;
                case 6: return 0x0E0;
                case 7: return 0x500;
                case 8: return 0x510;
                case 9: return 0x520;
                case 10: return 0x530;
                case 11: return 0x540;
                case 12: return 0x550;
                default:
                    throw new ArgumentOutOfRangeException(nameof(channel), "Invalid IOP DMA channel.");
            }
        }

        private static int CalculateSio2Dma11Delay(uint bcr)
        {
            if (SIO2_TX_MIN_COMPLETION_DELAY_TICKS <= 0)
                return 0;

            uint words = (bcr & 0xFFFFu) * ((bcr >> 16) & 0xFFFFu);
            if (words == 0)
                return SIO2_TX_MIN_COMPLETION_DELAY_TICKS;

            // DMA11 is atomic; expose its device visibility as transfer-sized DMA ticks.
            return Math.Max(SIO2_TX_MIN_COMPLETION_DELAY_TICKS, (int)((words + (SIO2_TX_WORDS_PER_COMPLETION_TICK - 1u)) / SIO2_TX_WORDS_PER_COMPLETION_TICK));
        }

        private static int CalculateSio2Dma12Delay(uint bcr)
        {
            if (SIO2_RX_MIN_COMPLETION_DELAY_TICKS <= 0)
                return 0;

            uint words = (bcr & 0xFFFFu) * ((bcr >> 16) & 0xFFFFu);
            if (words == 0)
                return SIO2_RX_MIN_COMPLETION_DELAY_TICKS;

            // DMA12 is atomic; expose its device visibility as transfer-sized DMA ticks.
            return Math.Max(SIO2_RX_MIN_COMPLETION_DELAY_TICKS, (int)((words + (SIO2_RX_WORDS_PER_COMPLETION_TICK - 1u)) / SIO2_RX_WORDS_PER_COMPLETION_TICK));
        }
    
    }
}
