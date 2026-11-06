using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PI
    {
        internal void WriteState(BinaryWriter writer)
        {
            foreach (uint register in Registers)
                writer.Write(register);
            writer.Write(dmaCycles);
        }

        internal void ReadState(BinaryReader reader, int version)
        {
            for (int i = 0; i < Registers.Length; i++)
                Registers[i] = reader.ReadUInt32();

            remaining = 0;
            dmaCycles = version >= 21 ? reader.ReadInt64() : 0;
            if (version < 21)
                Registers[4] &= ~1u;
            if (version < 20)
            {
                remaining = reader.ReadUInt32();
                toCartridge = reader.ReadBoolean();
                reader.ReadInt64();
                if (remaining != 0)
                {
                    Transfer();
                    Registers[4] = (Registers[4] & ~1u) | 8u;
                    bus.mi.Pending |= MI.PI;
                }
            }
        }
    }
}
