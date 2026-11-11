namespace PX86.N64Emulator.HWController
{
    public sealed partial class VI
    {
        public const int Control = 0, Origin = 1, Width = 2, Interrupt = 3;
        public const int Current = 4, Burst = 5, VSync = 6, HSync = 7, Leap = 8;
        public const int HVideo = 9, VVideo = 10, VBurst = 11, XScale = 12, YScale = 13;

        // Pinned: compiled VR4300 loads read these words directly (HardwareRegisterWord).
        public readonly uint[] Registers = GC.AllocateArray<uint>(14, pinned: true);
        private readonly MI mi;
        private long scanlinePhase;
        public ulong Frames;
        public bool Running => Registers[VSync] != 0 && (Registers[HSync] & 0xfff) != 0;
        public string ErrorMessage = string.Empty;
        public long VideoClock = 48681812;
        private static readonly uint[] WriteMasks =
        [
            0x0000ffff, 0x00ffffff, 0x00000fff, 0x000003ff,
            0, 0x3fffffff, 0x000003ff, 0x001f0fff, 0x0fff0fff,
            0x03ff03ff, 0x03ff03ff, 0x03ff03ff, 0x0fff0fff, 0x0fff0fff
        ];

        public VI(MI interrupts)
        {
            mi = interrupts;
        }

        public void Reset()
        {
            Array.Clear(Registers);
            scanlinePhase = 0;
            ErrorMessage = string.Empty;
            Frames = 0;
            mi.Pending &= ~MI.VI;
        }

        public uint Read(uint address)
        {
            uint index = (address & 0xffff) >> 2;
            return index < Registers.Length ? Registers[index] : 0;
        }

        public void Write(uint address, uint value)
        {
            uint index = (address & 0xffff) >> 2;
            if (index >= Registers.Length)
                return;

            if (index == Current)
                mi.Pending &= ~MI.VI;
            else
                Registers[index] = value & WriteMasks[index];
        }
    }
}
