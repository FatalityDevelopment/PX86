namespace PX86.NDSEmulator.HWController
{
    public sealed partial class Cartridge
    {
        public byte[] ROM = [];
        public int ROMSize;
        // How many ROMs were put in: what was read out of one is of that one alone.
        internal int Loads { get; private set; }
        public ushort AuxControl;
        public byte AuxData;
        private byte auxPending;
        private int auxCycles;
        public readonly Backup backup = new();
        public uint ROMControl;
        public string ErrorContext => $"Slot-1 AUXSPICNT={AuxControl:X4} AUXSPIDATA={AuxData:X2} ROMCTRL={ROMControl:X8} command={Convert.ToHexString(Command)} phase={phase} operation={operation:X2} address={address:X8} remaining={remaining}";
        public readonly byte[] Command = new byte[8];
        private uint address;
        private uint remaining;
        private byte operation;
        private byte phase;
        private readonly byte[] secureArea = new byte[0x800];
        private int secureAreaSize;
        private uint readBase;
        private CPUIO? interruptOwner;
        private int cyclesRemaining;
        private int wordCycles;

        public void Reset()
        {
            AuxControl = 0;
            AuxData = auxPending = 0;
            auxCycles = 0;
            backup.Reset();
            ROMControl = 0;
            address = remaining = 0;
            cyclesRemaining = wordCycles = 0;
            operation = phase = 0;
            readBase = 0;
            secureAreaSize = 0;
            ResetNAND();
            ResetKEY2();
            interruptOwner = null;
            Array.Clear(Command);
        }
    }
}
