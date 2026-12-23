using System;
using System.Runtime.InteropServices;

namespace PX86
{
    // Universal read-only text display; never calculates console-specific metrics.
    internal sealed class MetricsWindow
    {
        private const int DefaultWidth = 480;
        private const uint WS_OVERLAPPEDWINDOW = 0x00CF0000;
        private const uint WS_CHILD = 0x40000000;
        private const uint WS_VISIBLE = 0x10000000;
        private const uint WS_VSCROLL = 0x00200000;
        private const uint WS_HSCROLL = 0x00100000;
        private const uint WS_EX_TOOLWINDOW = 0x00000080;
        private const uint ES_MULTILINE = 0x0004;
        private const uint ES_AUTOVSCROLL = 0x0040;
        private const uint ES_AUTOHSCROLL = 0x0080;
        private const uint ES_READONLY = 0x0800;
        private const uint WM_CLOSE = 0x0010;
        private const uint WM_DESTROY = 0x0002;
        private const uint WM_SIZE = 0x0005;
        private const uint WM_SETFONT = 0x0030;
        private const uint EM_SETRECT = 0x00B3;
        private const uint WM_ERASEBKGND = 0x0014;
        private const uint WM_CTLCOLOREDIT = 0x0133;
        private const uint WM_CTLCOLORSTATIC = 0x0138;
        private const uint SWP_NOSIZE = 0x0001;
        private const uint METRICS_BACKGROUND = 0x00181818; // COLORREF RGB(24,24,24)
        private const uint METRICS_FOREGROUND = 0x00FFFFFF; // COLORREF white
        private const int SW_HIDE = 0;
        private const int SW_SHOWNOACTIVATE = 4;
        private const int DWMWA_EXTENDED_FRAME_BOUNDS = 9;
        private const uint SWP_NOACTIVATE = 0x0010;
        private const uint SWP_NOZORDER = 0x0004;
        private const int LOGPIXELSY = 90;
        private const int FW_NORMAL = 400;
        private const int DEFAULT_CHARSET = 1;
        private const int OUT_DEFAULT_PRECIS = 0;
        private const int CLIP_DEFAULT_PRECIS = 0;
        private const int DEFAULT_QUALITY = 0;
        private const int FIXED_PITCH = 1;
        private const int FF_MODERN = 0x30;

        private static int classSerial;
        private readonly IntPtr owner;
        private IntPtr hwnd;
        private IntPtr edit;
        private IntPtr font;
        private IntPtr backgroundBrush;
        private readonly WindowProc wndProc;
        private bool visible;
        private bool fullScreen;

