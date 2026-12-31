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
        if (!UIImages.TryReadEmbeddedPixels($"Resources/Cursors/{(kind == Shape.Stylus ? "Stylus" : "TargetReticle")}.png", out int[] image, out int width, out int height)) return pixels;
        for (int y = 0; y < Math.Min(Size, height); y++)
            for (int x = 0; x < Math.Min(Size, width); x++)
            {
                uint color = (uint)image[y * width + x], alpha = color >> 24;
                uint Channel(int shift) => ((color >> shift & 0xFF) * alpha + 127) / 255;
                pixels[y * Size + x] = Channel(16) | Channel(8) << 8 | Channel(0) << 16 | alpha << 24;
            }
        return pixels;
    }
}
