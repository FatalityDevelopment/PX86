using System.Runtime.InteropServices;

namespace PX86;

// Draws the overlay's lines as premultiplied BGRA pixels. Each line stands on its own: a name
// with its reading right after it, placed against the side of the screen it is shown on. The letters carry a dark outline, so they read on any picture without a
// panel behind them. The font is Windows' own text font at its own size, whatever the
// size of the window; it is only made smaller when the lines would not fit.
internal sealed unsafe class OverlayPicture
{
    internal const int MaxPixels = 1 << 20;
    private const int SmallestFont = 8;
    private int lastWidth, lastHeight;
    private string painted = string.Empty;

    // False when it would look the same as the last one.
    internal bool Paint(List<(string Label, string Value)> lines, int screenWidth, int screenHeight, HostText.Align side,
        ref uint[] pixels, out int width, out int height)
    {
        width = height = 0;
        string content = side + "\n" + string.Join('\n', lines.Select(line => line.Label + " " + line.Value));
        bool resized = screenWidth != lastWidth || screenHeight != lastHeight;
        if (!resized && content == painted) return false;
        (lastWidth, lastHeight) = (screenWidth, screenHeight);
        painted = content;
        if (lines.Count == 0) return true;

        IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
        try
        {
            var (size, name) = SystemFont();
            for (int font = size; ; font--)
            {
                IntPtr face = CreateFont(-font, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, AntiAliased, 0, name);
                IntPtr oldFace = SelectObject(dc, face);
                try
                {
                    var placed = new (int Left, int Value, int Right)[lines.Count];
                    int margin = (int)MathF.Ceiling(Outline(font)) + 1, gap = font / 2, row = font * 3 / 2;
                    for (int i = 0; i < placed.Length; i++)
                    {
                        int value = HostText.Width(dc, lines[i].Label) + gap;
                        placed[i] = (0, value, value + HostText.Width(dc, lines[i].Value));
                    }
                    int widest = placed.Max(line => line.Right);
                    width = margin * 2 + widest;
                    height = margin * 2 + row * lines.Count;
                    bool fits = width <= screenWidth && height <= screenHeight && width * height <= MaxPixels;
                    if (!fits && font > SmallestFont) continue;
                    if (!fits) { width = height = 0; return true; }
                    for (int i = 0; i < placed.Length; i++)
                    {
                        int free = widest - placed[i].Right;
                        int left = margin + (side == HostText.Align.Left ? 0 : side == HostText.Align.Center ? free / 2 : free);
                        placed[i] = (left, left + placed[i].Value, left + placed[i].Right);
                    }
                    Render(dc, lines, placed, ref pixels, width, height, margin, row, font);
                    return true;
                }
                finally
                {
                    SelectObject(dc, oldFace);
                    DeleteObject(face);
                }
            }
        }
        finally { DeleteDC(dc); }
    }

    private static void Render(IntPtr dc, List<(string Label, string Value)> lines,
        (int Left, int Value, int Right)[] placed, ref uint[] pixels, int width, int height, int margin, int row, int font)
    {
        var info = new BitmapInfo { Size = 40, Width = width, Height = -height, Planes = 1, BitCount = 32 };
        IntPtr bitmap = CreateDIBSection(dc, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
        if (bitmap == IntPtr.Zero) throw new OutOfMemoryException("Metrics overlay bitmap.");
        IntPtr oldBitmap = SelectObject(dc, bitmap);
        try
        {
            // White on black: each pixel's brightness is how much of it the text covers.
            new Span<uint>((void*)bits, width * height).Clear();
            SetBkMode(dc, 1);
            SetTextColor(dc, 0x00FFFFFF);
            for (int i = 0; i < lines.Count; i++)
            {
                int top = margin + i * row;
                HostText.Draw(dc, lines[i].Label, placed[i].Left, top, placed[i].Value, top + row, HostText.Align.Left);
                HostText.Draw(dc, lines[i].Value, placed[i].Value, top, placed[i].Right + 1, top + row, HostText.Align.Left);
            }
            GdiFlush();

            if (pixels.Length < width * height) pixels = new uint[width * height];
            uint* source = (uint*)bits;
            float radius = Outline(font);
            int reach = (int)MathF.Ceiling(radius);
            for (int y = 0; y < height; y++)
            {
                int valueStart = placed[Math.Clamp((y - margin) / row, 0, placed.Length - 1)].Value - 2;
                for (int x = 0; x < width; x++)
                {
                    // The outline is the letters' own shape, grown by its width.
                    float text = Cover(source, x, y, width), edge = 0;
                    for (int dy = -reach; dy <= reach; dy++)
                        for (int dx = -reach; dx <= reach; dx++)
                        {
                            if ((uint)(x + dx) >= (uint)width || (uint)(y + dy) >= (uint)height) continue;
                            float near = Math.Clamp(radius + 0.5f - MathF.Sqrt(dx * dx + dy * dy), 0, 1);
                            if (near > 0) edge = Math.Max(edge, near * Cover(source, x + dx, y + dy, width));
                        }
                    bool name = x < valueStart;
                    float alpha = text + (1 - text) * edge;
                    pixels[y * width + x] = Byte(alpha) << 24 | Byte(text * (name ? 0.72f : 1f)) << 16 |
                        Byte(text * (name ? 0.84f : 1f)) << 8 | Byte(text);
                }
            }
        }
        finally
        {
            SelectObject(dc, oldBitmap);
            DeleteObject(bitmap);
        }
    }

    private static uint Byte(float value) => (uint)Math.Clamp((int)(value * 255f + 0.5f), 0, 255);

    private static float Cover(uint* source, int x, int y, int width) => (source[y * width + x] >> 8 & 0xFF) / 255f;
    private static float Outline(int font) => Math.Max(1.5f, font / 9f);

    // The font of Windows' own messages: its height in pixels and its name.
    private static (int Size, string Name) SystemFont()
    {
        const int structure = 504, messageFont = 408; // NONCLIENTMETRICSW and its lfMessageFont
        byte* metrics = stackalloc byte[structure];
        *(int*)metrics = structure;
        if (!SystemParametersInfo(0x29, structure, metrics, 0)) return (12, "Segoe UI");
        return (Math.Max(SmallestFont, Math.Abs(*(int*)(metrics + messageFont))), new string((char*)(metrics + messageFont + 28)));
    }

    private const uint AntiAliased = 4;

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfo
    {
        public int Size, Width, Height;
        public short Planes, BitCount;
        public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ColorsUsed, ColorsImportant, Colors;
    }

    [DllImport("gdi32.dll")] private static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll", EntryPoint = "CreateFontW", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic,
        uint underline, uint strikeOut, uint charset, uint output, uint clip, uint quality, uint pitch, string face);
    [DllImport("gdi32.dll")] private static extern IntPtr CreateDIBSection(IntPtr dc, ref BitmapInfo info, uint usage, out IntPtr bits, IntPtr section, uint offset);
    [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
    [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
    [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW")]
    private static extern bool SystemParametersInfo(uint action, uint size, void* data, uint flags);
}
