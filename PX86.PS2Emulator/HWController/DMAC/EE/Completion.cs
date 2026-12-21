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
        public static void CompleteDMA(int channel)
        {
            if (instance != null)
                DmacNative.Complete(channel);
        }

        // CompleteDMA's VIF chain resume (the VIF's, reached from the native DMAC).
        internal void ResumeVifChainFromNative(int channel) => TryResumeVifChainFromCompletion(channel);

        private bool TryResumeVifChainFromCompletion(int channel)
        {
            if (channel != 0 && channel != 1)
                return false;

            if (DmaGloballyDisabled)
                return false;

            DmaRequest request = activeRequests[channel];
            if (request.IsNull || !request.VifChainResume || request.HandlerExecuting)
                return false;

            uint baseOffset = GetChannelBase(channel);

            // QWC is the unaccepted RAM payload, not the retained VIF FIFO tail.
            // Draining that tail cannot advance past bytes which DMAC has not sent.
            if (!hw.vif.IsDmaCompletionPending(channel) && request.Qwc == 0)
            {
                request.VifChainPayloadResume = false;
                request.VifChainPlainPayloadResume = false;
            }

            uint chcr = request.VifChainChcr;
            uint madr = RAM.HW_REGS[(baseOffset + MADR) >> 2];
            uint qwc = RAM.HW_REGS[(baseOffset + QWC) >> 2];
            uint tadr = request.VifChainTagAddr;

            bool complete;
            request.HandlerExecuting = true;
            try
            {
                complete = request.VifChainMfifoResume
                    ? RunVif1MfifoDma(madr, qwc, chcr, tadr)
                    : RunVifDma(channel, madr, qwc, chcr, tadr);
            }
            catch (DmaBusErrorException)
            {
                AbortBusError(channel);
                return true;
            }
            finally
            {
                request.HandlerExecuting = false;
            }

            if (complete && !hw.vif.IsDmaCompletionPending(channel))
                FinishDMA(channel);

            return true;
        }

        // Self-rescheduling resume for a sliced channel-2 source chain. Mirrors the IPU
        // model: run what this slice allows, reschedule while still making progress, and
        // complete the request when the chain finally ends.


        public static void ResumeGifPath3() => instance?.ResumeChannel(2);

        public static void ResumeVif1() => instance?.ResumeChannel(1);

        internal static void ScheduleVif1Resume() => instance?.ScheduleAtomicResume(1);

        public static void ResumeVif(int channel)
        {
            if (channel == 0 || channel == 1)
                instance?.ResumeChannel(channel);
        }

        public static void ResumeMfifoDrain()
        {
            if (instance == null)
                return;

            int channel = instance.mfifoDrainChannel;
            if (channel != 1 && channel != 2)
                return;

            instance.ResumeChannel(channel);
        }

        private const int IpuFromDrainDelay = (int)IPU_FROM_RETRY_DELAY_TICKS;     // parked-channel fallback re-poll
        private static bool ipu3ResumeScheduled { get => S->Ipu3ResumeScheduled != 0; set => S->Ipu3ResumeScheduled = (byte)(value ? 1 : 0); }
        private static bool ipu4ResumeScheduled { get => S->Ipu4ResumeScheduled != 0; set => S->Ipu4ResumeScheduled = (byte)(value ? 1 : 0); }
        private static bool ipuPumpActive { get => S->IpuPumpActive != 0; set => S->IpuPumpActive = (byte)(value ? 1 : 0); }
        private static bool ipuPumpWant3 { get => S->IpuPumpWant3 != 0; set => S->IpuPumpWant3 = (byte)(value ? 1 : 0); }
        private static bool ipuPumpWant4 { get => S->IpuPumpWant4 != 0; set => S->IpuPumpWant4 = (byte)(value ? 1 : 0); }

        // Run the IPU channels until neither has anything left to do right now. Re-entrant
        // requests (a FIFO edge fired from inside a handler, a handler that moved data and
        // wants another pass) only raise a want flag; the one active loop picks them up after
        // the current handler returns, so nothing recurses and a handler is never re-entered
        // (ResumeChannel also refuses while HandlerExecuting). The loop ends when a pass
        // raises no new want: every want is raised by real movement (a push, a drain to
        // low-water, MADR/QWC/TADR advance), so a channel that cannot move stops the loop.
        // The IPU channels' pump, edge wakes and fallback re-polls are the native DMAC's
        // (DMACx86Ipu): one state, whichever side asks.
        private static void PumpIpu()
        {
            if (instance != null)
                ((delegate* unmanaged<void>)DmacNative.PumpIpuEntry)();
        }

        public static void KickIpuFrom()
        {
            if (instance != null)
                ((delegate* unmanaged<void>)DmacNative.KickIpuFromEntry)();
        }

        public static void KickIpuTo()
        {
            if (instance != null)
                ((delegate* unmanaged<void>)DmacNative.KickIpuToEntry)();
        }


        public static bool HasIpuOutputConsumer()
        {
            Dmac d = instance;
            if (d == null)
                return false;

            uint chcr = RAM.HW_REGS[(DMA3_BASE + CHCR) >> 2];
            if ((chcr & CHCR_START) == 0)
                return false;

            return !d.activeRequests[3].IsNull && RAM.HW_REGS[(DMA3_BASE + QWC) >> 2] != 0;
        }

        public static bool HasActiveIpuToDma()
        {
            Dmac d = instance;
            if (d == null)
                return false;

            uint chcr = RAM.HW_REGS[(DMA4_BASE + CHCR) >> 2];
            if ((chcr & CHCR_START) == 0)
                return false;

            return !d.activeRequests[4].IsNull;
        }

        public static bool HasIpuInputProducer()
        {
            Dmac d = instance;
            if (d == null)
                return false;

            uint chcr = RAM.HW_REGS[(DMA4_BASE + CHCR) >> 2];
            if ((chcr & CHCR_START) == 0)
                return false;

            // Only a real active/queued DMA4 request is a producer.  Do NOT treat stale
            // QWC/TADR register contents as a producer: after the init escape path the
            // channel registers can still contain a non-zero chain pointer even though the
            // DMAC has no live request.  Counting those stale registers made IPU BDEC/IDEC
            // wait forever at init for bytes that no DMA could ever deliver.
            return !d.activeRequests[4].IsNull || d.pending[4].Count != 0;
        }

        // Fallback re-poll for a PARKED channel, always through the event heap (>= 1 tick):
        // in-line progress is the pump's job, this only guards against a missed edge.
        public static void ScheduleIpuToResume(int delay)
        {
            if (instance != null)
                ((delegate* unmanaged<int, void>)DmacNative.ScheduleIpuToEntry)(delay);
        }

        public static void ScheduleIpuFromResume(int delay)
        {
            if (instance != null)
                ((delegate* unmanaged<int, void>)DmacNative.ScheduleIpuFromEntry)(delay);
        }


        private void MarkRequestComplete(int channel, int delayTicks) => DmacNative.MarkComplete(channel, delayTicks);

        // A completion event (sequence << 4 | channel): the native DMAC's event kind; this is
        // its name in save states.
        private void CompleteScheduledEvent(ulong packed) => DmacNative.CompleteEvent(packed);

        public static void CheckInterrupt()
        {
            if (DmacNative.CheckInterrupt != null)
                DmacNative.CheckInterrupt();
        }
        private static uint GetChannelBase(int channel)
        {
            switch (channel)
            {
                case 0: return DMA0_BASE;
                case 1: return DMA1_BASE;
                case 2: return DMA2_BASE;
                case 3: return DMA3_BASE;
                case 4: return DMA4_BASE;
                case 5: return DMA5_BASE;
                case 6: return DMA6_BASE;
                case 7: return DMA7_BASE;
                case 8: return DMA8_BASE;
                case 9: return DMA9_BASE;
                default:
                    throw new ArgumentOutOfRangeException(nameof(channel), "Invalid EE DMA channel.");
            }
        }
        public static void SetMfifoDrain(int value)
        {
            if (instance == null)
                return;

            switch (value)
            {
                case 0:
                    instance.mfifoDrainChannel = -1;
                    return;

                case 2:
                    instance.mfifoDrainChannel = 1; // VIF1
                    return;

                case 3:
                    instance.mfifoDrainChannel = 2; // GIF
                    return;

                default:
                    throw new InvalidOperationException($"Invalid DMAC MFIFO drain channel {value}");
            }
        }

        public static void SetStallControl(int stallControl, int stallDrain)
        {
            if (instance == null)
                return;

            instance.stallControl = stallControl;
            instance.stallDrain = stallDrain;
        }
        public static void TestCPCond0()
        {
            if (instance?.hw?.ee == null)
                return;

            uint stat = RAM.HW_REGS[0xE010 >> 2]; // D_STAT
            uint pcr = RAM.HW_REGS[0xE020 >> 2]; // D_PCR

            bool cpcond0 = (((~pcr) | stat) & 0x3FFu) == 0x3FFu;

            if (cpcond0)
                instance.hw.ee.CPr[13] |= 1u << 23;
            else
                instance.hw.ee.CPr[13] &= ~(1u << 23);
        }
    
        internal string GetStateSnapshot()
        {
            var sb = new StringBuilder(512);
            sb.Append("EE DMAC disabled=").Append(DmaGloballyDisabled)

              .Append(" pendingStartMask=0x").Append(pendingStartMask.ToString("X"))
              .Append(" IPU retry3=").Append(ipu3ResumeScheduled)
              .Append(" retry4=").Append(ipu4ResumeScheduled)
              .Append(" pumpActive=").Append(ipuPumpActive)
              .Append(" want3=").Append(ipuPumpWant3)
              .Append(" want4=").Append(ipuPumpWant4);
            for (int channel = 0; channel < activeRequests.Length; channel++)
            {
                DmaRequest request = activeRequests[channel];
                if (request.IsNull && pending[channel].Count == 0)
                    continue;

                sb.Append(" | ch").Append(channel);
                if (request.IsNull)
                {
                    sb.Append(" idle pending=").Append(pending[channel].Count);
                    continue;
                }

                sb.Append(" seq=").Append(request.Sequence)
                  .Append(" started=").Append(request.Started ? 1 : 0)
                  .Append(" completeScheduled=").Append(request.CompletionScheduled ? 1 : 0)
                  .Append(" executing=").Append(request.HandlerExecuting ? 1 : 0)
                  .Append(" terminalAfterPayload=").Append(request.ChainTerminalAfterPayload ? 1 : 0)
                  .Append(" armed=").Append(request.DeviceArmed ? 1 : 0)
                  .Append(" MADR=0x").Append(request.Madr.ToString("X8"))
                  .Append(" QWC=").Append(request.Qwc)
                  .Append(" TADR=0x").Append(request.Tadr.ToString("X8"))
                  .Append(" CHCR=0x").Append(request.Chcr.ToString("X8"))
                  .Append(" pending=").Append(pending[channel].Count);
            }
            return sb.ToString();
        }

        // Per-channel CHCR/MADR/QWC/TADR/ASR0/ASR1/SADR (0x8000-0xD480) plus
        // D_CTRL/D_STAT/D_PCR/D_SQWC/D_RBOR/D_RBSR (0xE000-0xE050) are one
        // contiguous span of RAM.HW_REGS -- dump it as one slice. D_ENABLE
        // (0xF520/0xF590) sits outside that span. channelMode[]/handlers[] are
        // fixed configuration set once at construction, not
        // runtime state, so they're not saved. activeRequests[]/pending[] (the
        // pooled in-flight DMA burst objects) aren't serialized directly -- on
        // load, any channel whose restored CHCR shows STR=1 is simply re-armed
        // via TriggerDMA, which re-reads the just-restored MADR/QWC/TADR and
        // resumes the transfer from that exact point, same as a fresh kick.
    }
}
