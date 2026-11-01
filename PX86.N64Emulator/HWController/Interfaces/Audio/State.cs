using System.IO;

namespace PX86.N64Emulator.HWController
{
    public sealed partial class AI
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(dramAddress); w.Write(control); w.Write(dacRate); w.Write(bitRate);
            w.Write(activeLength); w.Write(queuedLength); w.Write(queuedAddress);
            w.Write(activeCycles); w.Write(queuedCycles); w.Write(status);
            w.Write(activeAddress); w.Write(activeSamplesOutput);
            w.Write(activeDuration);
        }
        internal void ReadState(BinaryReader r, int version)
        {
            dramAddress = r.ReadUInt32(); control = r.ReadUInt32();
            dacRate = r.ReadUInt32(); bitRate = r.ReadUInt32();
            activeLength = r.ReadUInt32(); queuedLength = r.ReadUInt32(); queuedAddress = r.ReadUInt32();
            activeCycles = r.ReadInt64(); queuedCycles = r.ReadInt64(); status = r.ReadUInt32();
            if (version >= 6)
            {
                activeAddress = r.ReadUInt32();
                activeSamplesOutput = r.ReadUInt32();
            }
            else
            {
                activeAddress = dramAddress;
                activeSamplesOutput = 0;
            }
            activeDuration = version >= 16 ? r.ReadInt64() : Math.Max(activeCycles, Duration(activeLength));
            if (version < 3)
            {
                activeCycles = (activeCycles * vi.VideoClock + Program.CPUClockHz - 1) / Program.CPUClockHz;
                queuedCycles = (queuedCycles * vi.VideoClock + Program.CPUClockHz - 1) / Program.CPUClockHz;
            }
        }
    }
}
