using PX86;
using System;
using System.IO;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class SPU2
    {
        private ushort ReadTransferFifo(int coreId)
        {
            uint tsa = GetTransferAddress(coreId);

            CheckTransferIrq(tsa);
            ushort value = ReadSpuRam16((tsa << 1) & SPU_RAM_MASK);

            SetTransferAddress(coreId, tsa + 1);
            return value;
        }

        private void WriteTransferFifo(int coreId, ushort value)
        {
            uint tsa = GetTransferAddress(coreId);

            CheckTransferIrq(tsa);
            WriteSpuRam16((tsa << 1) & SPU_RAM_MASK, value);
            SetTransferAddress(coreId, tsa + 1);
        }

        internal void CheckIrqAddress(uint addr)
        {
            addr &= SPU_ADDR_MASK;

            if ((REGS16[CORE0_ATTR >> 1] & 0x0040) != 0 && GetIrqAddress(0) == addr)
                SetSpu2Irq(0);

            if ((REGS16[CORE1_ATTR >> 1] & 0x0040) != 0 && GetIrqAddress(1) == addr)
                SetSpu2Irq(1);
        }

        internal void CheckIrqRange(uint startAddr, uint halfwordCount)
        {
            if (halfwordCount == 0)
                return;

            startAddr &= SPU_ADDR_MASK;
            uint endAddr = (startAddr + halfwordCount) & SPU_ADDR_MASK;

            if ((REGS16[CORE0_ATTR >> 1] & 0x0040) != 0)
            {
                uint irq = GetIrqAddress(0);
                bool hit = startAddr <= endAddr ? irq > startAddr && irq < endAddr : irq > startAddr || irq < endAddr;

                if (hit)
                    dmaIrqPending0 = true;
            }

            if ((REGS16[CORE1_ATTR >> 1] & 0x0040) != 0)
            {
                uint irq = GetIrqAddress(1);
                bool hit = startAddr <= endAddr ? irq > startAddr && irq < endAddr : irq > startAddr || irq < endAddr;

                if (hit)
                    dmaIrqPending1 = true;
            }
        }

        internal bool IsIrqInRange(int coreId, uint startAddr, uint halfwordCount)
        {
            if (halfwordCount == 0)
                return false;

            startAddr &= SPU_ADDR_MASK;
            uint endAddr = (startAddr + halfwordCount) & SPU_ADDR_MASK;
            uint irq = GetIrqAddress(coreId);

            return startAddr <= endAddr ? irq > startAddr && irq < endAddr : irq > startAddr || irq < endAddr;
        }

        private void CheckTransferIrq(uint addr)
        {
            CheckIrqAddress(addr);
        }

        internal uint GetIrqAddress(int coreId)
        {
            int off = GetIrqAddrOffset(coreId);

            uint raw = ((uint)REGS16[off >> 1] << 16) |
                       REGS16[(off + 2) >> 1];

            return raw & SPU_ADDR_MASK;
        }

        internal byte ReadSpuRam8(uint addr)
        {
            addr &= SPU_RAM_MASK;
            uint word = RAM.SPU2_RAM[addr >> 2];
            int shift = (int)((addr & 0x03) * 8);
            return (byte)((word >> shift) & 0xFF);
        }

        internal ushort ReadSpuRam16(uint addr)
        {
            addr &= SPU_RAM_MASK;
            uint word = RAM.SPU2_RAM[addr >> 2];
            int shift = ((addr & 0x02) != 0) ? 16 : 0;
            return (ushort)((word >> shift) & 0xFFFF);
        }

        internal void WriteSpuRam16(uint addr, ushort value)
        {
            addr &= SPU_RAM_MASK;
            uint index = addr >> 2;
            int shift = ((addr & 0x02) != 0) ? 16 : 0;
            uint mask = 0xFFFFu << shift;
            RAM.SPU2_RAM[index] = (RAM.SPU2_RAM[index] & ~mask) | ((uint)value << shift);
        }

        internal void WriteSpuRam8(uint addr, byte value)
        {
            addr &= SPU_RAM_MASK;
            uint index = addr >> 2;
            int shift = (int)((addr & 0x03) * 8);
            uint mask = 0xFFu << shift;
            RAM.SPU2_RAM[index] = (RAM.SPU2_RAM[index] & ~mask) | ((uint)value << shift);
        }

    }
}
