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
        private const int Vif1DmaLogSize = 512;
        private static readonly string[] vif1DmaLog = new string[Vif1DmaLogSize];
        private static int vif1DmaLogPos;

        // Address/size of the most recent VIF1 DMA transfer, so a misalign dump can
        // read back the actual RAM bytes that transfer delivered -- lets a failure be
        // checked against real memory content instead of only the decoded command
        // trail.
        internal static uint LastVif1TransferMadr { get => Native->LastVif1TransferMadr; set => Native->LastVif1TransferMadr = value; }
        internal static uint LastVif1TransferQwc { get => Native->LastVif1TransferQwc; set => Native->LastVif1TransferQwc = value; }

        internal static void RecordVif1Dma(string entry, uint madr, uint qwc)
        {
            vif1DmaLog[vif1DmaLogPos] = entry;
            vif1DmaLogPos = (vif1DmaLogPos + 1) % Vif1DmaLogSize;
            LastVif1TransferMadr = madr;
            LastVif1TransferQwc = qwc;
        }

        // Called by VIF's misalign dump (same assembly) to append the recent VIF1
        // DMA history, oldest -> newest.
        internal static string DumpVif1DmaLog()
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine("---- recent VIF1 (DMA ch1) transfers (oldest->newest) ----");
            for (int i = 0; i < Vif1DmaLogSize; i++)
            {
                string e = vif1DmaLog[(vif1DmaLogPos + i) % Vif1DmaLogSize];
                if (e != null)
                    sb.AppendLine("  " + e);
            }

            sb.AppendLine($"---- raw RAM at last VIF1 transfer (madr=0x{LastVif1TransferMadr:X8} qwc={LastVif1TransferQwc}) ----");
            uint dumpAddr = LastVif1TransferMadr;
            uint dumpQwc = Math.Min(LastVif1TransferQwc, 96u);
            for (uint q = 0; q < dumpQwc; q++)
            {
                uint w0 = ReadDma32(dumpAddr); uint w1 = ReadDma32(dumpAddr + 4u);
                uint w2 = ReadDma32(dumpAddr + 8u); uint w3 = ReadDma32(dumpAddr + 12u);
                sb.AppendLine($"  0x{dumpAddr:X8}: {w0:X8} {w1:X8} {w2:X8} {w3:X8}");
                dumpAddr += 16u;
            }
            return sb.ToString();
        }

        private bool PauseVifChain(
            int channel,
            uint baseOffset,
            uint chcr,
            uint postMadr,
            uint nextTag,
            uint qwcReg,
            bool resumeChain,
            bool mfifo,
            bool skipTte,
            bool payloadResume = false,
            bool plainPayload = false)
        {
            Diagnostics.VifChainPauses[(channel & 1) | (mfifo ? 2 : 0)]++; // DIAG
            uint storedMadr = mfifo && !plainPayload ? WrapMfifoAddress(postMadr) : AlignDmaAddress(postMadr);
            uint storedTadr = mfifo ? WrapMfifoAddress(nextTag) : AlignDmaAddress(nextTag);
            uint storedChcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];

            RAM.HW_REGS[(baseOffset + MADR) >> 2] = storedMadr;
            // A payload drained straight out of the MFIFO ring leaves TADR at the data last
            // read, not at the tag after the payload: TADR is the ring's consumer pointer,
            // and producers size their next write from TADR - D8_MADR. Showing the tag after
            // a partly drained payload made the ring look full while the drain was waiting
            // on the producer -- each side waited on the other.
            // The chain's own next-tag cursor (VifChainTagAddr below) is unchanged.
            RAM.HW_REGS[(baseOffset + TADR) >> 2] = mfifo && payloadResume && !plainPayload && qwcReg != 0
                ? storedMadr
                : storedTadr;
            RAM.HW_REGS[(baseOffset + QWC) >> 2] = qwcReg;


            DmaRequest request = activeRequests[channel];
            if (request != null)
            {
                request.Madr = storedMadr;
                request.Qwc = qwcReg;
                request.Chcr = storedChcr;
                request.Tadr = storedTadr;
                request.VifChainResume = resumeChain;
                request.VifChainMfifoResume = mfifo;
                request.VifChainSkipTte = skipTte;
                request.VifChainPayloadResume = payloadResume && qwcReg != 0;
                request.VifChainPlainPayloadResume = plainPayload;
                request.VifChainChcr = storedChcr;
                request.VifChainTagAddr = storedTadr;
            }

            return false;
        }

        private bool RunVifDma(int channel, uint madr, uint qwc, uint chcr, uint tadr)
        {
            uint mode = (chcr >> 2) & 0x3u;

            if (channel == 1 && (chcr & 0x1u) == 0)
            {
                RunVif1GsDownload(madr, qwc);
                return true;
            }

            if (channel == 1 && mfifoDrainChannel == 1 && mode == DMA_MODE_CHAIN)
                return RunVif1MfifoDma(madr, qwc, chcr, tadr);

            if (mode == DMA_MODE_NORMAL)
            {
                // QueueDMA applies the start-time underflow rule once. A resume
                // with QWC=0 has already transferred its payload.
                if (qwc == 0)
                    return true;
                bool drained = channel == 0 ? hw.vif.DmaVif0(madr, qwc, chcr) : hw.vif.DmaVif1(madr, qwc, chcr);
                uint accepted = Math.Min(qwc, hw.vif.LastDmaAcceptedQwc(channel));
                uint normalBase = GetChannelBase(channel);
                uint nextMadr = IncrementDmaAddress(madr, accepted * 16u);
                RAM.HW_REGS[(normalBase + MADR) >> 2] = nextMadr;
                RAM.HW_REGS[(normalBase + QWC) >> 2] = qwc - accepted;
                DmaRequest normalRequest = activeRequests[channel];
                normalRequest.Madr = nextMadr;
                normalRequest.Qwc = qwc - accepted;
                return drained;
            }

            if (mode == DMA_MODE_INTERLEAVE)
            {
                TransferVifInterleave(channel, madr, qwc, chcr);
                return true;
            }

            if (mode == DMA_MODE_UNDEFINED)
            {
                return true;
            }

            uint baseOffset = channel == 0 ? DMA0_BASE : DMA1_BASE;
            DmaRequest request = activeRequests[channel];
            bool resumingChain = request != null && request.VifChainResume && !request.VifChainMfifoResume;

            uint tagAddr = resumingChain
                ? request.VifChainTagAddr
                : tadr;

            if (resumingChain)
            {
                bool hadPayloadResume = request.VifChainPayloadResume;
                chcr = request.VifChainChcr;
                madr = request.Madr;
                qwc = hadPayloadResume ? request.Qwc : 0;

                // A finished chain stays finished until the channel completes: every resume
                // that arrives while VIF still holds the completion must land here again.
                if (request.VifChainDone && qwc == 0)
                    return true;
                request.VifChainResume = false;
                if (qwc == 0)
                {
                    request.VifChainPayloadResume = false;
                    request.VifChainPlainPayloadResume = false;
                }
            }

            if (qwc != 0)
            {
                bool resumedPayload = request != null && !request.VifChainMfifoResume && request.VifChainPayloadResume;
                bool initialDrained = TransferVifSourceChainQwords(channel, madr, qwc, chcr, out uint initialPostMadr, out uint initialRemainingQwc);
                bool initialTerminal = resumingChain ? request!.VifChainDone : InitialSourceChainPayloadEndsDma(chcr);
                if (!initialDrained)
                {
                    if (request != null)
                        request.VifChainDone = initialTerminal;
                    return PauseVifChain(channel, baseOffset, chcr, initialPostMadr, tagAddr, initialRemainingQwc, resumeChain: true, mfifo: false, skipTte: false, payloadResume: true);
                }

                if (resumedPayload)
                {
                    request.Madr = AlignDmaAddress(initialPostMadr);
                    request.Qwc = 0;
                    request.VifChainPayloadResume = false;
                    request.VifChainPlainPayloadResume = false;
                }

                if (initialDrained && !initialTerminal && hw.vif.PromotePendingInterruptStallForSourceChain(channel))
                    return PauseVifChain(channel, baseOffset, chcr, initialPostMadr, tagAddr, 0, resumeChain: true, mfifo: false, skipTte: false);

                if (initialTerminal)
                {
                    RememberSourceChainEnd(channel,
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                    // The terminal tag's payload has been delivered. If VIF still holds this
                    // DMA's completion (a stall inside that payload, e.g. an I-bit NOP), its
                    // resume must complete the channel, not walk the END tag and send the
                    // payload again -- that re-raised the stall's interrupt forever.
                    if (request != null)
                    {
                        request.VifChainResume = true;
                        request.VifChainMfifoResume = false;
                        request.VifChainDone = true;
                        request.VifChainPayloadResume = false;
                        request.VifChainPlainPayloadResume = false;
                        request.Qwc = 0;
                    }
                    return true;
                }
            }

            return VifSourceChainTagLoop(channel, request, tagAddr, chcr);
        }

        // RunVifDma's source-chain tag walk, from tagAddr with CHCR chcr (its ASP the call
        // depth). The emitted VIF1 chain walk (VIFx86Walk) hands a tag it does not take back
        // here, unwalked.
        private bool VifSourceChainTagLoop(int channel, DmaRequest request, uint tagAddr, uint chcr)
        {
            uint baseOffset = channel == 0 ? DMA0_BASE : DMA1_BASE;
            uint asp = GetSourceChainAsp(chcr);
            int safety = 0;
            bool done = false;

            while (!done && safety++ < 4096)
            {
                tagAddr = AlignDmaAddress(tagAddr);

                uint tag0 = ReadDma32(tagAddr);
                uint tag1 = ReadDma32(tagAddr + 0x04u);
                uint tagQwc = tag0 & 0xFFFFu;
                uint id = (tag0 >> 28) & 0x7u;
                bool irq = (tag0 & 0x80000000u) != 0;
                uint addr = AlignDmaAddress(tag1);
                uint nextTag = IncrementDmaAddress(tagAddr, 16u);
                uint nextAfterPayload = IncrementDmaAddress(nextTag, tagQwc * 16u);
                uint dataAddr;
                uint postMadr;
                uint remainingQwc = 0;
                bool payloadDrained = true;

                ulong tagLo = ((ulong)tag1 << 32) | tag0;

                RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = tagQwc;
                LatchSourceChainTag(channel, baseOffset, tag0);

                bool skipTte = request != null && request.VifChainSkipTte && request.VifChainTagAddr == tagAddr;
                if (skipTte)
                {
                    request.VifChainSkipTte = false;
                }
                else if ((chcr & 0x40u) != 0)
                {
                    bool tagWordsDrained = TransferVifTagWords(channel, tagAddr);
                    // A TTE stall returns QWC to zero; the payload has not begun.
                    if (!tagWordsDrained)
                        return PauseVifChain(channel, baseOffset, chcr, RAM.HW_REGS[(baseOffset + MADR) >> 2], tagAddr, 0, resumeChain: true, mfifo: false, skipTte: hw.vif.LastDmaTagWordsAccepted(channel));

                    if (tagWordsDrained && !done && hw.vif.PromotePendingInterruptStallForSourceChain(channel))
                        return PauseVifChain(channel, baseOffset, chcr, RAM.HW_REGS[(baseOffset + MADR) >> 2], tagAddr, 0, resumeChain: true, mfifo: false, skipTte: true);
                }

                switch (id)
                {
                    case 0: // REFE
                        dataAddr = addr;
                        payloadDrained = TransferVifSourceChainQwords(channel, dataAddr, tagQwc, chcr, out postMadr, out remainingQwc);
                        tagAddr = IncrementDmaAddress(tagAddr, 16u);
                        done = true;
                        break;

                    case 1: // CNT
                        dataAddr = nextTag;
                        payloadDrained = TransferVifSourceChainQwords(channel, dataAddr, tagQwc, chcr, out postMadr, out remainingQwc);
                        tagAddr = nextAfterPayload;
                        break;

                    case 2: // NEXT
                        dataAddr = nextTag;
                        payloadDrained = TransferVifSourceChainQwords(channel, dataAddr, tagQwc, chcr, out postMadr, out remainingQwc);
                        tagAddr = addr;
                        break;

                    case 3: // REF
                    case 4: // REFS
                        dataAddr = addr;
                        if (channel == 1 && ShouldStallVif1Refs(dataAddr, tagQwc, id))
                        {
                            RAM.HW_REGS[(baseOffset + MADR) >> 2] = dataAddr;
                            RAM.HW_REGS[(baseOffset + TADR) >> 2] = nextTag;
                            RAM.HW_REGS[(baseOffset + QWC) >> 2] = tagQwc;
                            FireStallInterrupt();
                            return false;
                        }
                        payloadDrained = TransferVifSourceChainQwords(channel, dataAddr, tagQwc, chcr, out postMadr, out remainingQwc);
                        tagAddr = nextTag;
                        break;

                    case 5: // CALL
                        dataAddr = nextTag;
                        payloadDrained = TransferVifSourceChainQwords(channel, dataAddr, tagQwc, chcr, out postMadr, out remainingQwc);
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
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"[DMA{channel}-DIAG] CALL stack overflow (ASP already 2) at tagAddr=0x{tagAddr:X8} -- terminating transfer");
                            done = true;
                        }
                        break;

                    case 6: // RET
                        dataAddr = nextTag;
                        payloadDrained = TransferVifSourceChainQwords(channel, dataAddr, tagQwc, chcr, out postMadr, out remainingQwc);
                        if (asp > 0)
                        {
                            asp--;
                            chcr = SetSourceChainAsp(chcr, asp);
                            StoreSourceChainAsp(baseOffset, chcr);
                            tagAddr = GetSourceChainAsr(baseOffset, asp);
                        }
                        else
                        {
                            done = true;
                        }
                        break;

                    case 7: // END
                        dataAddr = nextTag;
                        payloadDrained = TransferVifSourceChainQwords(channel, dataAddr, tagQwc, chcr, out postMadr, out remainingQwc);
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


                if (!payloadDrained)
                {
                    if (request != null)
                        request.VifChainDone = done;
                    return PauseVifChain(channel, baseOffset, chcr, postMadr, tagAddr, remainingQwc, resumeChain: true, mfifo: false, skipTte: false, payloadResume: true);
                }

                if (payloadDrained && !done && hw.vif.PromotePendingInterruptStallForSourceChain(channel))
                    return PauseVifChain(channel, baseOffset, chcr, postMadr, tagAddr, 0, resumeChain: true, mfifo: false, skipTte: false);

                if (done && SourceChainTagEndsDma(tag0, chcr))
                {
                    RememberSourceChainEnd(channel,
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                    // The terminal tag's payload has been delivered. If VIF still holds this
                    // DMA's completion (a stall inside that payload, e.g. an I-bit NOP), its
                    // resume must complete the channel, not walk the END tag and send the
                    // payload again -- that re-raised the stall's interrupt forever.
                    if (request != null)
                    {
                        request.VifChainResume = true;
                        request.VifChainMfifoResume = false;
                        request.VifChainDone = true;
                        request.VifChainPayloadResume = false;
                        request.VifChainPlainPayloadResume = false;
                        request.Qwc = 0;
                    }
                }
            }

            if (!done)
            {
                PauseVifChain(channel, baseOffset, chcr, RAM.HW_REGS[(baseOffset + MADR) >> 2], tagAddr, 0,
                    resumeChain: true, mfifo: false, skipTte: false);
                ScheduleAtomicResume(channel);
                return false;
            }

            return true;
        }

        private void RunVif1GsDownload(uint madr, uint qwc)
        {
            if (qwc == 0)
                return;

            hw.gif.WaitForWorkerIdle(maxWaitMs: 50);

            var gs = PX86.PS2Emulator.GS.PS2Vulkan.instance;
            uint addr = AlignDmaAddress(madr);
            uint remainingQwords = qwc;

            while (remainingQwords != 0)
            {
                bool scratch = IsSprDmaAddress(addr) || (addr >= 0x10000000u && addr < 0x10004000u);
                uint byteOffset;
                uint chunkQwords;
                uint[] target;
                if (scratch)
                {
                    byteOffset = addr & DmaScratchMask;
                    chunkQwords = Math.Min(remainingQwords, (DmaScratchSize - byteOffset) >> 4);
                    target = RAM.EE_SCRATCHPAD;
                }
                else if (addr < DmaMainSize)
                {
                    byteOffset = addr;
                    chunkQwords = Math.Min(remainingQwords, (DmaMainSize - addr) >> 4);
                    target = RAM.EE;
                }
                else if (addr < 0x10000000u)
                {
                    byteOffset = 0;
                    chunkQwords = Math.Min(remainingQwords, Math.Min((uint)dmaDiscardBuffer.Length >> 2, (0x10000000u - addr) >> 4));
                    target = dmaDiscardBuffer;
                }
                else
                {
                    throw new DmaBusErrorException();
                }

                fixed (uint* downloadTarget = target)
                            gs?.ReadImageDownloadQwords(downloadTarget, (int)(byteOffset >> 2), (int)chunkQwords);

                remainingQwords -= chunkQwords;
                addr = IncrementDmaAddress(addr, chunkQwords << 4);
            }

            RAM.HW_REGS[(DMA1_BASE + MADR) >> 2] = addr;
            RAM.HW_REGS[(DMA1_BASE + QWC) >> 2] = 0;
        }

        private bool RunVif1MfifoDma(uint madr, uint qwc, uint chcr, uint tadr)
        {
            Diagnostics.Vif1MfifoCalls++; // DIAG
            uint baseOffset = DMA1_BASE;
            DmaRequest request = activeRequests[1];
            bool resumingChain = request != null && request.VifChainResume && request.VifChainMfifoResume;

            uint tagAddr = resumingChain
                ? request.VifChainTagAddr
                : tadr;
            if (!resumingChain && qwc != 0 && request != null)
            {
                request.Madr = madr;
                request.Qwc = qwc;
                request.VifChainChcr = chcr;
                request.VifChainPayloadResume = true;
                request.VifChainPlainPayloadResume = ((chcr >> 28) & 7u) is 0u or 3u or 4u;
                request.VifChainDone = InitialSourceChainPayloadEndsDma(chcr);
                resumingChain = true;
            }
            if (resumingChain)
            {
                chcr = request.VifChainChcr;
                request.VifChainResume = false;

                // Resume only the unaccepted payload remainder. TTE pauses keep
                // QWC=0 and retain their tag cursor separately until acceptance.
                if (request.VifChainPayloadResume && request.Qwc != 0)
                {
                    bool plainResume = request.VifChainPlainPayloadResume;
                    bool resumeDrained;
                    uint resumeNext, resumeRemaining;
                    if (plainResume)
                    {
                        // REFE/REF/REFS's remainder lives in plain RAM, not the
                        // MFIFO ring -- must not go through WrapMfifoAddress.
                        resumeDrained = TransferVifQwords(1, request.Madr, request.Qwc, chcr);
                        uint acceptedQwc = resumeDrained ? request.Qwc : hw.vif.LastDmaAcceptedQwc(1);
                        resumeNext = IncrementDmaAddress(request.Madr, acceptedQwc * 16u);
                        resumeRemaining = request.Qwc - acceptedQwc;
                    }
                    else
                    {
                        resumeDrained = TransferVifMfifoQwords(request.Madr, request.Qwc, chcr, out resumeNext, out resumeRemaining);
                    }

                    if (!resumeDrained)
                    {
                        Diagnostics.Vif1MfifoPauseSite[0]++; // DIAG
                        return PauseVifChain(1, baseOffset, chcr, resumeNext, tagAddr, resumeRemaining, resumeChain: true, mfifo: true, skipTte: false, payloadResume: true, plainPayload: plainResume);
                    }

                    request.Madr = plainResume ? AlignDmaAddress(resumeNext) : WrapMfifoAddress(resumeNext);
                    request.Qwc = 0;
                    request.VifChainPayloadResume = false;
                    request.VifChainPlainPayloadResume = false;
                }
                else if (request.VifChainPayloadResume)
                {
                    request.VifChainPayloadResume = false;
                    request.VifChainPlainPayloadResume = false;
                }
            }

            if (request != null && request.VifChainDone)
            {
                uint producer = RAM.HW_REGS[(DMA8_BASE + MADR) >> 2] & DmaMainQwordMask;
                if (producer == WrapMfifoAddress(tagAddr))
                    FireMfifoEmpty();
                return true;
            }

            return Vif1MfifoTagLoop(request, tagAddr, chcr);
        }

        // RunVif1MfifoDma's tag walk, from tagAddr with CHCR chcr (its ASP the call depth).
        // The emitted walk (VIFx86Walk) hands a tag it does not take back here, unwalked.
        private bool Vif1MfifoTagLoop(DmaRequest request, uint tagAddr, uint chcr)
        {
            uint baseOffset = DMA1_BASE;
            uint asp = GetSourceChainAsp(chcr);
            int safety = 0;
            bool done = false;

            while (!done && safety++ < 4096)
            {
                tagAddr = WrapMfifoAddress(tagAddr);
                Diagnostics.Vif1MfifoTagVisits++; // DIAG

                uint availQwc = QwcInMfifo(tagAddr);
                if (availQwc == 0)
                {
                    Diagnostics.Vif1MfifoEmpty++; // DIAG
                    FireMfifoEmpty();
                    if (request != null && request.VifChainDone)
                        return true;

                    RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                    RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;
                    if (request != null)
                    {
                        request.VifChainResume = true;
                        request.VifChainMfifoResume = true;
                        request.VifChainSkipTte = false;
                        request.VifChainChcr = chcr;
                        request.VifChainTagAddr = tagAddr;
                        request.Tadr = tagAddr;
                        request.Qwc = 0;
                    }
                    return false;
                }

                uint tag0 = ReadDma32(tagAddr);
                uint tag1 = ReadDma32(tagAddr + 0x04u);
                uint tagQwc = tag0 & 0xFFFFu;
                uint id = (tag0 >> 28) & 0x7u;
                bool irq = (tag0 & 0x80000000u) != 0;
                uint addr = AlignDmaAddress(tag1);
                uint nextTag = WrapMfifoAddress(tagAddr + 16u);
                uint nextAfterPayload = WrapMfifoAddress(tagAddr + 16u + tagQwc * 16u);
                uint dataAddr;
                uint postMadr;
                uint mfifoRemainingQwc = 0;
                bool payloadDrained = true;

                RAM.HW_REGS[(baseOffset + TADR) >> 2] = tagAddr;
                ulong tagLo = ((ulong)tag1 << 32) | tag0;

                bool skipTte = request != null && request.VifChainSkipTte && request.VifChainTagAddr == tagAddr;
                if (skipTte)
                    request.VifChainSkipTte = false;
                else if ((chcr & 0x40u) != 0)
                {
                    bool tagWordsDrained = TransferVifTagWords(1, tagAddr);
                    if (!tagWordsDrained)
                    {
                        Diagnostics.Vif1MfifoPauseSite[1]++; // DIAG
                        return PauseVifChain(1, baseOffset, chcr, RAM.HW_REGS[(baseOffset + MADR) >> 2], tagAddr, 0, resumeChain: true, mfifo: true, skipTte: hw.vif.LastDmaTagWordsAccepted(1), plainPayload: true);
                    }

                    if (tagWordsDrained && !done && hw.vif.PromotePendingInterruptStallForSourceChain(1))
                    {
                        Diagnostics.Vif1MfifoPauseSite[2]++; // DIAG
                        return PauseVifChain(1, baseOffset, chcr, RAM.HW_REGS[(baseOffset + MADR) >> 2], tagAddr, 0, resumeChain: true, mfifo: true, skipTte: true, plainPayload: true);
                    }
                }

                // MFIFO has the same TTE-before-payload register transition.
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = tagQwc;
                LatchSourceChainTag(1, baseOffset, tag0);

                switch (id)
                {
                    case 0: // REFE
                        dataAddr = addr;
                        payloadDrained = TransferVifQwords(1, dataAddr, tagQwc, chcr);
                        {
                            uint acceptedQwc = payloadDrained ? tagQwc : hw.vif.LastDmaAcceptedQwc(1);
                            postMadr = IncrementDmaAddress(dataAddr, acceptedQwc * 16u);
                            mfifoRemainingQwc = tagQwc - acceptedQwc;
                        }
                        tagAddr = nextTag;
                        done = true;
                        break;

                    case 1: // CNT
                        dataAddr = nextTag;
                        payloadDrained = TransferVifMfifoQwords(dataAddr, tagQwc, chcr, out postMadr, out mfifoRemainingQwc);
                        tagAddr = nextAfterPayload;
                        break;

                    case 2: // NEXT
                        dataAddr = nextTag;
                        payloadDrained = TransferVifMfifoQwords(dataAddr, tagQwc, chcr, out postMadr, out mfifoRemainingQwc);
                        tagAddr = addr;
                        break;

                    case 3: // REF
                    case 4: // REFS
                        dataAddr = addr;
                        payloadDrained = TransferVifQwords(1, dataAddr, tagQwc, chcr);
                        {
                            uint acceptedQwc = payloadDrained ? tagQwc : hw.vif.LastDmaAcceptedQwc(1);
                            postMadr = IncrementDmaAddress(dataAddr, acceptedQwc * 16u);
                            mfifoRemainingQwc = tagQwc - acceptedQwc;
                        }
                        tagAddr = nextTag;
                        break;

                    case 5: // CALL
                        dataAddr = nextTag;
                        payloadDrained = TransferVifMfifoQwords(dataAddr, tagQwc, chcr, out postMadr, out mfifoRemainingQwc);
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
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"[DMA1-MFIFO-DIAG] CALL stack overflow (ASP already 2) at tagAddr=0x{tagAddr:X8} -- terminating transfer");
                            done = true;
                        }
                        break;

                    case 6: // RET
                        dataAddr = nextTag;
                        payloadDrained = TransferVifMfifoQwords(dataAddr, tagQwc, chcr, out postMadr, out mfifoRemainingQwc);
                        if (asp > 0)
                        {
                            asp--;
                            chcr = SetSourceChainAsp(chcr, asp);
                            StoreSourceChainAsp(baseOffset, chcr);
                            tagAddr = GetSourceChainAsr(baseOffset, asp);
                        }
                        else
                        {
                            done = true;
                        }
                        break;

                    case 7: // END
                        dataAddr = nextTag;
                        payloadDrained = TransferVifMfifoQwords(dataAddr, tagQwc, chcr, out postMadr, out mfifoRemainingQwc);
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
                    done = true;

                if (request != null)
                    request.VifChainDone = done;

                // Only print when the SAME tag genuinely fails to make forward
                // progress across repeated attempts -- a normal healthy stream has
                // many one-off pause/resume stalls per second that would otherwise
                // exhaust any small print budget long before a genuine stuck
                // repeat (the actual freeze) is ever reached.

                if (!payloadDrained)
                {
                    // REFE/REF/REFS (id 0/3/4) point at plain RAM, not the MFIFO
                    // ring -- their undelivered remainder must resume through
                    // TransferVifQwords directly, never ring-wrapped.
                    if (request != null)
                        request.VifChainPlainPayloadResume = id is 0 or 3 or 4;
                    // Reaching here already means !payloadDrained -- a resume is
                    // always needed regardless of `done` (REFE sets done=true
                    // above since it's the chain's last tag, but "no more tags to
                    // walk after this" isn't the same as "this payload finished
                    // delivering" -- passing !done here made it false for exactly
                    // that case, so request.VifChainResume never got set and the
                    // undelivered remainder was dropped with no resume scheduled
                    // at all). `done` itself is already stored via VifChainDone
                    // above and correctly re-read once the resume completes.
                    Diagnostics.Vif1MfifoPauseSite[3]++; // DIAG
                    return PauseVifChain(1, baseOffset, chcr, postMadr, tagAddr, mfifoRemainingQwc, resumeChain: true, mfifo: true, skipTte: false, payloadResume: true, plainPayload: id is 0 or 3 or 4);
                }

                if (payloadDrained && !done && hw.vif.PromotePendingInterruptStallForSourceChain(1))
                {
                    Diagnostics.Vif1MfifoPauseSite[4]++; // DIAG
                    return PauseVifChain(1, baseOffset, chcr, postMadr, tagAddr, 0, resumeChain: true, mfifo: true, skipTte: false);
                }

                if (done && SourceChainTagEndsDma(tag0, chcr))
                    RememberSourceChainEnd(1,
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
            }

            if (!done)
            {
                Diagnostics.Vif1MfifoPauseSite[5]++; // DIAG
                PauseVifChain(1, baseOffset, chcr, RAM.HW_REGS[(baseOffset + MADR) >> 2], tagAddr, 0,
                    resumeChain: true, mfifo: true, skipTte: false);
                ScheduleAtomicResume(1);
                return false;
            }

            return true;
        }

        private static bool TryRecoverTerminalVifResumeFromMadr(uint madr, out uint recoveredTadr)
        {
            recoveredTadr = 0;

            uint candidate = madr & 0x01FFFFF0u;
            if (!LooksLikeEeSourceTag(candidate, out uint qwc, out uint id))
                return false;

            if (id != 1u && id != 2u && id != 3u && id != 4u && id != 5u && id != 7u)
                return false;

            // Source-backed rule: QWC=0 chain starts should read a tag from TADR.
            // This recovery is only for the observed stale-terminal restart where
            // TADR points at low EE code but MADR already contains the next tag
            // after the previous END.  Require a plausible non-empty link so a
            // zero END at MADR cannot become an infinite loop.
            if (qwc == 0 && id == 7u)
                return false;

            recoveredTadr = candidate;
            return true;
        }

        private static bool LooksLikeEeSourceTag(uint tagAddr, out uint qwc, out uint id)
        {
            tagAddr = AlignDmaAddress(tagAddr);
            uint tag0 = ReadDma32(tagAddr);
            uint tag1 = ReadDma32(tagAddr + 4u);
            qwc = tag0 & 0xFFFFu;
            id = (tag0 >> 28) & 0x7u;
            uint addr = AlignDmaAddress(tag1);

            if (id > 7u || qwc > 0x4000u)
                return false;

            return id switch
            {
                0u or 3u or 4u or 5u => IsSprDmaAddress(addr) || addr < RAM.SIZE_EE,
                2u => IsSprDmaAddress(addr) || addr < RAM.SIZE_EE,
                1u or 6u or 7u => true,
                _ => false,
            };
        }

        private static uint MfifoBase()
        {
            return RAM.HW_REGS[0xE050 >> 2] & DmaMainQwordMask;
        }

        private static uint MfifoMask()
        {
            return RAM.HW_REGS[0xE040 >> 2] & DmaMainQwordMask;
        }

        private static uint WrapMfifoAddress(uint addr)
        {
            uint mask = MfifoMask();
            if (mask == 0)
                return addr & DmaMainQwordMask;

            return MfifoBase() + (addr & mask);
        }

        private static uint QwcInMfifo(uint drainAddr)
        {
            uint producer = RAM.HW_REGS[(DMA8_BASE + MADR) >> 2] & DmaMainQwordMask;
            uint baseAddr = MfifoBase();
            uint limit = baseAddr + MfifoMask() + 16u;
            drainAddr = WrapMfifoAddress(drainAddr);

            if (producer == drainAddr)
                return 0;

            if (drainAddr <= producer)
                return (producer - drainAddr) >> 4;

            return ((producer - baseAddr) + (limit - drainAddr)) >> 4;
        }

        private void FireMfifoEmpty()
        {
            RAM.HW_REGS[0xE010 >> 2] |= DMAC_STAT_MEIS;
            CheckInterrupt();
        }

        private bool TransferVifQwords(int channel, uint addr, uint qwc, uint chcr)
        {
            if (qwc == 0)
                return true;

            qwordsToDeviceCount[channel] += qwc;

            if (channel == 0)
                return hw.vif.DmaVif0(addr, qwc, chcr);

            LastVif1TransferMadr = addr;
            LastVif1TransferQwc = qwc;
            bool result = hw.vif.DmaVif1(addr, qwc, chcr);
            // The history line is formatted only when the trace is on: it was a string
            // built on every VIF1 transfer.
            return result;
        }

        private bool TransferVifSourceChainQwords(int channel, uint addr, uint qwc, uint chcr, out uint nextMadr, out uint remainingQwc)
        {
            nextMadr = AlignDmaAddress(addr);
            remainingQwc = qwc;

            // The whole payload goes to VIF in one transfer: DMA is atomic, and VIF's
            // DmaTransfer already bounds what it takes by its retained-input room and
            // reports partial acceptance. Handing it over sixteen qwords at a time paid a
            // full DmaTransfer + Commit per sixteen, and split every UNPACK that crossed
            // a sixteen-qword line off the in-place decode onto the per-word path.
            while (remainingQwc != 0)
            {
                uint chunk = remainingQwc;
                bool drained = TransferVifQwords(channel, nextMadr, chunk, chcr);
                uint acceptedQwc = drained ? chunk : hw.vif.LastDmaAcceptedQwc(channel);
                if (acceptedQwc > remainingQwc)
                    acceptedQwc = remainingQwc;

                nextMadr = IncrementDmaAddress(nextMadr, acceptedQwc * 16u);
                remainingQwc -= acceptedQwc;

                if (!drained)
                    return false;
            }

            return true;
        }

        private bool TransferVifMfifoQwords(uint addr, uint qwc, uint chcr, out uint nextAddr, out uint remainingQwc)
        {
            nextAddr = WrapMfifoAddress(addr);
            remainingQwc = qwc;

            if (qwc == 0)
                return true;

            qwordsToDeviceCount[1] += qwc;

            while (remainingQwc != 0)
            {
                uint availableQwc = QwcInMfifo(nextAddr);
                if (availableQwc == 0)
                {
                    FireMfifoEmpty();
                    return false;
                }

                uint ringEnd = MfifoBase() + MfifoMask() + 16u;
                uint untilEnd = (ringEnd - nextAddr) >> 4; if (untilEnd == 0) untilEnd = 1u;
                uint chunk = remainingQwc < untilEnd ? remainingQwc : untilEnd;
                if (chunk > availableQwc)
                    chunk = availableQwc;

                bool drained = hw.vif.DmaVif1(nextAddr, chunk, chcr);
                uint acceptedQwc = drained ? chunk : hw.vif.LastDmaAcceptedQwc(1);
                if (acceptedQwc > remainingQwc)
                    acceptedQwc = remainingQwc;
                if (acceptedQwc == 0)
                {
                    FireMfifoEmpty();
                    return false;
                }

                nextAddr = WrapMfifoAddress(nextAddr + acceptedQwc * 16u);
                remainingQwc -= acceptedQwc;

                if (!drained)
                    return false;
            }

            return true;
        }

        private bool TransferVifTagWords(int channel, uint tagAddr)
        {
            // TTE transfers the upper 64 bits of the 128-bit source tag to VIF.
            // Do not use IncrementDmaAddress() here: that helper qword-aligns the
            // result for MADR/TADR progression, so +8 would round back to tagAddr
            // and feed the DMA tag low words as VIF commands.
            uint addr = tagAddr + 8u;
            uint w0 = ReadDma32(addr);
            uint w1 = ReadDma32(addr + 4u);
            if (channel == 1)
            {
                LastVif1TransferMadr = addr;
                LastVif1TransferQwc = 1;
            }
            bool result = hw.vif.DmaVifTagWords(channel, w0, w1, tagAddr);
            return result;
        }

        private bool TransferGifQwords(uint addr, uint qwc) => TransferGifQwords(addr, qwc, deferDrain: false);

        // deferDrain=true is for a caller (the channel-2 source-chain tag walk) that is
        // about to make several of these calls back-to-back as part of one atomic DMA
        // activation and will drain once itself afterward (see
        // Gif.WritePath3Fifo128*Deferred/DrainPath3Deferred) -- draining once per DMA
        // TAG instead of once per activation was measured costing 100,000+ GIF drain
        // calls/s carrying ~3.5 qwords each during real gameplay (chained texture/
        // geometry transfers routinely use many small tags), the dominant real cost
        // behind the post-worker-removal "bursty" regression.
        private bool TransferGifQwords(uint addr, uint qwc, bool deferDrain)
        {
            if (qwc == 0)
                return true;

            qwordsToDeviceCount[2] += qwc;
            addr = AlignDmaAddress(addr);

            uint baseOffset = DMA2_BASE;
            uint byteCount = qwc * 16u;

            // Fastest normal path: do not copy EE RAM into a temporary DMA buffer at
            // all.  The all-at-once correctness model only requires that the whole
            // stream becomes GIF-visible before DMA completion; it does not require a
            // second host-side memcpy.  For contiguous main RAM / scratchpad ranges,
            // build PATH3 queue entries directly from the uint[] backing store and
            // update GIF STAT/FQC once for the whole burst.  Wrapped ranges still use
            // the reusable qword buffer fallback.
            if (!IsSprDmaAddress(addr) && addr < DmaMainSize)
            {
                uint byteOffset = addr;
                if (byteOffset + byteCount <= DmaMainSize)
                {
                    if (deferDrain)
                        hw.gif.WritePath3Fifo128BulkFromWordsDeferred(RAM.EE, (int)(byteOffset >> 2), (int)qwc);
                    else
                        hw.gif.WritePath3Fifo128BulkFromWords(RAM.EE, (int)(byteOffset >> 2), (int)qwc);
                    RAM.HW_REGS[(baseOffset + MADR) >> 2] = IncrementDmaAddress(addr, byteCount);
                    RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;
                    // The atomic DMA2 transaction is complete once the full payload has
                    // been accepted into the GIF PATH3 queue. PATH3 masking/stall controls
                    // when the GIF later drains that queue; it must not strand DMAC2 after
                    // QWC has already reached zero.
                    return true;
                }
            }
            else if (IsSprDmaAddress(addr) || (addr >= 0x10000000u && addr < 0x10004000u))
            {
                uint byteOffset = addr & DmaScratchMask;
                if (byteOffset + byteCount <= DmaScratchSize)
                {
                    if (deferDrain)
                        hw.gif.WritePath3Fifo128BulkFromWordsDeferred(RAM.EE_SCRATCHPAD, (int)(byteOffset >> 2), (int)qwc);
                    else
                        hw.gif.WritePath3Fifo128BulkFromWords(RAM.EE_SCRATCHPAD, (int)(byteOffset >> 2), (int)qwc);
                    RAM.HW_REGS[(baseOffset + MADR) >> 2] = IncrementDmaAddress(addr, byteCount);
                    RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;
                    // The atomic DMA2 transaction is complete once the full payload has
                    // been accepted into the GIF PATH3 queue. PATH3 masking/stall controls
                    // queue draining, not DMA acceptance/completion.
                    return true;
                }
            }

            ulong[] buffer = EnsureDmaQwordCopyBuffer((int)qwc * 2);
            CopyDmaQwordsToBuffer(addr, qwc, buffer);
            if (deferDrain)
                hw.gif.WritePath3Fifo128BulkDeferred(buffer, (int)qwc);
            else
                hw.gif.WritePath3Fifo128Bulk(buffer, (int)qwc);

            RAM.HW_REGS[(baseOffset + MADR) >> 2] = IncrementDmaAddress(addr, byteCount);
            RAM.HW_REGS[(baseOffset + QWC) >> 2] = 0;

            // Wrapped fallback has also enqueued the complete atomic payload.
            return true;
        }

        private static int NextDmaBufferSize(int required, int current)
        {
            int size = current == 0 ? 4096 : current << 1;
            while (size < required)
                size <<= 1;
            return size;
        }

        private ulong[] EnsureDmaQwordCopyBuffer(int ulongCount)
        {
            if (dmaQwordCopyBuffer.Length < ulongCount)
                dmaQwordCopyBuffer = new ulong[NextDmaBufferSize(ulongCount, dmaQwordCopyBuffer.Length)];

            return dmaQwordCopyBuffer;
        }

        private static void CopyDmaQwordsToBuffer(uint addr, uint qwc, ulong[] destination)
        {
            uint current = AlignDmaAddress(addr);
            uint remainingBytes = qwc * 16u;
            uint destinationOffset = 0;

            fixed (ulong* destinationPtr = destination)
            {
                while (remainingBytes != 0)
                {
                    if (IsSprDmaAddress(current) || (current >= 0x10000000u && current < 0x10004000u))
                    {
                        uint sourceOffset = current & DmaScratchMask;
                        uint chunk = Math.Min(remainingBytes, DmaScratchSize - sourceOffset);
                        NativeHelpers.Copy(
                            NativeHelpers.EeScratchpadPtr,
                            sourceOffset,
                            (nuint)destinationPtr,
                            destinationOffset,
                            chunk);
                        current = IncrementDmaAddress(current, chunk);
                        destinationOffset += chunk;
                        remainingBytes -= chunk;
                    }
                    else if (current < DmaMainSize)
                    {
                        uint sourceOffset = current;
                        uint chunk = Math.Min(remainingBytes, DmaMainSize - sourceOffset);
                        NativeHelpers.Copy(
                            NativeHelpers.EeRamPtr,
                            sourceOffset,
                            (nuint)destinationPtr,
                            destinationOffset,
                            chunk);
                        current = IncrementDmaAddress(current, chunk);
                        destinationOffset += chunk;
                        remainingBytes -= chunk;
                    }
                    else if (current < 0x10000000u)
                    {
                        uint chunk = Math.Min(remainingBytes, 0x10000000u - current);
                        NativeHelpers.ZeroFill((nuint)destinationPtr, destinationOffset, chunk);
                        current = IncrementDmaAddress(current, chunk);
                        destinationOffset += chunk;
                        remainingBytes -= chunk;
                    }
                    else
                    {
                        throw new DmaBusErrorException();
                    }
                }
            }
        }

        private void TransferVifInterleave(int channel, uint madr, uint qwc, uint chcr)
        {
            uint sqwc = RAM.HW_REGS[0xE030 >> 2];
            uint skipQwc = sqwc & 0xFFu;
            uint transferQwc = (sqwc >> 16) & 0xFFu;

            if (transferQwc == 0)
            {
                if (qwc != 0)
                    TransferVifQwords(channel, madr, qwc, chcr);
                return;
            }

            uint addr = madr;
            uint remaining = qwc;
            while (remaining != 0)
            {
                uint chunk = remaining < transferQwc ? remaining : transferQwc;
                TransferVifQwords(channel, addr, chunk, chcr);
                remaining -= chunk;
                addr += (chunk + skipQwc) * 16u;
            }
        }

        // GIF-side counterpart to TransferVifMfifoQwords: splits an in-ring payload
        // transfer at the ring wrap point and feeds each chunk through the normal
        // PATH3 admission path (deferDrain -- caller drains once itself, same
        // convention as every other RunGifMfifoDma transfer call).
        private bool TransferGifMfifoQwords(uint addr, uint qwc)
        {
            if (qwc == 0)
                return true;

            uint remaining = qwc;
            uint current = WrapMfifoAddress(addr);
            bool drained = true;
            while (remaining != 0)
            {
                uint ringEnd = MfifoBase() + MfifoMask() + 16u;
                uint untilEnd = (ringEnd - current) >> 4; if (untilEnd == 0) untilEnd = 1u;
                uint chunk = remaining < untilEnd ? remaining : untilEnd;

                drained &= TransferGifQwords(current, chunk, deferDrain: true);

                remaining -= chunk;
                current = WrapMfifoAddress(current + chunk * 16u);
            }

            return drained;
        }

        private bool TransferGifInterleave(uint madr, uint qwc)
        {
            uint sqwc = RAM.HW_REGS[0xE030 >> 2];
            uint skipQwc = sqwc & 0xFFu;
            uint transferQwc = (sqwc >> 16) & 0xFFu;

            if (transferQwc == 0)
                return qwc == 0 || TransferGifQwords(madr, qwc);

            // Same bug shape as the source-chain tag walk (see TransferGifQwords'
            // deferDrain comment): this loop makes several back-to-back
            // TransferGifQwords calls as part of one atomic DMA activation. Without
            // deferDrain:true, every chunk (transferQwc is an 8-bit SQWC field, so
            // this can be a small chunk size against a large qwc) drained GIF
            // individually instead of once for the whole interleaved transfer --
            // real games use GIF interleave mode for specific texture/data layouts,
            // so this was paying the exact same per-call drain multiplication cost
            // PATH2/the chain walk already had fixed for their own shapes.
            uint addr = madr;
            uint remaining = qwc;
            bool ok = true;
            while (remaining != 0)
            {
                uint chunk = remaining < transferQwc ? remaining : transferQwc;
                if (!TransferGifQwords(addr, chunk, deferDrain: true))
                {
                    ok = false;
                    break;
                }

                remaining -= chunk;
                addr += (chunk + skipQwc) * 16u;
            }

            hw.gif.DrainPath3Deferred();
            return ok;
        }

    }
}
