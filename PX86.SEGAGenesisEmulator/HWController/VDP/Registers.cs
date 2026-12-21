namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed unsafe partial class VDP
    {
        public readonly byte[] Registers = new byte[0x20];
        private ushort address;
        private byte code;
        private bool commandPending;
        private ushort readBuffer;
        private ushort status;
        private ushort latchedHV;
        private readonly byte[] spriteAttributes = new byte[80 * 4];
        private bool verticalInterrupt;
        private bool horizontalInterrupt;
        private int line;
        private int lineCycles;
        private int horizontalCounter;
        private bool pal;
        public ulong Frames { get; private set; }
        public int InterruptLevel => verticalInterrupt && (Registers[1] & 0x20) != 0 ? 6 :
            horizontalInterrupt && (Registers[0] & 0x10) != 0 ? 4 : 0;
        public bool Z80Interrupt => line == VisibleLines;
        public int VisibleLines => pal && (Registers[1] & 8) != 0 ? 240 : 224;
        public const int ScanlineCycles = 3420;
    }
}
