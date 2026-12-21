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
}
