using System;
using System.Runtime.InteropServices;

namespace PX86
{
    // Draws right-aligned rates or centered game text without changing the native caption.
    // This non-activating, click-through owned popup is positioned using the real
    // window geometry and DWM's caption-button bounds, never fixed space padding.
    internal sealed class WindowCaption
    {
        private const uint WS_POPUP = 0x80000000;
        private const uint WS_EX_TRANSPARENT = 0x00000020;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint WS_EX_LAYERED = 0x00080000;
        private const uint WS_EX_NOACTIVATE = 0x08000000;
        private const uint LWA_COLORKEY = 0x00000001;
        private const uint WM_PAINT = 0x000F;
        private const uint WM_ERASEBKGND = 0x0014;
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOZORDER = 0x0004;
        private const int DT_CENTER = 0x0001;
        private const int DT_RIGHT = 0x0002;
        private const int DT_END_ELLIPSIS = 0x8000;
        private const int DT_VCENTER = 0x0004;
        private const int DT_SINGLELINE = 0x0020;
        private const int DT_NOPREFIX = 0x0800;
        private const int TRANSPARENT = 1;
        private const int LOGPIXELSY = 90;
        private const int SM_CXSIZE = 30;
        private const int SM_CXEDGE = 45;
        private const int DWMWA_CAPTION_BUTTON_BOUNDS = 5;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        // Black chroma key: magenta contaminated the antialiased white glyph edges.
        private const uint COLOR_KEY = 0x00000000;

        private static int classSerial;
        private readonly IntPtr owner;
        private readonly bool centered;
        private readonly WindowCaption rightOverlay;
        private readonly WindowProc wndProc;
        private IntPtr hwnd;
        private IntPtr font;
        private string text;
        private bool active = true;

        public WindowCaption(IntPtr owner, bool centered = false, WindowCaption rightOverlay = null)
        {
            this.owner = owner;
            this.centered = centered;
            this.rightOverlay = rightOverlay;
            text = string.Empty;
            wndProc = WndProc;
            WNDCLASS wc = new WNDCLASS();
            wc.lpfnWndProc = wndProc;
            wc.hInstance = GetModuleHandle(null);
            wc.lpszClassName = "PX86VkCaptionRates_" + System.Threading.Interlocked.Increment(ref classSerial);
            RegisterClass(ref wc);

            hwnd = CreateWindowEx(WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW,
                wc.lpszClassName, "", WS_POPUP, 0, 0, 1, 1, owner, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                return;
            SetLayeredWindowAttributes(hwnd, COLOR_KEY, 0, LWA_COLORKEY);

            IntPtr dc = GetDC(hwnd);
            int dpi = dc != IntPtr.Zero ? GetDeviceCaps(dc, LOGPIXELSY) : 96;
            if (dc != IntPtr.Zero)
                ReleaseDC(hwnd, dc);
            font = CreateFont(-(int)Math.Round(9.0 * dpi / 72.0), 0, 0, 0, 400,
                0, 0, 0, 1, 0, 0, 0, 4, "Segoe UI"); // ANTIALIASED_QUALITY: grayscale, not colored ClearType fringes
            Reposition();
        }

        // Keep the custom caption text in sync with Windows' native caption activation.
        public void SetActive(bool active)
        {
            if (this.active == active)
                return;
            this.active = active;
            if (hwnd != IntPtr.Zero)
                InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        public void SetText(string text)
        {
            if (hwnd == IntPtr.Zero)
                return;
            string next = text ?? string.Empty;
            if (this.text == next)
                return;
            this.text = next;
            Reposition();
            InvalidateRect(hwnd, IntPtr.Zero, true);
        }

        public void Reposition()
        {
            if (hwnd == IntPtr.Zero)
                return;
            if (string.IsNullOrEmpty(text) || IsIconic(owner) || !GetWindowRect(owner, out RECT window))
            {
                ShowWindow(hwnd, SW_HIDE);
                return;
            }

            POINT clientOrigin = new POINT();
            if (!ClientToScreen(owner, ref clientOrigin))
                return;

            IntPtr dc = GetDC(hwnd);
            if (dc == IntPtr.Zero)
                return;
            IntPtr oldFont = font != IntPtr.Zero ? SelectObject(dc, font) : IntPtr.Zero;
            GetTextExtentPoint32(dc, text, text.Length, out SIZE extent);
            if (oldFont != IntPtr.Zero)
                SelectObject(dc, oldFont);
            ReleaseDC(hwnd, dc);

            int windowWidth = window.right - window.left;
            int controlsLeft;
            if (DwmGetWindowAttribute(owner, DWMWA_CAPTION_BUTTON_BOUNDS, out RECT buttons, Marshal.SizeOf<RECT>()) == 0 &&
                buttons.left > 0 && buttons.left < windowWidth)
                controlsLeft = buttons.left;
            else
                controlsLeft = windowWidth - GetSystemMetrics(SM_CXSIZE) * 3;

            int edge = Math.Max(2, GetSystemMetrics(SM_CXEDGE) * 2);
            int width = extent.cx + edge * 2;
            int height = Math.Max(extent.cy + 2, 18);
            int x = window.left + controlsLeft - edge - width;
            int captionHeight = clientOrigin.y - window.top;
            int y = window.top + (captionHeight - height) / 2;

            if (centered)
            {
                // DWM's visible frame excludes the invisible resize borders.
                RECT visibleFrame = window;
                if (DwmGetWindowAttribute(owner, DWMWA_EXTENDED_FRAME_BOUNDS,
                    out RECT frame, Marshal.SizeOf<RECT>()) == 0 && frame.right > frame.left)
                    visibleFrame = frame;

                int middle = visibleFrame.left + (visibleFrame.right - visibleFrame.left) / 2;
                int rightLimit = window.left + controlsLeft - edge;
                if (rightOverlay != null && rightOverlay.hwnd != IntPtr.Zero &&
                    IsWindowVisible(rightOverlay.hwnd) && GetWindowRect(rightOverlay.hwnd, out RECT ratesRect))
                    rightLimit = Math.Min(rightLimit, ratesRect.left - edge);

                // Keep the game text centered on the main window, and shorten
                // it with an ellipsis if it would collide with the FPS/VBS region.
                int maxWidth = (rightLimit - middle) * 2;
                width = Math.Min(width, maxWidth);
                x = middle - width / 2;
            }

            if (width <= 0 || x < window.left + 90 || captionHeight < height)
            {
                ShowWindow(hwnd, SW_HIDE);
                return;
            }

            SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SWP_NOACTIVATE | SWP_NOZORDER);
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);
        }

