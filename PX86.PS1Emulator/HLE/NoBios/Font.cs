using System.Runtime.InteropServices;
using System.Text;

namespace PX86.PS1Emulator.HLE.NoBios
{
    // The replacement for the font in the BIOS, drawn with a font of this PC: the Shift-JIS symbols
    // and letters 0x8140-0x84BE, then the kanji 0x889F-0x9872. 16x15 pixels each, one bit a pixel,
    // high bit first, in the console's order.
    internal static unsafe class Font
    {
        private const int Width = 16, Height = 15, Size = Width / 8 * Height, Columns = 128;

        // First and last code of each run without gaps.
        internal static readonly (int First, int Last)[] Ranges =
        [
            (0x8140, 0x817E), (0x8180, 0x81AC), (0x81B8, 0x81BF), (0x81C8, 0x81CE), (0x81DA, 0x81E8), (0x81F0, 0x81F7), (0x81FC, 0x81FC),
            (0x824F, 0x8258), (0x8260, 0x8279), (0x8281, 0x829A), (0x829F, 0x82F1), (0x8340, 0x837E), (0x8380, 0x8396), (0x839F, 0x83B6),
            (0x83BF, 0x83D6), (0x8440, 0x8460), (0x8470, 0x847E), (0x8480, 0x8491), (0x849F, 0x84BE)
        ];

        private static IEnumerable<int> Codes()
        {
            foreach ((int first, int last) in Ranges)
                for (int code = first; code <= last; code++) yield return code;
            for (int code = 0x889F; code <= 0x9872; code++)
                if ((code & 0xFF) is >= 0x40 and <= 0xFC and not 0x7F) yield return code;
        }

        internal static void Draw(Span<byte> target)
        {
            BitmapInfo info = new() { Size = 40, Width = Columns * Width, Height = -Height, Planes = 1, BitCount = 32 };
            nint context = CreateCompatibleDC(0);
            nint bitmap = CreateDIBSection(context, ref info, 0, out uint* pixels, 0, 0);
            nint face = CreateFontW(-Height, 0, 0, 0, 400, 0, 0, 0, 128, 0, 0, 3, 0, "MS Gothic");
            if (bitmap == 0 || face == 0) throw new InvalidOperationException("The console font could not be drawn.");
            nint oldBitmap = SelectObject(context, bitmap);
            nint oldFace = SelectObject(context, face);
            SetTextColor(context, 0xFFFFFF);
            SetBkMode(context, 1);

            Encoding japanese = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
            byte[] pair = new byte[2];
            char* text = stackalloc char[1];
            int at = 0;
            foreach (int[] line in Codes().Chunk(Columns))
            {
                new Span<uint>(pixels, Columns * Width * Height).Clear();
                for (int i = 0; i < line.Length; i++)
                {
                    pair[0] = (byte)(line[i] >> 8);
                    pair[1] = (byte)line[i];
                    string character = japanese.GetString(pair);
                    if (character.Length != 1 || character[0] is '\u3000') continue;
                    text[0] = character[0];
                    TextOutW(context, i * Width, 0, text, 1);
                }
                GdiFlush();
                for (int i = 0; i < line.Length; i++, at += Size)
                    for (int y = 0; y < Height; y++)
                        for (int x = 0; x < Width; x++)
                            if ((pixels[(y * Columns + i) * Width + x] & 0xFF) != 0)
                                target[at + y * 2 + x / 8] |= (byte)(0x80 >> (x & 7));
            }

            SelectObject(context, oldFace);
            SelectObject(context, oldBitmap);
            DeleteObject(face);
            DeleteObject(bitmap);
            DeleteDC(context);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant, Colors;
        }

        [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint context);
        [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint context, ref BitmapInfo info, uint usage, out uint* bits, nint section, uint offset);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline,
            uint strikeout, uint charset, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);
        [DllImport("gdi32.dll")] private static extern nint SelectObject(nint context, nint item);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint context);
        [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint context, uint color);
        [DllImport("gdi32.dll")] private static extern int SetBkMode(nint context, int mode);
        [DllImport("gdi32.dll")] private static extern bool TextOutW(nint context, int x, int y, char* text, int count);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    }
}
