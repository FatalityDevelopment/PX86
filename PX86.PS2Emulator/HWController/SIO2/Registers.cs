using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal partial class Sio2
    {
        internal ref uint Reg(uint sio2Offset)
        {
            return ref RAM.IOP_HW_REGS[(SIO2_HW_OFF + sio2Offset) >> 2];
        }

        public static uint Read32(uint pAddr)
        {
            if (instance == null)
                return RAM.IOP_HW_REGS[NormalizeIndex(pAddr)];

            return instance.ReadRegister32(pAddr);
        }

        public static void Write32(uint pAddr, uint value)
        {
            if (instance == null)
            {
                RAM.IOP_HW_REGS[NormalizeIndex(pAddr)] = value;
                return;
            }

            instance.WriteRegister32(pAddr, value);
        }

        public static ushort Read16(uint pAddr)
        {
            if (instance != null && (NormalizeOffset(pAddr) & ~3u) == 0x64u)
            {
                byte lo = instance.ReadByte();
                byte hi = instance.ReadByte();
                return (ushort)(lo | (hi << 8));
            }

            uint aligned = pAddr & ~3u;
            uint value = Read32(aligned);
            int shift = (int)((pAddr & 2u) << 3);
            return (ushort)((value >> shift) & 0xFFFFu);
        }

        public static byte Read8(uint pAddr)
        {
            if (instance != null && (NormalizeOffset(pAddr) & ~3u) == 0x64u)
                return instance.ReadByte();

            uint aligned = pAddr & ~3u;
            uint value = Read32(aligned);
            int shift = (int)((pAddr & 3u) << 3);
            return (byte)((value >> shift) & 0xFFu);
        }

        public static void Write16(uint pAddr, ushort value)
        {
            if (instance == null)
            {
                uint idx = (uint)NormalizeIndex(pAddr & ~3u);
                int shift = (int)((pAddr & 2u) << 3);
                uint mask = 0xFFFFu << shift;
                RAM.IOP_HW_REGS[idx] = (RAM.IOP_HW_REGS[idx] & ~mask) | ((uint)value << shift);
                return;
            }

            instance.WriteRegister16(pAddr, value);
        }

        public static void Write8(uint pAddr, byte value)
        {
            if (instance == null)
            {
                uint idx = (uint)NormalizeIndex(pAddr & ~3u);
                int shift = (int)((pAddr & 3u) << 3);
                uint mask = 0xFFu << shift;
                RAM.IOP_HW_REGS[idx] = (RAM.IOP_HW_REGS[idx] & ~mask) | ((uint)value << shift);
                return;
            }

            instance.WriteRegister8(pAddr, value);
        }

        public uint ReadRegister32(uint pAddr)
        {
            uint offset = NormalizeOffset(pAddr);

            if (offset <= 0x3Cu && (offset & 3u) == 0)
                return Reg(offset);

            if (offset >= 0x40u && offset <= 0x4Cu && (offset & 3u) == 0)
                return portCtrl0[(int)((offset - 0x40u) >> 2)];

            if (offset >= 0x50u && offset <= 0x5Cu && (offset & 3u) == 0)
                return portCtrl1[(int)((offset - 0x50u) >> 2)];

            return offset switch
            {
                0x60u => dataIn,
                0x64u => ReadDataOut32(),
                CTRL => Reg(CTRL),
                CMD_STAT => Reg(CMD_STAT),
                PORT_STAT => Reg(PORT_STAT),
                FIFO_STAT => Reg(FIFO_STAT),
                FIFO_TX_POS => Reg(FIFO_TX_POS),
                FIFO_RX_POS => Reg(FIFO_RX_POS),
                ISTAT => Reg(ISTAT),
                _ => Reg(offset)
            };
        }

        public void WriteRegister32(uint pAddr, uint value)
        {
            uint offset = NormalizeOffset(pAddr);

            if (offset <= 0x3Cu && (offset & 3u) == 0)
            {
                Reg(offset) = value;

                if (offset == 0)
                    SoftReset();

                return;
            }

            if (offset >= 0x40u && offset <= 0x4Cu && (offset & 3u) == 0)
            {
                portCtrl0[(int)((offset - 0x40u) >> 2)] = value;
                Reg(offset) = value;
                return;
            }

            if (offset >= 0x50u && offset <= 0x5Cu && (offset & 3u) == 0)
            {
                portCtrl1[(int)((offset - 0x50u) >> 2)] = value;
                Reg(offset) = value;
                return;
            }

            switch (offset)
            {
                case 0x60u:
                    WriteDataIn32(value);
                    return;

                case 0x64u:
                    dataOut = value;
                    Reg(offset) = value;
                    return;

                case CTRL:
                    SetCtrl(value);
                    return;

                case ISTAT:
                    WriteIstat(value);
                    return;

                default:
                    Reg(offset) = value;
                    return;
            }
        }

        public void WriteRegister16(uint pAddr, ushort value)
        {
            uint offset = NormalizeOffset(pAddr);

            if ((offset & ~3u) == 0x60u)
            {
                WriteDataInByte((byte)(value & 0xFF));
                WriteDataInByte((byte)(value >> 8));
                return;
            }

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 2u) << 3);
            uint mask = 0xFFFFu << shift;
            uint old = ReadRegister32(aligned);
            uint next = (old & ~mask) | ((uint)value << shift);
            WritePartialRegister(aligned, next);
        }

        public void WriteRegister8(uint pAddr, byte value)
        {
            uint offset = NormalizeOffset(pAddr);

            if ((offset & ~3u) == 0x60u)
            {
                WriteDataInByte(value);
                return;
            }

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 3u) << 3);
            uint mask = 0xFFu << shift;
            uint old = ReadRegister32(aligned);
            uint next = (old & ~mask) | ((uint)value << shift);
            WritePartialRegister(aligned, next);
        }

        private void WritePartialRegister(uint alignedOffset, uint value)
        {
            if (alignedOffset <= 0x3Cu)
            {
                Reg(alignedOffset) = value;

                if (alignedOffset == 0)
                    SoftReset();

                return;
            }

            WriteRegister32(alignedOffset, value);
        }

        private void WriteDataIn32(uint value)
        {
            dataIn = value;
            Reg(0x60u) = value;
            dmaBlockSize = 0;
            WriteByte((byte)(value & 0xFF));
            WriteByte((byte)((value >> 8) & 0xFF));
            WriteByte((byte)((value >> 16) & 0xFF));
            WriteByte((byte)((value >> 24) & 0xFF));
        }

        private void WriteDataInByte(byte value)
        {
            dataIn = value;
            Reg(0x60u) = value;
            dmaBlockSize = 0;
            WriteByte(value);
        }

        public void SetCtrl(uint value)
        {
            Reg(CTRL) = value;

            if ((value & 0x00000001u) != 0)
                Interrupt();
        }

        public void WriteIstat(uint value)
        {
            Reg(ISTAT) &= ~value;
        }

        private void Interrupt()
        {
            if (Reg(ISTAT) == 0)
                IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.SIO2);

            Reg(ISTAT) |= 1u;
        }


        private static uint NormalizeOffset(uint pAddr)
        {
            if (pAddr >= SIO2_BASE)
                return pAddr - SIO2_BASE;

            if (pAddr >= SIO2_HW_OFF)
                return pAddr - SIO2_HW_OFF;

            // Some IOP HW paths normalize 0x1F808200-0x1F808280 to the low
            // 0x0200-0x0280 alias. Treat that as the SIO2 register window too.
            if (pAddr >= 0x0200u && pAddr <= 0x0280u)
                return pAddr - 0x0200u;

            return pAddr;
        }

        private static int NormalizeIndex(uint pAddr)
        {
            uint offset = NormalizeOffset(pAddr);
            return (int)((SIO2_HW_OFF + offset) >> 2);
        }

    }
}
