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
        public void ListActiveChannels()
        {
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"  IOP Active DMA Channels: ");
            for (int i = 0; i < dmaActive.Length; i++)
            {
                if (dmaActive[i])
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"[{i}] ");
            }
            ConsoleOutput.PrintLine(ConsoleColor.Yellow, "");
        }


        public static void TriggerDMA(int channel)
        {
            instance?.QueueDMA(channel, secondBlock: false);
        }

        public static void SetCompletionMode(int channel, bool instant, int delay = DEFAULT_SCHEDULED_DELAY)
        {
            instance?.SetChannelCompletionMode(channel, instant, delay);
        }

        private void SetChannelCompletionMode(int channel, bool instant, int delay)
        {
            if ((uint)channel >= completeInstant.Length)
                return;

            completeInstant[channel] = instant;
            completeDelay[channel] = Math.Max(0, delay);
        }

        public static void ScheduleCompleteStatic(int channel, int delay = DEFAULT_SCHEDULED_DELAY)
        {
            if (instance == null)
                return;

            instance.ScheduleComplete(channel, delay);
        }

        private void ScheduleComplete(int channel, int delay = DEFAULT_SCHEDULED_DELAY)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            DmaRequest request = activeRequests[channel];

            if (request == null || !request.Started)
                return;

            MarkRequestComplete(channel, delay);
        }

        public static void TriggerDMA2(int channel)
        {
            instance?.QueueDMA(channel, secondBlock: true);
        }

        public static void WriteChcr(int channel, uint value)
        {
            WriteChcr(channel, value, allowPendingStart: true);
        }

        private void ClearStoppedChannel(int channel)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            DmaRequest active = activeRequests[channel];
            activeRequests[channel] = null;
            ReturnRequest(active);
            pendingStartMask &= ~(1u << channel);
            activePumpMask &= ~(1u << channel);
            atomicResumeScheduled[channel] = false;
            dmaByteCredit[channel] = 0;
            while (pending[channel].Count != 0)
                ReturnRequest(pending[channel].Dequeue());
            dmaActive[channel] = false;
            dmaGeneration[channel]++;

            if (channel == 3)
            {
                cdvdDmaActive = false;
                cdvdDmaMadr = 0;
            }
        }

        private void SupersedeChannel(int channel)
        {
            DmaRequest active = activeRequests[channel];
            activeRequests[channel] = null;
            ReturnRequest(active);
            pendingStartMask &= ~(1u << channel);
            activePumpMask &= ~(1u << channel);
            atomicResumeScheduled[channel] = false;
            dmaByteCredit[channel] = 0;
            while (pending[channel].Count != 0)
                ReturnRequest(pending[channel].Dequeue());
            dmaGeneration[channel]++;
        }

        private static void WriteChcr(int channel, uint value, bool allowPendingStart)
        {
            uint baseOffset = GetChannelBase(channel);
            uint index = (baseOffset + 0x8) >> 2;

            uint old = RAM.IOP_HW_REGS[index];
            bool oldStart = (old & CHCR_START) != 0;
            bool newStart = (value & CHCR_START) != 0;

            RAM.IOP_HW_REGS[index] = value;

            // Software cleared STR / CHCR.  Clear this emulator's queued/active
            // IOP DMA state too.  Do not complete, do not IRQ.
            if (!newStart)
            {
                instance?.ClearStoppedChannel(channel);
                return;
            }

            if (oldStart)
            {
                if (allowPendingStart)
                {
                    if (channel == 4)
                        TriggerDMA(channel);
                    else if (channel == 7 || channel == 9 || channel == 10 || channel == 11 || channel == 12)
                        TriggerDMA2(channel);
                }
                return;
            }

            // Byte/halfword stores are still real hardware writes.  Some IOP
            // modules set STR with a high-byte/high-halfword CHCR write, so the
            // start edge must be honored here too.  Duplicate armed rewrites are
            // filtered by oldStart and HasDuplicateRequest().
            if (!allowPendingStart)
                return;

            if (channel <= 6)
                TriggerDMA(channel);
            else
                TriggerDMA2(channel);
        }


        public static void WriteChcr16(int channel, uint pAddr, ushort value)
        {
            uint baseOffset = GetChannelBase(channel);
            uint chcrAddr = baseOffset + 0x8;
            uint index = chcrAddr >> 2;

            uint shift = (pAddr & 2u) * 8u;
            uint mask = 0xFFFFu << (int)shift;

            uint old = RAM.IOP_HW_REGS[index];
            uint next = (old & ~mask) | ((uint)value << (int)shift);

            WriteChcr(channel, next, allowPendingStart: true);
        }

        public static void WriteChcr8(int channel, uint pAddr, byte value)
        {
            uint baseOffset = GetChannelBase(channel);
            uint chcrAddr = baseOffset + 0x8;
            uint index = chcrAddr >> 2;

            uint shift = (pAddr & 3u) * 8u;
            uint mask = 0xFFu << (int)shift;

            uint old = RAM.IOP_HW_REGS[index];
            uint next = (old & ~mask) | ((uint)value << (int)shift);

            WriteChcr(channel, next, allowPendingStart: true);
        }

        private void QueueDMA(int channel, bool secondBlock)
        {
            if ((ReadDmacEnable() & 1u) == 0)
                return;

            if (!secondBlock)
            {
                if ((RAM.IOP_HW_REGS[DPCR >> 2] & (8u << (channel * 4))) == 0)
                    return;
            }
            else
            {
                if ((RAM.IOP_HW_REGS[DPCR2 >> 2] & (8u << ((channel - 7) * 4))) == 0)
                    return;
            }

            uint baseOffset = GetChannelBase(channel);
            uint chcr = RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2];

            if ((chcr & CHCR_START) == 0)
            {
                if ((uint)channel < dmaActive.Length)
                    dmaActive[channel] = false;

                //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP DMA{channel} not queued: CHCR=0x{chcr:X8}");
                return;
            }

            DmaRequest req = RentRequest();
            req.Sequence = ++nextSequence;
            req.Channel = channel;

            req.Madr = RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2];
            req.Bcr = RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2];
            req.Chcr = chcr;
            // IOP DMA registers are packed every 0x10 bytes: MADR +0x0, BCR +0x4, CHCR +0x8, TADR +0xC.
            req.Tadr = RAM.IOP_HW_REGS[(baseOffset + 0x0C) >> 2];

            if ((channel == 9 || channel == 10) && activeRequests[channel] != null && !req.ForceCompleteOnly)
            {
                bool endpointStillOwned = channel == 9
                    ? (Sif.instance?.Sif0?.IopEndpointBusy ?? false)
                    : (Sif.instance?.Sif1?.IopEndpointBusy ?? false);

                if (endpointStillOwned)
                {
                    if (channel == 9)
                        Sif.instance.Sif0.ResumeIop();
                    else
                        Sif.instance.Sif1.ResumeIop();

                    ReturnRequest(req);
                    return;
                }

                // The SIF endpoint already ended, so the visible active DMAC
                // request is only waiting for its completion edge. Do not let
                // duplicate suppression discard the next real arm behind it.
                if (activeRequests[channel].CompletionScheduled)
                {
                    pending[channel].Enqueue(req);
                    return;
                }

                // A new CHCR write is not evidence that the previous DMA completed.
                ReturnRequest(req);
                return;
            }
            else if (channel == 4 || channel == 7)
            {
                if (activeRequests[channel] != null || pending[channel].Count != 0)
                    SupersedeChannel(channel);
            }
            else if ((channel == 11 || channel == 12) && activeRequests[channel] != null)
            {
                DmaRequest active = activeRequests[channel];

                // DMA11/12 are stateful pumped transfers.  A repeated register/CHCR
                // write while STR is still active is not permission to tear down the
                // current transfer.  The old atomic path completed the live request
                // here, clearing its pump bit and losing partial SIO2 progress.
                if (!active.CompletionScheduled)
                {
                    ReturnRequest(req);
                    return;
                }

                // A genuine next arm may queue only after the current transfer has
                // reached its completion edge.
                pending[channel].Enqueue(req);
                return;
            }
            else if (HasDuplicateRequest(channel, req))
            {
                ReturnRequest(req);
                return;
            }

            pending[channel].Enqueue(req);
            TryStartNextRequest(channel);

            //ConsoleOutput.PrintLine(ConsoleColor.Yellow,
            //    $"IOP DMA{channel} queued seq={req.Sequence} MADR=0x{req.Madr:X8}, BCR=0x{req.Bcr:X8}, CHCR=0x{req.Chcr:X8} pending={pending[channel].Count}");
        }

        private void StartNextRequestAfterCompletion(int channel)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            if (pending[channel].Count == 0)
                return;

            // Completion is visible now: CHCR.STR is clear and DICR/IRQ have
            // been raised. Re-arming the same channel inside this same completion
            // stack rewrites CHCR/TADR before software can observe that edge.
            pendingStartMask |= 1u << channel;
        }

        private void AdvancePendingStarts()
        {
            uint mask = pendingStartMask;
            if (mask == 0)
                return;

            pendingStartMask = 0;
            while (mask != 0)
            {
                int channel = BitOperations.TrailingZeroCount(mask);
                mask &= ~(1u << channel);
                TryStartNextRequest(channel);
            }
        }

        private void TryStartNextRequest(int channel)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            if (activeRequests[channel] != null || pending[channel].Count == 0)
                return;

            DmaRequest next = pending[channel].Dequeue();
            activeRequests[channel] = next;
            StartRequest(next);
        }

        private bool HasDuplicateRequest(int channel, DmaRequest req)
        {
            if ((uint)channel >= activeRequests.Length)
                return false;

            DmaRequest active = activeRequests[channel];
            if (active != null &&
                active.Madr == req.Madr &&
                active.Bcr == req.Bcr &&
                active.Chcr == req.Chcr &&
                active.Tadr == req.Tadr)
                return true;

            foreach (DmaRequest queued in pending[channel])
            {
                if (queued.Madr == req.Madr &&
                    queued.Bcr == req.Bcr &&
                    queued.Chcr == req.Chcr &&
                    queued.Tadr == req.Tadr)
                    return true;
            }

            return false;
        }

        private void StartRequest(DmaRequest request)
        {
            int channel = request.Channel;
            uint madr = request.Madr;
            uint bcr = request.Bcr;
            uint chcr = request.Chcr;

            //ConsoleOutput.PrintLine(ConsoleColor.Yellow, $"IOP DMA{channel} start seq={request.Sequence}: MADR=0x{madr:X8}, BCR=0x{bcr:X8}, CHCR=0x{chcr:X8} pending={pending[channel].Count}");

            if ((chcr & CHCR_START) == 0)
            {
                dmaActive[channel] = false;
                activePumpMask &= ~(1u << channel);
                activeRequests[channel] = null;
                dmaByteCredit[channel] = 0;
                ReturnRequest(request);
                StartNextRequestAfterCompletion(channel);
                return;
            }

            uint baseOffset = GetChannelBase(channel);
            RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2] = request.Madr;
            RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2] = request.Bcr;
            RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2] = request.Chcr;
            RAM.IOP_HW_REGS[(baseOffset + 0x0C) >> 2] = request.Tadr;

            request.Started = true;
            dmaActive[channel] = true;
            dmaGeneration[channel]++;

            // Pump progress must live outside BCR. A partially consumed block cannot
            // always be represented by simply rounding BCR.H upward while preserving
            // BCR.L; doing that can leave BCR unchanged forever.
            if (channel == 6 || channel == 11 || channel == 12)
                request.RemainingBytes = (ulong)DecodeBcrWords(request.Bcr) * 4ul;
            else if (channel == 8)
                request.RemainingBytes = Dev9.DecodeDma8BytesStatic(request.Bcr);

            if (request.ForceCompleteOnly)
            {
                // Retire through the normal DMAC completion path, but do not run
                // the device transfer.  This preserves the completion edge
                // (DICR/DICR2, IRQ, CHCR.STR clear) without letting stale queued
                // DMA consume new FIFO/device data.
                ScheduleComplete(channel, 0);
                return;
            }

            if (channelMode[channel] == ChannelMode.Atomic)
            {
                if (handlers[channel] == null)
                    throw new InvalidOperationException($"IOP DMA{channel} has no handler registered -- call SetHandler({channel}, ...) first.");
                RunChannelAtomic(channel, request);
                return;
            }

            if ((channel == 6 || channel == 8 || channel == 11 || channel == 12) && request.RemainingBytes == 0)
            {
                MarkRequestComplete(channel, 0);
                return;
            }

            // Pumpable requests become visible through one active bit. Idle channels
            // are never scanned and never enter Advance().
            activePumpMask |= 1u << channel;
            return;
        }
        private void PumpActiveRequest(DmaRequest request, ref ulong byteBudget)
        {
            if (byteBudget == 0 || request == null)
                return;

            int channel = request.Channel;
            uint baseOffset = GetChannelBase(channel);
            uint chcr = RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2];
            if ((chcr & CHCR_START) == 0)
            {
                MarkRequestComplete(channel, 0);
                return;
            }

            if (request.ForceCompleteOnly)
            {
                MarkRequestComplete(channel, 0);
                return;
            }

            ChannelHandler handler = handlers[channel]
                ?? throw new InvalidOperationException($"IOP DMA{channel} has no handler registered -- call SetHandler({channel}, ...) first.");
            byte traceChannel = DmaTrace.CurrentChannel;
            DmaTrace.CurrentChannel = (byte)(DmaTrace.IopChannelBase | channel);
            handler(request, ref byteBudget);
            DmaTrace.CurrentChannel = traceChannel;
        }


        private void AtomicZeroFillToIop(int channel)
        {
            uint baseOffset = GetChannelBase(channel);
            uint madr = RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2];
            uint bcr = RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2];
            uint words = DecodeBcrWords(bcr);
            if (words == 0)
                return;

            uint writeBase = madr & 0x001FFFFFu;
            uint bytes = words * 4u;
            NativeHelpers.ZeroFillWrapped(NativeHelpers.IopRamPtr, 0x00200000u, writeBase, bytes);
            InvalidateIopRange(writeBase, bytes);

            RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2] = (madr + bytes) & 0x001FFFFFu;
            RetireBcrWords(baseOffset, words);
        }

        private bool PumpOtcClear(DmaRequest request, ref ulong byteBudget)
        {
            int channel = request.Channel;
            uint baseOffset = GetChannelBase(channel);

            uint otcChcr = RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2];
            if (otcChcr != 0x11000002u)
                return true;

            uint madr = RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2];
            ulong remainingWords = request.RemainingBytes >> 2;
            uint chunkWords = (uint)Math.Min(remainingWords, Math.Min(byteBudget >> 2, (ulong)uint.MaxValue));
            if (chunkWords == 0)
                return remainingWords == 0;

            for (uint i = 0; i < chunkWords; i++)
            {
                uint value = (remainingWords - i == 1) ? 0x00FFFFFFu : ((madr - 4u) & 0x001FFFFFu);
                RAM.IOP[(madr & 0x001FFFFFu) >> 2] = value;
                DmaTrace.NoteWord(RAM.IOP, madr & 0x001FFFFFu, 4, value);
                madr = (madr - 4u) & 0x001FFFFFu;
            }

            uint bytes = chunkWords * 4u;
            uint lowest = (madr + 4u) & 0x001FFFFFu;
            InvalidateIopRange(lowest, bytes);
            RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2] = madr;
            request.RemainingBytes -= bytes;
            WriteRemainingBcr(baseOffset, request.RemainingBytes);
            byteBudget -= bytes;
            return request.RemainingBytes == 0;
        }

        private static void WriteRemainingBcr(uint baseOffset, ulong remainingBytes)
        {
            uint index = (baseOffset + 0x4) >> 2;
            ulong remainingWords = (remainingBytes + 3ul) >> 2;
            if (remainingWords == 0)
            {
                RAM.IOP_HW_REGS[index] = 0;
                return;
            }

            // Canonical exact form for all normal device transfers. Internal pump
            // progress is held in DmaRequest.RemainingBytes, so larger values can
            // never stall even if the visible BCR needs a rounded representation.
            if (remainingWords <= 0xFFFFul)
            {
                RAM.IOP_HW_REGS[index] = (1u << 16) | (uint)remainingWords;
                return;
            }

            uint wordsPerBlock = 0xFFFFu;
            uint blocks = (uint)Math.Min(0xFFFFul, (remainingWords + wordsPerBlock - 1ul) / wordsPerBlock);
            RAM.IOP_HW_REGS[index] = (blocks << 16) | wordsPerBlock;
        }

        private static void RetireBcrWords(uint baseOffset, uint words)
        {
            uint bcr = RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2];
            uint blockWords = bcr & 0xFFFFu;
            uint blocks = (bcr >> 16) & 0xFFFFu;
            if (blockWords == 0 || blocks == 0)
            {
                RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2] = 0;
                return;
            }

            ulong total = (ulong)blockWords * blocks;
            total = total > words ? total - words : 0;
            if (total == 0)
            {
                RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2] = 0;
                return;
            }

            uint newBlocks = (uint)((total + blockWords - 1ul) / blockWords);
            RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2] = (newBlocks << 16) | blockWords;
        }


    }
}
