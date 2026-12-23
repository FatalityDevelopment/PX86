using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace PX86.GCEmulator.HLE.NoBios
{
    // The replacement for the console font that games read from the IPL ROM: the characters 20-FF
    // drawn with a font of this PC, in the ROM's sheet format and packing.
    internal static unsafe class Font
    {
        private const int Cell = 24, Height = 22, Baseline = 19, Columns = 21, Rows = 11, Sheet = 512;
        private const int First = 0x20, Last = 0xFF;
        private const int WidthTable = 48, Image = WidthTable + Last - First + 1;
        private const uint Address = 0x1FCF00;          // Latin characters
        private const uint JapaneseAddress = 0x1AFF00;  // the same characters for a program that asks for this one
        private const int Capacity = 0x3000;

        internal static void Load(uint* ipl)
        {
            byte[] font = Pack(Draw(true));
            // The Latin font's place in the ROM is limited: without grey levels it is far smaller.
            if (font.Length > Capacity) font = Pack(Draw(false));
            if (font.Length > Capacity) return;
            foreach (uint start in (ReadOnlySpan<uint>)[Address, JapaneseAddress])
                for (int i = 0; i < font.Length; i += 4)
                    ipl[(start + (uint)i) / 4] = BinaryPrimitives.ReadUInt32BigEndian(font.AsSpan(i));
        }

        // Header, character widths, then one 512x512 sheet of 8x8 tiles with two bits a pixel.
        private static byte[] Draw(bool grey)
        {
            byte[] font = new byte[Image + Sheet * Sheet / 4];
            void Half(int at, int value) => BinaryPrimitives.WriteUInt16BigEndian(font.AsSpan(at), (ushort)value);
            Half(2, First);
            Half(4, Last);
            Half(6, First);             // drawn for a character it does not have
            Half(8, Cell);              // ascent; the descent stays 0
            Half(12, Cell);             // widest character
            Half(14, Cell + 4);         // line height
            Half(16, Cell);
            Half(18, Cell);
            BinaryPrimitives.WriteInt32BigEndian(font.AsSpan(20), Sheet * Sheet / 2);
            Half(26, Columns);
            Half(28, Rows);
            Half(30, Sheet);
            Half(32, Sheet);
            Half(34, WidthTable);
            BinaryPrimitives.WriteInt32BigEndian(font.AsSpan(36), Image);
            BinaryPrimitives.WriteInt32BigEndian(font.AsSpan(40), Sheet * Sheet / 2);
            font[45] = 0x55;            // the four levels
            font[46] = 0xAA;
            font[47] = 0xFF;

            BitmapInfo info = new() { Size = 40, Width = Cell, Height = -Cell, Planes = 1, BitCount = 32 };
            nint context = CreateCompatibleDC(0);
            nint bitmap = CreateDIBSection(context, ref info, 0, out uint* pixels, 0, 0);
            nint face = CreateFontW(-Height, 0, 0, 0, 600, 0, 0, 0, 0, 0, 0, grey ? 4u : 3u, 0, "Segoe UI");
            if (bitmap == 0 || face == 0) throw new InvalidOperationException("The console font could not be drawn.");
            nint oldBitmap = SelectObject(context, bitmap);
            nint oldFace = SelectObject(context, face);
            SetTextColor(context, 0xFFFFFF);
            SetBkMode(context, 1);
            SetTextAlign(context, 24); // from the baseline
            char* text = stackalloc char[1];
            for (int code = First; code <= Last; code++)
            {
                text[0] = Character(code);
                new Span<uint>(pixels, Cell * Cell).Clear();
                GetTextExtentPoint32W(context, text, 1, out Extent extent);
                int width = Math.Min(extent.Width, Cell);
                TextOutW(context, 0, Baseline, text, 1);
                GdiFlush();
                int index = code - First;
                font[WidthTable + index] = (byte)width;
                int left = index % Columns * Cell, top = index / Columns * Cell;
                for (int y = 0; y < Cell; y++)
                    for (int x = 0; x < width; x++)
                    {
                        int level = (int)((pixels[y * Cell + x] >> 8 & 255) + 42) / 85;
                        int sheetX = left + x, sheetY = top + y;
                        int pixel = (sheetY / 8 * (Sheet / 8) + sheetX / 8) * 64 + sheetY % 8 * 8 + sheetX % 8;
                        font[Image + pixel / 4] |= (byte)(level << (6 - pixel % 4 * 2));
                    }
            }
            SelectObject(context, oldFace);
            SelectObject(context, oldBitmap);
            DeleteObject(face);
            DeleteObject(bitmap);
            DeleteDC(context);
            return font;
        }

        // Windows-1252, the console's Latin character set.
        private static char Character(int code) => code is >= 0x80 and < 0xA0
            ? "\u20AC \u201A\u0192\u201E\u2026\u2020\u2021\u02C6\u2030\u0160\u2039\u0152 \u017D  \u2018\u2019\u201C\u201D\u2022\u2013\u2014\u02DC\u2122\u0161\u203A\u0153 \u017E\u0178"[code - 0x80]
            : code == 0x7F ? ' ' : (char)code;

        // Yay0: flag bits (literal or copy), copies (length and distance) and literal bytes in
        // three runs behind a 16-byte header.
        private static byte[] Pack(byte[] data)
        {
            List<uint> flags = [];
            List<byte> copies = [], literals = [];
            int[] newest = new int[0x10000], older = new int[data.Length];
            Array.Fill(newest, -1);
            int count = 0, inserted = 0;
            (int Length, int Distance) Find(int at)
            {
                for (; inserted < at; inserted++)
                {
                    if (inserted + 1 >= data.Length) continue;
                    int pair = data[inserted] << 8 | data[inserted + 1];
                    older[inserted] = newest[pair];
                    newest[pair] = inserted;
                }
                if (at + 2 >= data.Length) return default;
                int limit = Math.Min(0x111, data.Length - at), best = 0, distance = 0, tries = 0;
                for (int from = newest[data[at] << 8 | data[at + 1]]; from >= 0 && at - from <= 0x1000 && tries < 512; from = older[from], tries++)
                {
                    int length = 2;
                    while (length < limit && data[from + length] == data[at + length]) length++;
                    if (length <= best) continue;
                    best = length;
                    distance = at - from;
                    if (best == limit) break;
                }
                return best >= 3 ? (best, distance) : default;
            }
            void Flag(bool literal)
            {
                if (count % 32 == 0) flags.Add(0);
                if (literal) flags[^1] |= 0x80000000u >> (count % 32);
                count++;
            }
            for (int at = 0; at < data.Length;)
            {
                (int length, int distance) = Find(at);
                // A longer copy one byte on is worth a literal.
                if (length != 0 && length < 0x111 && Find(at + 1).Length > length + 1) length = 0;
                Flag(length == 0);
                if (length == 0)
                {
                    literals.Add(data[at++]);
                    continue;
                }
                int packed = distance - 1 | (length < 18 ? length - 2 << 12 : 0);
                copies.Add((byte)(packed >> 8));
                copies.Add((byte)packed);
                if (length >= 18) literals.Add((byte)(length - 18));
                at += length;
            }
            int copyStart = 16 + flags.Count * 4, literalStart = copyStart + copies.Count;
            byte[] result = new byte[literalStart + literals.Count + 3 & ~3];
            "Yay0"u8.CopyTo(result);
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(4), data.Length);
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(8), copyStart);
            BinaryPrimitives.WriteInt32BigEndian(result.AsSpan(12), literalStart);
            for (int i = 0; i < flags.Count; i++) BinaryPrimitives.WriteUInt32BigEndian(result.AsSpan(16 + i * 4), flags[i]);
            copies.CopyTo(result, copyStart);
            literals.CopyTo(result, literalStart);
            return result;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct BitmapInfo
        {
            public int Size, Width, Height;
            public short Planes, BitCount;
            public int Compression, SizeImage, XPelsPerMeter, YPelsPerMeter, ClrUsed, ClrImportant, Colors;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Extent { public int Width, Height; }

        [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint context);
        [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint context, ref BitmapInfo info, uint usage, out uint* bits, nint section, uint offset);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
        private static extern nint CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline,
            uint strikeout, uint charset, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);
        [DllImport("gdi32.dll")] private static extern nint SelectObject(nint context, nint item);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint item);
        [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint context);
        [DllImport("gdi32.dll")] private static extern uint SetTextColor(nint context, uint color);
        [DllImport("gdi32.dll")] private static extern uint SetTextAlign(nint context, uint align);
        [DllImport("gdi32.dll")] private static extern int SetBkMode(nint context, int mode);
        [DllImport("gdi32.dll")] private static extern bool GetTextExtentPoint32W(nint context, char* text, int count, out Extent extent);
        [DllImport("gdi32.dll")] private static extern bool TextOutW(nint context, int x, int y, char* text, int count);
        [DllImport("gdi32.dll")] private static extern bool GdiFlush();
    }
}
