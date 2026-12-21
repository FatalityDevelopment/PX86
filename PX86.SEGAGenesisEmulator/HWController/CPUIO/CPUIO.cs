namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class CPUIO
    {
        public void Reset(bool pal, bool overseas)
        {
            MasterClock = pal ? PALClock : NTSCClock;
            Version = (byte)(0x20 | (pal ? 0x40 : 0) | (overseas ? 0x80 : 0));
            BusRequest = true;
            BusGranted = true;
            ResetAsserted = true;
            ResetPending = true;
            Z80Bank = 0;
        }

        public void WriteBusRequest(byte value)
        {
            BusRequest = (value & 1) != 0;
            BusGranted = BusRequest;
        }

        public void WriteReset(byte value)
        {
            bool asserted = (value & 1) == 0;
            if (asserted && !ResetAsserted)
                ResetPending = true;
            ResetAsserted = asserted;
        }

        public void WriteBank(byte value)
        {
            Z80Bank = ((Z80Bank >> 1) | ((uint)(value & 1) << 23)) & 0xFF8000;
        }
    }
}
