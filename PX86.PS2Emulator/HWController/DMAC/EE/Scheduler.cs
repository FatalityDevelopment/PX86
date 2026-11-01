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
        public bool HasPumpWork => pendingStartMask != 0 || activePumpMask != 0;

        public void Advance()
        {
            if (DmaGloballyDisabled)
                return;

            AdvancePendingStarts();

            uint runnableMask = activePumpMask;
            if (runnableMask == 0)
                return;

            // EE DMAC budget is shared by the DMAC, not duplicated per channel.
            // Keep the legacy pump rate: eeCycles * 8 bytes total, split across
            // currently pumping channels.
            // If a channel completes before spending its allocation, the leftover
            // carries forward into the next active channel in this advance.
            const ulong tickByteBudget = TICK_BANDWIDTH_BYTES;
            if (tickByteBudget == 0)
                return;
            lastEeDmaPumpBudgetBytes = tickByteBudget;

            int remainingChannels = System.Numerics.BitOperations.PopCount(runnableMask);
            ulong remainingBudget = tickByteBudget;

            while (runnableMask != 0)
            {
                int channel = System.Numerics.BitOperations.TrailingZeroCount(runnableMask);
                uint channelBit = 1u << channel;
                runnableMask &= ~channelBit;

                DmaRequest request = activeRequests[channel];
                if (request == null || request.CompletionScheduled)
                {
                    activePumpMask &= ~channelBit;
                    dmaByteCredit[channel] = 0;
                    remainingChannels--;
                    continue;
                }

                if (remainingChannels <= 0)
                    break;

                ulong localBudget = remainingBudget == 0
                    ? 0
                    : (remainingBudget + (ulong)remainingChannels - 1ul) / (ulong)remainingChannels;
                localBudget = RoundUpToBusWidth(localBudget);

                // Divide the remaining bus budget across the remaining live channels
                // at the moment each channel is serviced. If one finishes early, its
                // unused share naturally stays in remainingBudget for the rest of
                // this same DMA tick instead of being lost or banked for a later tick.
                ulong channelBudget = localBudget;
                ulong beforeTotal = channelBudget;
                PumpActiveRequest(request, ref channelBudget);

                ulong consumedThisCall = beforeTotal >= channelBudget ? beforeTotal - channelBudget : 0ul;
                if (consumedThisCall >= remainingBudget)
                    remainingBudget = 0;
                else
                    remainingBudget -= consumedThisCall;

                dmaByteCredit[channel] = 0;
                if (activeRequests[channel] != request || request.CompletionScheduled)
                {
                    activePumpMask &= ~channelBit;
                    dmaByteCredit[channel] = 0;
                }

                remainingChannels--;
            }
        }

        private static ulong RoundUpToBusWidth(ulong bytes)
        {
            if (bytes == 0)
                return 0;

            const ulong busWidthBytes = 16ul;
            return (bytes + (busWidthBytes - 1ul)) & ~(busWidthBytes - 1ul);
        }

        public static uint ReadEnable()
        {
            return instance?.enable ?? DMAC_ENABLE_RESET;
        }

        public static void WriteEnable(uint value)
        {
            if (instance == null)
                return;

            bool wasSuspended = (instance.enable & 0x10000u) != 0;
            instance.enable = value;
            RAM.HW_REGS[0xF520 >> 2] = value;
            NotifyControlChanged(wasSuspended);
        }

        public static void NotifyControlChanged(bool resume)
        {
            CheckInterrupt();
            if (!resume || instance == null || instance.DmaGloballyDisabled)
                return;

            for (int channel = 0; channel < 10; channel++)
            {
                DmaRequest request = instance.activeRequests[channel];
                if (request == null)
                    instance.TryStartNextRequest(channel);
                else if (!request.CompletionScheduled && instance.channelMode[channel] == ChannelMode.Atomic)
                {
                    Diagnostics.Vif1ResumeSource = 12; // DIAG
                    instance.ResumeChannel(channel);
                }
            }
        }

        public static void SetCompletionMode(int channel, bool scheduled, int delay = DEFAULT_COMPLETION_DELAY_TICKS)
        {
            if (instance == null)
                return;

            if ((uint)channel >= instance.scheduledCompletion.Length)
                return;

            instance.scheduledCompletion[channel] = scheduled;
            instance.completionDelay[channel] = delay > 0 ? delay : 0;
        }

        public static void FinishDMA(int channel)
        {
            if (instance == null)
                return;

            int delay = 0;
            // IPU's inline FIFO pump keeps its pre-deferral completion policy,
            // including when a state restores the experimental delayed settings.
            if (channel != 3 && channel != 4 &&
                (uint)channel < instance.scheduledCompletion.Length && instance.scheduledCompletion[channel])
                delay = instance.completionDelay[channel] > 0 ? instance.completionDelay[channel] : 0;

            instance.MarkRequestComplete(channel, delay);
        }

        public static void ScheduleCompleteStatic(int channel, int delay = DEFAULT_COMPLETION_DELAY_TICKS)
        {
            if (instance == null)
                return;

            instance.MarkRequestComplete(channel, delay > 0 ? delay : 0);
        }

        public static bool ShouldStallSif1(uint madr, uint qwc, uint chcr, int freeQwords)
        {
            if (instance == null || instance.stallDrain != STD_SIF1 || qwc == 0 || freeQwords <= 0)
                return false;

            uint mode = (chcr >> 2) & 0x3u;
            uint tagId = (chcr >> 28) & 0x7u;
            if (mode != DMA_MODE_NORMAL && tagId != 4u) 
                return false;

            uint writeQwc = qwc < (uint)freeQwords ? qwc : (uint)freeQwords;
            ulong end = (ulong)madr + ((ulong)writeQwc << 4);
            return end > RAM.HW_REGS[0xE060 >> 2];
        }

        private static bool ShouldStallRefsDrain(int drain, uint madr, uint qwc, uint tagId)
        {
            if (instance == null || instance.stallDrain != drain || tagId != 4u || qwc == 0)
                return false;

            ulong end = (ulong)madr + ((ulong)qwc << 4);
            return end > RAM.HW_REGS[0xE060 >> 2];
        }

        private static bool ShouldStallVif1Refs(uint madr, uint qwc, uint tagId)
        {
            return ShouldStallRefsDrain(STD_VIF1, madr, qwc, tagId);
        }

        private static bool ShouldStallGifRefs(uint madr, uint qwc, uint tagId)
        {
            return ShouldStallRefsDrain(STD_GIF, madr, qwc, tagId);
        }

        public static void FireStallInterrupt()
        {
            RAM.HW_REGS[0xE010 >> 2] |= DMAC_STAT_SIS;
            CheckInterrupt();
        }

        public static void NotifyStallSourceProgress()
        {
            Dmac d = instance;
            if (d == null)
                return;

            int channel = d.stallDrain switch
            {
                STD_VIF1 => 1,
                STD_GIF => 2,
                STD_SIF1 => 6,
                _ => -1,
            };

            if ((uint)channel >= d.activeRequests.Length)
                return;

            DmaRequest request = d.activeRequests[channel];
            if (request == null || request.CompletionScheduled)
                return;

            uint chcr = RAM.HW_REGS[(GetChannelBase(channel) + CHCR) >> 2];
            if ((chcr & CHCR_START) == 0)
                return;

            Diagnostics.Vif1ResumeSource = 13; // DIAG
            d.ResumeChannel(channel);
        }

        private static bool IsStallSourceFromIpu()
        {
            return instance != null && instance.stallControl == STS_FROM_IPU;
        }

        private static void UpdateStadrIfFromIpuStall()
        {
            if (!IsStallSourceFromIpu())
                return;

            RAM.HW_REGS[0xE060 >> 2] = RAM.HW_REGS[(DMA3_BASE + MADR) >> 2];
            NotifyStallSourceProgress();
        }

        public static void WriteStat(uint value)
        {
            WriteStat(value, 0);
        }

        public static void WriteStat(uint value, uint pc)
        {
            uint stat = RAM.HW_REGS[0xE010 >> 2];

            uint clearFlags = value & 0x0000FFFFu;
            uint toggleMask = value & 0xFFFF0000u;

            stat &= ~clearFlags;
            stat ^= toggleMask;

            RAM.HW_REGS[0xE010 >> 2] = stat;
            CheckInterrupt();
        }


        public static void CancelChannelOnSoftwareClear(int channel)
        {
            instance?.CancelChannel(channel, "CHCR.STR clear");
        }

        // Channel 2's payload is all in the PATH3 queue and D2 is waiting for the GIF
        // to take it before it ends.
        private bool gifDrainWait;

        private void CancelChannel(int channel, string reason)
        {
            if (channel == 2)
                gifDrainWait = false;
            if ((uint)channel >= activeRequests.Length)
                return;

            atomicResumeScheduled[channel] = false;
            activePumpMask &= ~(1u << channel);
            DmaRequest active = activeRequests[channel];
            if (active != null)
            {
                //ConsoleOutput.PrintLine(ConsoleColor.DarkYellow, $"EE DMA{channel} canceled by {reason} seq={active.Sequence}");
                activeRequests[channel] = null;
                ReturnRequest(active);
                dmaActive[channel] = false;
                dmaByteCredit[channel] = 0;
            }

            int queuedCount = pending[channel].Count;
            while (pending[channel].Count != 0)
                ReturnRequest(pending[channel].Dequeue());

            if (active != null || queuedCount != 0)
            {
                pendingStartMask &= ~(1u << channel);

                uint baseOffset = GetChannelBase(channel);
                RAM.HW_REGS[(baseOffset + CHCR) >> 2] &= ~CHCR_START;
            }
        }

        public static void TriggerDMA(int channel)
        {
            instance?.QueueDMA(channel);
        }


        public static ulong MaxVifGifAllAtOnceTransferBytes => instance?.maxVifGifAllAtOnceTransferBytes ?? 0ul;

        public static ulong VifGifOverBudgetTransferCount => instance?.vifGifOverBudgetTransferCount ?? 0ul;

        public static ulong VifGifOd1TransferCount => instance?.vifGifOd1TransferCount ?? 0ul;

        public static ulong VifGifOd2TransferCount => instance?.vifGifOd2TransferCount ?? 0ul;

        public static string VifGifAllAtOnceTitleText => (instance?.maxVifGifAllAtOnceTransferBytes ?? 0ul).ToString("N0", CultureInfo.InvariantCulture);

        public static string VifGifOverBudgetTitleText => (instance?.vifGifOverBudgetTransferCount ?? 0ul).ToString("N0", CultureInfo.InvariantCulture);

        public static string VifGifOd1TitleText => (instance?.vifGifOd1TransferCount ?? 0ul).ToString("N0", CultureInfo.InvariantCulture);

        public static string VifGifOd2TitleText => (instance?.vifGifOd2TransferCount ?? 0ul).ToString("N0", CultureInfo.InvariantCulture);

        private void RecordVifGifAllAtOnceTransferBytes(ulong bytes)
        {
            if (bytes > maxVifGifAllAtOnceTransferBytes)
                maxVifGifAllAtOnceTransferBytes = bytes;

            // Diagnostic only: VIF/GIF are intentionally all-at-once right now.
            // OD1 counts transfers that are at or above the full EE DMAC pump
            // budget.  OD2 counts transfers that are below the full budget but
            // at or above the divided per-pumpable-channel budget.
            // Keep the diagnostic threshold stable.  lastEeDmaPumpBudgetBytes can be
            // 8/16 bytes when edge-wake paths call Advance(1/2), which made OD1
            // explode even though the real steady EE pump budget being evaluated is
            // 2048 cycles * 8 bytes = 16 KiB.
            const ulong totalBudget = DiagnosticEeDmaPumpBudgetBytes;
            int pumpableCount = CountConfiguredPumpableDmaChannelsForBudget();
            ulong dividedBudget = totalBudget / (ulong)pumpableCount;
            if (dividedBudget == 0)
                dividedBudget = 1ul;

            if (bytes >= totalBudget)
            {
                vifGifOd1TransferCount++;
                vifGifOverBudgetTransferCount++;
            }
            else if (bytes >= dividedBudget)
            {
                vifGifOd2TransferCount++;
                vifGifOverBudgetTransferCount++;
            }
        }

        private int CountConfiguredPumpableDmaChannelsForBudget()
        {
            // Diagnostic divisor for OD2: count the EE DMA channels that remain on
            // the pump scheme while VIF0/VIF1/GIF are intentionally all-at-once.
            // This must not depend on which channels happen to be active during the
            // same tick, or the threshold jumps around and the title counter lies.
            int count = 0;
            for (int channel = 0; channel < activeRequests.Length; channel++)
            {
                if (channel == 0 || channel == 1 || channel == 2)
                    continue;

                count++;
            }

            return count <= 0 ? 1 : count;
        }

        private void QueueDMA(int channel)
        {
            uint baseOffset = GetChannelBase(channel);

            uint chcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];
            if ((chcr & CHCR_START) == 0)
                return;

            DmaRequest req = RentRequest();
            req.Sequence = ++nextSequence;
            req.Channel = channel;

            req.Chcr = chcr;
            req.Madr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
            req.Qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
            req.Tadr = RAM.HW_REGS[(baseOffset + TADR) >> 2];
            req.Sadr = RAM.HW_REGS[(baseOffset + SADR) >> 2];


            // The EE DMAC does not have a per-channel command FIFO.  Each channel
            // has one visible register set (CHCR/MADR/QWC/TADR/SADR), and a STR
            // write while the channel is already active is not a second independent
            // DMA packet to execute later.  Queueing those writes is what made VIF1
            // later walk stale CPU code addresses such as TADR=0x80002290.
            //
            // An already-armed channel must finish or be explicitly cancelled.
            if (activeRequests[channel] != null || pending[channel].Count != 0)
            {
                ReturnRequest(req);
                return;
            }

            // Apply the start-time underflow once, to the live channel. Software
            // may still replace QWC while a suspended start is waiting to run.
            if (IsNormalModeZeroQwcStart(req.Chcr, req.Qwc))
                RAM.HW_REGS[(baseOffset + QWC) >> 2] = req.Qwc = 0x10000u;

            terminalResumeRetired[channel] = false;

            pending[channel].Enqueue(req);
            TryStartNextRequest(channel);
            //ConsoleOutput.PrintLine(ConsoleColor.Yellow,
            //    $"EE DMA{channel} queued seq={req.Sequence}: MADR=0x{req.Madr:X8}, QWC={req.Qwc}, S_ADDR=0x{req.Sadr:X8}, CHCR=0x{req.Chcr:X8} pending={pending[channel].Count}");
        }

        private void StartNextRequestAfterCompletion(int channel)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            if (pending[channel].Count == 0)
                return;

            // Completion is visible now: CHCR.STR is clear and D_STAT/INTC have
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
                int channel = System.Numerics.BitOperations.TrailingZeroCount(mask);
                mask &= ~(1u << channel);
                TryStartNextRequest(channel);
            }
        }

        private void TryStartNextRequest(int channel)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            if (DmaGloballyDisabled || activeRequests[channel] != null || pending[channel].Count == 0)
                return;

            DmaRequest next = pending[channel].Dequeue();
            activeRequests[channel] = next;
            StartRequest(next);
        }
        private void StartRequest(DmaRequest request)
        {
            int channel = request.Channel;
            uint baseOffset = GetChannelBase(channel);
            // A queued start owns a wakeup, not a second register bank. Capture
            // live registers now; replaying the queued snapshot can write to an
            // old destination after software reprograms a suspended channel.
            uint chcr = request.Chcr = RAM.HW_REGS[(baseOffset + CHCR) >> 2];
            uint madr = request.Madr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
            uint qwc = request.Qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
            uint sadr = request.Sadr = RAM.HW_REGS[(baseOffset + SADR) >> 2];
            uint tadr = request.Tadr = RAM.HW_REGS[(baseOffset + TADR) >> 2];

            if ((chcr & CHCR_START) == 0)
            {
                activeRequests[channel] = null;
                ReturnRequest(request);
                StartNextRequestAfterCompletion(channel);
                return;
            }


            request.Started = true;
            dmaActive[channel] = true;
            terminalResumeRetired[channel] = false;

            if (request.ForceCompleteOnly)
            {
                MarkRequestComplete(channel, 0);
                return;
            }

            if (channelMode[channel] == ChannelMode.Pumped)
            {
                activePumpMask |= 1u << channel;
                return; // Advance()'s pump loop takes it from here.
            }

            ChannelHandler startHandler = handlers[channel]
                ?? throw new InvalidOperationException($"EE DMA{channel} has no handler registered -- call SetHandler({channel}, ...) first.");
            ulong startBudget = ulong.MaxValue;
            try
            {
                if (startHandler(request, ref startBudget))
                    CompleteDMA(channel);
            }
            catch (DmaBusErrorException)
            {
                AbortBusError(channel);
            }
            // No implicit retry here: whether/how an incomplete Atomic channel gets
            // resumed is entirely up to that channel's own handler (e.g. ch2 self-
            // schedules only while PATH3 can accept more; ch3/4 self-schedule via
            // their IPU FIFO-backpressure delay; ch0/1/5/6 never self-schedule at
            // all, matching the old per-channel dispatcher exactly -- there is no
            // generic "every non-edge channel gets a blind 1-tick retry" rule.
        }

        private void PumpActiveRequest(DmaRequest request, ref ulong byteBudget)
        {
            if (byteBudget == 0 || request == null)
                return;

            int channel = request.Channel;

            if ((request.Chcr & CHCR_START) == 0)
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
                ?? throw new InvalidOperationException($"EE DMA{channel} has no handler registered -- call SetHandler({channel}, ...) first.");
            byte traceChannel = DmaTrace.CurrentChannel;
            DmaTrace.CurrentChannel = (byte)channel;
            try
            {
                if (handler(request, ref byteBudget))
                    FinishDMA(channel);
            }
            catch (DmaBusErrorException)
            {
                AbortBusError(channel);
            }
            DmaTrace.CurrentChannel = traceChannel;
        }


    }
}
