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
        // Derived, not machine state: the history ring stored twice in a row
        // (a 32-tap window never wraps) and each ear's taps reversed and
        // padded to 32 (tap 31 is zero). Rebuilt from the state on load.
        private readonly double[] hrtfLinear = new double[64 * 2 * 256];
        private readonly double[] hrtfReversed = new double[64 * 2 * 32];
        private void RebuildHrtfLinear()
        {
            for (int line = 0; line < 128; line++)
            {
                for (int i = 0; i < 128; i++)
                    hrtfLinear[line * 256 + i] = hrtfLinear[line * 256 + 128 + i] = hrtfHistory[line * 128 + i];
                ReverseHrtfTaps(line);
            }
        }
        private void ReverseHrtfTaps(int line)
        {
            hrtfReversed[line * 32] = 0;
            for (int tap = 0; tap < 31; tap++) hrtfReversed[line * 32 + 31 - tap] = hrtfTaps[line * 31 + tap];
        }

        private void SetHrtf(uint voice, uint handle)
        {
            int v = (int)voice;
            if (handle == 0xFFFF)
            {
                if (hrtfVoiceHandle[v] != 0xFFFF)
                {
                    Array.Clear(hrtfHistory, v * 256, 256);
                    Array.Clear(hrtfLinear, v * 512, 512);
                    hrtfPosition[v] = 0;
                    hrtfVoiceHandle[v] = 0xFFFF;
                }
                return;
            }
            if (hrtfVoiceHandle[v] == handle && hrtfVoiceRevision[v] == hrtfRevision[handle]) return;
            int entry = (int)handle * 16;
            double scale = 0;
            for (int ear = 0; ear < 2; ear++)
            {
                int at = (v * 2 + ear) * 31;
                double sum = 0;
                for (int tap = 0; tap < 31; tap++)
                {
                    hrtfTaps[at + tap] = unchecked((sbyte)(hrtf[entry + tap / 2] >> ((tap & 1) * 16 + ear * 8))) / 128.0;
                    sum += Math.Abs(hrtfTaps[at + tap]);
                }
                scale = Math.Max(scale, sum);
            }
            // The signed 8-bit taps are a filter shape, not an absolute gain: a
            // raw HRIR sums to several times unity. Scale the pair so the louder
            // ear has unit absolute sum and never amplifies. One factor for
            // both: their level difference (up to ~10 dB) places the sound.
            if (scale > 0)
                for (int tap = 0; tap < 62; tap++) hrtfTaps[v * 62 + tap] /= scale;
            ReverseHrtfTaps(v * 2); ReverseHrtfTaps(v * 2 + 1);
            hrtfDelay[v] = unchecked((short)(hrtf[entry + 15] >> 16)) / 512.0;
            hrtfVoiceHandle[v] = handle;
            hrtfVoiceRevision[v] = hrtfRevision[handle];
        }

        // sum over taps of c[t] * lerp(x[p - t], x[p - t - 1], f)
        //   = s1 + (s2 - s1) * f with s1 = sum c[t] x[p - t], s2 = sum c[t] x[p - t - 1],
        // two contiguous 32-tap dot products in the doubled history.
        private void HrtfSample(uint voice, double left, double right, out double earLeft, out double earRight)
        {
            int v = (int)voice, pos = hrtfPosition[v];
            double delay = hrtfDelay[v];
            earLeft = earRight = 0;
            for (int ear = 0; ear < 2; ear++)
            {
                int line = v * 2 + ear;
                double input = ear == 0 ? left : right;
                hrtfHistory[line * 128 + pos] = input;
                hrtfLinear[line * 256 + pos] = hrtfLinear[line * 256 + 128 + pos] = input;
                double d = Math.Max(0, ear == 0 ? delay : -delay);
                int integer = (int)d;
                double fraction = d - integer;
                // x[p - t] for t = 0..31 is the window ending at 128 + p.
                int end = line * 256 + 128 + ((pos - integer) & 127);
                ReadOnlySpan<double> taps = hrtfReversed.AsSpan(line * 32, 32);
                ReadOnlySpan<double> now = hrtfLinear.AsSpan(end - 31, 32), before = hrtfLinear.AsSpan(end - 32, 32);
                var a = System.Numerics.Vector<double>.Zero;
                var b = System.Numerics.Vector<double>.Zero;
                int width = System.Numerics.Vector<double>.Count;
                for (int i = 0; i < 32; i += width)
                {
                    var c = new System.Numerics.Vector<double>(taps.Slice(i));
                    a += c * new System.Numerics.Vector<double>(now.Slice(i));
                    b += c * new System.Numerics.Vector<double>(before.Slice(i));
                }
                double s1 = System.Numerics.Vector.Sum(a), s2 = System.Numerics.Vector.Sum(b);
                double sum = s1 + (s2 - s1) * fraction;
                if (ear == 0) earLeft = sum; else earRight = sum;
            }
            hrtfPosition[v] = (pos + 1) & 127;
        }
    }
}
