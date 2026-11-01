using System;
using System.IO;

namespace PX86.GBAEmulator.HWController
{
    public sealed partial class CPUIO
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(IE);
            writer.Write(IF);
            writer.Write(WAITCNT);
            writer.Write(IME);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            IE = reader.ReadUInt16();
            IF = reader.ReadUInt16();
            WAITCNT = reader.ReadUInt16();
            IME = reader.ReadBoolean();
        }
    }
}
