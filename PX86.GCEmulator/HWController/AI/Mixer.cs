using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.HWController
{
    // Host side: the drive's music joins the samples of the DSP. Both run at 32 or 48 kHz, a ratio
    // of 2:3, and the sound device follows the DSP.
    public static partial class AI
    {
        private const int Taps = 24;
        private const int Lead = 64;
        private const int Sixths = 6;
        private static readonly short[] musicLeft = new short[2048], musicRight = new short[2048];
        private static int musicRead, musicCount, musicPhase;
        private static bool musicPlaying;
        private static readonly float[] fullBand = MakeFilter(1), lowBand = MakeFilter(2.0 / 3);

        private static float[] MakeFilter(double band)
        {
            float[] filter = new float[Sixths * Taps];
            for (int phase = 0; phase < Sixths; phase++)
            {
                double sum = 0;
                double[] row = new double[Taps];
                for (int tap = 0; tap < Taps; tap++)
                {
                    double x = tap - (Taps / 2 - 1) - phase / (double)Sixths;
                    double window = Math.Abs(x) >= Taps / 2 ? 0 : 0.5 + 0.5 * Math.Cos(Math.PI * x / (Taps / 2));
                    row[tap] = (x == 0 ? band : Math.Sin(Math.PI * band * x) / (Math.PI * x)) * window;
                    sum += row[tap];
                }
                for (int tap = 0; tap < Taps; tap++) filter[phase * Taps + tap] = (float)(row[tap] / sum);
            }
            return filter;
        }

        private static void ResetMusic()
        {
            musicRead = musicCount = musicPhase = 0;
            musicPlaying = false;
        }

        private static int PlayMusic(ulong samples)
        {
            uint volume = RAM.HW_REGS[VOLUME];
            bool direct = (RAM.HW_REGS[DSPInterface.AUDIO_CONTROL] & 0x8000) == 0;
            if (direct && DSPInterface.Output != null)
            {
                int result = DSPInterface.ConfigureAudio?.Invoke((RAM.HW_REGS[CONTROL] & 2) != 0 ? 48043 : 32028) ?? 0;
                if (result < 0) return result;
            }
            for (; samples != 0 && DI.NextStreamSample(out short left, out short right); samples--)
            {
                if (DSPInterface.Output == null) continue;
                left = (short)(left * (int)(volume & 0xFF) >> 8);
                right = (short)(right * (int)(volume >> 8 & 0xFF) >> 8);
                if (direct)
                {
                    DSPInterface.Output(left, right);
                    continue;
                }
                if (musicCount == musicLeft.Length)
                {
                    musicRead += musicCount - Lead;
                    musicCount = Lead;
                }
                int index = (musicRead + musicCount++) & (musicLeft.Length - 1);
                musicLeft[index] = left;
                musicRight[index] = right;
            }
            return 0;
        }

        internal static void MixMusic(ref short left, ref short right)
        {
            if (!musicPlaying)
            {
                if (musicCount < Lead) return;
                musicPlaying = true;
            }
            if (musicCount < Taps)
            {
                musicPlaying = false;
                return;
            }
            uint control = RAM.HW_REGS[CONTROL];
            bool music48 = (control & 2) != 0, output48 = (control & 0x40) == 0;
            float[] filter = music48 && !output48 ? lowBand : fullBand;
            float l = 0, r = 0;
            for (int tap = 0; tap < Taps; tap++)
            {
                int index = (musicRead + tap) & (musicLeft.Length - 1);
                float scale = filter[musicPhase * Taps + tap];
                l += musicLeft[index] * scale;
                r += musicRight[index] * scale;
            }
            musicPhase += music48 == output48 ? Sixths : music48 ? 9 : 4;
            int used = musicPhase / Sixths;
            musicPhase %= Sixths;
            musicRead += used;
            musicCount -= used;
            left = (short)Math.Clamp(left + (int)MathF.Round(l), short.MinValue, short.MaxValue);
            right = (short)Math.Clamp(right + (int)MathF.Round(r), short.MinValue, short.MaxValue);
        }
    }
}
