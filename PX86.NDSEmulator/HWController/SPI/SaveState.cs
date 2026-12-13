using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPI
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Control);
            w.Write(Data);
            w.Write(pendingData);
            w.Write(cyclesRemaining);
            w.Write(selectedDevice);
        }
        internal void ReadState(BinaryReader r)
        {
            Control = r.ReadUInt16();
            Data = r.ReadByte();
            pendingData = r.ReadByte();
            cyclesRemaining = r.ReadInt32();
            selectedDevice = r.ReadInt32();
        }
    }
}
