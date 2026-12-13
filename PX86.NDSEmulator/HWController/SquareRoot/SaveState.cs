using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SquareRoot
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Control);
            w.Write(Parameter);
            w.Write(Result);
            w.Write(cyclesRemaining);
        }
        internal void ReadState(BinaryReader r)
        {
            Control = r.ReadUInt16();
            Parameter = r.ReadUInt64();
            Result = r.ReadUInt32();
            cyclesRemaining = r.ReadInt32();
        }
    }
}
