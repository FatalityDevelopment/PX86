namespace PX86.GCEmulator.HWController
{
    public static unsafe partial class CP
    {
        // Word indices in RAM.HW_REGS, physical 0x0C000000 / SDK 0xCC000000.
        // Control/status use normal big-endian halfword lanes. FIFO pairs at
        // 0x20-0x3E expose the LOW half first; their backing stores numeric uints.
        public const int STATUS_CONTROL = 0x00 / 4;
        public const int CLEAR_PERF = 0x04 / 4;
        public const int FIFO_BASE = 0x20 / 4;
        public const int FIFO_END = 0x24 / 4;
        public const int HIGH_WATERMARK = 0x28 / 4;
        public const int LOW_WATERMARK = 0x2C / 4;
        public const int FIFO_DISTANCE = 0x30 / 4;
        public const int FIFO_WRITE = 0x34 / 4;
        public const int FIFO_READ = 0x38 / 4;
        public const int FIFO_BREAKPOINT = 0x3C / 4;

    }
}
