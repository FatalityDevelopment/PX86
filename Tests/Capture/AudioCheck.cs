using PX86;

// Small inverse transform for the stereo long-block subset emitted by PX86.
// Share only the ISO tables. Decode the actual MP4 sample bits, then compare
// overlapping reconstructed windows against the two input tones.
internal sealed class AudioCheck
{
    private byte[] data = [];
    private int bit;
    private readonly double[][] tail = [new double[1024], new double[1024]];

    private int Read(int count)
    {
        int v = 0;
        while (count-- > 0)
        {
            v = (v << 1) | ((data[bit / 8] >> (7 - bit % 8)) & 1);
            bit++;
        }
        return v;
    }

    private int Symbol(ReadOnlySpan<AacEncoder.Code> table)
    {
        int code = 0;
        for (int length = 1; length <= 19; length++)
        {
            code = (code << 1) | Read(1);
            for (int i = 0; i < table.Length; i++)
                if (table[i].Length == length && table[i].Value == code) return i;
        }
        throw new InvalidDataException("Invalid AAC code");
    }

    private double Coefficient(int magnitude, int sign, int scale)
    {
        if (magnitude == 16)
        {
            int n = 4;
            while (Read(1) != 0) n++;
            if (n > 12) throw new InvalidDataException("AAC escape out of range");
            magnitude = (1 << n) + Read(n);
        }
        return (sign == 0 ? 1 : -1) * Math.Pow(magnitude, 4.0 / 3) * Math.Pow(2, (scale - 100) / 4.0);
    }

    internal void Verify(byte[] sample, int frame)
    {
        data = sample;
        bit = 0;
        if (Read(8) != 0x21 || Read(4) != 0) throw new InvalidDataException("Expected stereo long block");
        int bands = Read(6);
        if (Read(3) != 0 || bands >= AacEncoder.BandEdges.Length) throw new InvalidDataException("AAC window");
        for (int ch = 0; ch < 2; ch++)
        {
            int scale = Read(8);
            int[] scales = new int[bands];
            for (int b = 0; b < bands;)
            {
                int book = Read(4), run = 0, part;
                do { part = Read(5); run += part; } while (part == 31);
                if (book is not (0 or 11) || run == 0 || b + run > bands) throw new InvalidDataException("AAC section");
                Array.Fill(scales, book, b, run);
                b += run;
            }
            for (int b = 0; b < bands; b++)
                if (scales[b] != 0) scales[b] = scale += Symbol(AacEncoder.ScaleCodes) - 60;
            if (Read(3) != 0) throw new InvalidDataException("Unexpected AAC tool");
            double[] spectrum = new double[1024];
            for (int b = 0; b < bands; b++)
            {
                if (scales[b] == 0) continue;
                for (int k = AacEncoder.BandEdges[b]; k < AacEncoder.BandEdges[b + 1]; k += 2)
                {
                    int pair = Symbol(AacEncoder.PairCodes);
                    int x = pair / 17, y = pair % 17;
                    int sx = x == 0 ? 0 : Read(1), sy = y == 0 ? 0 : Read(1);
                    spectrum[k] = Coefficient(x, sx, scales[b]);
                    spectrum[k + 1] = Coefficient(y, sy, scales[b]);
                }
            }
            double error = 0, energy = 0;
            for (int n = 0; n < 2048; n++)
            {
                double sum = 0, phase = Math.PI / 1024 * (n + 512.5);
                for (int k = 0; k < 1024; k++)
                    if (spectrum[k] != 0) sum += spectrum[k] * Math.Cos(phase * (k + .5));
                double value = sum * Math.Sin(Math.PI * (n + .5) / 2048) / 512;
                if (n >= 1024) { tail[ch][n - 1024] = value; continue; }
                double expected = (ch == 0 ? 9800 : 6500) * Math.Sin(Math.Tau * (frame * 1024 + n) * (ch == 0 ? 440 : 660) / 48000);
                double delta = expected - value - tail[ch][n];
                error += delta * delta;
                energy += expected * expected;
            }
            // The first window has no preceding overlap at a stream boundary.
            if (frame > 0 && error > energy * .0001)
                throw new InvalidDataException($"AAC channel {ch} reconstruction error {Math.Sqrt(error / energy):P2}");
        }
        if (Read(3) != 7 || (bit + 7) / 8 != data.Length) throw new InvalidDataException("AAC alignment");
    }
}
