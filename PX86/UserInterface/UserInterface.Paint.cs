using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public sealed partial class UserInterface
    {
        // Glyph runs are rasterized just once for each string/layout, then the
        // resulting white alpha mask is tinted and blended by UIVulkan on GPU.
        internal static void RasterizeHostText(string value, int width, int height,
            int fontHeight, bool bold, bool alignLeft, bool alignRight, bool multiline, int[] pixels)
        {
            IntPtr screen = GetDC(IntPtr.Zero);
            if (screen == IntPtr.Zero) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
            IntPtr dc = IntPtr.Zero, bitmap = IntPtr.Zero, old = IntPtr.Zero;
            try
            {
                dc = CreateCompatibleDC(screen);
                var info = new BITMAPINFO();
                info.Header.Size = (uint)Marshal.SizeOf<BITMAPINFOHEADER>();
                info.Header.Width = width;
                info.Header.Height = -height;
                info.Header.Planes = 1;
                info.Header.BitCount = 32;
                bitmap = CreateDIBSection(screen, ref info, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (dc == IntPtr.Zero || bitmap == IntPtr.Zero || bits == IntPtr.Zero)
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                old = SelectObject(dc, bitmap);
                int count = checked(width * height);
                Array.Clear(pixels, 0, count);
                Marshal.Copy(pixels, 0, bits, count);
                DrawHostText(dc, value, 0, 0, width, height, fontHeight, bold,
                    0x00FFFFFF, alignLeft, multiline, alignRight);
                GdiFlush();
                Marshal.Copy(bits, pixels, 0, count);
                for (int i = 0; i < count; i++)
                {
                    int rgb = pixels[i] & 0x00FFFFFF;
                    int a = Math.Max(rgb & 255, Math.Max((rgb >> 8) & 255, (rgb >> 16) & 255));
                    pixels[i] = a == 0 ? 0 : (a << 24) | 0x00FFFFFF;
                }
            }
            finally
            {
                if (old != IntPtr.Zero && dc != IntPtr.Zero) SelectObject(dc, old);
                if (bitmap != IntPtr.Zero) DeleteObject(bitmap);
                if (dc != IntPtr.Zero) DeleteDC(dc);
                ReleaseDC(IntPtr.Zero, screen);
            }
        }

        private readonly UIVulkanCanvas persistentCanvas = new(640, 448);

        private void PaintGpuOverlay(UIVulkan renderer)
        {
            if (!displayedVisible || activePage == null)
            {
                UIRasterCache.ClearArtwork();
                return;
            }

            UIVulkanCanvas commands = persistentCanvas;
            commands.Reset(surfaceWidth, surfaceHeight);
            PaintPage(new UIRenderContext(commands, surfaceWidth, surfaceHeight));
            renderer.Present(commands);
        }

        private void PaintPage(UIRenderContext canvas)
        {
            navigator.Prepare(activePage, canvas);
            if (activePage.DrawFrame)
            {
                canvas.Fill(new UIRect(92, 64, 456, 320), 0x00231B14u, 20);
            }

            activePage.Draw(canvas);

            var controls = activePage.Controls;

            for (int i = 0; i < controls.Count; i++)
            {
                if (controls[i].Visible) controls[i].Draw(canvas, i == hoveredControl || navigator.IsFocused(controls[i]));
            }

            activePage.DrawOverlay(canvas);
            navigator.Draw(canvas);
        }

        // The x position of every character, and of the end, in the font DrawHostText uses.
        internal static int[] MeasureHostText(string text, int fontHeight)
        {
            int[] positions = new int[text.Length + 1];
            if (text.Length == 0) return positions;
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            IntPtr font = CreateFont(-fontHeight, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            IntPtr old = SelectObject(dc, font);
            int[] ends = new int[text.Length];
            if (GetTextExtentExPoint(dc, text, text.Length, 0, IntPtr.Zero, ends, out _)) ends.CopyTo(positions, 1);
            SelectObject(dc, old);
            DeleteObject(font);
            DeleteDC(dc);
            return positions;
        }

        internal static int CountHostTextLines(string text, int width, int fontHeight)
        {
            if (text.Length == 0 || width <= 0) return 1;
            IntPtr dc = CreateCompatibleDC(IntPtr.Zero);
            IntPtr font = CreateFont(-fontHeight, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            IntPtr old = SelectObject(dc, font);
            int lines = HostText.Lines(dc, text, width);
            SelectObject(dc, old);
            DeleteObject(font);
            DeleteDC(dc);
            return lines;
        }

        internal static void DrawHostText(IntPtr hdc, string text, int left, int top, int right, int bottom, int fontHeight, bool bold, uint color = 0x00F5F5F5, bool alignLeft = false, bool multiline = false, bool alignRight = false)
        {
            if (string.IsNullOrEmpty(text))
            {
                return;
            }

            IntPtr font = CreateFont(-fontHeight, 0, 0, 0, bold ? 700 : 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            IntPtr oldFont = SelectObject(hdc, font);
            uint oldColor = SetTextColor(hdc, color);
            int oldMode = SetBkMode(hdc, TRANSPARENT);
            HostText.Draw(hdc, text, left, top, right, bottom,
                multiline || alignLeft ? HostText.Align.Left : alignRight ? HostText.Align.Right : HostText.Align.Center, multiline);

            SetBkMode(hdc, oldMode);
            SetTextColor(hdc, oldColor);
            SelectObject(hdc, oldFont);
            DeleteObject(font);
        }
    }
}
