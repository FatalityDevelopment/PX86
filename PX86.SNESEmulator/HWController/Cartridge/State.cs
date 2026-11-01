using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class Cartridge
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(SRAM.AsSpan(0, SRAMSize));
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            reader.BaseStream.ReadExactly(SRAM.AsSpan(0, SRAMSize));
        }
    }
}
