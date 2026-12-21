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

        // The pending-start sweep (every channel is atomic: nothing is pumped).
        public void Advance() => DmacNative.Advance();

        public static uint ReadEnable()
        {
            return instance?.enable ?? DMAC_ENABLE_RESET;
        }

        public static void WriteEnable(uint value)
        {
            if (instance == null)
                return;

            DmacNative.WriteEnable(value);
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

            DmacNative.Finish(channel);
        }

        public static void ScheduleCompleteStatic(int channel, int delay = DEFAULT_COMPLETION_DELAY_TICKS)
        {
            if (instance == null)
                return;

            DmacNative.MarkComplete(channel, delay > 0 ? delay : 0);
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
            if (request.IsNull || request.CompletionScheduled)
                return;

            uint chcr = RAM.HW_REGS[(GetChannelBase(channel) + CHCR) >> 2];
            if ((chcr & CHCR_START) == 0)
                return;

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
            if (instance != null)
                DmacNative.WriteStat(value);
        }


        public static void CancelChannelOnSoftwareClear(int channel)
        {
            if (instance != null)
                DmacNative.Cancel(channel);
        }

        // Channel 2's payload is all in the PATH3 queue and D2 is waiting for the GIF
        // to take it before it ends.
        private bool gifDrainWait { get => S->GifDrainWait != 0; set => S->GifDrainWait = (byte)(value ? 1 : 0); }

        private void CancelChannel(int channel, string reason) => DmacNative.Cancel(channel);

        // The channel and control register writes (HW_Write_EE): the native DMAC's.
        public static void WriteChannelControl(int channel, uint value)
        {
            if (instance != null)
                DmacNative.WriteChcr(channel, value);
        }

        public static void WriteControl(uint value)
        {
            if (instance != null)
                DmacNative.WriteCtrl(value);
        }

        public static void WritePriorityControl(uint value)
        {
            if (instance != null)
                DmacNative.WritePcr(value);
        }

        public static void TriggerDMA(int channel)
        {
            if (instance != null)
                DmacNative.Queue(channel);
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

    }
}
