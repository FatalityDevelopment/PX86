using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Touchscreen
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(result);
            w.Write(Microphone);
            w.Write(position);
            w.Write(contact);
            w.Write(adcX1);
            w.Write(adcY1);
            w.Write(adcX2);
            w.Write(adcY2);
            w.Write(screenX1);
            w.Write(screenY1);
            w.Write(screenX2);
            w.Write(screenY2);
            w.Write(IsLite);
            w.Write(PenIRQEnabled);
        }
        internal void ReadState(BinaryReader r)
        {
            result = r.ReadUInt16();
            Microphone = r.ReadUInt16();
            position = r.ReadInt32();
            contact = r.ReadInt32();
            adcX1 = r.ReadInt32();
            adcY1 = r.ReadInt32();
            adcX2 = r.ReadInt32();
            adcY2 = r.ReadInt32();
            screenX1 = r.ReadInt32();
            screenY1 = r.ReadInt32();
            screenX2 = r.ReadInt32();
            screenY2 = r.ReadInt32();
            IsLite = r.ReadBoolean();
            PenIRQEnabled = r.ReadBoolean();
        }
    }
}
