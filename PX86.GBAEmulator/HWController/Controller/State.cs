using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class Controller
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(Keys);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            Keys = reader.ReadUInt16();
        }
    }
}
