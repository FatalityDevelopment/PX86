using System.Numerics;
using System.Runtime.Intrinsics;

namespace PX86;

// AAC-LC, one stereo channel pair. 48 kHz, sine window, long blocks.
// The worker supplies one hop of interleaved float PCM at a time.
internal sealed class AacEncoder
{
    internal const int Hop = 1024;
    private const int N = 2 * Hop;
    private const int TargetBits = 160000 * Hop / 48000;
    private static readonly int[] Bands =
    [
        0,4,8,12,16,20,24,28,32,36,40,48,56,64,72,80,88,96,108,120,132,144,160,
        176,196,216,240,264,292,320,352,384,416,448,480,512,544,576,608,640,672,
        704,736,768,800,832,864,896,928,1024
    ];
    private const int BandCount = 44; // low-pass at 18.75 kHz
    private readonly float[][] history = [new float[N], new float[N]];
    private readonly float[] window = new float[N];
    private readonly float[] work = new float[N];
    private readonly Complex[] rotate = new Complex[N], twiddle = new Complex[Hop], post = new Complex[Hop];
    private readonly Complex[] fft = new Complex[N];
    private readonly int[] reverse = new int[N];
    private readonly float[] powers = new float[2 * Hop];
    private readonly int[] gain = new int[2 * BandCount], sf = new int[2 * BandCount], values = new int[2 * Hop];
    private readonly byte[] raw = new byte[8192];
    private int bits;

    internal AacEncoder()
    {
        for (int i = 0; i < N; i++)
        {
            window[i] = (float)(32768 * Math.Sin(Math.PI * (i + .5) / N));
            rotate[i] = Complex.FromPolarCoordinates(1, -Math.PI * i / N);
            reverse[i] = (reverse[i / 2] >> 1) | ((i & 1) << 10);
            if (i >= Hop) continue;
            twiddle[i] = Complex.FromPolarCoordinates(1, -2 * Math.PI * i / N);
            post[i] = Complex.FromPolarCoordinates(1, -Math.PI * (Hop + 1) * (i + .5) / N);
        }
    }

    private void Analyse(ReadOnlySpan<float> pcm, int ch)
    {
        var x = history[ch];
        Array.Copy(x, Hop, x, 0, Hop);
        for (int i = 0; i < Hop; i++) x[Hop + i] = pcm[2 * i + ch];
        for (int i = 0; i < N; i += 4)
            (Vector128.LoadUnsafe(ref x[i]) * Vector128.LoadUnsafe(ref window[i])).StoreUnsafe(ref work[i]);
        // Modulate both half-bin shifts around a radix-2 FFT to form the MDCT.
        for (int i = 0; i < N; i++) fft[reverse[i]] = work[i] * rotate[i];
        for (int size = 2; size <= N; size *= 2)
        {
            int half = size / 2;
            for (int p = 0; p < N; p += size)
            for (int j = 0; j < half; j++)
            {
                Complex a = fft[p + j], b = fft[p + j + half] * twiddle[j * (N / size)];
                fft[p + j] = a + b;
                fft[p + j + half] = a - b;
            }
        }

        // Bound the cost of low-level leakage and resampling noise. A purely
        // relative step for every quiet band can exhaust the bit budget and
        // leave only one or two quantizer levels for the dominant tone.
        double total = 0;
        for (int i = 0; i < Hop; i++)
        {
            float value = (float)(fft[i] * post[i]).Real;
            work[i] = value;
            total += (double)value * value;
        }
        float floor = Math.Max(1, (float)Math.Sqrt(total) * .00012f);
        for (int b = 0; b < BandCount; b++)
        {
            float peak = 0, energy = 0;
            for (int i = Bands[b]; i < Bands[b + 1]; i++)
            {
                float coefficient = work[i];
                float a = Math.Abs(coefficient);
                peak = Math.Max(peak, a);
                energy += a * a;
                powers[ch * Hop + i] = MathF.CopySign(MathF.Sqrt(a * MathF.Sqrt(a)), coefficient);
            }
            // Give isolated tones more precision. Raise the masking threshold
            // toward the high end and discard inaudible bands.
            float rms = MathF.Sqrt(energy / (Bands[b + 1] - Bands[b]));
            float threshold = floor * (1 + Bands[b] * .002f);
            float step = Math.Max(threshold, rms * (.012f + .00005f * Bands[b]));
            gain[ch * BandCount + b] = peak < threshold ? 0 :
                Math.Clamp(100 + (int)MathF.Round(4 * MathF.Log2(step)), 1, 230);
        }
    }

