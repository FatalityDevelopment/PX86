using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Firmware
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(Data.Length);
            StateData.Write(w, Data);
            StateData.Write(w, page);
            w.Write(command);
            w.Write(position);
            w.Write(busyCycles);
            w.Write(address);
            w.Write(writeEnable);
            w.Write(poweredDown);
        }
        internal void ReadState(BinaryReader r)
        {
            int size = r.ReadInt32();
            if (size is not (0x40000 or 0x80000)) throw new InvalidDataException("Invalid firmware size");
            SelectSize(size);
            StateData.Read(r, Data);
            StateData.Read(r, page);
            command = r.ReadByte();
            position = r.ReadInt32();
            busyCycles = r.ReadInt32();
            address = r.ReadUInt32();
            writeEnable = r.ReadBoolean();
            poweredDown = r.ReadBoolean();
        }
    }
}
