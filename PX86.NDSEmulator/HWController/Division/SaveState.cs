using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Division
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Control);
            w.Write(Numerator);
            w.Write(Denominator);
            w.Write(Quotient);
            w.Write(Remainder);
            w.Write(cyclesRemaining);
        }
        internal void ReadState(BinaryReader r)
        {
            Control = r.ReadUInt16();
            Numerator = r.ReadUInt64();
            Denominator = r.ReadUInt64();
            Quotient = r.ReadUInt64();
            Remainder = r.ReadUInt64();
            cyclesRemaining = r.ReadInt32();
        }
    }
}
