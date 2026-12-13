using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Wifi
    {
        internal void WriteState(BinaryWriter w)
        {
            StateData.Write(w, registers);
            StateData.Write(w, baseband);
            StateData.Write(w, rf);
            w.Write(powered);
            w.Write(lite);
            w.Write(irq);
            w.Write(rfType);
            w.Write(bbCycles);
            w.Write(rfCycles);
            w.Write(bbCommand);
            w.Write(random);
            w.Write(rfCommand);
            w.Write(counter);
            w.Write(compare);
            w.Write(clockRemainder);
        }
        internal void ReadState(BinaryReader r)
        {
            StateData.Read(r, registers);
            StateData.Read(r, baseband);
            StateData.Read(r, rf);
            powered = r.ReadBoolean();
            lite = r.ReadBoolean();
            irq = r.ReadBoolean();
            rfType = r.ReadInt32();
            bbCycles = r.ReadInt32();
            rfCycles = r.ReadInt32();
            bbCommand = r.ReadUInt16();
            random = r.ReadUInt16();
            rfCommand = r.ReadUInt32();
            counter = r.ReadUInt64();
            compare = r.ReadUInt64();
            clockRemainder = r.ReadInt64();
        }
    }
}
