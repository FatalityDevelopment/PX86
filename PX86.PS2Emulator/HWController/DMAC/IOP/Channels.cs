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
        private void RegisterDefaultChannelHandlers()
        {
            // Every channel registers one handler in one shape via SetHandler and
            // defaults to Atomic (see the ChannelMode/ChannelHandler doc above) --
            // flip any channel's mode independently with SetChannelMode, no handler
            // changes required either way.

            // MDEC_IN (ch0): not device-emulated, completes instantly.
            SetHandler(0, (DmaRequest request, ref ulong byteBudget) => ScheduleComplete(0, -1));
            SetChannelMode(0, ChannelMode.Atomic);

            // MDEC_OUT (ch1): zero-fills the destination, completes instantly.
            SetHandler(1, (DmaRequest request, ref ulong byteBudget) =>
            {
                AtomicZeroFillToIop(1);
                ScheduleComplete(1, -1);
            });
            SetChannelMode(1, ChannelMode.Atomic);

            // GPU (ch2): not device-emulated, completes instantly.
            SetHandler(2, (DmaRequest request, ref ulong byteBudget) => ScheduleComplete(2, -1));
            SetChannelMode(2, ChannelMode.Atomic);

            // CDVD -> IOP RAM (ch3): gated on sector data availability.
            SetHandler(3, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = GetChannelBase(3);
                if (!request.DeviceArmed)
                {
                    request.DeviceArmed = true;
                    StartCdvdToIop(
                        RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2],
                        RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2]);
                }
                if (!Cdvd.HasNDataOutStatic())
                    return;
                ContinueCdvdToIop();
                byteBudget = byteBudget > 2048ul ? byteBudget - 2048ul : 0ul;
            });
            SetChannelMode(3, ChannelMode.Atomic);

            // SPU1 / SPU2 core0 (ch4): device owns completion.
            SetHandler(4, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = GetChannelBase(4);
                hw.spu2.Dma4(
                    RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2]);
            });
            SetChannelMode(4, ChannelMode.Atomic);

            // PIO (ch5): no backend, completes instantly.
            SetHandler(5, (DmaRequest request, ref ulong byteBudget) =>
            {
                byteBudget = byteBudget > 4ul ? byteBudget - 4ul : 0ul;
                MarkRequestComplete(request.Channel, 0);
            });
            SetChannelMode(5, ChannelMode.Atomic);

            // OTC (ch6): scratchpad tag-clear.
            SetHandler(6, (DmaRequest request, ref ulong byteBudget) =>
            {
                if (PumpOtcClear(request, ref byteBudget))
                    MarkRequestComplete(request.Channel, 0);
            });
            SetChannelMode(6, ChannelMode.Atomic);

            // SPU2 core1 (ch7): device owns completion.
            SetHandler(7, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = GetChannelBase(7);
                hw.spu2.Dma7(
                    RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2]);
            });
            SetChannelMode(7, ChannelMode.Atomic);

            // DEV9 (ch8): byte-chunk transfer.
            SetHandler(8, (DmaRequest request, ref ulong byteBudget) =>
            {
                int channel = request.Channel;
                uint baseOffset = GetChannelBase(channel);
                uint chcr = RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2];
                uint madr = RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2];
                uint chunk = (uint)Math.Min(request.RemainingBytes, Math.Min(byteBudget, (ulong)uint.MaxValue));
                if (chunk == 0)
                {
                    if (request.RemainingBytes == 0)
                        MarkRequestComplete(channel, 0);
                    return;
                }

                bool finalChunk = request.RemainingBytes == chunk;
                uint copied = Dev9.PumpDma8ChunkStatic(madr, chunk, chcr, finalChunk);
                if (copied == 0)
                    return;

                request.RemainingBytes -= copied;
                byteBudget -= copied;
                RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2] = madr + copied;
                WriteRemainingBcr(baseOffset, request.RemainingBytes);

                if (request.RemainingBytes == 0)
                    MarkRequestComplete(channel, 0);
            });
            SetChannelMode(8, ChannelMode.Atomic);

            // SIF0 IOP side (ch9): END/EOT owns completion (see UsesEdgeTriggeredWake
            // -- StartIop() re-arms handshake state on every call).
            SetHandler(9, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = GetChannelBase(9);
                request.DeviceArmed = true;
                Sif.instance.Sif0.StartIop(
                    RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2]);
            });
            SetChannelMode(9, ChannelMode.Atomic);

            // SIF1 IOP side (ch10): same ownership model as SIF0.
            SetHandler(10, (DmaRequest request, ref ulong byteBudget) =>
            {
                uint baseOffset = GetChannelBase(10);
                request.DeviceArmed = true;
                Sif.instance.Sif1.StartIop(
                    RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x4) >> 2],
                    RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2]);
            });
            SetChannelMode(10, ChannelMode.Atomic);

            // SIO2_IN (ch11) / SIO2_OUT (ch12): byte-chunk transfer.
            SetHandler(11, (DmaRequest request, ref ulong byteBudget) => PumpSio2Chunk(request, isChannel11: true, ref byteBudget));
            SetChannelMode(11, ChannelMode.Atomic);
            SetHandler(12, (DmaRequest request, ref ulong byteBudget) => PumpSio2Chunk(request, isChannel11: false, ref byteBudget));
            SetChannelMode(12, ChannelMode.Atomic);
        }

        private void PumpSio2Chunk(DmaRequest request, bool isChannel11, ref ulong byteBudget)
        {
            int channel = request.Channel;
            uint baseOffset = GetChannelBase(channel);
            uint chcr = RAM.IOP_HW_REGS[(baseOffset + 0x8) >> 2];
            uint madr = RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2];
            uint chunk = (uint)Math.Min(request.RemainingBytes, Math.Min(byteBudget, (ulong)uint.MaxValue));
            if (chunk == 0)
            {
                if (request.RemainingBytes == 0)
                    MarkRequestComplete(channel, -1);
                return;
            }

            bool finalChunk = request.RemainingBytes == chunk;
            bool accepted = isChannel11
                ? hw.sio2.PumpDma11Chunk(madr, request.Bcr, chcr, chunk, finalChunk)
                : hw.sio2.PumpDma12Chunk(madr, request.Bcr, chcr, chunk, finalChunk);
            if (!accepted)
            {
                MarkRequestComplete(channel, -1);
                return;
            }

            request.RemainingBytes -= chunk;
            byteBudget -= chunk;
            RAM.IOP_HW_REGS[(baseOffset + 0x0) >> 2] = madr + chunk;
            WriteRemainingBcr(baseOffset, request.RemainingBytes);

            if (request.RemainingBytes == 0)
                MarkRequestComplete(channel, -1);
        }

        public void Tick()
        {
            Advance();
        }

        // Every channel is scheduled one of two ways: Atomic (runs once per kick and
        // self-manages its own completion -- MDEC/GPU/SPU2/SIF all complete or hand
        // off completion ownership themselves, none of them need a generic "am I
        // done" wrapper) or Pumped (bounded per-SystemAdvance progress against the
        // shared IOP DMA byte budget) or Pumped (spread across ticks sharing that
        // budget in Advance()). This is a per-channel FLAG, not a hardcoded
        // classification -- SetChannelMode lets any channel be reassigned freely at
        // runtime. Every channel registers exactly ONE handler via SetHandler, in
        // ONE shape; ChannelMode alone decides how the DMAC calls it. There is no
        // separate "Atomic handler" vs "Pumped handler" to write or convert between
        // -- a handler never needs to know or care which mode it's running under,
        // and flipping a channel's mode never touches its handler. The handler
        // self-completes via ScheduleComplete/MarkRequestComplete exactly as it
        // always did (there's no bool-return completion protocol on the IOP side);
        // byteBudget is however many bytes this call may move -- the real shared
        // per-tick allocation when Pumped, or an effectively unbounded amount when
        // Atomic, mirroring the EE side.
        internal enum ChannelMode : byte { Atomic, Pumped }
        internal delegate void ChannelHandler(DmaRequest request, ref ulong byteBudget);

        private readonly ChannelMode[] channelMode = new ChannelMode[13];
        private readonly ChannelHandler[] handlers = new ChannelHandler[13];
        private readonly bool[] atomicResumeScheduled = new bool[13];

        public void SetChannelMode(int channel, ChannelMode mode) => channelMode[channel] = mode;
        internal void SetHandler(int channel, ChannelHandler handler) => handlers[channel] = handler;

        // fromIOP-side SIF0 (9) / SIF1 (10) are a deliberate exception: Sif0/Sif1.
        // StartIop() unconditionally re-arms handshake state (iopBusy=true,
        // iopEnd=false) on every call because it's written to run exactly once per
        // kick, with Sif's own code calling MarkRequestComplete directly when the
        // handshake finishes -- calling it again mid-transfer would reset progress,
        // not check it. Every other channel's handler recomputes everything fresh
        // from live register/request state each call (or, like MDEC/GPU, always
        // completes synchronously on the first call), so a generic one-tick retry
        // is exactly equivalent to real hardware continuing to move bytes.
        //
        // SPU2 core0 (4) / core1 (7) are the same exception, for the same reason:
        // Dma4/Dma7 arm an AutoDMA transfer (BeginSpuDma + StartAdmaTransfer) and
        // then wait for SPU2 itself to call back via ScheduleDmaComplete once the
        // buffer has fully drained into MEMIN at audio-consumption pace (see
        // SPU2.cs TryCompleteAdmaDma). Re-calling Dma4/Dma7 before that happens
        // re-arms StartAdmaTransfer from scratch, wiping out whatever had already
        // drained -- this reproduced the exact "each re-arm resets the FIFO
        // cursors, playback never advances" livelock SPU2.cs's RunSpuDma comment
        // already documents, but from the DMAC resume side: BeginSpuDma fires
        // every tick, EndSpuDma never fires, and the IOP driver spins forever on
        // a STATX busy bit that can never clear (observed as a "rmreset" boot
        // hang -- ~205k unbroken BeginSpuDma prints, zero EndSpuDma, once ADMA
        // engaged).
        private static bool UsesEdgeTriggeredWake(int channel) => channel == 4 || channel == 7 || channel == 9 || channel == 10;

        // Runs a channel's handler with an effectively unbounded Atomic budget and,
        // if it didn't complete (request.CompletionScheduled still false -- a
        // genuine async wait, e.g. CDVD's HasNDataOut gate), self-reschedules a
        // retry on the next tick instead of waiting for Advance()'s pump sweep to
        // come back around to it. IOP handlers have no bool-return completion
        // protocol, so this closes over the request directly rather than checking
        // a return value.
        private void RunChannelAtomic(int channel, DmaRequest request)
        {
            ChannelHandler handler = handlers[channel];
            if (handler == null)
                return;

            ulong sequence = request.Sequence;
            ulong budget = ulong.MaxValue;
            byte traceChannel = DmaTrace.CurrentChannel;
            DmaTrace.CurrentChannel = (byte)(DmaTrace.IopChannelBase | channel);
            handler(request, ref budget);
            DmaTrace.CurrentChannel = traceChannel;
            if (activeRequests[channel] == request && request.Sequence == sequence &&
                !request.CompletionScheduled && !UsesEdgeTriggeredWake(channel))
                ScheduleAtomicResume(channel, request);
        }

        private void ScheduleAtomicResume(int channel, DmaRequest request)
        {
            if (atomicResumeScheduled[channel])
                return;
            atomicResumeScheduled[channel] = true;
            // (sequence, channel) as the event state through a delegate built once --
            // the sequence is unique per request -- instead of a closure per retry.
            hw.ScheduleEvent(1u, atomicResumeEvent, (request.Sequence << 4) | (uint)channel);
        }

        private readonly Action<ulong> atomicResumeEvent;

        private void AtomicResumeEvent(ulong state)
        {
            int channel = (int)(state & 0xFu);
            DmaRequest request = activeRequests[channel];
            if (request == null || request.Sequence != state >> 4 || request.CompletionScheduled)
                return;
            atomicResumeScheduled[channel] = false;
            RunChannelAtomic(channel, request);
        }

        public bool HasPumpWork => pendingStartMask != 0 || activePumpMask != 0;

        public void Advance()
        {
            AdvancePendingStarts();

            uint runnableMask = activePumpMask;
            if (runnableMask == 0)
                return;

            // CDVD consumes no bus bandwidth until a sector is actually ready. Keep
            // the request armed, but exclude it from this tick's budget split.
            if ((runnableMask & (1u << 3)) != 0 && !Cdvd.HasNDataOutStatic())
                runnableMask &= ~(1u << 3);

            if (runnableMask == 0)
                return;

            ulong remainingBudget = TICK_BANDWIDTH_BYTES;
            int remainingChannels = BitOperations.PopCount(runnableMask);

            while (runnableMask != 0)
            {
                int channel = BitOperations.TrailingZeroCount(runnableMask);
                uint channelBit = 1u << channel;
                runnableMask &= ~channelBit;

                DmaRequest request = activeRequests[channel];
                if (request == null || request.CompletionScheduled)
                {
                    activePumpMask &= ~channelBit;
                    remainingChannels--;
                    continue;
                }

                if (remainingChannels <= 0)
                    break;

                ulong localBudget = remainingBudget == 0
                    ? 0
                    : (remainingBudget + (ulong)remainingChannels - 1ul) / (ulong)remainingChannels;
                localBudget = RoundUpToBusWidth(localBudget);

                // Divide the remaining IOP DMA budget across the remaining live
                // channels at service time. Completed/short transfers hand their
                // unused share to later channels in the same tick; nothing is banked
                // across SystemAdvance calls.
                ulong credit = localBudget;
                ulong before = credit;
                PumpActiveRequest(request, ref credit);
                ulong consumed = before - credit;
                dmaByteCredit[channel] = 0;

                if (consumed <= remainingBudget)
                    remainingBudget -= consumed;
                else
                    remainingBudget = 0;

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

            const ulong busWidthBytes = 4ul;
            return (bytes + (busWidthBytes - 1ul)) & ~(busWidthBytes - 1ul);
        }

    }
}
