using System.IO;

namespace PX86.GBCEmulator.HWController
{
    public sealed unsafe partial class PPU 
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(dot);
            writer.Write(physicalLine);
            writer.Write(offCycles);
            writer.Write(windowLine);
            writer.Write(statSignal);
            writer.Write(windowTriggered);
            writer.Write(Mode);
            writer.Write(Frames);
            writer.Write(hblankDot);
            writer.Write(pixelCount);
            writer.Write(renderedX);
            writer.Write(renderedLine);
            writer.Write(fetchDelay);
            writer.Write(scrollFine);
            writer.Write(spriteCount);
            writer.Write(spriteCursor);
            writer.Write(previousSpriteTile);
            writer.Write(windowStarted);
            foreach (int x in spritePositions) writer.Write(x);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            dot = reader.ReadInt32();
            physicalLine = reader.ReadInt32();
            offCycles = reader.ReadInt32();
            windowLine = reader.ReadInt32();
            statSignal = reader.ReadBoolean();
            windowTriggered = reader.ReadBoolean();
            Mode = reader.ReadInt32();
            Frames = reader.ReadUInt64();
            hblankDot = stream.Position < stream.Length ? reader.ReadInt32() : 252 + (bus.Registers[0x43] & 7);
            if (stream.Position < stream.Length)
            {
                pixelCount = reader.ReadInt32();
                renderedX = reader.ReadInt32();
                renderedLine = reader.ReadInt32();
                fetchDelay = reader.ReadInt32();
                scrollFine = reader.ReadInt32();
                spriteCount = reader.ReadInt32();
                spriteCursor = reader.ReadInt32();
                previousSpriteTile = reader.ReadInt32();
                windowStarted = reader.ReadBoolean();
                for (int i = 0; i < spritePositions.Length; i++) spritePositions[i] = reader.ReadInt32();
            }
            else
            {
                scrollFine = bus.Registers[0x43] & 7;
                pixelCount = Math.Clamp(dot - 92 - scrollFine, 0, ScreenWidth);
                renderedX = pixelCount;
                renderedLine = physicalLine;
                fetchDelay = Math.Max(0, 92 + scrollFine - dot);
                spriteCount = spriteCursor = 0;
                previousSpriteTile = int.MinValue;
                windowStarted = false;
            }
            int restoredMode = Mode;
            Mode = 0;
            Array.Clear(gpuWords);
            Array.Clear(dirty);
            dirtyWordCount = 0;
            commandCount = 1;
            commands[0] = new GPUCommand(uint.MaxValue, 0);
            for (int i = 0; i < Memory.RAM.SIZE_VRAM; i++)
                RecordWrite(i, bus.ram.VRAM[i]);
            for (int i = 0; i < Memory.RAM.SIZE_OAM; i++)
                RecordWrite(0x4000 + i, bus.ram.OAM[i]);
            for (int i = 0; i < Memory.RAM.SIZE_Palette; i++)
                RecordWrite(0x40A0 + i, bus.ram.Palette[i]);
            Mode = restoredMode;
        }
    }
}