    internal byte[] Encode(ReadOnlySpan<float> pcm)
    {
        if (pcm.Length != N) throw new ArgumentException("Expected 1024 stereo frames.");
        Analyse(pcm, 0);
        Analyse(pcm, 1);
        // Fit the access unit to the bitrate by adjusting quantizer steps
        // together. The same pass counts section, sign and escape bits.
        int lo = -20, hi = 140;
        while (lo < hi)
        {
            int mid = lo + (hi - lo) / 2;
            Quantize(mid);
            if (Count() > TargetBits) lo = mid + 1;
            else hi = mid;
        }
        Quantize(lo);
        bits = 0;
        Put(1, 3); Put(0, 4); Put(1, 1); // CPE, tag, common window
        Put(0, 4); Put(BandCount, 6); Put(0, 3); // long, no prediction, no MS
        for (int ch = 0; ch < 2; ch++) Channel(ch, true);
        Put(7, 3);
        Put(0, (-bits) & 7);
        return raw.AsSpan(0, bits / 8).ToArray();
    }

    private void Quantize(int bias)
    {
        int previous = 0;
        for (int b = 0; b < gain.Length; b++)
        {
            int band = b % BandCount, offset = b / BandCount * Hop;
            int g = Math.Clamp(gain[b] + bias, 1, 255);
            if (band == 0) previous = 0;
            // The transmitted difference has to match the quantizer used here.
            if (previous != 0) g = Math.Clamp(g, previous - 60, previous + 60);
            float factor = MathF.Pow(2f, (100 - g) * .1875f);
            bool any = false;
            for (int i = offset + Bands[band]; i < offset + Bands[band + 1]; i++)
            {
                int v = gain[b] == 0 ? 0 : Math.Min(8191, (int)(Math.Abs(powers[i]) * factor + .4054f));
                values[i] = v;
                any |= v > 0;
            }
            sf[b] = any ? g : 0;
            if (any) previous = g;
        }
    }

    private int Count()
    {
        bits = 24; // pair header and end marker
        Channel(0, false); Channel(1, false);
        return bits;
    }

    private void Channel(int ch, bool write)
    {
        int start = ch * BandCount, end = start + BandCount;
        int first = start;
        while (first < end && sf[first] == 0) first++;
        int scale = first < end ? sf[first] : 100;
        Emit(scale, 8, write);
        for (int i = start; i < end;)
        {
            int last = i + 1;
            while (last < end && (sf[i] == 0) == (sf[last] == 0)) last++;
            Emit(sf[i] == 0 ? 0 : 11, 4, write);
            int length = last - i;
            while (length >= 31) { Emit(31, 5, write); length -= 31; }
            Emit(length, 5, write);
            i = last;
        }
        for (int i = start; i < end; i++)
        {
            if (sf[i] == 0) continue;
            int delta = sf[i] - scale;
            var code = Scale[delta + 60];
            Emit(code.Value, code.Length, write);
            scale += delta;
        }
        Emit(0, 3, write); // pulse, TNS and gain control absent
        for (int b = 0; b < BandCount; b++)
        {
            if (sf[start + b] == 0) continue;
            for (int i = ch * Hop + Bands[b]; i < ch * Hop + Bands[b + 1]; i += 2)
            {
                int a = values[i], c = values[i + 1];
                var code = Spectrum[17 * Math.Min(16, a) + Math.Min(16, c)];
                Emit(code.Value, code.Length, write);
                if (a != 0) Emit(powers[i] < 0 ? 1 : 0, 1, write);
                if (c != 0) Emit(powers[i + 1] < 0 ? 1 : 0, 1, write);
                if (a >= 16) Escape(a, write);
                if (c >= 16) Escape(c, write);
            }
        }
    }

    private void Escape(int v, bool write)
    {
        int n = BitOperations.Log2((uint)v);
        Emit((1 << (n - 3)) - 2, n - 3, write);
        Emit(v - (1 << n), n, write);
    }

    private void Emit(int value, int n, bool write)
    {
        if (write) Put(value, n);
        else bits += n;
    }

    private void Put(int value, int n)
    {
        for (int i = n - 1; i >= 0; i--)
        {
            if ((bits & 7) == 0) raw[bits >> 3] = 0;
            raw[bits >> 3] |= (byte)(((value >> i) & 1) << (7 - (bits & 7)));
            bits++;
        }
    }

