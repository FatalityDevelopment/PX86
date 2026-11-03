using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed partial class RDRAM
    {
        internal void WriteState(BinaryWriter w) { foreach (uint reg in registers) w.Write(reg); }
        internal void ReadState(BinaryReader r)
        {
            for (int i = 0; i < registers.GetLength(0); i++)
                for (int j = 0; j < registers.GetLength(1); j++)
                    registers[i, j] = r.ReadUInt32();
            UpdateCalibration();
        }
    }
}
