using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed partial class RI
    {
        internal void WriteState(BinaryWriter w) { foreach (uint reg in registers) w.Write(reg); }
        internal void ReadState(BinaryReader r)
        {
            for (int i = 0; i < registers.Length; i++) registers[i] = r.ReadUInt32();
        }
    }
}
