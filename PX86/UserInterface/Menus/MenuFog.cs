using System;
using System.Diagnostics;

namespace PX86.Menus
{
    // A small, reusable pixel surface: no image files, network I/O, or
    // per-frame allocations. Two different fields drift upward continuously.
    internal sealed class MenuFog
    {
        private const int Width = 240;
        private const int Height = 168;
        private const int FieldHeight = 512;

        private static readonly byte[] near = BuildField(31);
        private static readonly byte[] far = BuildField(97);
        private static readonly int[] gpuNoise = BuildGpuNoise();
        private static readonly long startTicks = Stopwatch.GetTimestamp();
        public static double CurrentTime => (Stopwatch.GetTimestamp() - startTicks) / (double)Stopwatch.Frequency;

        public void Draw(UIRenderContext canvas, double seconds, uint tintRgb)
        {
            canvas.DrawFog(gpuNoise, Width, FieldHeight, seconds, tintRgb);
        }

        private static int[] BuildGpuNoise()
        {
            int[] result = new int[Width * FieldHeight];
            for (int index = 0; index < result.Length; index++)
                result[index] = unchecked((int)0xFF000000) | (near[index] << 16) | (far[index] << 8);
            return result;
        }

        private static byte[] BuildField(int seed)
        {
            byte[] field = new byte[Width * FieldHeight];

            for (int y = 0; y < FieldHeight; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    float value = Noise(x * 0.014f, y * 0.013f, seed) * 0.62f;
                    value += Noise(x * 0.030f, y * 0.028f, seed + 17) * 0.28f;
                    value += Noise(x * 0.062f, y * 0.053f, seed + 41) * 0.10f;
                    field[y * Width + x] = (byte)Math.Clamp((int)(128 + value * 110), 0, 255);
                }
            }

            // Blend the field's seam so a complete scroll never snaps back.
            for (int y = FieldHeight - 40; y < FieldHeight; y++)
            {
                float amount = (y - (FieldHeight - 40)) / 39.0f;
                for (int x = 0; x < Width; x++)
                {
                    int index = y * Width + x;
                    field[index] = (byte)(field[index] * (1 - amount) + field[x] * amount);
                }
            }

            return field;
        }

        private static float Noise(float x, float y, int seed)
        {
            int ix = (int)MathF.Floor(x);
            int iy = (int)MathF.Floor(y);
            float fx = x - ix;
            float fy = y - iy;
            fx = fx * fx * (3 - 2 * fx);
            fy = fy * fy * (3 - 2 * fy);

            float top = Hash(ix, iy, seed) * (1 - fx) + Hash(ix + 1, iy, seed) * fx;
            float bottom = Hash(ix, iy + 1, seed) * (1 - fx) + Hash(ix + 1, iy + 1, seed) * fx;
            return top * (1 - fy) + bottom * fy;
        }

        private static float Hash(int x, int y, int seed)
        {
            uint value = unchecked((uint)(x * 374761393 + y * 668265263 + seed * 1442695041));
            value = unchecked((value ^ (value >> 13)) * 1274126177u);
            value ^= value >> 16;
            return (value & 65535) / 32767.5f - 1;
        }
    }
}