        public MetricsWindow(IntPtr owner)
        {
            this.owner = owner;
            wndProc = WndProc;
            WNDCLASS wc = new WNDCLASS();
            wc.lpfnWndProc = wndProc;
            wc.hInstance = GetModuleHandle(null);
            wc.lpszClassName = "PX86MetricsWindow_" + System.Threading.Interlocked.Increment(ref classSerial);
            backgroundBrush = CreateSolidBrush(METRICS_BACKGROUND);
            wc.hbrBackground = backgroundBrush;
            RegisterClass(ref wc);

            hwnd = CreateWindowEx(WS_EX_TOOLWINDOW, wc.lpszClassName, "System Metrics",
                WS_OVERLAPPEDWINDOW, 0, 0, DefaultWidth, 420, owner, IntPtr.Zero, wc.hInstance, IntPtr.Zero);
            if (hwnd == IntPtr.Zero)
                return;
            int darkTitleBar = 1;
            if (DwmSetWindowAttribute(hwnd, 20, ref darkTitleBar, sizeof(int)) != 0)
                DwmSetWindowAttribute(hwnd, 19, ref darkTitleBar, sizeof(int));

            edit = CreateWindowEx(0, "EDIT", "", WS_CHILD | WS_VISIBLE | WS_VSCROLL |
                ES_MULTILINE | ES_AUTOVSCROLL | ES_READONLY,
                0, 0, DefaultWidth, 420, hwnd, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

            // Request the dark Windows visual style for the EDIT control's scrollbar.
            // The custom WM_CTLCOLORSTATIC handler continues to own text colors.
            if (edit != IntPtr.Zero)
                SetWindowTheme(edit, "DarkMode_Explorer", null);

            IntPtr hdc = GetDC(edit);
            int dpi = hdc != IntPtr.Zero ? GetDeviceCaps(hdc, LOGPIXELSY) : 96;
            if (hdc != IntPtr.Zero)
                ReleaseDC(edit, hdc);
            // Exactly Courier New, 8 point at the window's current screen DPI.
            int fontHeight = -(int)Math.Round(8.0 * dpi / 72.0);
            font = CreateFont(fontHeight, 0, 0, 0, FW_NORMAL, 0, 0, 0, DEFAULT_CHARSET,
                OUT_DEFAULT_PRECIS, CLIP_DEFAULT_PRECIS, DEFAULT_QUALITY,
                FIXED_PITCH | FF_MODERN, "Courier New");
            if (edit != IntPtr.Zero && font != IntPtr.Zero)
                SendMessage(edit, WM_SETFONT, font, (IntPtr)1);

            // Pad the multiline EDIT text without changing the control bounds.
            // EM_SETMARGINS only supports left/right; EM_SETRECT also sets top/bottom.
            SetTextRect();

            // The window starts hidden; the active console explicitly controls visibility.
        }

        private void SetTextRect()
        {
            if (edit == IntPtr.Zero || !GetClientRect(edit, out RECT textRect))
                return;

            textRect.left += 8;
            textRect.top += 8;
            textRect.right -= 8;
            textRect.bottom -= 8;
            SendMessageRect(edit, EM_SETRECT, IntPtr.Zero, ref textRect);
        }

        public void SetText(string text)
        {
            if (edit != IntPtr.Zero)
                SetWindowText(edit, (text ?? string.Empty).Replace("\r\n", "\n").Replace("\n", "\r\n"));
        }

        public void Show()
        {
            if (hwnd == IntPtr.Zero) return;
            visible = true;
            if (fullScreen) return;
            Dock(true);
            ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            Dock(true);
        }

        public void Hide()
        {
            visible = false;
            if (hwnd != IntPtr.Zero) ShowWindow(hwnd, SW_HIDE);
        }

        // Full screen never shows metrics. The requested state is kept, so leaving
        // full screen brings back a window that was open and only that.
        public void SetFullScreen(bool enabled)
        {
            if (fullScreen == enabled) return;
            fullScreen = enabled;
            if (!visible) return;
            if (enabled) ShowWindow(hwnd, SW_HIDE);
            else Show();
        }

        // Host window moves dock by position; a resize can explicitly match
        // the metrics window's height. Preserve any user-adjusted width.
        public void Dock(bool matchHeight = false)
        {
            if (hwnd == IntPtr.Zero || !visible || fullScreen || IsIconic(owner))
                return;
            if (!GetWindowRect(owner, out RECT rect))
                return;

            bool dockLeft = Settings.GetString("debug_metrics_position") == "Left";
            int x = dockLeft ? rect.left : rect.right;
            int y = rect.top;
            int height = rect.bottom - rect.top;

            // Align visible frame edges, excluding invisible resizing borders.
            if (DwmGetWindowAttribute(owner, DWMWA_EXTENDED_FRAME_BOUNDS,
                out RECT mainFrame, Marshal.SizeOf<RECT>()) == 0 &&
                mainFrame.right > mainFrame.left && mainFrame.bottom > mainFrame.top)
            {
                x = dockLeft ? mainFrame.left : mainFrame.right;
                y = mainFrame.top;
                height = mainFrame.bottom - mainFrame.top;
            }

            int visibleWidth = DefaultWidth;
            int leftInset = 0;
            int rightInset = 0;
            if (GetWindowRect(hwnd, out RECT debugOuter))
            {
                visibleWidth = debugOuter.right - debugOuter.left;
                if (DwmGetWindowAttribute(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS,
                    out RECT debugFrame, Marshal.SizeOf<RECT>()) == 0 &&
                    debugFrame.right > debugFrame.left && debugFrame.bottom > debugFrame.top)
                {
                    visibleWidth = debugFrame.right - debugFrame.left;
                    leftInset = debugFrame.left - debugOuter.left;
                    rightInset = debugOuter.right - debugFrame.right;
                    int topInset = debugFrame.top - debugOuter.top;
                    y -= topInset;
                    if (matchHeight)
                        height += topInset + debugOuter.bottom - debugFrame.bottom;
                }
            }
            x = dockLeft ? x - visibleWidth - rightInset : x - leftInset;

            if (matchHeight)
            {
                // Keep the current debug-window width; change height only.
                if (GetWindowRect(hwnd, out RECT current))
                    SetWindowPos(hwnd, IntPtr.Zero, x, y,
                        current.right - current.left, height,
                        SWP_NOACTIVATE | SWP_NOZORDER);
            }
            else
            {
                // WM_MOVE: never resize the debug window.
                SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0,
                    SWP_NOACTIVATE | SWP_NOZORDER | SWP_NOSIZE);
            }
        }

