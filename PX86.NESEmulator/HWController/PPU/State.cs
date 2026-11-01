using System;
using System.IO;
using System.Collections.Generic;

namespace PX86.NESEmulator.HWController
{
    public sealed partial class PPU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
                writer.Write(scanline);
                writer.Write(dot);
                writer.Write(oddFrame);
                writer.Write(latch);
                writer.Write(nmiLine);
                writer.Write(v);
                writer.Write(t);
                writer.Write(fineX);
                writer.Write(buffered);
                writer.Write(openBus);
                writer.Write(control);
                writer.Write(mask);
                writer.Write(status);
                writer.Write(oamAddress);
                writer.Write(scrollX);
                writer.Write(scrollY);
                writer.Write(Frames);
                writer.Write(NMI);
                writer.Write(lineV);
                writer.Write(lineFineX);
                writer.Write(a12High);
                writer.Write(a12LowDots);
                writer.Write(spritePatternBanks);
                writer.Write(lineStart);
                writer.Write(lineOrigin);
                writer.Write(evaluationSprite);
                writer.Write(evaluationByte);
                writer.Write(evaluationCount);

            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
                scanline = reader.ReadInt32();
                dot = reader.ReadInt32();
                oddFrame = reader.ReadBoolean();
                latch = reader.ReadBoolean();
                nmiLine = reader.ReadBoolean();
                v = reader.ReadUInt16();
                t = reader.ReadUInt16();
                fineX = reader.ReadByte();
                buffered = reader.ReadByte();
                openBus = reader.ReadByte();
                control = reader.ReadByte();
                mask = reader.ReadByte();
                status = reader.ReadByte();
                oamAddress = reader.ReadByte();
                scrollX = reader.ReadByte();
                scrollY = reader.ReadByte();
                Frames = reader.ReadUInt64();
                NMI = reader.ReadBoolean();
                // Existing v2 states have no scanline latch; reconstruct on the next pre-render.
                lineV = stream.Length - stream.Position >= 3 ? reader.ReadUInt16() : v;
                lineFineX = stream.Length - stream.Position >= 1 ? reader.ReadByte() : fineX;
                a12High = stream.Length - stream.Position >= 1 && reader.ReadBoolean();
                a12LowDots = stream.Length - stream.Position >= 4 ? reader.ReadInt32() : 16;
                a12LowDots = Math.Clamp(a12LowDots, 0, 16);
                Array.Fill(spritePatternBanks, (byte)1);
                if (stream.Length - stream.Position >= spritePatternBanks.Length)
                    reader.Read(spritePatternBanks, 0, spritePatternBanks.Length);
                lineStart = stream.Length - stream.Position >= 4 ? reader.ReadInt32() : 0;
                lineOrigin = stream.Length - stream.Position >= 4 ? reader.ReadInt32() : 0;
                lineStart = Math.Clamp(lineStart, 0, 256);
                lineOrigin = Math.Clamp(lineOrigin, 0, 255);
                evaluationSprite = stream.Length - stream.Position >= 4 ? reader.ReadInt32() : 0;
                evaluationByte = stream.Length - stream.Position >= 4 ? reader.ReadInt32() : 0;
                evaluationCount = stream.Length - stream.Position >= 4 ? reader.ReadInt32() : 0;
            // Vulkan handles are never serialized. Rebuild all GPU state from PPU/CHR/VRAM.
            Array.Clear(gpuWords);
            Array.Clear(dirty);
            dirtyWordCount = 0;
            Array.Clear(dirtyNametable);
            dirtyNametableCount = 0;
            Array.Fill(nametableBases, -1);
            gpuMemoryDirty = true;
            commandCount = 1;
            commands[0] = new GPUCommand(uint.MaxValue, 0);
            chrDirty = true;
        }
    }
}
