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
        public static void CompleteDMA(int channel)
        {
            if (instance == null)
                return;

            instance.MarkRequestComplete(channel, 0);
        }

        public static void NotifyCdvdDataReadyStatic()
        {
            // CDVD DMA3 is advanced by IOPTick(cycles). Data-ready only makes
            // the next IOP DMA pump productive; it must not copy a whole block
            // from an async notification path.
        }
        private void MarkRequestComplete(int channel, int delayTicks)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            DmaRequest request = activeRequests[channel];
            if (request == null || request.CompletionScheduled)
                return;

            if ((uint)channel < completeInstant.Length && completeInstant[channel])
                delayTicks = 0;
            else if (delayTicks < 0)
                delayTicks = ((uint)channel < completeDelay.Length) ? completeDelay[channel] : DEFAULT_SCHEDULED_DELAY;

            request.CompletionScheduled = true;
            if (delayTicks <= 0)
            {
                CompleteScheduledChannel(channel, request.Sequence);
                return;
            }

            hw.ScheduleEvent((uint)delayTicks, CompleteScheduledEvent, (request.Sequence << 4) | (uint)channel);
        }

        private void CompleteScheduledEvent(ulong packed)
        {
            int channel = (int)(packed & 0xFu);
            ulong requestSequence = packed >> 4;
            CompleteScheduledChannel(channel, requestSequence);
        }

        private void CompleteScheduledChannel(int channel, ulong requestSequence)
        {
            if ((uint)channel >= activeRequests.Length)
                return;

            DmaRequest request = activeRequests[channel];
            if (request == null || request.Sequence != requestSequence)
                return;
            CompleteActiveRequest(request);

            StartNextRequestAfterCompletion(channel);
        }

        private void CompleteActiveRequest(DmaRequest request)
        {
            if (request == null)
                return;

            int channel = request.Channel;
            uint baseOffset = GetChannelBase(channel);
            uint chcrIndex = (baseOffset + 0x8) >> 2;
            uint oldChcr = RAM.IOP_HW_REGS[chcrIndex];

            dmaActive[channel] = false;

            if ((oldChcr & CHCR_START) != 0)
                RAM.IOP_HW_REGS[chcrIndex] = oldChcr & ~CHCR_START;

            if (channel == 4)
            {
                hw.spu2.Spu2DmaInterrupt(0);
            }
            else if (channel == 7)
            {
                hw.spu2.Spu2DmaInterrupt(1);
            }

            bool completionCanInterrupt = SetDicrFlag(channel);
            CheckDmaIrq(forceDmaIntcPulse: completionCanInterrupt);

            if (channel == 3)
            {
                // Source order matters for native CDVDFSV/cdrom0 reads:
                // DMA3 must retire and publish its DMA completion state before
                // the CDVD read command raises command-complete.  The sector
                // bytes were already copied in ContinueCdvdToIop(); this call
                // only releases the deferred CDVD command IRQ after the DMA3
                // channel completion edge has been made visible.
                Cdvd.NotifyDma3ReadCompleteStatic();
            }

            //ConsoleOutput.PrintLine(ConsoleColor.DarkGreen, $"IOP DMA{channel} complete seq={request.Sequence} pending={pending[channel].Count}");

            activePumpMask &= ~(1u << channel);
            atomicResumeScheduled[channel] = false;
            activeRequests[channel] = null;
            dmaByteCredit[channel] = 0;
            ReturnRequest(request);
        }

        private static bool SetDicrFlag(int channel)
        {
            if (channel < 0)
                return false;

            if (channel <= 6)
            {
                uint enable = (RAM.IOP_HW_REGS[DICR >> 2] >> 16) & 0x7Fu;
                if ((enable & (1u << channel)) == 0)
                    return false;

                uint flag = 0x01000000u << channel;
                RAM.IOP_HW_REGS[DICR >> 2] |= flag;
                return true;
            }

            int dma2Channel = GetDma2Channel(channel);

            if (dma2Channel < 0)
                return false;

            uint enable2 = (RAM.IOP_HW_REGS[DICR2 >> 2] >> 16) & 0x3Fu;
            bool sifTagInterrupt = dma2Channel == 2 || dma2Channel == 3;
            if (!sifTagInterrupt && (enable2 & (1u << dma2Channel)) == 0)
                return false;

            uint flag2 = 0x01000000u << dma2Channel;
            RAM.IOP_HW_REGS[DICR2 >> 2] |= flag2;
            return true;
        }

        public static void SignalSifTagInterrupt(int channel)
        {
            int dma2Channel = GetDma2Channel(channel);

            if (dma2Channel != 2 && dma2Channel != 3)
                return;

            uint flag2 = 0x01000000u << dma2Channel;
            RAM.IOP_HW_REGS[DICR2 >> 2] |= flag2;
            CheckDmaIrq(forceDmaIntcPulse: true);
        }

        private static void CheckDmaIrq(bool forceDmaIntcPulse = false)
        {
            uint dicr = RAM.IOP_HW_REGS[DICR >> 2];
            uint dicr2 = RAM.IOP_HW_REGS[DICR2 >> 2];

            bool busError = (dicr & 0x00008000u) != 0;
            bool forceIrq2 = (dicr2 & 0x00008000u) != 0;
            bool masterEnable = (dicr & 0x00800000u) != 0;

            uint enable1 = (dicr >> 16) & 0x7Fu;
            uint flags1 = (dicr >> 24) & 0x7Fu;

            uint enable2 = (dicr2 >> 16) & 0x3Fu;
            uint flags2 = (dicr2 >> 24) & 0x3Fu;

            bool dicrPending = (flags1 & enable1) != 0;
            uint sifAlwaysEnabled = flags2 & 0x0Cu;
            bool dicr2Pending = ((flags2 & enable2) | sifAlwaysEnabled) != 0;

            bool controllerInterruptEnabled = (dmacInten & 0x00000001u) != 0;
            bool masterInterruptEnabled = (dmacInten & 0x00000002u) == 0;

            bool dicrMasterCondition = busError || (masterEnable && dicrPending);
            bool dicr2MasterCondition = forceIrq2 || (((dicr2 & 0x00800000u) != 0) && dicr2Pending);

            bool fireIntc = forceDmaIntcPulse ||
                            ((busError || forceIrq2 || dicrPending || dicr2Pending) &&
                             controllerInterruptEnabled &&
                             masterInterruptEnabled);

            dicr &= 0x7FFFFFFFu;
            if (dicrMasterCondition && controllerInterruptEnabled)
                dicr |= 0x80000000u;

            dicr2 &= 0x7FFFFFFFu;
            if (dicr2MasterCondition && controllerInterruptEnabled)
                dicr2 |= 0x80000000u;

            RAM.IOP_HW_REGS[DICR >> 2] = dicr;
            RAM.IOP_HW_REGS[DICR2 >> 2] = dicr2;

            if (fireIntc)
                IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.DMA);
        }

        // Use this from your IOP HW write path for writes to 0x1F8010F4.
    }
}
