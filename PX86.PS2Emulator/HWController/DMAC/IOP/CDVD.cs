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
        private void StartCdvdToIop(uint madr, uint bcr)
        {
            cdvdDmaMadr = madr & 0x001FFFFFu;

            uint blockWords = bcr & 0xFFFFu;
            uint blocks = (bcr >> 16) & 0xFFFFu;
            cdvdDmaActive = blockWords != 0 && blocks != 0;

            if (!cdvdDmaActive)
            {
                ScheduleComplete(3, -1);
                return;
            }

        }

        private void ContinueCdvdToIop()
        {
            if (!cdvdDmaActive)
                return;

            if (cdvdDmaActive && Cdvd.HasNDataOutStatic())
            {
                int pendingBlockBytes = Cdvd.CurrentDmaBlockSizeStatic();

                if (pendingBlockBytes <= 0)
                    return;

                uint dma3Base = GetChannelBase(3);
                uint dma3Bcr = RAM.IOP_HW_REGS[(dma3Base + 0x4) >> 2];
                uint dma3Chcr = RAM.IOP_HW_REGS[(dma3Base + 0x8) >> 2];

                if ((dma3Chcr & CHCR_START) == 0)
                {
                    cdvdDmaActive = false;
                    RAM.IOP_HW_REGS[(dma3Base + 0x0) >> 2] = cdvdDmaMadr;
                    ScheduleComplete(3, -1);
                    return;
                }

                uint blockWords = dma3Bcr & 0xFFFFu;
                uint blocks = (dma3Bcr >> 16) & 0xFFFFu;
                if (blockWords == 0 || blocks == 0)
                {
                    cdvdDmaActive = false;
                    RAM.IOP_HW_REGS[(dma3Base + 0x0) >> 2] = cdvdDmaMadr;
                    RAM.IOP_HW_REGS[(dma3Base + 0x8) >> 2] = dma3Chcr & ~CHCR_START;
                    ScheduleComplete(3, -1);
                    return;
                }

                uint bytesPerBcrBlock = blockWords * 4u;
                uint rawBcrBytes = bytesPerBcrBlock * blocks;

                if (rawBcrBytes < (uint)pendingBlockBytes)
                {
                    cdvdDmaActive = false;
                    RAM.IOP_HW_REGS[(dma3Base + 0x0) >> 2] = cdvdDmaMadr;
                    RAM.IOP_HW_REGS[(dma3Base + 0x8) >> 2] = dma3Chcr & ~CHCR_START;
                    ScheduleComplete(3, -1);
                    return;
                }


                if (!Cdvd.TryGetNextDmaBlockStatic(out byte[] block, out int blockSize) || block == null || blockSize <= 0)
                    return;


                int retireBlockSize = blockSize;

                uint writeBase = cdvdDmaMadr & 0x001FFFFFu;
                fixed (byte* blockPtr = block)
                {
                    uint firstBytes = Math.Min((uint)blockSize, 0x00200000u - writeBase);
                    NativeHelpers.Copy((nuint)blockPtr, 0u, NativeHelpers.IopRamPtr, writeBase, firstBytes);

                    uint remainingBytes = (uint)blockSize - firstBytes;
                    if (remainingBytes != 0)
                        NativeHelpers.Copy((nuint)blockPtr, firstBytes, NativeHelpers.IopRamPtr, 0u, remainingBytes);
                }
                InvalidateIopRange(writeBase, (uint)blockSize);

                cdvdDmaMadr = (cdvdDmaMadr + (uint)blockSize) & 0x001FFFFFu;

                DecrementCdvdBcrByBlock(retireBlockSize);

                dma3Bcr = RAM.IOP_HW_REGS[(dma3Base + 0x4) >> 2];
                if (((dma3Bcr >> 16) & 0xFFFFu) == 0)
                {
                    cdvdDmaActive = false;
                    RAM.IOP_HW_REGS[(dma3Base + 0x0) >> 2] = cdvdDmaMadr;
                    ScheduleComplete(3, -1);
                    return;
                }

                Cdvd.NotifyDma3SectorCopiedStatic();
            }

            RAM.IOP_HW_REGS[(GetChannelBase(3) + 0x0) >> 2] = cdvdDmaMadr;

            // If CDVD has no sector ready yet but BCR still has blocks left, keep
            // DMA3 armed.  The next CDVD read-ready event will enter here again.
        }

        private static void DecrementCdvdBcrByBlock(int blockBytes)
        {
            if (blockBytes <= 0)
                return;

            uint baseOffset = GetChannelBase(3);
            uint bcrIndex = (baseOffset + 0x4) >> 2;
            uint bcr = RAM.IOP_HW_REGS[bcrIndex];

            uint blockWords = bcr & 0xFFFFu;
            uint blocks = (bcr >> 16) & 0xFFFFu;

            if (blockWords == 0)
                return;

            uint bytesPerBlock = blockWords * 4u;
            if (bytesPerBlock == 0)
                return;

            uint blockDelta = (uint)blockBytes / bytesPerBlock;

            if (blocks > blockDelta)
                blocks -= blockDelta;
            else
                blocks = 0;

            RAM.IOP_HW_REGS[bcrIndex] = (blocks << 16) | blockWords;
        }

    }
}
