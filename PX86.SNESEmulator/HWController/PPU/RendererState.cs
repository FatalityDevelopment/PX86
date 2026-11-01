using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed unsafe partial class PPUVulkan
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(VBlankStartCount);
            writer.Write(videoCount);
            writer.Write(lineStart);
            writer.Write(nextLine);
            writer.Write(frameLines);
            writer.Write(frameInterlace);
            writer.Write(nextHDMA);
            writer.Write(lastIRQTimestamp);
            writer.Write(scanline);
            writer.Write(joypadEndCount);
            writer.Write(nextJoypadClock);
            writer.Write(joypadBits);
            writer.Write(nextRefresh);
            writer.Write(field);
            writer.Write(lineColorState);
            writer.Write(lineBGState);
            writer.Write(lineWindowState);
            writer.Write(lineExtraState);
            writer.Write(lineMemoryState);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            VBlankStartCount = reader.ReadUInt64();
            videoCount = reader.ReadInt64();
            lineStart = reader.ReadInt64();
            nextLine = reader.ReadInt64();
            frameLines = reader.ReadInt32();
            frameInterlace = reader.ReadBoolean();
            nextHDMA = reader.ReadInt64();
            lastIRQTimestamp = reader.ReadInt64();
            scanline = reader.ReadInt32();
            joypadEndCount = reader.ReadInt64();
            nextJoypadClock = reader.ReadInt64();
            joypadBits = reader.ReadInt32();
            nextRefresh = reader.ReadInt64();
            field = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(lineColorState);
            reader.BaseStream.ReadExactly(lineBGState);
            reader.BaseStream.ReadExactly(lineWindowState);
            reader.BaseStream.ReadExactly(lineExtraState);
            reader.BaseStream.ReadExactly(lineMemoryState);
        }
    }
}
