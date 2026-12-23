using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Runtime.CompilerServices;


namespace PX86.PS2Emulator.HWController
{
    internal sealed unsafe partial class Vif
    {
        public bool DmaVif0(uint madr, uint qwc, uint chcr)
        {
            // VIF0 writes VU0 data memory.
            SyncVu0ToEe();
            bool complete = vif0.DmaTransfer(madr, qwc, chcr);
            return complete;
        }

        public bool DmaVif1(uint madr, uint qwc, uint chcr)
        {
            bool complete = vif1.DmaTransfer(madr, qwc, chcr);
            return complete;
        }

        public bool DmaVifTagWords(int unit, uint w0, uint w1, uint tagAddr)
        {
            if (unit == 0)
            {
                SyncVu0ToEe();
                return vif0.DmaTransferWords(w0, w1, tagAddr);
            }

            return vif1.DmaTransferWords(w0, w1, tagAddr);
        }

        private const uint DmaSprBit = 0x80000000u;
        private const uint DmaMainMask = 0x01FFFFFFu;
        private const uint DmaMainQwordMask = 0x01FFFFF0u;
        private const uint DmaScratchMask = 0x00003FFFu;
        private const uint DmaScratchQwordMask = 0x00003FF0u;

        private static bool IsSprDmaAddress(uint addr) => (addr & DmaSprBit) != 0;

        private static uint AlignDmaAddress(uint addr)
        {
            return IsSprDmaAddress(addr)
                ? DmaSprBit | (addr & DmaScratchQwordMask)
                : addr & 0x1FFFFFF0u;
        }

        private static uint IncrementDmaAddress(uint addr, uint bytes)
        {
            return IsSprDmaAddress(addr)
                ? DmaSprBit | ((addr + bytes) & DmaScratchQwordMask)
                : (addr + bytes) & 0x1FFFFFF0u;
        }

        private static uint ReadDma32(uint addr)
        {
            if (IsSprDmaAddress(addr))
                return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE_SCRATCHPAD[(addr & DmaScratchMask) >> 2]);

            addr &= 0x1FFFFFFFu;
            if (addr <= DmaMainMask)
                return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE[addr >> 2]);
            if (addr < 0x10000000u)
                return 0;
            if (addr < 0x10004000u)
                return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE_SCRATCHPAD[(addr & DmaScratchMask) >> 2]);
            throw new Dmac.DmaBusErrorException();
        }
    }
}