        public void Dispose()
        {
            if (hwnd != IntPtr.Zero)
            {
                DestroyWindow(hwnd);
                hwnd = IntPtr.Zero;
                edit = IntPtr.Zero;
            }
            if (font != IntPtr.Zero)
            {
                DeleteObject(font);
                font = IntPtr.Zero;
            }
            if (backgroundBrush != IntPtr.Zero)
            {
                DeleteObject(backgroundBrush);
                backgroundBrush = IntPtr.Zero;
            }
        }

        private IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            switch (msg)
            {
                case WM_CLOSE:
                    Hide();
                    return IntPtr.Zero;
                case WM_SIZE:
                    if (edit != IntPtr.Zero && GetClientRect(hWnd, out RECT client))
                    {
                        MoveWindow(edit, 0, 0, client.right, client.bottom, true);
                        SetTextRect();
                    }
                    return IntPtr.Zero;
                case WM_CTLCOLOREDIT:
                case WM_CTLCOLORSTATIC: // Windows uses this for read-only EDIT controls.
                    SetTextColor(wParam, METRICS_FOREGROUND);
                    SetBkColor(wParam, METRICS_BACKGROUND);
                    return backgroundBrush;
                case WM_ERASEBKGND:
                    // Let DefWindowProcW paint the window's registered dark brush.
                    return DefWindowProc(hWnd, msg, wParam, lParam);
                case WM_DESTROY:
                    hwnd = IntPtr.Zero;
                    edit = IntPtr.Zero;
                    return IntPtr.Zero;
            }
            return DefWindowProc(hWnd, msg, wParam, lParam);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int left, top, right, bottom; }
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

        [DllImport("uxtheme.dll", CharSet = CharSet.Unicode)]
        private static extern int SetWindowTheme(IntPtr hwnd, string appName, string? idList);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
        [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out RECT value, int size);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr GetModuleHandle(string module);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClass(ref WNDCLASS wc);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateWindowEx(uint ex, string cls, string name, uint style, int x, int y, int width, int height, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool SetWindowText(IntPtr hwnd, string text);
        [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool GetClientRect(IntPtr hwnd, out RECT rect);
        [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int cx, int cy, uint flags);
        [DllImport("user32.dll")] private static extern bool MoveWindow(IntPtr hwnd, int x, int y, int cx, int cy, bool repaint);
        [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int command);
        [DllImport("user32.dll")] private static extern bool DestroyWindow(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern bool IsIconic(IntPtr hwnd);
        // This class is registered and created as Unicode. Calling DefWindowProcA
        // truncates the Unicode title to its first character ("S").
        [DllImport("user32.dll", EntryPoint = "DefWindowProcW", ExactSpelling = true)]
        private static extern IntPtr DefWindowProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessage(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);
        [DllImport("user32.dll", EntryPoint = "SendMessageW")] private static extern IntPtr SendMessageRect(IntPtr hwnd, uint msg, IntPtr wParam, ref RECT rect);
        [DllImport("user32.dll")] private static extern IntPtr GetDC(IntPtr hwnd);
        [DllImport("user32.dll")] private static extern int ReleaseDC(IntPtr hwnd, IntPtr hdc);
        [DllImport("gdi32.dll")] private static extern int GetDeviceCaps(IntPtr hdc, int index);
        [DllImport("gdi32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr CreateFont(int height, int width, int escapement, int orientation, int weight,
            uint italic, uint underline, uint strikeOut, uint charset, uint outputPrecision, uint clipPrecision, uint quality, uint pitchFamily, string face);
        [DllImport("gdi32.dll")] private static extern bool DeleteObject(IntPtr obj);
        [DllImport("gdi32.dll")] private static extern IntPtr CreateSolidBrush(uint color);
        [DllImport("gdi32.dll")] private static extern uint SetTextColor(IntPtr hdc, uint color);
        [DllImport("gdi32.dll")] private static extern uint SetBkColor(IntPtr hdc, uint color);
        [DllImport("gdi32.dll")] private static extern IntPtr GetStockObject(int index);
    }
}
