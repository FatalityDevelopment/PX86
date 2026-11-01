using System;
using System.IO;

namespace PX86.SNESEmulator.HWController
{
    public sealed partial class APUPorts
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
            writer.Write(DSPAddress);
            writer.Write(CPUToAPU);
            writer.Write(APUToCPU);
            writer.Write(DSPRegisters);
            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
            DSPAddress = reader.ReadByte();
            reader.BaseStream.ReadExactly(CPUToAPU);
            reader.BaseStream.ReadExactly(APUToCPU);
            reader.BaseStream.ReadExactly(DSPRegisters);
        }
    }
}
