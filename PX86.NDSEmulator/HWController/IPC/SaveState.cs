using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class IPC
    {
        internal void WriteState(BinaryWriter w)
        {
            StateData.Write(w, sync);
            StateData.Write(w, control);
            StateData.Write(w, fifo[0]);
            StateData.Write(w, fifo[1]);
            StateData.Write(w, lastRead);
            StateData.Write(w, head);
            StateData.Write(w, count);
        }
        internal void ReadState(BinaryReader r)
        {
            StateData.Read(r, sync);
            StateData.Read(r, control);
            StateData.Read(r, fifo[0]);
            StateData.Read(r, fifo[1]);
            StateData.Read(r, lastRead);
            StateData.Read(r, head);
            StateData.Read(r, count);
        }
    }
}
