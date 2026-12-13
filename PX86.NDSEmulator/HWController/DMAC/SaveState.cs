using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class DMAC
    {
        internal void WriteState(BinaryWriter w)
        {
            StateData.Write(w, Source);
            StateData.Write(w, Destination);
            StateData.Write(w, Control);
            StateData.Write(w, source);
            StateData.Write(w, destination);
            StateData.Write(w, remaining);
            StateData.Write(w, enablePC);
            StateData.Write(w, enableControl);
            StateData.Write(w, initialSource);
            StateData.Write(w, initialDestination);
            w.Write(pendingMask);
            StateData.Write(w, geometryBurst);
            w.Write(stalledChannel);
        }
        internal void ReadState(BinaryReader r)
        {
            StateData.Read(r, Source);
            StateData.Read(r, Destination);
            StateData.Read(r, Control);
            StateData.Read(r, source);
            StateData.Read(r, destination);
            StateData.Read(r, remaining);
            StateData.Read(r, enablePC);
            StateData.Read(r, enableControl);
            StateData.Read(r, initialSource);
            StateData.Read(r, initialDestination);
            pendingMask = r.ReadUInt32();
            StateData.Read(r, geometryBurst);
            stalledChannel = r.ReadInt32();
            LastError = string.Empty;
        }
    }
}
