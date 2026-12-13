

namespace PX86.XBOXEmulator.DSP
{
    public sealed partial class DSP
    {
        public struct RuntimeState
        {
            public uint GlobalIndex, RepeatAddress, RepeatRemaining, RepeatSavedLC;
            public ulong TotalCycles, RetiredInstructions;
            public int StackDepth;
            public uint ClockRemainder;
            public bool FrameActive;
            public uint FrameStatus;
            public bool Waiting, Stopped, ResetHeld;
            public ulong PollingCycles;
        }
    }
}
