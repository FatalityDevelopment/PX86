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
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + masked, 1, false);
            uint word = RAM.IOP[masked >> 2];
            int shift = (int)((masked & 3u) * 8u);
            return (byte)(word >> shift);
        }

        private static uint ReadIop32(uint addr)
        {
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + (addr & 0x001FFFFCu), 4, false);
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
            IopInvalidateNative.Build(instance.hw.iop);
            IopInvalidateNative.Invalidate(addr, byteCount);
        }

        private static void WriteIop32(uint addr, uint value)
        {
            uint masked = addr & 0x001FFFFFu;
            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + (masked & ~3u), 4, true);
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

            global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaAccess((byte*)RAM.IOP + masked, 1, true);
            RAM.IOP[index] = (RAM.IOP[index] & ~mask) | ((uint)value << shift);
            instance.hw.iop.InvalidateICacheWriteRange((int)index, 1, RAM.IOP);
            DmaTrace.NoteWord(RAM.IOP, masked, 1, value);
        }
    }
}
