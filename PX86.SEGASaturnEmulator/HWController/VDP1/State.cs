using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public unsafe partial class VDP1
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(framebufferWriteCount);
            writer.Write(drawBank);
            writer.Write(commandAddress);
            writer.Write(returnAddress);
            writer.Write(drawCycles);
            writer.Write(localX);
            writer.Write(localY);
            writer.Write(systemX);
            writer.Write(systemY);
            writer.Write(userLeft);
            writer.Write(userTop);
            writer.Write(userRight);
            writer.Write(userBottom);
            writer.Write(packetCount);
            writer.Write(frameControlWritten);
            writer.Write(erasedAtBlank);
            writer.Write(eraseDuringDisplay);
            writer.Write(drawing);
            writer.Write(MemoryMarshal.AsBytes(registers.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(framebufferWrites.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(framebufferIndices.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(packets.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(writes.Words.AsSpan()));
            writer.Write(writes.Count);
            writer.Write(MemoryMarshal.AsBytes(writes.Indices.AsSpan(0, writes.Count)));
        }

        internal void LoadState(BinaryReader reader)
        {
            framebufferWriteCount = reader.ReadInt32();
            drawBank = reader.ReadInt32();
            commandAddress = reader.ReadInt32();
            returnAddress = reader.ReadInt32();
            drawCycles = reader.ReadInt32();
            localX = reader.ReadInt32();
            localY = reader.ReadInt32();
            systemX = reader.ReadInt32();
            systemY = reader.ReadInt32();
            userLeft = reader.ReadInt32();
            userTop = reader.ReadInt32();
            userRight = reader.ReadInt32();
            userBottom = reader.ReadInt32();
            packetCount = reader.ReadInt32();
            if ((uint)framebufferWriteCount > (uint)framebufferIndices.Length || (uint)drawBank > 1 || (uint)packetCount > PacketCapacity) throw new InvalidDataException("Invalid Saturn VDP1 state.");
            frameControlWritten = reader.ReadBoolean();
            erasedAtBlank = reader.ReadBoolean();
            eraseDuringDisplay = reader.ReadBoolean();
            drawing = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(registers.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(framebufferWrites.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(framebufferIndices.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(packets.AsSpan()));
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
