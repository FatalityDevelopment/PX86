using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Timers
    {
        internal void WriteState(BinaryWriter w)
        {
            StateData.Write(w, Counter);
            StateData.Write(w, Control);
            StateData.Write(w, reload);
            StateData.Write(w, phase);
        }
        internal void ReadState(BinaryReader r)
        {
            StateData.Read(r, Counter);
            StateData.Read(r, Control);
            StateData.Read(r, reload);
            StateData.Read(r, phase);
        }
    }
}
