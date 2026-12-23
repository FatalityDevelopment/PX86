using System;
using System.Runtime.InteropServices;

namespace PX86
{
    // Text in the font selected into a device context, always shown whole: text too long
    // for its box is drawn in the largest smaller size that fits, on more lines where the
    // box has room for them. Nothing is cut off or shortened with dots.
    internal static class HostText
    {
        internal enum Align { Left, Center, Right }

        private const int SmallestFont = 5;

        internal static void Draw(IntPtr dc, string text, int left, int top, int right, int bottom, Align align, bool multiline = false)
        {
            if (string.IsNullOrEmpty(text) || right <= left || bottom <= top) return;
            int width = right - left, height = bottom - top;
            uint format = DT_NOPREFIX | (align == Align.Center ? DT_CENTER : align == Align.Right ? DT_RIGHT : 0);
            if (!multiline && Fits(dc, text, width, int.MaxValue, DT_SINGLELINE | DT_NOPREFIX, out _))
            {
                DrawAt(dc, text, left, top, right, bottom, format | DT_SINGLELINE | DT_VCENTER);
                return;
            }

            IntPtr original = GetCurrentObject(dc, OBJ_FONT);
            LOGFONT font = default;
            if (original == IntPtr.Zero || GetObject(original, Marshal.SizeOf<LOGFONT>(), ref font) == 0) return;
            int sign = font.Height < 0 ? -1 : 1, full = Math.Max(SmallestFont, Math.Abs(font.Height));
            for (int size = full; size >= SmallestFont; size--)
            {
                font.Height = sign * size;
                IntPtr sized = CreateFontIndirect(ref font);
                SelectObject(dc, sized);
                bool done = true;
                int used = height;
                // Breaking inside a word (a long path) is better than very small letters.
                uint wrap = DT_WORDBREAK | (size == SmallestFont || size * 10 <= full * 7 ? DT_EDITCONTROL : 0);
                if (!multiline && Fits(dc, text, width, int.MaxValue, DT_SINGLELINE | DT_NOPREFIX, out _))
                    DrawAt(dc, text, left, top, right, bottom, format | DT_SINGLELINE | DT_VCENTER);
                else if (Fits(dc, text, width, height, wrap | DT_NOPREFIX, out used) || size == SmallestFont)
                {
                    int start = multiline ? top : top + Math.Max(0, (height - used) / 2);
                    DrawAt(dc, text, left, start, right, bottom, format | wrap);
                }
                else done = false;
                SelectObject(dc, original);
                DeleteObject(sized);
                if (done) return;
            }
        }

        internal static int Width(IntPtr dc, string text)
        {
            RECT measured = default;
            DrawText(dc, text, text.Length, ref measured, DT_CALCRECT | DT_SINGLELINE | DT_NOPREFIX);
            return measured.Right - measured.Left;
        }

        // Lines the text takes when wrapped at this width.
        internal static int Lines(IntPtr dc, string text, int width)
        {
            Fits(dc, "A", int.MaxValue, int.MaxValue, DT_SINGLELINE | DT_NOPREFIX, out int line);
            Fits(dc, text, width, int.MaxValue, DT_WORDBREAK | DT_NOPREFIX, out int all);
            return Math.Max(1, line == 0 ? 1 : (all + line / 2) / line);
        }

        private static bool Fits(IntPtr dc, string text, int width, int height, uint format, out int used)
        {
            RECT measured = new() { Right = width };
            DrawText(dc, text, text.Length, ref measured, format | DT_CALCRECT);
            used = measured.Bottom - measured.Top;
            return measured.Right - measured.Left <= width && used <= height;
        }

        private static void DrawAt(IntPtr dc, string text, int left, int top, int right, int bottom, uint format)
        {
            RECT bounds = new() { Left = left, Top = top, Right = right, Bottom = bottom };
            DrawText(dc, text, text.Length, ref bounds, format);
        }

        private const uint DT_CENTER = 0x1, DT_RIGHT = 0x2, DT_VCENTER = 0x4, DT_WORDBREAK = 0x10, DT_SINGLELINE = 0x20,
            DT_CALCRECT = 0x400, DT_NOPREFIX = 0x800, DT_EDITCONTROL = 0x2000;
        private const uint OBJ_FONT = 6;

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct LOGFONT
        {
            public int Height, Width, Escapement, Orientation, Weight;
            public byte Italic, Underline, StrikeOut, Script, OutPrecision, ClipPrecision, Quality, PitchAndFamily;
            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FaceName;
        }

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int DrawText(IntPtr dc, string text, int length, ref RECT bounds, uint format);
        [DllImport("gdi32.dll")] private static extern IntPtr GetCurrentObject(IntPtr dc, uint type);
        [DllImport("gdi32.dll", EntryPoint = "GetObjectW", CharSet = CharSet.Unicode)]
        private static extern int GetObject(IntPtr handle, int size, ref LOGFONT font);
        [DllImport("gdi32.dll", EntryPoint = "CreateFontIndirectW", CharSet = CharSet.Unicode)]
        private static extern IntPtr CreateFontIndirect(ref LOGFONT font);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr handle);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr handle);
    }
}
