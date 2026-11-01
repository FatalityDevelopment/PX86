using PX86;
using PX86.PS2Emulator.Memory;

namespace PX86.PS2Emulator.HWController
{
    internal class IOP_Intc
    {
        public static IOP_Intc instance;

        private readonly HWController hw;

        // IOP HW base = 0x1F801000
        public const int I_STAT = (int)(0x0070u >> 2);
        public const int I_MASK = (int)(0x0074u >> 2);
        public const int I_CTRL = (int)(0x0078u >> 2);

        public bool IRQ { get; private set; }

        public enum IRQBit : int
        {
            VBLANK = 0,
            GPU = 1,
            CDVD = 2,
            DMA = 3,
            RTC0 = 4,
            RTC1 = 5,
            RTC2 = 6,
            SIO0 = 7,
            SIO1 = 8,
            SPU2 = 9,
            PIO = 10,

            VBLANK2 = 11,
            DVD = 12,
            PCMCIA = 13,
            RTC3 = 14,
            RTC4 = 15,
            RTC5 = 16,

            SIO2 = 17,

            HTR0 = 18,
            HTR1 = 19,
            HTR2 = 20,
            HTR3 = 21,

            USB = 22,
            EXTR = 23,
            FWRE = 24,
            FDMA = 25
        }

        public IOP_Intc(HWController HW)
        {
            instance = this;

            hw = HW;
            Reset();
        }

        public void Reset()
        {
            RAM.IOP_HW_REGS[I_STAT] = 0;
            RAM.IOP_HW_REGS[I_MASK] = 0;
            RAM.IOP_HW_REGS[I_CTRL] = 1;

            IRQ = false;
        }
        public static void CheckInterrupt()
        {
            if (instance == null)
                return;

            uint stat = RAM.IOP_HW_REGS[I_STAT];
            uint mask = RAM.IOP_HW_REGS[I_MASK];
            uint ctrl = RAM.IOP_HW_REGS[I_CTRL];

            instance.IRQ = (ctrl & 1u) != 0 && (stat & mask) != 0;


        }

        public static uint Read32(uint offset)
        {
            uint value;

            switch (offset)
            {
                case 0x70:
                    value = RAM.IOP_HW_REGS[I_STAT];
                    break;

                case 0x74:
                    value = RAM.IOP_HW_REGS[I_MASK];
                    break;

                case 0x78:
                    value = RAM.IOP_HW_REGS[I_CTRL];
                    RAM.IOP_HW_REGS[I_CTRL] = 0;
                    break;

                default:
                    value = RAM.IOP_HW_REGS[offset >> 2];
                    break;
            }

            CheckInterrupt();
            return value;
        }

        public static void Write32(uint offset, uint value)
        {
            switch (offset)
            {
                case 0x70:
                    RAM.IOP_HW_REGS[I_STAT] &= value;
                    break;

                case 0x74:
                    RAM.IOP_HW_REGS[I_MASK] = value;
                    break;

                case 0x78:
                    RAM.IOP_HW_REGS[I_CTRL] = value;
                    break;

                default:
                    RAM.IOP_HW_REGS[offset >> 2] = value;
                    break;
            }

            CheckInterrupt();
        }
        public static void SetInterrupt(IRQBit irq)
        {
            uint bit = 1u << (int)irq;
            RAM.IOP_HW_REGS[I_STAT] |= bit;

            CheckInterrupt();
        }

        public static void ClearInterrupt(IRQBit irq)
        {
            uint bit = 1u << (int)irq;

            RAM.IOP_HW_REGS[I_STAT] &= ~bit;

            CheckInterrupt();
        }

        public static uint GetPending()
        {
            return RAM.IOP_HW_REGS[I_STAT] &
                   RAM.IOP_HW_REGS[I_MASK];
        }


        // I_STAT/I_MASK/I_CTRL live in the shared RAM.IOP_HW_REGS array -- dump
        // just this module's own three words. IRQ is derived, recomputed via
        // CheckInterrupt() on load rather than saved directly.
        public byte[] DumpState()
        {
            byte[] data = new byte[12];
            int offset = 0;

            uint stat = RAM.IOP_HW_REGS[I_STAT];
            data[offset++] = (byte)stat;
            data[offset++] = (byte)(stat >> 8);
            data[offset++] = (byte)(stat >> 16);
            data[offset++] = (byte)(stat >> 24);

            uint mask = RAM.IOP_HW_REGS[I_MASK];
            data[offset++] = (byte)mask;
            data[offset++] = (byte)(mask >> 8);
            data[offset++] = (byte)(mask >> 16);
            data[offset++] = (byte)(mask >> 24);

            uint ctrl = RAM.IOP_HW_REGS[I_CTRL];
            data[offset++] = (byte)ctrl;
            data[offset++] = (byte)(ctrl >> 8);
            data[offset++] = (byte)(ctrl >> 16);
            data[offset++] = (byte)(ctrl >> 24);

            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            RAM.IOP_HW_REGS[I_STAT] = (uint)(stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24));
            offset += 4;

            RAM.IOP_HW_REGS[I_MASK] = (uint)(stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24));
            offset += 4;

            RAM.IOP_HW_REGS[I_CTRL] = (uint)(stateData[offset]
                | (stateData[offset + 1] << 8)
                | (stateData[offset + 2] << 16)
                | (stateData[offset + 3] << 24));

            CheckInterrupt();
        }
    }
}