        public void Dispose()
        {
            if (hwnd != IntPtr.Zero)
            {
                DestroyWindow(hwnd);
                hwnd = IntPtr.Zero;
            }
            if (font != IntPtr.Zero)
            {
                DeleteObject(font);
                font = IntPtr.Zero;
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case WM_ERASEBKGND:
                    return (IntPtr)1;
                case WM_PAINT:
                    IntPtr dc = BeginPaint(hWnd, out PAINTSTRUCT ps);
                    if (dc != IntPtr.Zero)
                    {
                        GetClientRect(hWnd, out RECT rect);
                        IntPtr brush = CreateSolidBrush(COLOR_KEY);
                        FillRect(dc, ref rect, brush);
                        DeleteObject(brush);
                        IntPtr oldFont = font != IntPtr.Zero ? SelectObject(dc, font) : IntPtr.Zero;
                        SetBkMode(dc, TRANSPARENT);
                        SetTextColor(dc, (uint)(active ? 0x00FFFFFF : 0x00888888));
                        DrawText(dc, text, -1, ref rect,
                            (centered ? DT_CENTER | DT_END_ELLIPSIS : DT_RIGHT) | DT_VCENTER | DT_SINGLELINE | DT_NOPREFIX);
                        if (oldFont != IntPtr.Zero)
                            SelectObject(dc, oldFont);
                    }
                    EndPaint(hWnd, ref ps);
                    return IntPtr.Zero;
            }
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)] private struct RECT { public int left, top, right, bottom; }
        [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
        [StructLayout(LayoutKind.Sequential)] private struct POINT { public int x, y; }
        [StructLayout(LayoutKind.Sequential)] private struct PAINTSTRUCT
        {
            public IntPtr hdc;
            public int fErase;
            public RECT rcPaint;
            public int fRestore, fIncUpdate;
            [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)] public byte[] rgbReserved;
        }
        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        private struct WNDCLASS
        {
            public uint style;
            public WindowProc lpfnWndProc;
            public int cbClsExtra, cbWndExtra;
            public IntPtr hInstance, hIcon, hCursor, hbrBackground;
            public string lpszMenuName, lpszClassName;
        }
        private delegate IntPtr WindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WNDCLASS wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int w, int h, IntPtr owner, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll")] private static extern bool SetLayeredWindowAttributes(IntPtr hwnd, uint colorKey, byte alpha, uint flags);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool ClientToScreen(IntPtr hwnd, ref POINT point);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height, uint flags);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wp, IntPtr lp);
        [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
        [DllImport("user32.dll")] private static extern IntPtr BeginPaint(IntPtr hwnd, out PAINTSTRUCT ps);
        [DllImport("user32.dll")] private static extern bool EndPaint(IntPtr hwnd, ref PAINTSTRUCT ps);
        [DllImport("user32.dll")] private static extern bool InvalidateRect(IntPtr hwnd, IntPtr rect, bool erase);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr dc);
        [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr dc, int index);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strike, uint charset, uint output, uint clip, uint quality, uint pitch, string face);
        [DllImport("gdi32.dll")] private static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
        [DllImport("user32.dll")] private static extern int FillRect(IntPtr dc, ref RECT rect, IntPtr brush);
        [DllImport("gdi32.dll")] private static extern int SetBkMode(IntPtr dc, int mode);
        [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr dc, uint color);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern bool GetTextExtentPoint32(IntPtr dc, string text, int length, out SIZE size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int DrawText(IntPtr dc, string text, int length, ref RECT rect, int format);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT rect, int size);
    }
}
