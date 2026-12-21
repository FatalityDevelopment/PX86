namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed partial class YM2612
    {
        private readonly byte[] registers = new byte[512];
        private readonly byte[] addresses = new byte[2];
        private readonly uint[] phase = new uint[24];
        private readonly double[] envelope = new double[24];
        private readonly byte[] envelopeState = new byte[24];
        private readonly bool[] keyed = new bool[24];
        private readonly double[] feedback = new double[12];
        private int timerA, timerB, timerACycles, timerBCycles;
        private int clockRemainder, busyCycles;
        private int envelopeClock;
        private uint ssgInverted;
        private byte frequencyHigh;
        private byte specialFrequencyHigh;
        private int lfoClock;
        private int lfoPhase;
        private static readonly int[] LFOClocks = [108, 77, 71, 67, 62, 44, 8, 5];
        private static readonly int[] LFOAmplitudeShifts = [8, 3, 1, 0];
        private static readonly double[,] LFOPitchFactors = CreateLFOPitchFactors();
        private const int ChannelAmplitude = 3072;
        private byte status;
        private byte dac;
        private bool dacEnabled;
        public int Left { get; private set; }
        public int Right { get; private set; }
        private static readonly int[] SlotOffsets = [0, 8, 4, 12];
        private static readonly double[] SineTable = CreateSineTable();
        private static readonly double[] AttenuationTable = CreateAttenuationTable();
    }
}
