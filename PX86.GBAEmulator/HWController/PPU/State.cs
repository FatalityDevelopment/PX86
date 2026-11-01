using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed unsafe partial class PPU
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(line);
            writer.Write(dot);
            writer.Write(Frames);
            writer.Write(FrameState);
            foreach (var value in ReferenceX) writer.Write(value);
            foreach (var value in ReferenceY) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            line = reader.ReadInt32();
            dot = reader.ReadInt32();
            Frames = reader.ReadUInt64();
            reader.BaseStream.ReadExactly(FrameState);
            for (int i = 0; i < ReferenceX.Length; i++) ReferenceX[i] = reader.ReadInt32();
            for (int i = 0; i < ReferenceY.Length; i++) ReferenceY[i] = reader.ReadInt32();
        }
    }
}
