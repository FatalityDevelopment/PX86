using System.Runtime.InteropServices;

namespace PX86.SEGASaturnEmulator.HWController
{
    public unsafe partial class ExpansionRAM
    {
        internal void DumpState(BinaryWriter writer)
        {
            writer.Write(SizeMB);
            writer.Write(initialized);
            writer.Write(new Span<byte>(memory, Memory.RAM.SIZE_EXPANSION_RAM));

        }

        internal void LoadState(BinaryReader reader)
        {
            SizeMB = reader.ReadInt32();
            if (SizeMB != 0 && SizeMB != 1 && SizeMB != 4) throw new InvalidDataException("Invalid Saturn expansion RAM size.");
            initialized = reader.ReadBoolean();
            reader.BaseStream.ReadExactly(new Span<byte>(memory, Memory.RAM.SIZE_EXPANSION_RAM));

        }
    }
}
