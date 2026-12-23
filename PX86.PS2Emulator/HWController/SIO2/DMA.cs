using PX86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using PX86.PS2Emulator.HWController.X86;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Sio2
    {
        public bool Dma11(uint madr, uint bcr, uint chcr)
        {
            uint bytes = DecodeDmaBytes(bcr);
            if (bytes == 0)
                return true;

            return PumpDma11Chunk(madr, bcr, chcr, bytes, true);
        }

        public bool PumpDma11Chunk(uint madr, uint originalBcr, uint chcr, uint bytes, bool finalChunk)
        {
            if (chcr != 0x01000201u)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red,
                    $"[SIO2 DMA11] unexpected CHCR=0x{chcr:X8} MADR=0x{madr:X8} BCR=0x{originalBcr:X8}");
                dma11Streaming = false;
                return false;
            }

            if (!dma11Streaming)
            {
                uint blockBytes = DecodeDmaBlockBytes(originalBcr);
                ResetTransferState((int)blockBytes);
                dma11Streaming = true;
                dma11StreamingBlockBytes = blockBytes;
            }

            EnsureDma11InputScratch(bytes);
            uint readBase = madr & 0x001FFFFFu;
            uint firstBytes = Math.Min(bytes, 0x00200000u - readBase);
            NativeHelpers.CopyUnmanaged(RAM.IOP, readBase, dma11InputScratch, 0u, firstBytes);
            uint wrappedBytes = bytes - firstBytes;
            if (wrappedBytes != 0)
                NativeHelpers.CopyUnmanaged(RAM.IOP, 0u, dma11InputScratch, firstBytes, wrappedBytes);

            for (int i = 0; i < (int)bytes; i++)
                WriteByte(dma11InputScratch[i]);

            Reg(FIFO_STAT) = 0;
            Reg(FIFO_TX_POS) = 0;
            Reg(FIFO_RX_POS) = (uint)fifoOut.Count;

            if (finalChunk)
            {
                dma11Streaming = false;
                dma11StreamingBlockBytes = 0;
            }

            return true;
        }

        public bool Dma12(uint madr, uint bcr, uint chcr)
        {
            uint bytes = DecodeDmaBytes(bcr);
            if (bytes == 0)
                return true;

            return PumpDma12Chunk(madr, bcr, chcr, bytes, true);
        }

        public bool PumpDma12Chunk(uint madr, uint originalBcr, uint chcr, uint bytes, bool finalChunk)
        {
            if (chcr != 0x41000200u)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red,
                    $"[SIO2 DMA12] unexpected CHCR=0x{chcr:X8} MADR=0x{madr:X8} BCR=0x{originalBcr:X8}");
                return false;
            }

            uint writeBase = madr & 0x001FFFFFu;
            uint copied = fifoOut.CopyToIop(writeBase, bytes);
            if (copied != 0)
                InvalidateIopRange(writeBase, copied);

            if (copied < bytes)
            {
                uint missing = bytes - copied;
                FillIopDeadAir(writeBase + copied, missing);
                InvalidateIopRange(writeBase + copied, missing);
            }

            Reg(FIFO_STAT) = 0;
            Reg(FIFO_RX_POS) = (uint)fifoOut.Count;

            if (finalChunk)
            {
                dma12Pending = false;
                dma12Madr = 0;
                dma12Bcr = 0;
                dma12Chcr = 0;
                dma12CompletionDelay = 0;
            }

            return true;
        }

        private static void RetireDmaBytes(uint bcrOffset, uint bytes)
        {
            uint bcr = RAM.IOP_HW_REGS[bcrOffset >> 2];
            uint blockWords = bcr & 0xFFFFu;
            uint blocks = (bcr >> 16) & 0xFFFFu;
            if (blockWords == 0 || blocks == 0)
            {
                RAM.IOP_HW_REGS[bcrOffset >> 2] = 0;
                return;
            }
            ulong totalBytes = (ulong)blockWords * blocks * 4ul;
            totalBytes = totalBytes > bytes ? totalBytes - bytes : 0;
            if (totalBytes == 0)
            {
                RAM.IOP_HW_REGS[bcrOffset >> 2] = 0;
                return;
            }
            uint remainingWords = (uint)((totalBytes + 3ul) >> 2);
            uint remainingBlocks = (remainingWords + blockWords - 1u) / blockWords;
            RAM.IOP_HW_REGS[bcrOffset >> 2] = (remainingBlocks << 16) | blockWords;
        }

        private void ResetTransferState(int bytes)
        {
            queuePosition = 0;
            queueRead = false;
            queueComplete = false;
            commandLength = 0;
            dmaBlockSize = bytes;
            fifoIn.Clear();
            Reg(CMD_STAT) = 0;
        }
        private static uint DecodeDmaBytes(uint bcr)
        {
            uint blockWords = bcr & 0xFFFF;
            uint blocks = (bcr >> 16) & 0xFFFF;
            return blockWords * blocks * 4;
        }

        private static uint DecodeDmaBlockBytes(uint bcr)
        {
            return (bcr & 0xFFFFu) * 4u;
        }

        private void EnsureDma11InputScratch(uint bytes)
        {
            if (bytes <= dma11InputScratch.Length)
                return;

            int capacity = dma11InputScratch.Length;
            while ((uint)capacity < bytes)
                capacity <<= 1;
            dma11InputScratch = new byte[capacity];
        }

        private static readonly byte[] DeadAirFill = CreateDeadAirFill();

        private static byte[] CreateDeadAirFill()
        {
            byte[] fill = new byte[4096];
            Array.Fill(fill, (byte)0xFF);
            return fill;
        }

        private static void FillIopDeadAir(uint address, uint bytes)
        {
            uint destination = address & 0x001FFFFFu;
            uint remaining = bytes;
            while (remaining != 0)
            {
                uint chunk = Math.Min(remaining, Math.Min((uint)DeadAirFill.Length, 0x00200000u - destination));
                NativeHelpers.CopyUnmanaged(DeadAirFill, 0u, RAM.IOP, destination, chunk);
                remaining -= chunk;
                destination += chunk;
                if (destination == 0x00200000u)
                    destination = 0;
            }
        }

        private static byte ReadIop8(uint addr)
        {
            uint phys = addr & 0x001FFFFF;
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + phys, 1, false);
            uint word = RAM.IOP[phys >> 2];
            int shift = (int)((phys & 3) * 8);
            return (byte)((word >> shift) & 0xFF);
        }

        private static void InvalidateIopRange(uint addr, uint byteCount)
        {
            if (byteCount == 0)
                return;

            const uint ramBytes = 0x00200000u;
            uint startByte = addr & (ramBytes - 1u);
            uint firstBytes = Math.Min(byteCount, ramBytes - startByte);
            int start = (int)(startByte >> 2);
            int words = (int)((firstBytes + 3u) >> 2);
            instance.hw.iop.InvalidateICacheWriteRange(start, words, RAM.IOP);

            uint remaining = byteCount - firstBytes;
            if (remaining != 0)
            {
                words = (int)((remaining + 3u) >> 2);
                instance.hw.iop.InvalidateICacheWriteRange(0, words, RAM.IOP);
            }
        }

        private static void WriteIop8NoInvalidate(uint addr, byte value)
        {
            uint phys = addr & 0x001FFFFF;
            uint index = phys >> 2;
            int shift = (int)((phys & 3) * 8);
            uint mask = 0xFFu << shift;
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + phys, 1, true);
            RAM.IOP[index] = (RAM.IOP[index] & ~mask) | ((uint)value << shift);
            DmaTrace.NoteWord(RAM.IOP, phys, 1, value);
        }

        private static void WriteIop8(uint addr, byte value)
        {
            uint phys = addr & 0x001FFFFF;
            uint index = phys >> 2;
            int shift = (int)((phys & 3) * 8);
            uint mask = 0xFFu << shift;
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + phys, 1, true);
            RAM.IOP[index] = (RAM.IOP[index] & ~mask) | ((uint)value << shift);
            instance.hw.iop.InvalidateICacheWriteRange((int)index, 1, RAM.IOP);
            DmaTrace.NoteWord(RAM.IOP, phys, 1, value);
        }

    }
}
