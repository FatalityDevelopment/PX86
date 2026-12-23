namespace PX86.GCEmulator.HWController
{
    public static partial class PI
    {
        // Word indices into RAM.HW_REGS. CPU addresses are physical 0x0C003xxx;
        // the SDK normally exposes the same registers at effective 0xCC003xxx.
        public const int INTSR = 0x3000 / 4;
        public const int INTMR = 0x3004 / 4;
        public const int FIFO_BASE = 0x300C / 4;
        public const int FIFO_END = 0x3010 / 4;
        public const int FIFO_WRITE = 0x3014 / 4;
        public const uint FIFO_RESET = 0x3018; // write only
        public const int RESET_CODE = 0x3024 / 4;
        public const int REVISION = 0x302C / 4;
        public const uint FLIPPER_REV_C = 0x246500B1;

        public enum IRQ : int
        {
            Error = 0,
            ResetSwitch = 1,
            DI = 2,
            SI = 3,
            EXI = 4,
            AI = 5,
            DSP = 6,
            MI = 7,
            VI = 8,
            PEToken = 9,
            PEFinish = 10,
            CP = 11,
            Debug = 12,
            HSP = 13
        }
    }
}
