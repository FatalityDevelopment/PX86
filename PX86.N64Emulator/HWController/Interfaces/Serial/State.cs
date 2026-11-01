using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class SI
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(DramAddress); w.Write(Status); w.Write(cyclesRemaining); w.Write(toPif);
        }
        internal void ReadState(BinaryReader r, int version)
        {
            DramAddress = r.ReadUInt32(); Status = r.ReadUInt32();
            cyclesRemaining = r.ReadInt64(); toPif = r.ReadBoolean();
            if (version < 3)
                cyclesRemaining = (cyclesRemaining * 2 + 11) / 12;
        }
    }
}
