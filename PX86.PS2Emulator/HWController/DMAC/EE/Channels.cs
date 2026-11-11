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
        private void RegisterDefaultChannelHandlers()
        {
            // Every channel registers one handler in one shape via SetHandler and
            // defaults to Atomic (see the ChannelMode/ChannelHandler doc above) --
            // flip any channel's mode independently with SetChannelMode, no handler
            // changes required either way.
            SetHandler(0, (DmaRequest request, ref ulong byteBudget) =>
            {
                request.HandlerExecuting = true;
                try
                {
                    uint baseOffset = GetChannelBase(0);
                    bool complete = RunVifDma(0,
                        RAM.HW_REGS[(baseOffset + MADR) >> 2],
                        RAM.HW_REGS[(baseOffset + QWC) >> 2],
                        RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                        RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                    return complete && !hw.vif.IsDmaCompletionPending(0);
                }
                finally
                {
                    request.HandlerExecuting = false;
                }
            });
            SetChannelMode(0, ChannelMode.Atomic);

            SetHandler(1, (DmaRequest request, ref ulong byteBudget) =>
            {
                // GIF can wake VIF synchronously while MSKPATH3/DIRECT is decoded.
                // The current walk owns the cursor until its accepted count is committed.
                request.HandlerExecuting = true;
                try
                {
                    uint baseOffset = GetChannelBase(1);
                    ulong beforeDirect = hw.vif.Vif1DirectQwordCount;
                    bool complete;
                    // The emitted walk handed a tag back: the MFIFO tag loop goes on from it.
                    if (Native->WalkHandover == 1)
                    {
                        Native->WalkHandover = 0;
                        complete = Vif1MfifoTagLoop(request, Native->HandoverTagAddr, Native->HandoverChcr);
                    }
                    else if (Native->WalkHandover == 2)
                    {
                        Native->WalkHandover = 0;
                        complete = VifSourceChainTagLoop(1, request, Native->HandoverTagAddr, Native->HandoverChcr);
                    }
                    else
                        complete = RunVifDma(1,
                            RAM.HW_REGS[(baseOffset + MADR) >> 2],
                            RAM.HW_REGS[(baseOffset + QWC) >> 2],
                            RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                            RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                    ulong directBytes = (hw.vif.Vif1DirectQwordCount - beforeDirect) * 16ul;
                    RecordVifGifAllAtOnceTransferBytes(directBytes);
                    return complete && !hw.vif.IsDmaCompletionPending(1);
                }
                finally
                {
                    request.HandlerExecuting = false;
                }
            });
            SetChannelMode(1, ChannelMode.Atomic);

            // GIF/PATH3 (ch2): full enqueue, self-scheduled retirement while masked.
            SetHandler(2, (DmaRequest request, ref ulong byteBudget) =>
            {
                // A transfer whose whole payload is already queued is waiting for the GIF
                // to take it: STR stays set until then, as on the hardware, where D2 does
                // not end while PATH3 still holds its data. The GIF wakes this when PATH3
                // drains (Gif.WakeDmacWhenPath3Drained).
                if (gifDrainWait)
                {
                    if (hw.gif.Path3Queued)
                        return false;
                    gifDrainWait = false;
                    return true;
                }

                uint baseOffset = GetChannelBase(2);
                // PATH3 competes with VU1's PATH1 output: bring VU1 level first so an
                // XGKICK that already happened in guest time is queued before this DMA.
                PX86.PS2Emulator.HWController.Vif.SyncVu1ToEe();

                ulong before = qwordsToDeviceCount[2];
                bool complete = RunGifDma(
                    RAM.HW_REGS[(baseOffset + MADR) >> 2],
                    RAM.HW_REGS[(baseOffset + QWC) >> 2],
                    RAM.HW_REGS[(baseOffset + CHCR) >> 2],
                    RAM.HW_REGS[(baseOffset + TADR) >> 2]);
                ulong deltaQwords = qwordsToDeviceCount[2] - before;
                RecordVifGifAllAtOnceTransferBytes(deltaQwords * 16ul);

                // Accepted into the software PATH3 queue is not taken by the GIF. Ending
                // D2 here told the game its frame was drawn while the draw still sat
                // queued behind a masked/busy PATH3, and it flipped to a buffer the draw
                // had not reached -- every-other-frame trash.
                if (complete && hw.gif.Path3Queued)
                {
                    gifDrainWait = true;
                    hw.gif.WakeDmacWhenPath3Drained();
                    return false;
                }

                // Matches the old dispatcher's channel-2 case exactly: only self-
                // schedule a retry while GIF can actually accept more PATH3 data.
                // If masked, do nothing here -- ResumeGifPath3() is the real
                // external unmask wake that resumes it later.
                if (!complete && hw.gif.CanAcceptPath3Dma)
                    ScheduleAtomicResume(2);
                return complete;
            });
            SetChannelMode(2, ChannelMode.Atomic);

            // fromIPU (ch3): atomic payload; IPU-owned wake/resume only on real FIFO backpressure.
            //
            // HandlerExecuting is not optional here. The drain loop refills the output FIFO by
            // running the decoder in-line, and every decoder push fires the output-FIFO edge
            // hook -> KickIpuFrom -> PumpIpu. While the pump is already running that only
            // raises a want flag, but a push from a decode started OUTSIDE the pump (an IPU
            // command write) would land back in ResumeChannel(3) while this handler
            // still holds the transfer's MADR/QWC in locals it has not written back, so the
            // nested run restarts from the ORIGINAL registers: it re-writes qwords the outer
            // run already placed, and the outer run's final writeback then rewinds MADR/QWC
            // over the nested run's progress. The channel walks past the buffer the game sized
            // and scribbles on whatever follows it. The VIF channels above already carry this
            // guard for the same reason; ch3/ch4 never got it.
            SetHandler(3, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint beforeMadr = RAM.HW_REGS[(DMA3_BASE + MADR) >> 2];
                uint beforeQwc = RAM.HW_REGS[(DMA3_BASE + QWC) >> 2];
                request.HandlerExecuting = true;
                bool complete;
                try
                {
                    complete = RunAtomicIpuFrom(request);
                }
                finally
                {
                    request.HandlerExecuting = false;
                }
                if (!complete && activeRequests[3] == request)
                {
                    // Moved something: the core may already have refilled the FIFO behind
                    // it, so let the pump run this channel again right now. Moved nothing:
                    // park, the core's next output push wakes it (fallback re-poll only).
                    if (RAM.HW_REGS[(DMA3_BASE + MADR) >> 2] != beforeMadr || RAM.HW_REGS[(DMA3_BASE + QWC) >> 2] != beforeQwc)
                    {
                        ipuPumpWant3 = true;
                        PumpIpu();
                    }
                    else
                        ScheduleIpuFromResume(IpuFromDrainDelay);
                }
                return complete;
            });
            SetChannelMode(3, ChannelMode.Atomic);

            // toIPU (ch4): atomic normal/source-chain transaction; no shared DMAC budget.
            // Same in-line re-entry exposure as ch3, and worse in source-chain mode: a nested
            // entry mid tag-walk re-reads the tag at TADR and re-delivers a payload the outer
            // walk is still accounting for.
            SetHandler(4, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint mode = (RAM.HW_REGS[(GetChannelBase(4) + CHCR) >> 2] >> 2) & 0x3u;
                uint beforeMadr = RAM.HW_REGS[(DMA4_BASE + MADR) >> 2];
                uint beforeQwc = RAM.HW_REGS[(DMA4_BASE + QWC) >> 2];
                uint beforeTadr = RAM.HW_REGS[(DMA4_BASE + TADR) >> 2];
                request.HandlerExecuting = true;
                bool complete;
                try
                {
                    complete = RunAtomicIpuTo(request, mode);
                }
                finally
                {
                    request.HandlerExecuting = false;
                }
                if (!complete && activeRequests[4] == request)
                {
                    if (RAM.HW_REGS[(DMA4_BASE + MADR) >> 2] != beforeMadr || RAM.HW_REGS[(DMA4_BASE + QWC) >> 2] != beforeQwc || RAM.HW_REGS[(DMA4_BASE + TADR) >> 2] != beforeTadr)
                    {
                        ipuPumpWant4 = true;
                        PumpIpu();
                    }
                    else
                        ScheduleIpuToResume(IpuFromDrainDelay);
                }
                return complete;
            });
            SetChannelMode(4, ChannelMode.Atomic);

            // SIF0 (ch5): IOP -> EE. END/EOT owns completion -- Sif calls back into
            // CompleteDMA/MarkRequestComplete itself; this handler never self-
            // schedules a retry (StartEe() re-arms handshake state on every call,
            // so it must only ever run once per kick).
            SetHandler(5, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = GetChannelBase(5);
                if (request.DeviceArmed)
                {
                    Sif.instance.Sif0.ResumeEe();
                    return false;
                }
                request.DeviceArmed = true;
                Sif.instance.Sif0.StartEe(
                    RAM.HW_REGS[(baseOffset + MADR) >> 2],
                    RAM.HW_REGS[(baseOffset + QWC) >> 2],
                    RAM.HW_REGS[(baseOffset + CHCR) >> 2]);
                return false;
            });
            SetChannelMode(5, ChannelMode.Atomic);

            // SIF1 (ch6): EE -> IOP. Same ownership model as SIF0.
            SetHandler(6, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = GetChannelBase(6);
                if (request.DeviceArmed)
                {
                    Sif.instance.Sif1.ResumeEe();
                    return false;
                }
                request.DeviceArmed = true;
                Sif.instance.Sif1.StartEe(
                    RAM.HW_REGS[(baseOffset + MADR) >> 2],
                    RAM.HW_REGS[(baseOffset + QWC) >> 2],
                    RAM.HW_REGS[(baseOffset + CHCR) >> 2]);
                return false;
            });
            SetChannelMode(6, ChannelMode.Atomic);

            // SIF2 (ch7): previously Pumped, now Atomic -- an unlimited byteBudget
            // means PumpEe normally finishes in one call, but if it ever can't, a
            // plain 1-tick self-retry is needed since there's no old atomic-mode
            // precedent for this channel to match.
            SetHandler(7, (DmaRequest request, ref ulong byteBudget) =>
            {
                if (!request.DeviceArmed)
                {
                    request.DeviceArmed = true;
                    Sif.instance.Sif2.StartEe(
                        RAM.HW_REGS[(DMA7_BASE + MADR) >> 2],
                        RAM.HW_REGS[(DMA7_BASE + QWC) >> 2],
                        RAM.HW_REGS[(DMA7_BASE + CHCR) >> 2]);
                }
                bool complete = Sif.instance.Sif2.PumpEe(ref byteBudget);
                if (!complete)
                    ScheduleAtomicResume(7);
                return complete;
            });
            SetChannelMode(7, ChannelMode.Atomic);

            // SPR channels are fully atomic: Spr owns the complete normal/interleave/
            // chain walk and returns only after the logical DMA transaction terminates.
            SetHandler(8, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = DMA8_BASE;
                return hw.spr.DmaFromSpr(
                    RAM.HW_REGS[(baseOffset + MADR) >> 2],
                    RAM.HW_REGS[(baseOffset + QWC) >> 2],
                    RAM.HW_REGS[(baseOffset + SADR) >> 2],
                    RAM.HW_REGS[(baseOffset + CHCR) >> 2]);
            });
            SetChannelMode(8, ChannelMode.Atomic);

            SetHandler(9, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = DMA9_BASE;
                return hw.spr.DmaToSpr(
                    RAM.HW_REGS[(baseOffset + MADR) >> 2],
                    RAM.HW_REGS[(baseOffset + QWC) >> 2],
                    RAM.HW_REGS[(baseOffset + SADR) >> 2],
                    RAM.HW_REGS[(baseOffset + CHCR) >> 2]);
            });
            SetChannelMode(9, ChannelMode.Atomic);
        }

    }
}
