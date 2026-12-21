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
        // DMA2 can hand a whole source chain to the GIF ring atomically, but the
        // guest must not observe DMA completion while that ring still contains
        // more traffic than the physical GIF could have accepted. Keep the source
        // chain atomic; only defer the completion notification until retirement.
        private bool gifDmaAwaitingPath3Retirement { get => S->GifDmaAwaitingPath3Retirement != 0; set => S->GifDmaAwaitingPath3Retirement = (byte)(value ? 1 : 0); }
        private bool gifDmaFinishAfterRetirement { get => S->GifDmaFinishAfterRetirement != 0; set => S->GifDmaFinishAfterRetirement = (byte)(value ? 1 : 0); }

        private bool FinishGifDmaAtRetirement(bool finishGs)
        {
            if (hw.gif.Path3Queued)
            {
                gifDmaAwaitingPath3Retirement = true;
                gifDmaFinishAfterRetirement = finishGs;
                ScheduleAtomicResume(2);
                return false;
            }
            if (finishGs)
                hw.gif.FinishPath3Dma();
            return true;
        }

        private bool RunGifDma(uint madr, uint qwc, uint chcr, uint tadr)
        {
            // A completed atomic transfer may still be retiring from the GIF.
            // Do not re-read DMA tags or submit the same IMAGE payload twice.
            if (gifDmaAwaitingPath3Retirement)
            {
                if (hw.gif.Path3Queued)
                {
                    ScheduleAtomicResume(2);
                    return false;
                }
                gifDmaAwaitingPath3Retirement = false;
                bool finishGs = gifDmaFinishAfterRetirement;
                gifDmaFinishAfterRetirement = false;
                if (finishGs)
                    hw.gif.FinishPath3Dma();
                return true;
            }

            // EE DMAC CHCR.MOD: 0 = normal, 1 = chain, 2 = interleave, 3 = undefined.
            // Only chain mode consumes DMA tags.  Interpreting interleave/undefined
            // traffic as source-chain data can leave the channel walking stale memory.
            uint mode = (chcr >> 2) & 0x3u;

            if (mfifoDrainChannel == 2 && mode == DMA_MODE_CHAIN)
                return RunGifMfifoDma(madr, qwc, chcr, tadr);

            if (mode == DMA_MODE_NORMAL)
            {
                if (!hw.gif.CanAcceptPath3Dma)
                    return false;
                if (!TransferGifQwords(madr, qwc))
                    return false;
                return FinishGifDmaAtRetirement(false);
            }

            if (mode == DMA_MODE_INTERLEAVE)
            {
                if (!hw.gif.CanAcceptPath3Dma)
                    return false;
                if (!TransferGifInterleave(madr, qwc))
                    return false;
                return FinishGifDmaAtRetirement(true);
            }

            if (mode == DMA_MODE_UNDEFINED)
            {
                return true;
            }

            uint baseOffset = DMA2_BASE;

            if (qwc != 0)
            {
                if (!TransferGifQwords(madr, qwc))
                    return false;
                if (InitialSourceChainPayloadEndsDma(chcr))
                {
                    RememberSourceChainEnd(2,
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                    return FinishGifDmaAtRetirement(true);
                }
            }

            uint tagAddr = tadr;
            int safety = 0;
            bool done = false;
            uint asp = GetSourceChainAsp(chcr);

            // The tag walk below enqueues every constituent tag's payload with
            // deferDrain:true and drains PATH3 exactly once, at whichever point this
            // activation actually finishes (normal completion or an early return) --
            // see TransferGifQwords(deferDrain) and Gif.DrainPath3Deferred for why:
            // draining once per TAG instead of once per activation was the dominant
            // real cost behind the post-worker-removal "bursty" gameplay regression.
            // No try/finally here -- explicit calls at each exit instead, this is a
            // hot path.
            while (!done && safety++ < 4096)
            {
                tagAddr = AlignDmaAddress(tagAddr);

                // Bus-slice boundary: yield the channel at a TAG boundary so channel 1 can
                // interleave, exactly as the hardware DMAC arbitrates. State is resumable —
                // TADR points at the next unread tag and QWC is zero, which is precisely what
                // the entry path expects, so ScheduledGifSliceResumeEvent continues cleanly.

                ulong tagLo = ReadEe64(tagAddr);
                ulong tagHi = ReadEe64(tagAddr + 8u);

                uint tagQwc = (uint)(tagLo & 0xFFFFu);
                uint id = (uint)((tagLo >> 28) & 0x7u);
                bool irq = ((tagLo >> 31) & 1u) != 0;
                uint addr = AlignDmaAddress((uint)(tagLo >> 32));

                RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = tagQwc;
                LatchSourceChainTag(2, baseOffset, (uint)tagLo);

                // TTE (CHCR bit 6) transfers the source-chain DMA tag's EMBEDDED data — the
                // UPPER 64 bits [127:64] (tagHi) the program optionally places in the tag — to
                // the GIF, NOT the lower 64 DMA-control bits (QWC/ID/ADDR = tagLo). Sending
                // tagLo made the GIF decode the control word as a GIFtag (e.g. CNT qwc=6 ->
                // 0x10000006 -> a bogus PACKED tag) and consume the real texture stream as
                // registers, corrupting TEX0/PRIM. When tagHi is 0 the program isn't using the
                // embedded-tag slot, so nothing is injected (matching hardware's NOP).
                if ((chcr & 0x40u) != 0 && tagHi != 0)
                    hw.gif.WritePath3Fifo128(tagHi, 0);

                uint dataAddr;
                uint nextTag;
                uint postMadr;

                switch (id)
                {
                    case 0: // refe: transfer from ADDR, then end
                        dataAddr = addr;
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        tagAddr = IncrementDmaAddress(tagAddr, 16u);
                        done = true;
                        break;

                    case 1: // cnt: payload follows tag
                        dataAddr = IncrementDmaAddress(tagAddr, 16u);
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        nextTag = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        postMadr = nextTag;
                        tagAddr = nextTag;
                        break;

                    case 2: // next: payload follows tag, next tag at ADDR
                        dataAddr = IncrementDmaAddress(tagAddr, 16u);
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        tagAddr = addr;
                        break;

                    case 3: // ref: transfer from ADDR, then continue after tag
                    case 4: // refs: stall-control variant; behave as ref for now
                        dataAddr = addr;
                        if (ShouldStallGifRefs(dataAddr, tagQwc, id))
                        {
                            RAM.HW_REGS[(baseOffset + MADR) >> 2] = dataAddr;
                            RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                            RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;
                            FireStallInterrupt();
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        tagAddr = IncrementDmaAddress(tagAddr, 16u);
                        break;

                    case 7: // end: payload follows tag, then end
                        dataAddr = IncrementDmaAddress(tagAddr, 16u);
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        done = true;
                        break;

                    case 5: // call: payload follows tag, push following tag, jump to ADDR
                        dataAddr = IncrementDmaAddress(tagAddr, 16u);
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        nextTag = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        postMadr = nextTag;
                        if (asp < 2)
                        {
                            SetSourceChainAsr(baseOffset, asp, nextTag);
                            asp++;
                            chcr = SetSourceChainAsp(chcr, asp);
                            StoreSourceChainAsp(baseOffset, chcr);
                            tagAddr = addr;
                        }
                        else
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"[DMA2-DIAG] CALL stack overflow (ASP already 2) at tagAddr=0x{tagAddr:X8} -- terminating transfer");
                            done = true;
                        }
                        break;

                    case 6: // ret: payload follows tag, then pop previous CALL return
                        dataAddr = IncrementDmaAddress(tagAddr, 16u);
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        if (asp > 0)
                        {
                            asp--;
                            chcr = SetSourceChainAsp(chcr, asp);
                            StoreSourceChainAsp(baseOffset, chcr);
                            tagAddr = GetSourceChainAsr(baseOffset, asp);
                        }
                        else
                            done = true;
                        break;

                    default:
                        postMadr = tagAddr;
                        done = true;
                        break;
                }

                RAM.HW_REGS[(baseOffset + MADR) >> 2] = AlignDmaAddress(postMadr);
                RAM.HW_REGS[(baseOffset + TADR) >> 2] = AlignDmaAddress(tagAddr);
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;

                if (irq && ((chcr & 0x80u) != 0))
                {
                    done = true;
                }

                if (done && SourceChainTagEndsDma((uint)tagLo, chcr))
                    RememberSourceChainEnd(2,
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
            }

            hw.gif.DrainPath3Deferred();
            if (!done)
            {
                ScheduleAtomicResume(2);
                return false;
            }
            return FinishGifDmaAtRetirement(true);
        }

        private bool RunGifMfifoDma(uint madr, uint qwc, uint chcr, uint tadr)
        {
            uint baseOffset = DMA2_BASE;

            uint tagAddr = tadr;
            int safety = 0;
            bool done = false;
            uint asp = GetSourceChainAsp(chcr);

            while (!done && safety++ < 4096)
            {
                tagAddr = WrapMfifoAddress(tagAddr);

                uint availQwc = QwcInMfifo(tagAddr);
                if (availQwc == 0)
                {
                    FireMfifoEmpty();
                    RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                    RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;
                    hw.gif.DrainPath3Deferred();
                    return false;
                }

                ulong tagLo = ReadEe64(tagAddr);
                ulong tagHi = ReadEe64(tagAddr + 8u);

                uint tagQwc = (uint)(tagLo & 0xFFFFu);
                uint id = (uint)((tagLo >> 28) & 0x7u);
                bool irq = ((tagLo >> 31) & 1u) != 0;
                uint addr = AlignDmaAddress((uint)(tagLo >> 32));
                uint nextTag = WrapMfifoAddress(tagAddr + 16u);
                uint nextAfterPayload = WrapMfifoAddress(tagAddr + 16u + tagQwc * 16u);

                RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = tagQwc;
                LatchSourceChainTag(2, baseOffset, (uint)tagLo);

                if ((chcr & 0x40u) != 0 && tagHi != 0)
                    hw.gif.WritePath3Fifo128(tagHi, 0);

                uint dataAddr;
                uint postMadr;

                switch (id)
                {
                    case 0: // refe: transfer from ADDR (outside the ring), then end
                        dataAddr = addr;
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        tagAddr = nextTag;
                        done = true;
                        break;

                    case 1: // cnt: payload follows tag, in-ring
                        dataAddr = nextTag;
                        if (!TransferGifMfifoQwords(dataAddr, tagQwc))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = nextAfterPayload;
                        tagAddr = nextAfterPayload;
                        break;

                    case 2: // next: payload follows tag (in-ring), next tag at ADDR
                        dataAddr = nextTag;
                        if (!TransferGifMfifoQwords(dataAddr, tagQwc))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = nextAfterPayload;
                        tagAddr = addr;
                        break;

                    case 3: // ref: transfer from ADDR (outside the ring)
                    case 4: // refs: stall-control variant; behave as ref for now
                        dataAddr = addr;
                        if (ShouldStallGifRefs(dataAddr, tagQwc, id))
                        {
                            RAM.HW_REGS[(baseOffset + MADR) >> 2] = dataAddr;
                            RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                            RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;
                            FireStallInterrupt();
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        if (!TransferGifQwords(dataAddr, tagQwc, deferDrain: true))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = IncrementDmaAddress(dataAddr, tagQwc * 16u);
                        tagAddr = nextTag;
                        break;

                    case 7: // end: payload follows tag (in-ring), then end
                        dataAddr = nextTag;
                        if (!TransferGifMfifoQwords(dataAddr, tagQwc))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = nextAfterPayload;
                        done = true;
                        break;

                    case 5: // call: payload follows tag (in-ring), push return, jump to ADDR
                        dataAddr = nextTag;
                        if (!TransferGifMfifoQwords(dataAddr, tagQwc))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = nextAfterPayload;
                        if (asp < 2)
                        {
                            SetSourceChainAsr(baseOffset, asp, nextAfterPayload);
                            asp++;
                            chcr = SetSourceChainAsp(chcr, asp);
                            StoreSourceChainAsp(baseOffset, chcr);
                            tagAddr = addr;
                        }
                        else
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"[DMA2-MFIFO-DIAG] CALL stack overflow (ASP already 2) at tagAddr=0x{tagAddr:X8} -- terminating transfer");
                            done = true;
                        }
                        break;

                    case 6: // ret: payload follows tag (in-ring), then pop previous CALL return
                        dataAddr = nextTag;
                        if (!TransferGifMfifoQwords(dataAddr, tagQwc))
                        {
                            hw.gif.DrainPath3Deferred();
                            return false;
                        }
                        postMadr = nextAfterPayload;
                        if (asp > 0)
                        {
                            asp--;
                            chcr = SetSourceChainAsp(chcr, asp);
                            StoreSourceChainAsp(baseOffset, chcr);
                            tagAddr = GetSourceChainAsr(baseOffset, asp);
                        }
                        else
                            done = true;
                        break;

                    default:
                        postMadr = tagAddr;
                        done = true;
                        break;
                }

                if (id is 1 or 2 or 5 or 6 or 7)
                    postMadr = WrapMfifoAddress(postMadr);

                RAM.HW_REGS[(baseOffset + MADR) >> 2] = postMadr;
                RAM.HW_REGS[(baseOffset + TADR) >> 2] = WrapMfifoAddress(tagAddr);
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;

                if (irq && ((chcr & 0x80u) != 0))
                {
                    done = true;
                }

                if (done && SourceChainTagEndsDma((uint)tagLo, chcr))
                    RememberSourceChainEnd(2,
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
            }

            hw.gif.DrainPath3Deferred();
            if (!done)
            {
                ScheduleAtomicResume(2);
                return false;
            }
            return FinishGifDmaAtRetirement(true);
        }

        // Rolling log of the most recent channel-1 (VIF1) DMA events so a VIF1
        // stream misalignment can dump exactly which DMA transfer/chain-tag fed it
        // garbage. Content-correlated (flushed by the VIF misalign one-shot), not
        // time-based, so it survives boot-timing variance.
    }
}
