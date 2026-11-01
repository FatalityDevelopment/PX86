using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed unsafe partial class DMAC
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(HDMAChannels);
            writer.Write(HDMAActive);
            writer.Write(dmaActive);
            writer.Write(Registers);
            writer.Write(linesRemaining);
            foreach (var value in repeat) writer.Write(value);
            foreach (var value in transfer) writer.Write(value);
            writer.Write(HDMACompleted);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            HDMAChannels = reader.ReadByte();
            HDMAActive = reader.ReadByte();
            dmaActive = reader.ReadByte();
            reader.BaseStream.ReadExactly(Registers);
            reader.BaseStream.ReadExactly(linesRemaining);
            for (int i = 0; i < repeat.Length; i++) repeat[i] = reader.ReadBoolean();
            for (int i = 0; i < transfer.Length; i++) transfer[i] = reader.ReadBoolean();
            HDMACompleted = stream.Position < stream.Length ? reader.ReadByte() : (byte)(HDMAChannels & ~HDMAActive);
        }
    }
}
