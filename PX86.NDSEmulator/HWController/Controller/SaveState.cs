using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Controller
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(irq9);
            w.Write(irq7);
        }
        internal void ReadState(BinaryReader r)
        {
            irq9 = r.ReadBoolean();
            irq7 = r.ReadBoolean();
        }
    }
}
