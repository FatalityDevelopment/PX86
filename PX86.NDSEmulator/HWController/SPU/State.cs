namespace PX86.NDSEmulator.HWController
{
    public sealed partial class SPU
    {
        private struct Channel
        {
            public uint Control, Source, Length;
            public ushort Timer, Loop, Noise;
            public int Remaining, Offset, Phase, Sample, StepIndex, LoopSample, LoopIndex;
            public bool HeaderPending, LoopValid;
        }

        private struct Capture
        {
            public byte Control;
            public uint Destination;
            public ushort Length;
            public int Offset, Remaining;
        }
    }
}
