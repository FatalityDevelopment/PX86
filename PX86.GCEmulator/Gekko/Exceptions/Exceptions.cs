namespace PX86.GCEmulator.Gekko
{
    public unsafe partial class Gekko
    {
        // Exception vector offsets; MSR.IP selects the low or IPL vector base.
        public const int EXC_DSI = 0x300;
        public const int EXC_ISI = 0x400;
        public const int EXC_External = 0x500;
        public const int EXC_Alignment = 0x600;
        public const int EXC_Program = 0x700;
        public const int EXC_FPUUnavailable = 0x800;
        public const int EXC_Decrementer = 0x900;
        public const int EXC_SystemCall = 0xC00;
        public const int EXC_Trace = 0xD00;
    }
}
