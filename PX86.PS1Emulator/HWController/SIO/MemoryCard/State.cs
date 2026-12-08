using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.HWController
{
    public sealed partial class MemoryCard
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(command);
            writer.Write(flag);
            writer.Write(previous);
            writer.Write(checksum);
            writer.Write(writeResult);
            writer.Write(position);
            writer.Write(sector);
            writer.Write(MemoryMarshal.AsBytes(writeSector.AsSpan()));
            writer.Write(inserted);
        }

        internal void LoadState(BinaryReader reader)
        {
            command = reader.ReadByte();
            flag = reader.ReadByte();
            previous = reader.ReadByte();
            checksum = reader.ReadByte();
            writeResult = reader.ReadByte();
            position = reader.ReadInt32();
            sector = reader.ReadInt32();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(writeSector.AsSpan()));
            if (reader.ReadBoolean() != inserted)
                throw new InvalidDataException("Memory card availability differs from the saved state.");
        }
    }
}
