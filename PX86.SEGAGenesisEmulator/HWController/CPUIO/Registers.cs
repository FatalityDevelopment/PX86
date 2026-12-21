namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class CPUIO
    {
        public const int NTSCClock = 53693175;
        public const int PALClock = 53203424;
        public int MasterClock { get; private set; } = NTSCClock;
        public byte Version { get; private set; } = 0xA0;
        public bool BusRequest { get; private set; }
        public bool BusGranted { get; set; }
        public bool ResetAsserted { get; private set; }
        public uint Z80Bank { get; private set; }
        public bool ResetPending { get; set; }
    }
}