    // Canonical codes reconstructed from length populations and the symbol
    // order for AAC scalefactors and escape pairs (ISO/IEC 13818-7, Annex A).
    internal readonly record struct Code(int Value, int Length);
    internal static ReadOnlySpan<Code> ScaleCodes => Scale;
    internal static ReadOnlySpan<Code> PairCodes => Spectrum;
    internal static ReadOnlySpan<int> BandEdges => Bands;
    private static Code[] Build(int[] counts, int[] symbols)
    {
        Code[] result = new Code[symbols.Length];
        int code = 0, i = 0;
        for (int length = 1; length < counts.Length; length++)
        {
            code <<= 1;
            for (int k = 0; k < counts[length]; k++) result[symbols[i++]] = new(code++, length);
        }
        return result;
    }

    private static readonly Code[] Scale = Build(
        [0, 1, 0, 1, 3, 2, 4, 3, 5, 4, 6, 6, 6, 5, 8, 4, 7, 3, 7, 46],
        [
            60, 59, 61, 58, 62, 57, 63, 56, 64, 55, 65, 66, 54, 67, 53, 68,
            52, 69, 51, 70, 50, 49, 71, 72, 48, 73, 47, 74, 46, 76, 75, 77,
            78, 45, 43, 44, 79, 42, 41, 80, 40, 81, 39, 82, 38, 83, 37, 35,
            85, 33, 36, 34, 84, 32, 87, 89, 30, 31, 86, 29, 26, 27, 28, 24,
            88, 25, 22, 23, 90, 21, 19, 3, 1, 2, 0, 98, 99, 100, 101, 102,
            117, 97, 91, 92, 93, 94, 95, 96, 104, 111, 112, 113, 114, 115, 116, 110,
            105, 106, 107, 108, 109, 118, 6, 8, 9, 10, 5, 103, 120, 119, 4, 7,
            15, 16, 18, 20, 17, 11, 12, 14, 13,
        ]);
    private static readonly Code[] Spectrum = Build(
        [0, 0, 0, 0, 2, 6, 7, 16, 59, 55, 95, 43, 6],
        [
            0, 18, 288, 17, 1, 35, 19, 36, 20, 52, 53, 34, 37, 2, 54, 69,
            21, 70, 38, 71, 55, 51, 3, 86, 87, 39, 72, 22, 88, 56, 89, 73,
            104, 40, 103, 105, 57, 23, 84, 67, 277, 275, 276, 106, 278, 68, 74, 4,
            50, 90, 101, 279, 274, 280, 41, 121, 58, 107, 91, 118, 282, 122, 120, 281,
            135, 33, 24, 75, 283, 123, 284, 152, 273, 108, 169, 42, 92, 186, 285, 139,
            138, 59, 85, 286, 203, 124, 76, 109, 125, 5, 140, 287, 220, 25, 137, 254,
            93, 237, 60, 141, 126, 43, 142, 155, 156, 271, 77, 110, 102, 157, 94, 143,
            127, 26, 173, 6, 172, 154, 158, 78, 44, 159, 61, 111, 174, 144, 175, 160,
            190, 27, 119, 176, 128, 62, 95, 171, 79, 189, 223, 112, 224, 45, 272, 96,
            192, 191, 161, 129, 145, 16, 81, 7, 64, 193, 222, 225, 207, 47, 226, 146,
            113, 178, 177, 240, 208, 28, 80, 188, 63, 30, 206, 130, 65, 97, 98, 242,
            82, 194, 241, 209, 227, 210, 136, 195, 46, 162, 243, 115, 180, 257, 147, 163,
            244, 179, 99, 196, 239, 48, 114, 29, 229, 8, 228, 131, 211, 132, 258, 205,
            116, 49, 260, 259, 31, 164, 83, 245, 149, 230, 148, 100, 66, 181, 197, 212,
            261, 262, 150, 256, 133, 153, 9, 166, 165, 213, 246, 183, 247, 214, 117, 134,
            167, 263, 198, 201, 32, 182, 184, 232, 231, 200, 199, 151, 249, 233, 217, 264,
            248, 170, 215, 168, 10, 216, 187, 218, 185, 234, 13, 250, 265, 266, 202, 251,
            221, 11, 235, 267, 268, 219, 238, 252, 236, 204, 253, 14, 12, 269, 255, 15,
            270,
        ]);
}
