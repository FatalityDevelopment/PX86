using System;
using System.IO;

namespace PX86.NESEmulator.Memory
{
    public sealed unsafe partial class Bus
    {
        public byte[] DumpState()
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream);
                writer.Write(Cycles);
                writer.Write(openBus);
                writer.Write(new ReadOnlySpan<byte>(ram.WRAM, RAM.SIZE_WRAM));
                writer.Write(new ReadOnlySpan<byte>(ram.VRAM, RAM.SIZE_VRAM));
                writer.Write(new ReadOnlySpan<byte>(ram.OAM, RAM.SIZE_OAM));
                writer.Write(new ReadOnlySpan<byte>(ram.Palette, RAM.SIZE_Palette));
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
                reader.ReadExactly(new Span<byte>(ram.WRAM, RAM.SIZE_WRAM));
                reader.ReadExactly(new Span<byte>(ram.VRAM, RAM.SIZE_VRAM));
                reader.ReadExactly(new Span<byte>(ram.OAM, RAM.SIZE_OAM));
                reader.ReadExactly(new Span<byte>(ram.Palette, RAM.SIZE_Palette));
                DMAStallCycles = stream.Position < stream.Length ? reader.ReadInt64() : 0;
                oamDMAPage = stream.Position < stream.Length ? reader.ReadInt32() : -1;

        }
    }
}
