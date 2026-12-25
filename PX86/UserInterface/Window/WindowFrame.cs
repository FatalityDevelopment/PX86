using System;
using System.Runtime.InteropServices;

namespace PX86
{
    // What DWM knows about a window's frame, in the units PX86 places its windows in.
    // With display scaling (125%, 150%...) Windows gives PX86 scaled-down coordinates, but
    // DWM answers in the screen's real pixels: the two may not be mixed unconverted.
    internal static class WindowFrame
    {
        // The invisible resize borders between the window's bounds and its visible frame.
        internal static bool Borders(IntPtr hwnd, out int left, out int top, out int right, out int bottom)
        {
            left = top = right = bottom = 0;
            if (!GetWindowRect(hwnd, out RECT window) || !PixelBounds(hwnd, out RECT pixels) ||
                DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out RECT frame, Marshal.SizeOf<RECT>()) != 0 ||
                frame.right <= frame.left || frame.bottom <= frame.top)
                return false;
            int width = window.right - window.left, pixelWidth = pixels.right - pixels.left;
            left = FromPixels(frame.left - pixels.left, width, pixelWidth);
            top = FromPixels(frame.top - pixels.top, width, pixelWidth);
            right = FromPixels(pixels.right - frame.right, width, pixelWidth);
            bottom = FromPixels(pixels.bottom - frame.bottom, width, pixelWidth);
            return true;
        }

        // Where the minimize, maximize and close buttons begin, from the window's left edge; 0 unknown.
        internal static int CaptionButtonsLeft(IntPtr hwnd)
        {
            if (!GetWindowRect(hwnd, out RECT window) || !PixelBounds(hwnd, out RECT pixels) ||
                DwmGetWindowAttribute(hwnd, DWMWA_CAPTION_BUTTON_BOUNDS, out RECT buttons, Marshal.SizeOf<RECT>()) != 0)
                return 0;
            int width = window.right - window.left;
            // The buttons end inside the window: past its width, the answer is in real pixels.
            int left = buttons.right > width ? FromPixels(buttons.left, width, pixels.right - pixels.left) : buttons.left;
            return left > 0 && left < width ? left : 0;
        }

        private static int FromPixels(int value, int width, int pixelWidth) =>
            width == pixelWidth || pixelWidth <= 0 ? value : (int)Math.Round((double)value * width / pixelWidth);

        // The window's bounds in the screen's real pixels, whatever the display scaling.
        private static bool PixelBounds(IntPtr hwnd, out RECT bounds)
        {
            IntPtr previous = SetThreadDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE);
            bool known = GetWindowRect(hwnd, out bounds);
            if (previous != IntPtr.Zero) SetThreadDpiAwarenessContext(previous);
            return known;
        }

        private const int DWMWA_CAPTION_BUTTON_BOUNDS = 5, DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private static readonly IntPtr DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE = -3;

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern IntPtr SetThreadDpiAwarenessContext(IntPtr context);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT rect, int size);
    }
}
