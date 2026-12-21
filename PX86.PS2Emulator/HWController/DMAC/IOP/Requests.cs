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


        public static void TriggerDMA(int channel) => IopDmacNative.Queue(channel, 0);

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
            IopDmacNative.ScheduleComplete(channel, delay);
        }

        private void ScheduleComplete(int channel, int delay = DEFAULT_SCHEDULED_DELAY) =>
            IopDmacNative.ScheduleComplete(channel, delay);

        public static void TriggerDMA2(int channel) => IopDmacNative.Queue(channel, 1);

        public static void WriteChcr(int channel, uint value) => IopDmacNative.WriteChcr(channel, value);





        public static void WriteChcr16(int channel, uint pAddr, ushort value)
        {
            uint baseOffset = GetChannelBase(channel);
            uint chcrAddr = baseOffset + 0x8;
            uint index = chcrAddr >> 2;

            uint shift = (pAddr & 2u) * 8u;
            uint mask = 0xFFFFu << (int)shift;

            uint old = RAM.IOP_HW_REGS[index];
            uint next = (old & ~mask) | ((uint)value << (int)shift);

            IopDmacNative.WriteChcr(channel, next);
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

            IopDmacNative.WriteChcr(channel, next);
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



    }
}
