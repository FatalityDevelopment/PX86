namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class Cartridge
    {
        public const int SIZE_ROM = 0x400000;
        public const int SIZE_SRAM = 0x100000;
        public const int SIZE_ROM_BANK = 0x80000;
        public const int MAX_SIZE_ROM = 0x8000000;
        public byte[] ROM { get; private set; } = new byte[SIZE_ROM];
        public bool BankedROM { get; private set; }
        private readonly byte[] romBanks = new byte[8];
        internal byte* ROMPointer => rom;
        public readonly byte[] SRAM = new byte[SIZE_SRAM];
        public bool PAL { get; private set; }
        public bool Overseas { get; private set; }
        public int ROMSize { get; private set; }
        public int SRAMSize { get; private set; }
        public bool Battery { get; private set; }
        public uint SRAMStart { get; private set; }
        public uint SRAMEnd { get; private set; }
        public uint SRAMStride { get; private set; }
        public byte SRAMControl { get; private set; }
        public string Error = string.Empty;
        public string Hash { get; private set; } = string.Empty;
        private bool saveDirty;
        private string savePath = string.Empty;
        internal string SavePath => savePath;
        // The file inserted for the next launch, and whether the present one may be written.
        private (string Path, bool ReadOnly)? nextSave;
        internal bool SaveReadOnly { get; private set; }
        private byte* rom;
        private byte* sram;
        private System.Runtime.InteropServices.GCHandle romPin;
        private System.Runtime.InteropServices.GCHandle sramPin;
    }
}
