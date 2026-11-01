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
        private bool RunAtomicIpuFrom(DmaRequest request)
        {
            uint baseOffset = DMA3_BASE;
            UpdateStadrIfFromIpuStall();

            uint qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
            if (qwc == 0)
                return true;

            uint beforeMadr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
            bool complete = IPU.DmaFromIpuStatic(
                RAM.HW_REGS[(baseOffset + MADR) >> 2],
                qwc,
                RAM.HW_REGS[(baseOffset + CHCR) >> 2]);
            if (RAM.HW_REGS[(baseOffset + MADR) >> 2] != beforeMadr)
                UpdateStadrIfFromIpuStall();

            return complete;
        }

        private bool RunAtomicIpuTo(DmaRequest request, uint mode)
        {
            if (mode == DMA_MODE_NORMAL)
                return RunAtomicIpuToNormal(request);

            if (mode == DMA_MODE_CHAIN)
                return RunAtomicIpuToSourceChain(request);

            return false;
        }

        private bool RunAtomicIpuToNormal(DmaRequest request)
        {
            uint baseOffset = DMA4_BASE;
            uint qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
            if (qwc == 0)
                return true;

            bool complete = IPU.DmaToIpuStatic(
                RAM.HW_REGS[(baseOffset + MADR) >> 2],
                qwc,
                RAM.HW_REGS[(baseOffset + CHCR) >> 2]);

            // Keep the active request identical to the architectural channel after every
            // partial/full transfer. This is especially important when the 8-qword input
            // FIFO backpressures DMA4, but normal mode must obey the same invariant.
            request.Madr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
            request.Qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
            request.Tadr = RAM.HW_REGS[(baseOffset + TADR) >> 2];
            request.Chcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];
            return complete;
        }

        private bool RunAtomicIpuToSourceChain(DmaRequest request)
        {
            uint baseOffset = DMA4_BASE;
            uint chcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];

            if (!request.DeviceArmed)
            {
                request.DeviceArmed = true;
                if (RAM.HW_REGS[(baseOffset + QWC) >> 2] != 0 && InitialSourceChainPayloadEndsDma(chcr))
                    request.ChainTerminalAfterPayload = true;
            }

            while (true)
            {
                uint qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
                if (qwc != 0)
                {
                    uint beforeMadr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
                    bool donePayload = IPU.DmaToIpuStatic(
                        beforeMadr,
                        qwc,
                        chcr);

                    uint liveChcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];
                    if (((liveChcr >> 28) & 0x7u) == 1u &&
                        RAM.HW_REGS[(baseOffset + MADR) >> 2] != beforeMadr)
                    {
                        RAM.HW_REGS[(baseOffset + TADR) >> 2] =
                            RAM.HW_REGS[(baseOffset + MADR) >> 2];
                    }

                    // Keep the scheduler request coherent with the architectural channel.
                    // DMA4 can stop part-way through a source-tag payload when the 8-qword
                    // IPU input FIFO fills; DmaToIpuStatic advances live MADR/QWC immediately.
                    // Leaving the active request at the pre-transfer values creates two
                    // different states for the same in-flight DMA and breaks save/resume and
                    // any request-side logic which examines the active transaction.
                    request.Madr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
                    request.Qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
                    request.Tadr = RAM.HW_REGS[(baseOffset + TADR) >> 2];
                    request.Chcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];

                    if (!donePayload)
                        return false; // real IPU FIFO backpressure; resume from an IPU-owned wake event.

                    if (request.ChainTerminalAfterPayload)
                    {
                        RememberSourceChainEnd(4,
                            RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                            RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                        return true;
                    }
                }

                // Tag fetches obey the input request too, including after the last
                // payload qword fills the FIFO. Leave the next tag/registers untouched.
                if (!IPU.IsInputDataRequested())
                    return false;

                uint tagAddr = RAM.HW_REGS[(baseOffset + TADR) >> 2];
                tagAddr = AlignDmaAddress(tagAddr);

                ulong tagLo = ReadEe64(tagAddr);
                ulong tagHi = ReadEe64(tagAddr + 8u);
                uint tagQwc = (uint)(tagLo & 0xFFFFu);
                uint id = (uint)((tagLo >> 28) & 0x7u);
                bool irq = ((tagLo >> 31) & 1ul) != 0;
                uint addr = AlignDmaAddress((uint)(tagLo >> 32));
                uint nextTag = IncrementDmaAddress(tagAddr, 16u);
                uint dataAddr;
                uint postTadr;
                bool terminal = false;

                RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                LatchSourceChainTag(4, baseOffset, (uint)tagLo);

                switch (id)
                {
                    case 0: dataAddr = addr; postTadr = nextTag; terminal = true; break;      // REFE
                    case 1: dataAddr = nextTag; postTadr = dataAddr; break;                       // CNT
                    case 2: dataAddr = nextTag; postTadr = addr; break;                       // NEXT
                    case 3:
                    case 4: dataAddr = addr; postTadr = nextTag; break;                       // REF/REFS
                    case 5:                                                                    // CALL (unsupported on IPU1)
                    case 6: dataAddr = addr; postTadr = tagAddr; terminal = true; break;      // RET  (unsupported on IPU1)
                    case 7: dataAddr = nextTag; postTadr = tagAddr; terminal = true; break;   // END
                    default: return true;
                }

                if (SourceChainTagEndsDma((uint)tagLo, chcr))
                    terminal = true;

                RAM.HW_REGS[(baseOffset + MADR) >> 2] = AlignDmaAddress(dataAddr);
                RAM.HW_REGS[(baseOffset + TADR) >> 2] = AlignDmaAddress(postTadr);
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = tagQwc;
                request.Madr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
                request.Qwc = tagQwc;
                request.Tadr = RAM.HW_REGS[(baseOffset + TADR) >> 2];
                request.Chcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];
                request.ChainTerminalAfterPayload = terminal;

                if (tagQwc == 0 && terminal)
                {
                    RememberSourceChainEnd(4,
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                    return true;
                }
            }
        }



    }
}
