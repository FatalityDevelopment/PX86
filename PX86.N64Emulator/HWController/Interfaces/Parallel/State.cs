using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PI
    {
        internal void WriteState(BinaryWriter writer)
        {
            foreach (uint register in Registers)
                writer.Write(register);

            writer.Write(remaining);
            writer.Write(toCartridge);
            writer.Write(phase);
        }

        internal void ReadState(BinaryReader reader, int version)
        {
            for (int i = 0; i < Registers.Length; i++)
                Registers[i] = reader.ReadUInt32();

            remaining = reader.ReadUInt32();
            toCartridge = reader.ReadBoolean();
            phase = reader.ReadInt64();
            if (version < 3)
                phase = phase * 2 / 3;
        }
    }
}
