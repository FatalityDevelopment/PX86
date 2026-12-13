using System;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class DMAC
    {
        // One card data-ready event transfers one word. Other request modes run
        // until their latched count expires, with channel 0 taking priority.
        public int Advance(int cycles, bool cardReady, int displayChannel = -1, bool cardWrite = false)
        {
            if (cardReady) Trigger(isARM9 ? 5 : 2);
            if (pendingMask == 0) return 0;
            int firstChannel = displayChannel >= 0 ? displayChannel : stalledChannel < 0 ? 0 : stalledChannel;
            int endChannel = displayChannel >= 0 ? displayChannel + 1 : 4;
            for (int channel = firstChannel; channel < endChannel && cycles > 0; channel++)
            {
                uint channelBit = 1u << channel;
                if ((pendingMask & channelBit) == 0) continue;
                uint control = Control[channel];
                int timing = Timing(control);
                bool card = timing == (isARM9 ? 5 : 2);
                bool geometry = isARM9 && timing == 7;
                bool display = isARM9 && timing == 4;
                // One card-ready assertion represents one word, not one word per channel.
                if (card && !cardReady) { pendingMask &= ~channelBit; continue; }
                if (remaining[channel] == 0)
                {
                    uint count = control & CountMask(channel);
                    remaining[channel] = count == 0 ? CountMask(channel) + 1 : count;
                }
                int bytes = (control & 0x04000000) != 0 ? 4 : 2;
                int srcMode = (int)((control >> 23) & 3);
                int dstMode = (int)((control >> 21) & 3);
                if (srcMode == 3 || (card && (bytes != 4 ||
                    (cardWrite ? destination[channel] != 0x04100010 : source[channel] != 0x04100010))))
                {
                    ErrorChannel = channel;
                    ErrorSource = source[channel];
                    ErrorDestination = destination[channel];
                    string reason = srcMode == 3 ? "reserved source address mode 3" : cardWrite ? "card DMA requires 32-bit writes to 04100010" : "card DMA requires 32-bit reads from 04100010";
                    LastError = $"DMA{channel} {reason}; CNT={control:X8} enableCNT={enableControl[channel]:X8} enablePC={enablePC[channel]:X8} SAD={Source[channel]:X8} DAD={Destination[channel]:X8} initial={initialSource[channel]:X8}->{initialDestination[channel]:X8} current={ErrorSource:X8}->{ErrorDestination:X8} timing={timing} width={bytes * 8} srcMode={srcMode} dstMode={dstMode} remaining={remaining[channel]}";
                    return -2;
                }
                int srcStep = srcMode == 0 ? bytes : srcMode == 1 ? -bytes : 0;
                int dstStep = dstMode == 0 || dstMode == 3 ? bytes : dstMode == 1 ? -bytes : 0;
                int countThisSlice = card ? 1 : (int)Math.Min(remaining[channel], (uint)(geometry ? Math.Min(cycles, geometryBurst[channel]) : cycles));
                int result = tlb.DMA_Transfer(source[channel], destination[channel], bytes, srcStep, dstStep, countThisSlice);
                if (result < 0)
                {
                    ErrorChannel = channel;
                    ErrorSource = source[channel];
                    ErrorDestination = destination[channel];
                    LastError = $"DMA{channel} bus {(tlb.LastAccessWrite ? "write" : "read")} failed at {tlb.LastAccessAddress:X8} (map={tlb.LastAccessType}, code={result}); CNT={control:X8} enableCNT={enableControl[channel]:X8} enablePC={enablePC[channel]:X8} SAD={Source[channel]:X8} DAD={Destination[channel]:X8} initial={initialSource[channel]:X8}->{initialDestination[channel]:X8} current={ErrorSource:X8}->{ErrorDestination:X8} timing={timing} width={bytes * 8} srcMode={srcMode} dstMode={dstMode} remaining={remaining[channel]}";
                    return result;
                }
                if (result == 0)
                {
                    // The current bus beat was not accepted. Keep the latched
                    // addresses, count, request and burst budget for the retry.
                    stalledChannel = channel;
                    return 0;
                }
                if (stalledChannel == channel) stalledChannel = -1;
                source[channel] = unchecked(source[channel] + (uint)(srcStep * result)) & (isARM9 || channel != 0 ? 0x0FFFFFFFu : 0x07FFFFFFu);
                destination[channel] = unchecked(destination[channel] + (uint)(dstStep * result)) & (isARM9 || channel == 3 ? 0x0FFFFFFFu : 0x07FFFFFFu);
                if (card)
                {
                    cardReady = false;
                    for (int n = 0; n < 4; n++)
                        if (Timing(Control[n]) == timing) pendingMask &= ~(1u << n);
                }
                // A DMA write to its own CNT can disable the channel.
                if ((Control[channel] & 0x80000000u) == 0)
                {
                    cycles -= result;
                    continue;
                }
                remaining[channel] -= (uint)result;
                cycles -= result;
                if (geometry) geometryBurst[channel] -= result;
                if (card || (geometry && geometryBurst[channel] == 0)) pendingMask &= ~channelBit;
                if (remaining[channel] != 0)
                {
                    if ((pendingMask & channelBit) != 0) channel--;
                    continue;
                }
                pendingMask &= ~channelBit;
                geometryBurst[channel] = 0;
                // Main-memory display remains armed between FIFO requests;
                // the frame boundary, not each four-word refill, completes it.
                if (display)
                {
                    if (dstMode == 3) destination[channel] = Destination[channel] & ~(uint)(bytes - 1);
                    continue;
                }
                if ((control & 0x40000000) != 0) cpuio.Request(8 + channel);
                if ((control & 0x02000000) == 0 || timing == 0) Control[channel] &= 0x7FFFFFFF;
                else if (dstMode == 3) destination[channel] = Destination[channel] & ~(uint)(bytes - 1);
            }
            return 0;
        }

        // The LCD requests four 32-bit words (eight pixels) at a time.
        // Service only the requesting DMA channel, using the ordinary bus
        // transfer/cursor accounting. A request cannot spill into the next
        // FIFO refill or run a second, unrelated DMA channel.
        public int RequestDisplayFIFO()
        {
            for (int channel = 0; channel < 4; channel++)
            {
                uint control = Control[channel];
                if ((control & 0x80000000u) == 0 || Timing(control) != 4) continue;
                uint bit = 1u << channel;
                if (stalledChannel >= 0 || (pendingMask & (bit - 1)) != 0) return 0;
                pendingMask |= bit;
                int result = Advance(4, false, channel);
                pendingMask &= ~bit;
                return result;
            }
            return 0;
        }

        public void CompleteDisplayFIFO()
        {
            for (int channel = 0; channel < 4; channel++)
            {
                uint control = Control[channel];
                if ((control & 0x80000000u) == 0 || Timing(control) != 4) continue;
                pendingMask &= ~(1u << channel);
                remaining[channel] = 0;
                if (stalledChannel == channel) stalledChannel = -1;
                Control[channel] &= 0x7FFFFFFF;
                if ((control & 0x40000000u) != 0) cpuio.Request(8 + channel);
            }
        }
    }
}
