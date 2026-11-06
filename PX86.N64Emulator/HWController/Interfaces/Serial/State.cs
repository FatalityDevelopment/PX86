using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class SI
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(DramAddress); w.Write(Status);
        }
        internal void ReadState(BinaryReader r, int version)
        {
            DramAddress = r.ReadUInt32(); Status = r.ReadUInt32();
            if (version < 20)
            {
                long remaining = r.ReadInt64();
                bool toPif = r.ReadBoolean();
                if (remaining > 0)
                    Transfer(toPif);
            }
        }
    }
}
