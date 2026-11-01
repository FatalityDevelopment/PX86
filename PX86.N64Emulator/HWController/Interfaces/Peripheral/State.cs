using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class PIF
    {
        internal void WriteState(BinaryWriter writer)
        {
            writer.Write(data);
        }

        internal void ReadState(BinaryReader reader)
        {
            reader.BaseStream.ReadExactly(data);
        }
    }
}
