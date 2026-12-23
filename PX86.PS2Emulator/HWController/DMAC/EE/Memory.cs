using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Collections.Generic;
using System.IO;
using System.Globalization;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Dmac
    {
        private const uint DmaSprBit = 0x80000000u;
        private const uint DmaMainMask = 0x01FFFFFFu;
        private const uint DmaMainSize = DmaMainMask + 1u;
        private const uint DmaMainQwordMask = 0x1FFFFFF0u;
        private const uint DmaScratchMask = 0x00003FFFu;
        private const uint DmaScratchSize = DmaScratchMask + 1u;
        private const uint DmaScratchQwordMask = 0x00003FF0u;

        // Unwinds a faulting transfer to its owning channel, never to the CPU.
        // Constructed only on a bus fault; successful DMA allocates nothing here.
        internal sealed class DmaBusErrorException : Exception { }

        private void AbortBusError(int channel)
        {
            CancelChannel(channel, "bus error");
            RAM.HW_REGS[(GetChannelBase(channel) + CHCR) >> 2] &= ~CHCR_START;
            RAM.HW_REGS[0xE010 >> 2] |= 0x8000u | (1u << channel);
            CheckInterrupt();
        }

        // Device callbacks can run under another channel's dispatch. Report the
        // owning EE channel explicitly rather than unwinding into that caller.
        internal static bool TryResolveDeviceMemory(int channel, uint address,
            out uint* memory, out uint offset, out uint availableBytes)
        {
            offset = address & 0x1FFFFFFCu;
            if ((address & DmaSprBit) != 0 || (offset >= 0x10000000u && offset < 0x10004000u))
            {
                memory = RAM.EE_SCRATCHPAD;
                offset = address & DmaScratchMask & ~3u;
                availableBytes = DmaScratchSize - offset;
                return true;
            }
            if (offset < DmaMainSize)
            {
                global::PX86.PS2Emulator.GS.PS2Vulkan.FinishDownloads();
                memory = RAM.EE;
                availableBytes = DmaMainSize - offset;
                return true;
            }
            memory = null;
            if (offset < 0x10000000u)
            {
                availableBytes = 0x10000000u - offset;
                return true; // Unpopulated RAM: zero reads, discarded writes.
            }
            availableBytes = 0;
            instance.AbortBusError(channel);
            return false;
        }

        private static bool IsSprDmaAddress(uint addr) => (addr & DmaSprBit) != 0;

        private static uint AlignDmaAddress(uint addr)
        {
            return IsSprDmaAddress(addr)
                ? DmaSprBit | (addr & DmaScratchQwordMask)
                : addr & 0x1FFFFFF0u;
        }

        internal static uint IncrementDmaAddress(uint addr, uint bytes)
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
            if (addr < DmaMainSize)
                return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE[addr >> 2]);
            if (addr < 0x10000000u)
                return 0;
            if (addr < 0x10004000u)
                return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE_SCRATCHPAD[(addr & DmaScratchMask) >> 2]);
            throw new DmaBusErrorException();
        }

        private static ulong ReadEe64(uint addr)
        {
            uint lo = ReadDma32(addr);
            uint hi = ReadDma32(addr + 4u);
            return ((ulong)hi << 32) | lo;
        }

        private static bool SourceChainTagEndsDma(uint tagLow, uint chcr)
        {
            uint id = (tagLow >> 28) & 0x7u;
            bool terminal = id == 0u || id == 7u; // REFE / END
            bool tagIrq = (tagLow & 0x80000000u) != 0;
            bool tie = (chcr & 0x80u) != 0;
            return terminal || (tie && tagIrq);
        }

        private static bool SourceChainChcrEndsDma(uint chcr)
        {
            uint id = (chcr >> 28) & 0x7u;
            bool terminal = id == 0u || id == 7u; // REFE / END
            bool tagIrq = (chcr & 0x80000000u) != 0;
            bool tie = (chcr & 0x80u) != 0;
            return terminal || (tie && tagIrq);
        }

        private static bool SourceChainChcrIsRefeOrEnd(uint chcr)
        {
            uint id = (chcr >> 28) & 0x7u;
            return id == 0u || id == 7u;
        }

        private void RememberSourceChainEnd(int channel, uint chcr, uint tadr)
        {
            if ((uint)channel >= terminalResumeRetired.Length)
                return;

            terminalResumeRetired[channel] = true;
            terminalResumeChcr[channel] = chcr;
            terminalResumeTadr[channel] = tadr;
        }

        private static bool IsNormalModeZeroQwcStart(uint chcr, uint qwc)
        {
            return qwc == 0 && ((chcr >> 2) & 0x3u) == DMA_MODE_NORMAL;
        }

        private static bool InitialSourceChainPayloadEndsDma(uint chcr)
        {
            // Only meaningful for the QWC>0 resume case where CHCR.TAG is the
            // last-read tag. REFE/END and IRQ+TIE are all terminal after the
            // resumed QWC payload has transferred.
            return SourceChainTagEndsDma(chcr, chcr);
        }

        private static uint GetSourceChainAsp(uint chcr) => (chcr >> 4) & 0x3u;

        private static uint SetSourceChainAsp(uint chcr, uint asp)
        {
            return (chcr & ~(0x3u << 4)) | ((asp & 0x3u) << 4);
        }

        private static uint GetSourceChainAsr(uint baseOffset, uint index)
        {
            uint offset = index == 0 ? ASR0 : ASR1;
            return AlignDmaAddress(RAM.HW_REGS[(baseOffset + offset) >> 2]);
        }

        private static void SetSourceChainAsr(uint baseOffset, uint index, uint value)
        {
            uint offset = index == 0 ? ASR0 : ASR1;
            RAM.HW_REGS[(baseOffset + offset) >> 2] = AlignDmaAddress(value);
        }

        private static void StoreSourceChainAsp(uint baseOffset, uint chcr)
        {
            uint reg = (baseOffset + CHCR) >> 2;
            RAM.HW_REGS[reg] = SetSourceChainAsp(RAM.HW_REGS[reg], GetSourceChainAsp(chcr));
        }

        private void LatchSourceChainTag(int channel, uint baseOffset, uint tagLow)
        {
            uint reg = (baseOffset + CHCR) >> 2;
            uint latched = (RAM.HW_REGS[reg] & 0x0000FFFFu) | (tagLow & 0xFFFF0000u);
            RAM.HW_REGS[reg] = latched;

            DmaRequest active = activeRequests[channel];
            if (!active.IsNull)
                active.Chcr = (active.Chcr & 0x0000FFFFu) | (tagLow & 0xFFFF0000u);

            if (pending[channel].Count != 0)
            {
                DmaRequest queued = pending[channel].Peek();
                queued.Chcr = (queued.Chcr & 0x0000FFFFu) | (tagLow & 0xFFFF0000u);
            }
        }

    }
}
