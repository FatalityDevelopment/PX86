using System.IO;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class CPUIO
    {
        internal void WriteState(BinaryWriter w)
        {
            w.Write(MasterClock);
            w.Write(Version);
            w.Write(BusRequest);
            w.Write(BusGranted);
            w.Write(ResetAsserted);
            w.Write(ResetPending);
            w.Write(Z80Bank);
        }

        internal void ReadState(BinaryReader r, bool pal, bool overseas)
        {
            MasterClock = r.ReadInt32();
            Version = r.ReadByte();
            BusRequest = r.ReadBoolean();
            BusGranted = r.ReadBoolean();
            ResetAsserted = r.ReadBoolean();
            ResetPending = r.ReadBoolean();
            Z80Bank = r.ReadUInt32();
            if (MasterClock != (pal ? PALClock : NTSCClock) ||
                (Z80Bank & ~0xFF8000u) != 0 ||
                ((Version & 0x40) != 0) != pal ||
                ((Version & 0x80) != 0) != overseas)
                throw new InvalidDataException("Invalid Genesis CPU I/O state.");
        }
    }
}
