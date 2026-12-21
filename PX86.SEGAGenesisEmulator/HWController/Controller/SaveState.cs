using System.IO;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class Controller
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(data);
            w.Write(control);
            w.Write(phase);
            w.Write(transmit);
            w.Write(serialControl);
            for (int port = 0; port < 2; port++)
            {
                w.Write(sixButton[port]);
                w.Write(timeout[port]);
            }
        }

        internal void ReadState(BinaryReader r)
        {
            r.BaseStream.ReadExactly(data);
            r.BaseStream.ReadExactly(control);
            r.BaseStream.ReadExactly(phase);
            r.BaseStream.ReadExactly(transmit);
            r.BaseStream.ReadExactly(serialControl);
            for (int port = 0; port < 2; port++)
            {
                sixButton[port] = r.ReadBoolean();
                timeout[port] = r.ReadInt32();
                if (phase[port] > 3 || timeout[port] < 0)
                    throw new InvalidDataException("Invalid Genesis controller state.");
            }
        }
    }
}
