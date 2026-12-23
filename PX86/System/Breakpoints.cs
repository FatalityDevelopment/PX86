namespace PX86
{
    // Breakpoint flags shared by every emulator's breakpoint operations.
    [Flags]
    public enum BPFlags : byte
    {
        None = 0,
        PauseEmulator = 1 << 0,     // Bit 1
        ConsoleOutput = 1 << 1,     // Bit 2
        FileOutput = 1 << 2,        // Bit 3
        RemoteCallback = 1 << 3,    // Bit 4
        Reserved5 = 1 << 4,         // Bit 5
        Reserved6 = 1 << 5,         // Bit 6
        Reserved7 = 1 << 6,         // Bit 7
        Reserved8 = 1 << 7          // Bit 8
    }

    // One per executable address unit of a CPU's code memory, in that CPU's breakpoint cache
    // (Unified Memory). OpType 0 = none. Which breakpoint a CPU paused at (to run its opcode on
    // resume) is the CPU's own BreakpointResume, never a byte of the entry.
    public struct BreakpointEntry
    {
        public byte OpType; // BPOperation
        public byte Flags;  // BPFlags
    }

    // Breakpoint operations, the same numbers on every CPU (up to 255).
    public static class BPOperation
    {
        public const byte Pause = 0x01;
        public const byte RegDump = 0x02;
        public const byte StackTrace = 0x03;
        public const byte MemDump = 0x04;
    }
}
