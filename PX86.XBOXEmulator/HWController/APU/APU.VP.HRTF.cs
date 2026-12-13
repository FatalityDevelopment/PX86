namespace PX86.XBOXEmulator.HWController
{
    public sealed partial class APU
    {
        // Each hardware entry contains two 31-tap signed HRIRs and a signed
        // 6.9 interaural delay. Tracking of time-varying coefficients is not
        // hardware-verified; apply the programmed targets at VP frame boundaries.
        private readonly double[] hrtfHistory = new double[64 * 2 * 128];
        private readonly double[] hrtfTaps = new double[64 * 2 * 31];
        private readonly double[] hrtfDelay = new double[64];
        private readonly int[] hrtfPosition = new int[64];
        private readonly ulong[] hrtfRevision = new ulong[128], hrtfVoiceRevision = new ulong[64];
        private readonly uint[] hrtfVoiceHandle = new uint[64];

        private void SetHrtf(uint voice, uint handle)
        {
            int v = (int)voice;
            if (handle == 0xFFFF)
            {
                if (hrtfVoiceHandle[v] != 0xFFFF)
                {
                    Array.Clear(hrtfHistory, v * 256, 256);
                    hrtfPosition[v] = 0;
                    hrtfVoiceHandle[v] = 0xFFFF;
                }
                return;
            }
            if (hrtfVoiceHandle[v] == handle && hrtfVoiceRevision[v] == hrtfRevision[handle]) return;
            int entry = (int)handle * 16;
            for (int ear = 0; ear < 2; ear++)
            {
                int at = (v * 2 + ear) * 31;
                double sum = 0;
                for (int tap = 0; tap < 31; tap++)
                {
                    hrtfTaps[at + tap] = unchecked((sbyte)(hrtf[entry + tap / 2] >> ((tap & 1) * 16 + ear * 8))) / 128.0;
                    sum += Math.Abs(hrtfTaps[at + tap]);
                }
                // The signed 8-bit taps are a filter shape, not an absolute gain:
                // a raw HRIR sums to several times unity (50 Cent's 3D submix came
                // out ~4.7x too hot and clipped). Scale each ear to unit absolute
                // sum so the filter never amplifies, as xemu's MCPX HRTF does.
                if (sum > 0)
                    for (int tap = 0; tap < 31; tap++) hrtfTaps[at + tap] /= sum;
            }
            hrtfDelay[v] = unchecked((short)(hrtf[entry + 15] >> 16)) / 512.0;
            hrtfVoiceHandle[v] = handle;
            hrtfVoiceRevision[v] = hrtfRevision[handle];
        }

        private void HrtfSample(uint voice, double left, double right, out double earLeft, out double earRight)
        {
            int v = (int)voice, pos = hrtfPosition[v];
            double delay = hrtfDelay[v];
            earLeft = earRight = 0;
            for (int ear = 0; ear < 2; ear++)
            {
                int history = (v * 2 + ear) * 128, coeff = (v * 2 + ear) * 31;
                hrtfHistory[history + pos] = ear == 0 ? left : right;
                double d = Math.Max(0, ear == 0 ? delay : -delay);
                int integer = (int)d;
                double fraction = d - integer, sum = 0;
                for (int tap = 0; tap < 31; tap++)
                {
                    int at = (pos - integer - tap) & 127;
                    double x = hrtfHistory[history + at];
                    sum += hrtfTaps[coeff + tap] * (x + (hrtfHistory[history + ((at - 1) & 127)] - x) * fraction);
                }
                if (ear == 0) earLeft = sum; else earRight = sum;
            }
            hrtfPosition[v] = (pos + 1) & 127;
        }
    }
}
