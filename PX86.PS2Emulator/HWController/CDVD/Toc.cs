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
        public bool TryGetDiscBootPath(out string bootPath)
        {
            bootPath = null;

            if (!TryReadIsoFile("SYSTEM.CNF;1", out byte[] bytes) ||
                bytes == null ||
                bytes.Length == 0)
            {
                if (!TryReadIsoFile("\\SYSTEM.CNF;1", out bytes) ||
                    bytes == null ||
                    bytes.Length == 0)
                    return false;
            }

            string text = System.Text.Encoding.ASCII.GetString(bytes);

            foreach (string rawLine in text.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None))
            {
                string line = rawLine.Trim();

                if (line.Length == 0)
                    continue;

                int comment = line.IndexOf('#');
                if (comment >= 0)
                    line = line.Substring(0, comment).Trim();

                if (!line.StartsWith("BOOT2", StringComparison.OrdinalIgnoreCase))
                    continue;

                int eq = line.IndexOf('=');
                if (eq < 0)
                    continue;

                string value = line.Substring(eq + 1).Trim();

                if (value.Length == 0)
                    continue;

                bootPath = value.Replace('/', '\\');

                if (!bootPath.StartsWith("cdrom0:", StringComparison.OrdinalIgnoreCase) &&
                    !bootPath.StartsWith("cdrom:", StringComparison.OrdinalIgnoreCase))
                {
                    if (bootPath.StartsWith("\\"))
                        bootPath = "cdrom0:" + bootPath;
                    else
                        bootPath = "cdrom0:\\" + bootPath;
                }

                return true;
            }

            return false;
        }
        private void WriteIop8Direct(uint addr, byte value)
        {
            uint masked = addr & 0x001FFFFFu;
            uint index = masked >> 2;
            int shift = (int)((masked & 3u) * 8u);
            uint mask = 0xFFu << shift;

            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + masked, 1, true);
            RAM.IOP[index] = (RAM.IOP[index] & ~mask) | ((uint)value << shift);
            DmaTrace.NoteWord(RAM.IOP, masked, 1, value);
        }

        private void InvalidateIopRange(uint addr, uint byteCount)
        {
            if (byteCount == 0)
                return;

            const uint ramBytes = 0x00200000u;
            uint startByte = addr & (ramBytes - 1u);
            uint firstBytes = Math.Min(byteCount, ramBytes - startByte);
            int start = (int)(startByte >> 2);
            int words = (int)((firstBytes + 3u) >> 2);
            hw.iop.InvalidateICacheWriteRange(start, words, RAM.IOP);

            uint remaining = byteCount - firstBytes;
            if (remaining != 0)
            {
                words = (int)((remaining + 3u) >> 2);
                hw.iop.InvalidateICacheWriteRange(0, words, RAM.IOP);
            }
        }

        private void CompleteDma3ImmediateForToc()
        {
            Dmac_IOP.CompleteDMA(3);
        }

        private static byte Bcd(int value) => (byte)((value / 10 << 4) | value % 10);

        private static void TocEntry(Span<byte> entry, bool audio, byte point, byte minute, byte second, byte frame)
        {
            entry[0] = audio ? (byte)0x01 : (byte)0x41;
            entry[2] = point;
            entry[7] = minute;
            entry[8] = second;
            entry[9] = frame;
        }

        private static void TocEntry(Span<byte> entry, bool audio, byte point, int lba)
        {
            lba += 150;
            TocEntry(entry, audio, point, Bcd(lba / 4500), Bcd(lba / 75 % 60), Bcd(lba % 75));
        }

        // The lead-in entries of a CD: first track, last track, lead-out, then each track's start.
        private byte[] BuildCdToc()
        {
            byte[] toc = new byte[1024];
            int count = cue?.Tracks.Count ?? 1;
            TocEntry(toc, false, 0xA0, 0x01, 0x20, 0);
            TocEntry(toc.AsSpan(10), false, 0xA1, Bcd(count), 0, 0);
            TocEntry(toc.AsSpan(20), false, 0xA2, cue?.Sectors ?? (int)GetLastDiscSector() + 1);
            for (int i = 0; i < count; i++)
                TocEntry(toc.AsSpan(30 + i * 10), cue?.Tracks[i].Audio == true, Bcd(i + 1), cue?.Tracks[i].Start ?? 0);
            return toc;
        }

        private void BuildTocResult()
        {
            if (discType == CDVD_DISC_PS2_CD)
            {
                WriteToc(BuildCdToc());
                return;
            }

            byte[] toc = new byte[2048];
            bool dualLayer = dvdLayer1Start != 0;

            // READ DVD STRUCTURE format 0. Flat dual-layer images use PTP
            // addressing, matching the layer-relative IDs in DVD DMA headers.
            toc[0] = dualLayer ? (byte)0x24 : (byte)0x04;
            toc[1] = 0x02;
            toc[2] = 0xF2;
            toc[3] = 0x00;
            toc[4] = dualLayer ? (byte)0x41 : (byte)0x86;
            toc[5] = dualLayer ? (byte)0x95 : (byte)0x72;

            toc[12] = 0x01;
            toc[13] = 0x02;
            toc[14] = dualLayer ? (byte)0x21 : (byte)0x01;
            toc[15] = dualLayer ? (byte)0x10 : (byte)0x00;

            // Data area start = physical sector 0x030000 (fixed, per format).
            toc[16] = 0x00;
            toc[17] = 0x03;
            toc[18] = 0x00;
            toc[19] = 0x00;

            // The driver derives the second volume's base from the layer-0 end.
            uint maxLsn = (dualLayer ? dvdLayer1Start - 1u : GetLastDiscSector()) + 0x030000u;
            toc[20] = (byte)((maxLsn >> 24) & 0xFF);
            toc[21] = (byte)((maxLsn >> 16) & 0xFF);
            toc[22] = (byte)((maxLsn >> 8) & 0xFF);
            toc[23] = (byte)(maxLsn & 0xFF);
            WriteToc(toc);
        }

        private void WriteToc(byte[] toc)
        {
            const uint dma3Base = 0x0B0u;
            uint madr = RAM.IOP_HW_REGS[(dma3Base + 0x0u) >> 2] & 0x001FFFFFu;
            for (int i = 0; i < toc.Length; i++)
                WriteIop8Direct(madr + (uint)i, toc[i]);
            InvalidateIopRange(madr, (uint)toc.Length);

            CompleteDma3ImmediateForToc();
        }

        private uint GetLastDiscSector()
        {
            if (mountedDriveMode && virtualIsoReady)
            {
                uint last = 0;
                foreach (VirtualFileExtent ext in virtualFileExtents)
                {
                    uint end = ext.StartLba + ext.SectorCount;
                    if (end > last)
                        last = end;
                }
                return last != 0 ? last - 1u : 0u;
            }

            if (driveLength > 0)
            {
                long sectors = driveLength / Math.Max(1, rawSectorSize);
                if (sectors <= 0)
                    return 0u;
                if (sectors > uint.MaxValue)
                    return uint.MaxValue;
                return (uint)(sectors - 1);
            }

            return 0u;
        }

        private void RaiseInterrupt(byte reason)
        {
            CDVD_REGS8[INTR_STAT] |= reason;
            IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.CDVD);
        }

        private static uint ReadU32LE(byte[] buffer, int offset)
        {
            if (buffer == null || offset < 0 || offset + 3 >= buffer.Length)
                return 0u;

            return (uint)buffer[offset + 0] |
                   ((uint)buffer[offset + 1] << 8) |
                   ((uint)buffer[offset + 2] << 16) |
                   ((uint)buffer[offset + 3] << 24);
        }

        private void EnqueueNvram(int offset, int count)
        {
            for (int i = 0; i < count; i++)
                sResult.Enqueue(NvmBytes[(offset + i) & (NvmBytes.Length - 1)]);
        }

    }
}
