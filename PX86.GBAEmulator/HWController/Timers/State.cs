using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Timers
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(activeMask);
            foreach (var value in reload) writer.Write(value);
            foreach (var value in phase) writer.Write(value);
            foreach (var value in Counter) writer.Write(value);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            activeMask = reader.ReadUInt32();
            for (int i = 0; i < reload.Length; i++) reload[i] = reader.ReadUInt16();
            for (int i = 0; i < phase.Length; i++) phase[i] = reader.ReadInt32();
            for (int i = 0; i < Counter.Length; i++) Counter[i] = reader.ReadUInt16();
        }
    }
}
