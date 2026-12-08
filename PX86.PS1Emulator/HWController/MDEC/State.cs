using System.Runtime.InteropServices;

namespace PX86.PS1Emulator.HWController
{
    public sealed partial class MDEC
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(command);
            writer.Write(control);
            writer.Write(last);
            writer.Write(remaining);
            writer.Write(parameter);
            writer.Write(block);
            writer.Write(coefficient);
            writer.Write(qScale);
            writer.Write(outputWord);
            writer.Write(busy);
            writer.Write(MemoryMarshal.AsBytes(quant.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(scale.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(coefficients.AsSpan()));
            writer.Write(MemoryMarshal.AsBytes(intermediate.AsSpan()));
            for (int y = 0; y < blocks.GetLength(0); y++)
                for (int x = 0; x < blocks.GetLength(1); x++)
                    writer.Write(blocks[y, x]);
            writer.Write(output.Count);
            foreach (uint value in output)
                writer.Write(value);
            writer.Write(decodeTicks);
            writer.Write(halfPending);
            writer.Write(pendingHalf);
            writer.Write(input.Count);
            foreach (uint value in input) writer.Write(value);
        }

        internal void LoadState(BinaryReader reader, int version)
        {
            command = reader.ReadUInt32();
            control = reader.ReadUInt32();
            last = reader.ReadUInt32();
            remaining = reader.ReadInt32();
            parameter = reader.ReadInt32();
            block = reader.ReadInt32();
            coefficient = reader.ReadInt32();
            qScale = reader.ReadInt32();
            outputWord = reader.ReadInt32();
            busy = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(quant.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(scale.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(coefficients.AsSpan()));
            reader.BaseStream.ReadExactly(MemoryMarshal.AsBytes(intermediate.AsSpan()));
            for (int y = 0; y < blocks.GetLength(0); y++)
                for (int x = 0; x < blocks.GetLength(1); x++)
                    blocks[y, x] = reader.ReadInt32();
            int words = reader.ReadInt32();
            if (words < 0 || words > 0x100000)
                throw new InvalidDataException("Invalid MDEC FIFO.");
            output.Clear();
            for (int i = 0; i < words; i++)
                output.Enqueue(reader.ReadUInt32());
            input.Clear();
            decodeTicks = 0;
            halfPending = false;
            pendingHalf = 0;
            if (version >= 4)
            {
                decodeTicks = reader.ReadInt32();
                halfPending = reader.ReadBoolean();
                pendingHalf = reader.ReadUInt16();
                int queued = reader.ReadInt32();
                if (queued < 0 || queued > 0x100000 || decodeTicks < 0 || decodeTicks > 2688)
                    throw new InvalidDataException("Invalid MDEC input state.");
                for (int i = 0; i < queued; i++) input.Enqueue(reader.ReadUInt32());
            }
        }
    }
}
