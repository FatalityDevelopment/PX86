using System;
using System.IO;

namespace PX86.NESEmulator.Memory
{
    public sealed partial class Bus
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
                writer.Write(Cycles);
                writer.Write(openBus);
                writer.Write(ram.WRAM);
                writer.Write(ram.VRAM);
                writer.Write(ram.OAM);
                writer.Write(ram.Palette);
                writer.Write(DMAStallCycles);
                writer.Write(oamDMAPage);

            return stream.ToArray();
        }

        public void LoadState(byte[] data)
        {
            using var stream = new MemoryStream(data, false);
            using var reader = new BinaryReader(stream);
                Cycles = reader.ReadInt64();
                openBus = reader.ReadByte();
                reader.ReadExactly(ram.WRAM);
                reader.ReadExactly(ram.VRAM);
                reader.ReadExactly(ram.OAM);
                reader.ReadExactly(ram.Palette);
                DMAStallCycles = stream.Position < stream.Length ? reader.ReadInt64() : 0;
                oamDMAPage = stream.Position < stream.Length ? reader.ReadInt32() : -1;

        }
    }
}
