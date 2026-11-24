namespace PX86.GCEmulator.HWController
{
    public static partial class SI
    {
        // Word indices in RAM.HW_REGS, physical 0x0C006400 / effective 0xCC006400.
        // 0x00-0x2F: four output/high-input/low-input triples, all 32-bit ports.
        // 0x80-0xFF: 128-byte communication RAM, big-endian lanes in uint words.
        public const int BASE = 0x6400 / 4;
        public const int POLL = 0x6430 / 4;
        public const int CONTROL = 0x6434 / 4;
        public const int STATUS = 0x6438 / 4;
        public const int CLOCK = 0x643C / 4;
        public const int BUFFER = 0x6480 / 4;
    }
}
