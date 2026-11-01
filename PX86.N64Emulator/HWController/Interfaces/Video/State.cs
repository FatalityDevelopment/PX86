using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed partial class VI
    {
        internal void WriteState(BinaryWriter w)
        {
            foreach (uint reg in Registers) w.Write(reg);
            w.Write(scanlinePhase); w.Write(Frames); w.Write(VideoClock);
        }
        internal void ReadState(BinaryReader r, int version)
        {
            for (int i = 0; i < Registers.Length; i++) Registers[i] = r.ReadUInt32();
            scanlinePhase = r.ReadInt64(); Frames = r.ReadUInt64(); VideoClock = r.ReadInt64();
            if (version < 3)
                scanlinePhase /= Program.CPUClockHz;
        }
    }
}
