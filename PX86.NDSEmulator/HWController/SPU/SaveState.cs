using System.IO;
using PX86.NDSEmulator.SaveStates;

namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPU
    {
        internal void WriteState(BinaryWriter w)
        {
            StateData.Write(w, channels);
            StateData.Write(w, captures);
            w.Write(control);
            w.Write(bias);
            w.Write(speakerEnabled);
            w.Write(outputCycles);
            w.Write(Left);
            w.Write(Right);
        }
        internal void ReadState(BinaryReader r)
        {
            StateData.Read(r, channels);
            activeChannels = 0;
            for (int i = 0; i < channels.Length; i++)
                if ((channels[i].Control & 0x80000000) != 0) activeChannels |= 1u << i;
            StateData.Read(r, captures);
            control = r.ReadUInt16();
            bias = r.ReadUInt16();
            speakerEnabled = r.ReadBoolean();
            outputCycles = r.ReadInt32();
            Left = r.ReadInt16();
            Right = r.ReadInt16();
        }
    }
}
