using System.Runtime.InteropServices;
using System.Text;

namespace PX86.SEGADreamcastEmulator.HLE.NoBios
{
    // The replacement for the font in the boot ROM, drawn with a font of this PC: 288 narrow
    // characters (12x24: ASCII, Latin-1, half-width Japanese), then the 7056 wide ones of JIS X 0208
    // (24x24). One bit a pixel, high bit first, rows without gaps. The ROM's own symbols that
    // follow stay blank.
    internal static unsafe class Font
    {
        private const int Start = 0x100020, Height = 24, NarrowWidth = 12, WideWidth = 24, Row = 94;
        private const int NarrowSize = NarrowWidth * Height / 8, WideSize = WideWidth * Height / 8;

        internal static void Draw(Span<byte> rom)
        {
            BitmapInfo info = new() { Size = 40, Width = Row * WideWidth, Height = -Height, Planes = 1, BitCount = 32 };
            nint context = CreateCompatibleDC(0);
            nint bitmap = CreateDIBSection(context, ref info, 0, out uint* pixels, 0, 0);
            nint face = CreateFontW(-Height, 0, 0, 0, 400, 0, 0, 0, 128, 0, 0, 3, 0, "MS Gothic");
            if (bitmap == 0 || face == 0) throw new InvalidOperationException("The console font could not be drawn.");
            nint oldBitmap = SelectObject(context, bitmap);
            nint oldFace = SelectObject(context, face);
            SetTextColor(context, 0xFFFFFF);
            SetBkMode(context, 1);

            Encoding japanese = CodePagesEncodingProvider.Instance.GetEncoding(932)!;
            char* text = stackalloc char[Row];
            // 'characters' side by side, then their pixels to 'at'.
            void Line(ReadOnlySpan<char> characters, int width, Span<byte> target)
            {
                new Span<uint>(pixels, Row * WideWidth * Height).Clear();
                for (int i = 0; i < characters.Length; i++)
                {
                    text[0] = characters[i];
                    if (text[0] != ' ') TextOutW(context, i * width, 0, text, 1);
                }
                GdiFlush();
                for (int i = 0; i < characters.Length; i++)
                    for (int y = 0, bit = 0; y < Height; y++)
                        for (int x = 0; x < width; x++, bit++)
                            if ((pixels[y * Row * WideWidth + i * width + x] & 0xFF) != 0)
                                target[i * width * Height / 8 + bit / 8] |= (byte)(0x80 >> (bit & 7));
            }

            char[] narrow = new char[288];
            byte[] one = new byte[1];
            for (int i = 0; i < 96; i++)
            {
                narrow[i] = i == 0 ? '\u203E' : i == 95 ? '\u00A5' : (char)(0x20 + i);
                narrow[96 + i] = i == 0 ? ' ' : (char)(0xA0 + i);
                one[0] = (byte)(0xA0 + i);
                narrow[192 + i] = i is > 0 and < 64 ? japanese.GetString(one)[0] : ' ';
            }
            for (int i = 0; i < narrow.Length; i += Row)
                Line(narrow.AsSpan(i, Math.Min(Row, narrow.Length - i)), NarrowWidth, rom[(Start + i * NarrowSize)..]);

            // Japanese fonts have a yen sign in the backslash's place: a mirrored slash instead.
            Span<byte> slash = rom.Slice(Start + ('/' - ' ') * NarrowSize, NarrowSize), backslash = rom.Slice(Start + ('\\' - ' ') * NarrowSize, NarrowSize);
            backslash.Clear();
            for (int bit = 0; bit < NarrowWidth * Height; bit++)
            {
                int mirrored = bit - bit % NarrowWidth + NarrowWidth - 1 - bit % NarrowWidth;
                if ((slash[bit / 8] & 0x80 >> (bit & 7)) != 0) backslash[mirrored / 8] |= (byte)(0x80 >> (mirrored & 7));
            }

            // Rows 1-7 (symbols, letters) and 16-84 (kanji; the last one is short).
            int at = Start + narrow.Length * NarrowSize;
            byte[] pair = new byte[2];
            char[] wide = new char[Row];
            for (int row = 1; row <= 84; row++)
            {
                if (row == 8) row = 16;
                int count = row == 84 ? 6 : Row;
                for (int i = 0; i < count; i++)
                {
                    pair[0] = (byte)((row - 1) / 2 + (row <= 62 ? 0x81 : 0xC1));
                    pair[1] = (byte)((row & 1) != 0 ? 0x40 + i + (i >= 63 ? 1 : 0) : 0x9F + i);
                    string character = japanese.GetString(pair);
                    wide[i] = character.Length == 1 && character[0] is not ('\u3000' or '\u30FB') || row == 1 && i == 5 ? character[0] : ' ';
                }
                Line(wide.AsSpan(0, count), WideWidth, rom[at..]);
                at += count * WideSize;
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
