using System.Drawing;
using System.Runtime.InteropServices;

namespace PX86;

// The game's cursor (the DS stylus, the light-gun reticle) for the video. On screen it is the system's
// mouse cursor, which no presented frame contains, so the encoder draws it into its own copy.
internal readonly record struct CaptureCursor(CaptureCursor.Shape Kind, float Left, float Top, int WindowWidth, int WindowHeight)
{
    internal enum Shape { None, Reticle, Stylus }
    internal const int Size = 32;

    // RGBA with premultiplied alpha, so that scaling keeps the edges clean.
    internal static uint[] Pixels(Shape kind)
    {
        uint[] pixels = new uint[Size * Size];
        using Stream? png = typeof(CaptureCursor).Assembly.GetManifestResourceStream($"PX86.Resources.Cursors.{(kind == Shape.Stylus ? "Stylus" : "TargetReticle")}.png");
        if (png == null) return pixels;
        using var image = new Bitmap(png);
        for (int y = 0; y < Math.Min(Size, image.Height); y++)
            for (int x = 0; x < Math.Min(Size, image.Width); x++)
            {
                Color color = image.GetPixel(x, y);
                uint Channel(int value) => (uint)(value * color.A + 127) / 255;
                pixels[y * Size + x] = Channel(color.R) | Channel(color.G) << 8 | Channel(color.B) << 16 | (uint)color.A << 24;
            }
        return pixels;
    }
}
