namespace PX86.XBOXEmulator.HWController
{
    // Host output level of the Xbox's analog PCM. Titles mix for a TV's line
    // input with a lot of headroom (peaks near -18 dBFS and lower are
    // common), far below what other PC audio plays at, while a few titles mix
    // close to full scale. The host copy therefore passes through a make-up
    // gain that follows the program's average level (0 to +18 dB, toward
    // -18 dBFS RMS, slow rises, never raised on silence) and a look-ahead peak
    // limiter (-1 dBFS ceiling) so a loud title or transient never clips.
    // Host output only: the guest's ring, the ACI state and timing are untouched.
    public sealed partial class AC97
    {
        private const int LevelRate = 48000;
        private const int LookAhead = 48;                              // 1 ms
        private const double LevelTarget = 0.125892541;                // -18 dBFS RMS
        private const double LevelMaxGain = 7.943282347;               // +18 dB
        private const double LevelGate = 0.001;                        // -60 dBFS: hold the gain
        private const double LimitCeiling = 0.891250938;               // -1 dBFS
        private static readonly double levelPowerCoef = 1 - Math.Exp(-1.0 / (0.4 * LevelRate));    // 400 ms loudness window
        private static readonly double levelRise = Math.Pow(10, 6.0 / 20 / LevelRate);              // at most +6 dB/s
        private static readonly double levelFall = Math.Pow(10, -40.0 / 20 / LevelRate);            // at most -40 dB/s
        private static readonly double limitAttack = 1 - Math.Exp(-1.0 / (0.00025 * LevelRate));   // reaches the target within the look-ahead
        private static readonly double limitRelease = 1 - Math.Exp(-1.0 / (0.15 * LevelRate));     // 150 ms
        private readonly double[] levelDelay = new double[LookAhead * 2];
        private int levelAt;
        // Sliding maximum of the delayed frames' peaks: decreasing (frame, peak) queue.
        private readonly long[] peakFrame = new long[LookAhead + 1];
        private readonly double[] peakValue = new double[LookAhead + 1];
        private int peakHead, peakCount;
        private long levelFrame;
        private double levelPower, levelGain = 4, limitGain = 1;

        private void ResetLevel()
        {
            Array.Clear(levelDelay); levelAt = 0; levelPower = 0; limitGain = 1;
            peakHead = peakCount = 0; levelFrame = 0;
        }

        private void Level(ref short left, ref short right)
        {
            double l = left / 32768.0, r = right / 32768.0;
            // Make-up gain from the program's average power.
            levelPower += ((l * l + r * r) * 0.5 - levelPower) * levelPowerCoef;
            double rms = Math.Sqrt(levelPower);
            if (rms > LevelGate)
            {
                double wanted = Math.Clamp(LevelTarget / rms, 1.0, LevelMaxGain);
                levelGain = wanted > levelGain ? Math.Min(wanted, levelGain * levelRise) : Math.Max(wanted, levelGain * levelFall);
            }
            // Delay the gained signal by the look-ahead; the limiter sees the
            // largest peak about to be played and is down before it arrives.
            double gainedLeft = l * levelGain, gainedRight = r * levelGain;
            levelDelay[levelAt * 2] = gainedLeft; levelDelay[levelAt * 2 + 1] = gainedRight;
            if (++levelAt == LookAhead) levelAt = 0;
            double framePeak = Math.Max(Math.Abs(gainedLeft), Math.Abs(gainedRight));
            const int ring = LookAhead + 1;
            while (peakCount != 0 && peakValue[peakHead + peakCount - 1 is int last && last >= ring ? last - ring : last] <= framePeak) peakCount--;
            int tail = peakHead + peakCount;
            if (tail >= ring) tail -= ring;
            peakFrame[tail] = levelFrame; peakValue[tail] = framePeak; peakCount++;
            if (peakFrame[peakHead] <= levelFrame - LookAhead) { if (++peakHead == ring) peakHead = 0; peakCount--; }
            levelFrame++;
            double peak = peakValue[peakHead];
            double wantedLimit = peak > LimitCeiling ? LimitCeiling / peak : 1.0;
            limitGain += (wantedLimit - limitGain) * (wantedLimit < limitGain ? limitAttack : limitRelease);
            double outLeft = levelDelay[levelAt * 2] * limitGain, outRight = levelDelay[levelAt * 2 + 1] * limitGain;
            left = (short)Math.Clamp(Math.Round(outLeft * 32768), short.MinValue, short.MaxValue);
            right = (short)Math.Clamp(Math.Round(outRight * 32768), short.MinValue, short.MaxValue);
        }
    }
}
