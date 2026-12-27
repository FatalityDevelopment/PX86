using PX86;
using PX86.PS2Emulator.HWController.X86;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Runtime.InteropServices;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Cdvd
    {
        private void ReadDataReadyEvent(ulong generation)
        {
            if (generation != readDataReadyGeneration)
                return;

            readDataDelay = 0;
            readDataReady = readActive && readRemaining != 0;

            if (readDataReady)
                Dmac_IOP.NotifyCdvdDataReadyStatic();
        }

        private void AbortCompleteEvent(ulong generation)
        {
            if (!abortPending || generation != abortGeneration)
                return;

            abortPending = false;
            CDVD_REGS8[ERROR] = 0x01;
            SetReady((byte)(READY_READY | READY_FLAG_ERROR));
            SetStatus(driveOpen ? CDVD_STATUS_PAUSE : CDVD_STATUS_TRAY_OPEN);
            RaiseInterrupt(INTR_COMPLETE);
        }

        private void CancelAbortEvent()
        {
            abortGeneration++;
            abortPending = false;
        }

        private void CancelReadDataReadyEvent()
        {
            readDataReadyGeneration++;
            readDataDelay = 0;
            readDataReady = false;
            readEventPending = false;
        }

        public static bool HasNDataOutStatic()
        {
            return instance != null && instance.HasNDataOut();
        }

        public static void NotifyDma3ReadCompleteStatic()
        {
            instance?.NotifyDma3ReadComplete();
        }
        public static void NotifyDma3SectorCopiedStatic()
        {
            instance?.NotifyDma3SectorCopied();
        }
        public static bool TryGetNextDmaBlockStatic(out byte[] block, out int blockSize)
        {
            block = null;
            blockSize = 0;
            return instance != null && instance.TryGetNextDmaBlock(out block, out blockSize);
        }

        public static bool TryGetNextDmaBlockForWindowStatic(int dmaWindowBytes, out byte[] block, out int blockSize, out int retireBlockSize)
        {
            // Compatibility shim only.  The source-backed DMA3 path does not use
            // a separate windowed/hybrid transfer API; DMA3 validates BCR first,
            // then consumes exactly one CDVD block transaction via TryGetNextDmaBlock().
            block = null;
            blockSize = 0;
            retireBlockSize = 0;

            if (instance == null || instance.CurrentDmaBlockSize() <= 0 || dmaWindowBytes < instance.CurrentDmaBlockSize())
                return false;

            bool ok = instance.TryGetNextDmaBlock(out block, out blockSize);
            retireBlockSize = blockSize;
            return ok;
        }

        public static int CurrentDmaBlockSizeStatic()
        {
            return instance != null ? instance.CurrentDmaBlockSize() : 0;
        }

        private int CurrentDmaBlockSize()
        {
            if (readEventPending)
                SyncReadEvent();
            return (readActive && readRemaining != 0 && readDataReady) ? readBlockSize : 0;
        }

        private bool TryGetNextDmaBlock(out byte[] block, out int blockSize)
        {
            block = null;
            blockSize = CurrentDmaBlockSize();

            if (blockSize <= 0 || blockSize > dmaSector.Length)
                return false;

            Array.Clear(sectorBuffer, 0, sectorBuffer.Length);
            if (!TryReadSectorBytes(readLsn, sectorBuffer))
            {
                CancelActiveRead();
                CDVD_REGS8[ERROR] = 0x80;
                return false;
            }

            block = dmaSector;
            if (!BuildDmaBlockFromCurrentSector(block, blockSize))
            {
                block = null;
                blockSize = 0;
                return false;
            }

            if (DnasAuthSectorTraceEnabled && readLsn == 10141u)
            {
                int dmaPayloadOffset = readDvd || blockSize == 2340 ? 12 : 0;
                int dmaProbeOffset = dmaPayloadOffset + 0x480;
                string file = ResolveSectorFile(readLsn);
                long mediaOffset = mountedDriveMode ? -1L : ((long)readLsn * rawSectorSize) + rawSectorDataOffset + 0x480L;
                string raw = Convert.ToHexString(sectorBuffer, 0x480, 0x20);
                string dmaPre = dmaProbeOffset + 0x20 <= blockSize
                    ? Convert.ToHexString(block, dmaProbeOffset, 0x20)
                    : "OUT-OF-RANGE";
                ConsoleOutput.PrintLine(
                    ConsoleColor.Magenta,
                    $"[CDVD DNAS AUTH] stage=pre lsn={readLsn} file=\"{file}\" media={(mediaOffset >= 0 ? $"0x{mediaOffset:X}" : "virtual")} sector+0x480={raw} dma+0x{dmaProbeOffset:X}={dmaPre} block={blockSize} dvd={(readDvd ? 1 : 0)} dec=0x{decSet:X2}");
            }

            ApplyMechaDecrypt(block, blockSize);

            if (DnasAuthSectorTraceEnabled && readLsn == 10141u)
            {
                int dmaPayloadOffset = readDvd || blockSize == 2340 ? 12 : 0;
                int dmaProbeOffset = dmaPayloadOffset + 0x480;
                string dmaPost = dmaProbeOffset + 0x20 <= blockSize
                    ? Convert.ToHexString(block, dmaProbeOffset, 0x20)
                    : "OUT-OF-RANGE";
                ConsoleOutput.PrintLine(
                    ConsoleColor.Magenta,
                    $"[CDVD DNAS AUTH] stage=post lsn={readLsn} dma+0x{dmaProbeOffset:X}={dmaPost} xor=0x{key[4]:X2} dec=0x{decSet:X2}");
            }

            ConsumePreparedDmaBlock();
            return true;
        }

        private bool BuildDmaBlockFromCurrentSector(byte[] block, int blockSize)
        {
            if (block == null || block.Length < blockSize)
                return false;

            Array.Clear(block, 0, blockSize);

            if (readDvd)
            {
                if (blockSize < 2064)
                    return false;

                // PTP layer 1 restarts physical sector numbering at 0x30000;
                // the payload still comes from the absolute image LSN.
                bool layer1 = dvdLayer1Start != 0 && readLsn >= dvdLayer1Start;
                uint rawLsn = readLsn - (layer1 ? dvdLayer1Start : 0u) + 0x30000u;
                block[0] = layer1 ? (byte)0x21 : (byte)0x20;
                block[1] = (byte)(rawLsn >> 16);
                block[2] = (byte)(rawLsn >> 8);
                block[3] = (byte)rawLsn;
                NativeHelpers.CopyUnmanaged(sectorBuffer, 0u, block, 12u, SECTOR_SIZE);
                return true;
            }

            if (blockSize == SECTOR_SIZE)
            {
                NativeHelpers.CopyUnmanaged(sectorBuffer, 0u, block, 0u, SECTOR_SIZE);
                return true;
            }

            // A CD image has the bytes around the data as well.
            if (blockSize != SECTOR_SIZE && rawSectorSize == 2352 && !mountedDriveMode)
            {
                int from = blockSize == 2340 ? 12 : 24;
                driveStream.Seek(rawImageOffset + readLsn * 2352L + from, SeekOrigin.Begin);
                return driveStream.ReadAtLeast(block.AsSpan(0, 2352 - from), 2352 - from, false) == 2352 - from;
            }

            if (blockSize == 2328)
            {
                NativeHelpers.CopyUnmanaged(sectorBuffer, 0u, block, 0u, SECTOR_SIZE);
                return true;
            }

            if (blockSize == 2340)
            {
                // An ISO lacks the sector's header: its position, mode 2, and a data subheader.
                uint position = readLsn + 150u;
                block[0] = Bcd((int)(position / 4500u));
                block[1] = Bcd((int)(position / 75u % 60u));
                block[2] = Bcd((int)(position % 75u));
                block[3] = 2;
                block[6] = block[10] = 8;
                NativeHelpers.CopyUnmanaged(sectorBuffer, 0u, block, 12u, SECTOR_SIZE);
                return true;
            }

            return false;
        }

        private void ApplyMechaDecrypt(byte[] block, int size)
        {
            if (block == null || size <= 0 || decSet == 0)
                return;

            int count = Math.Min(size, block.Length);
            int shiftAmount = (decSet >> 4) & 7;
            bool doXor = (decSet & 1) != 0;
            bool doShift = (decSet & 2) != 0;
            byte xorKey = key[4];

            for (int i = 0; i < count; i++)
            {
                byte value = block[i];

                if (doXor)
                    value ^= xorKey;

                if (doShift)
                    value = (byte)((value >> shiftAmount) | (value << (8 - shiftAmount)));

                block[i] = value;
            }
        }

        internal bool IsKeyRegister(uint offset, out int index)
        {
            if (offset >= 0x20 && offset <= 0x24)
            {
                index = (int)(offset - 0x20);
                return true;
            }

            if (offset >= 0x28 && offset <= 0x2C)
            {
                index = (int)(offset - 0x23);
                return true;
            }

            if (offset >= 0x30 && offset <= 0x34)
            {
                index = (int)(offset - 0x26);
                return true;
            }

            if (offset == 0x38)
            {
                index = 15;
                return true;
            }

            index = -1;
            return false;
        }

        private void ConsumePreparedDmaBlock()
        {
            dmaSectorPos = 0;
            dmaSectorSize = 0;

            if (!readActive || readRemaining == 0)
                return;

            readLsn++;
            if (readRemaining != 0)
                readRemaining--;

            CancelReadDataReadyEvent();
            ReadSectorTransferred(readRemaining != 0);

            if (readRemaining == 0)
            {
                readActive = false;
                readDvd = false;
                readBlockSize = 0;
                SetStatus(driveOpen ? CDVD_STATUS_PAUSE : CDVD_STATUS_TRAY_OPEN);
            }
            // With sectors left, ReadSectorTransferred armed the next read event:
            // the block DMA time if a sector is buffered, otherwise the time until
            // the next one is read plus its DMA.
        }


        private void NotifyDma3ReadComplete()
        {
            CompleteDeferredReadCommandIfReady();
        }

        private void NotifyDma3SectorCopied()
        {
            CompleteDeferredReadCommandIfReady();
        }

        private void CompleteDeferredReadCommandIfReady()
        {
            if (!readCommandWaitingForDma3 || readActive)
                return;

            byte command = readCommandWaitingCommand;
            readCommandWaitingForDma3 = false;
            readCommandWaitingCommand = 0;

            SetReady(READY_READY);
            SetStatus(driveOpen ? CDVD_STATUS_PAUSE : CDVD_STATUS_TRAY_OPEN);
            RaiseInterrupt(INTR_COMPLETE);
        }

        public bool HasNDataOut()
        {
            if (readEventPending)
                SyncReadEvent();
            return readActive && readRemaining != 0 && readDataReady;
        }

        public static int PendingDmaBlockSizeStatic()
        {
            return instance != null ? instance.PendingDmaBlockSize() : 0;
        }

        public static int PendingDmaBytesForNextTransferStatic()
        {
            return instance != null ? instance.PendingDmaBytesForNextTransfer() : 0;
        }

        private int PendingDmaBytesForNextTransfer()
        {
            return CurrentDmaBlockSize();
        }

        private int PendingDmaBlockSize()
        {
            return CurrentDmaBlockSize();
        }

        private byte PeekNextDmaOrResultByte()
        {
            // Sector bytes are DMA3-only.  Do not prepare or consume CDVD read
            // sectors from NDATAOUT register reads.
            return nResult.Count != 0 ? nResult.Peek() : (byte)0x00;
        }

        // Removed the old PrepareDmaSectorIfNeeded() cache path.  DMA3 now uses
        // CurrentDmaBlockSize() only for non-mutating BCR validation, and
        // TryGetNextDmaBlock() performs the single mutating read/copy/advance
        // transaction.

    }
}
