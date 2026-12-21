using System.IO;
using PX86.SEGAGenesisEmulator.Memory;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Registers);
            w.Write(new ReadOnlySpan<byte>(RAM.VRAM, RAM.SIZE_VRAM));
            w.Write(new ReadOnlySpan<byte>(RAM.CRAM, RAM.SIZE_CRAM));
            w.Write(new ReadOnlySpan<byte>(RAM.VSRAM, RAM.SIZE_VSRAM));
            w.Write(address);
            w.Write(code);
            w.Write(commandPending);
            w.Write(readBuffer);
            w.Write(status);
            w.Write(verticalInterrupt);
            w.Write(horizontalInterrupt);
            w.Write(line);
            w.Write(lineCycles);
            w.Write(horizontalCounter);
            w.Write(pal);
            w.Write(Frames);
            w.Write(dmaRemaining);
            w.Write(dmaSource);
            w.Write(dmaMode);
            w.Write(dmaCycles);
            w.Write(dmaFill);
            w.Write(dmaWaiting);
            w.Write(latchedHV);
            w.Write(spriteAttributes);
            w.Write(lineHScrollA); w.Write(lineHScrollB);
            w.Write(lineVScrollA); w.Write(lineVScrollB);
        }

        internal void ReadState(BinaryReader r, bool cartridgePAL, int version)
        {
            r.BaseStream.ReadExactly(Registers);
            r.BaseStream.ReadExactly(new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM));
            r.BaseStream.ReadExactly(new Span<byte>(RAM.CRAM, RAM.SIZE_CRAM));
            r.BaseStream.ReadExactly(new Span<byte>(RAM.VSRAM, RAM.SIZE_VSRAM));
            address = r.ReadUInt16();
            code = r.ReadByte();
            commandPending = r.ReadBoolean();
            readBuffer = r.ReadUInt16();
            status = r.ReadUInt16();
            verticalInterrupt = r.ReadBoolean();
            horizontalInterrupt = r.ReadBoolean();
            line = r.ReadInt32();
            lineCycles = r.ReadInt32();
            horizontalCounter = r.ReadInt32();
            pal = r.ReadBoolean();
            Frames = r.ReadUInt64();
            dmaRemaining = r.ReadInt32();
            dmaSource = r.ReadUInt32();
            dmaMode = r.ReadInt32();
            dmaCycles = r.ReadInt32();
            dmaFill = r.ReadUInt16();
            dmaWaiting = r.ReadBoolean();
            if (version >= 5)
            {
                latchedHV = r.ReadUInt16();
                r.BaseStream.ReadExactly(spriteAttributes);
            }
            else
            {
                latchedHV = 0;
                bool h40 = (Registers[12] & 1) != 0;
                int table = (Registers[5] & (h40 ? 0x7E : 0x7F)) << 9;
                Array.Clear(spriteAttributes);
                for (int i = 0; i < (h40 ? 80 : 64); i++)
                    for (int j = 0; j < 4; j++)
                        spriteAttributes[i * 4 + j] = RAM.VRAM[(table + i * 8 + j) & 0xFFFF];
            }
            if (pal != cartridgePAL || code > 0x3F || line < 0 || line >= (pal ? 313 : 262) ||
                lineCycles < 0 || lineCycles >= ScanlineCycles || horizontalCounter < 0 || horizontalCounter > 255 ||
                dmaRemaining < 0 || dmaRemaining > 0x10000 || dmaMode < 0 || dmaMode > 3 ||
                dmaCycles < 0 || dmaCycles >= ScanlineCycles * 2)
                throw new InvalidDataException("Invalid Genesis VDP state.");
            if (version >= 8)
            {
                lineHScrollA = r.ReadUInt16(); lineHScrollB = r.ReadUInt16();
                lineVScrollA = r.ReadUInt16(); lineVScrollB = r.ReadUInt16();
            }
            else LatchLineScroll();
            RestoreGPU();
            SynchronizedCount = 0;
            UpdateNextEvent();
        }
    }
}
