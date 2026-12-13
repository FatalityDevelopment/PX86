using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class CPUIO
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(IE);
            w.Write(IF);
            w.Write(IME);
        }
        internal void ReadState(BinaryReader r)
        {
            IE = r.ReadUInt32();
            IF = r.ReadUInt32();
            IME = r.ReadBoolean();
        }
    }
}
