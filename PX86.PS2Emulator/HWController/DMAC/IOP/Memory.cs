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
        // IOP RAM access for the IOP DMA channels: byte/word reads and writes that
        // invalidate the IOP instruction cache over what they write.
        private static byte ReadIop8(uint addr)
        {
            uint masked = addr & 0x001FFFFFu;
            uint word = RAM.IOP[masked >> 2];
            int shift = (int)((masked & 3u) * 8u);
            return (byte)(word >> shift);
        }

        private static uint ReadIop32(uint addr)
        {
            return RAM.IOP[(addr & 0x001FFFFFu) >> 2];
        }

        private static uint DecodeBcrWords(uint bcr)
        {
            return (bcr & 0xFFFFu) * ((bcr >> 16) & 0xFFFFu);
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

        private static void WriteIop32(uint addr, uint value)
        {
            uint masked = addr & 0x001FFFFFu;
            RAM.IOP[masked >> 2] = value;
            instance.hw.iop.InvalidateICacheWriteRange((int)(masked >> 2), 1, RAM.IOP);
            DmaTrace.NoteWord(RAM.IOP, masked, 4, value);
        }

        private static void WriteIop8(uint addr, byte value)
        {
            uint masked = addr & 0x001FFFFFu;
            uint index = masked >> 2;
            int shift = (int)((masked & 3u) * 8u);
            uint mask = 0xFFu << shift;

            RAM.IOP[index] = (RAM.IOP[index] & ~mask) | ((uint)value << shift);
            instance.hw.iop.InvalidateICacheWriteRange((int)index, 1, RAM.IOP);
            DmaTrace.NoteWord(RAM.IOP, masked, 1, value);
        }
    }
}
