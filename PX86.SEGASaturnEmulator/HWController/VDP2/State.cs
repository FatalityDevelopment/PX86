using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public unsafe partial class VDP2
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(hblank);
            writer.Write(fieldChangePending);
            writer.Write(oddField);
            writer.Write(Pal);
            writer.Write(Clock352);
            writer.Write(Frames);
            writer.Write(linePhase);
            writer.Write(line);
            writer.Write(fieldVisibleLines);
            writer.Write(MemoryMarshal.AsBytes(registers.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(writes.Words.AsSpan()));
            writer.Write(writes.Count);
            writer.Write(MemoryMarshal.AsBytes(writes.Indices.AsSpan(0, writes.Count)));
        }

        internal void LoadState(BinaryReader reader)
        {
            hblank = reader.ReadBoolean();
            fieldChangePending = reader.ReadBoolean();
            oddField = reader.ReadBoolean();
            Pal = reader.ReadBoolean();
            Clock352 = reader.ReadBoolean();
            Frames = reader.ReadUInt64();
            linePhase = reader.ReadInt64();
            line = reader.ReadInt32();
            fieldVisibleLines = reader.ReadInt32();
            if (fieldVisibleLines is not (224 or 240 or 256 or MonitorLines)) throw new InvalidDataException("Invalid Saturn field height.");
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(registers.AsSpan()));
            writes.Reset();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(writes.Words.AsSpan()));
            int count = reader.ReadInt32();
            if (count < 0 || count > writes.Words.Length) throw new InvalidDataException("Invalid Saturn video write count.");
            for (int i = 0; i < count; i++)
            {
                int index = reader.ReadInt32();
                if ((uint)index >= (uint)writes.Words.Length) throw new InvalidDataException("Invalid Saturn video write index.");
                writes.Write(index * 4, writes.Words[index], 4, false);
            }
            Error = string.Empty;

        }
    }
}
