using System;
using System.Diagnostics;
using System.Threading.Tasks;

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

        // The Background settings: the fog moves or stands still, or a wallpaper replaces it.
        private const string DefaultWallpaper = "Default";
        // It shares the menus' texture with the covers and texts.
        private const int WallpaperWidth = 1280, WallpaperHeight = 900;
        private static bool animated = true;
        private static string wallpaperPath = DefaultWallpaper;
        private static volatile UIBitmap? wallpaper;

        internal static void LoadOptions()
        {
            animated = global::PX86.Settings.GetString("ui_animated_background") != "0";
            string path = global::PX86.Settings.GetString("ui_wallpaper") ?? DefaultWallpaper;
            if (path == wallpaperPath) return;
            wallpaperPath = path;
            wallpaper = null;
            if (path.Length == 0 || path == DefaultWallpaper) return;
            Task.Run(() =>
            {
                UIBitmap? picture = LoadWallpaper(path);
                if (path == wallpaperPath) wallpaper = picture;
            });
        }

        private static UIBitmap? LoadWallpaper(string path)
        {
            if (!UIImages.TryReadPixels(path, null, out int[] pixels, out int width, out int height, fullSize: true))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, "Wallpaper could not be read: " + path);
                return null;
            }
            double scale = Math.Min(1, Math.Min((double)WallpaperWidth / width, (double)WallpaperHeight / height));
            int newWidth = Math.Max(1, (int)(width * scale)), newHeight = Math.Max(1, (int)(height * scale));
            int[] result = new int[newWidth * newHeight];
            // Each pixel is the average of those it replaces, darkened so that the texts on it stay readable.
            const int Shade = 85;
            Parallel.For(0, newHeight, y =>
            {
                int top = (int)((long)y * height / newHeight), bottom = Math.Max(top + 1, (int)((long)(y + 1) * height / newHeight));
                for (int x = 0; x < newWidth; x++)
                {
                    int left = (int)((long)x * width / newWidth), right = Math.Max(left + 1, (int)((long)(x + 1) * width / newWidth));
                    long red = 0, green = 0, blue = 0;
                    for (int row = top; row < bottom; row++)
                        for (int column = left; column < right; column++)
                        {
                            uint pixel = (uint)pixels[row * width + column];
                            uint alpha = pixel >> 24;
                            red += (pixel >> 16 & 255) * alpha;
                            green += (pixel >> 8 & 255) * alpha;
                            blue += (pixel & 255) * alpha;
                        }
                    long count = (long)(bottom - top) * (right - left) * 255 * 255;
                    result[y * newWidth + x] = unchecked((int)0xFF000000) | (int)(red * Shade / count) << 16 |
                        (int)(green * Shade / count) << 8 | (int)(blue * Shade / count);
                }
            });
            return new UIBitmap(result, newWidth, newHeight);
        }

        // Behind the menus, as the settings ask.
        public void Draw(UIRenderContext canvas, uint tintRgb)
        {
            if (wallpaper is { } picture) canvas.DrawBackground(picture);
            else Draw(canvas, animated ? CurrentTime : 0, tintRgb);
        }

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
