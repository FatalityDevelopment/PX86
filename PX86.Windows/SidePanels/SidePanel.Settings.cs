using System;
using System.Runtime.InteropServices;
using System.Buffers;
using System.Threading;

namespace PX86
{
    public partial class SidePanel
    {
        private const int SettingsWidth = 640;
        private const int SettingsHeight = 448;
        private const uint WM_KEYDOWN_SETTINGS = 0x0100;
        private const uint WM_KEYUP_SETTINGS = 0x0101;
        private const uint WM_CHAR_SETTINGS = 0x0102;
        private const uint WM_CLOSE_SETTINGS = 0x0010;
        private const uint WM_LBUTTONDOWN_SETTINGS = 0x0201;
        private const uint WM_LBUTTONUP_SETTINGS = 0x0202;
        private const uint WM_MOUSEWHEEL_SETTINGS = 0x020A;
        private const uint SRCCOPY_SETTINGS = 0x00CC0020;
        private const uint TME_LEAVE_SETTINGS = 0x00000002;

        [StructLayout(LayoutKind.Sequential)]
        private struct SettingsMouseTracking
        {
            public uint Size;
            public uint Flags;
            public IntPtr Window;
            public uint HoverTime;
        }

        [DllImport("user32.dll", EntryPoint = "TrackMouseEvent")]
        private static extern bool TrackSettingsMouse(ref SettingsMouseTracking tracking);
        private NativeWindowProc? settingsWindowProc;
        private UserInterface? settingsUI;
        private IntPtr settingsWindow;
        private IntPtr settingsPaintDc;
        private IntPtr settingsPaintBitmap;
        private IntPtr settingsOldBitmap;
        private int settingsPaintWidth;
        private int settingsPaintHeight;
        private int settingsTab;
        private int settingsHovered = -1;
        private int settingsPressed = -1;
        private bool settingsOpen;
        private int settingsX = int.MinValue;
        private int settingsY = int.MinValue;
        private int settingsWidth;
        private int settingsHeight;
        private float settingsScale = 1;

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr window);

        [DllImport("gdiplus.dll")]
        private static extern int GdipCreateSolidFill(uint color, out IntPtr brush);

        [DllImport("gdiplus.dll")]
        private static extern int GdipDeleteBrush(IntPtr brush);

        [DllImport("gdiplus.dll")]
        private static extern int GdipFillRectangleI(IntPtr graphics, IntPtr brush, int x, int y, int width, int height);

        [DllImport("gdiplus.dll")]
        private static extern int GdipSetSmoothingMode(IntPtr graphics, int mode);

        [DllImport("gdiplus.dll")]
        private static extern int GdipDrawEllipseI(IntPtr graphics, IntPtr pen, int x, int y, int width, int height);

        [DllImport("gdiplus.dll")]
        private static extern int GdipCreatePen1(uint color, float width, int unit, out IntPtr pen);

        [DllImport("gdiplus.dll")]
        private static extern int GdipDeletePen(IntPtr pen);

        [DllImport("gdiplus.dll")]
        private static extern int GdipDrawLineI(IntPtr graphics, IntPtr pen, int x1, int y1, int x2, int y2);

        [DllImport("gdiplus.dll")]
        private static extern int GdipSetClipRectI(IntPtr graphics, int x, int y, int width, int height, int mode);

        [DllImport("gdiplus.dll")]
        private static extern int GdipResetClip(IntPtr graphics);

        [DllImport("gdiplus.dll")]
        private static extern int GdipCreateBitmapFromScan0(int width, int height, int stride, int pixelFormat, IntPtr scan, out IntPtr bitmap);

        [DllImport("gdiplus.dll")]
        private static extern int GdipDrawImageRectRectI(IntPtr graphics, IntPtr image,
            int dstX, int dstY, int dstW, int dstH, int sourceX, int sourceY, int sourceW, int sourceH,
            int unit, IntPtr attributes, IntPtr callback, IntPtr callbackData);

        internal void BindSettingsOverlay(UserInterface ui) => settingsUI = ui;

        private void CreateSettingsOverlay(IntPtr instance)
        {
            settingsWindowProc = SettingsWindowProc;
            WNDCLASS type = new WNDCLASS
            {
                lpfnWndProc = settingsWindowProc,
                hInstance = instance,
                lpszClassName = "PX86SettingsOverlay_" + Interlocked.Increment(ref windowClassSerial),
                hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512)
            };
            if (RegisterClass(ref type) == 0) return;
            // This is the same kind of owned native popup as Volume and Save States.
            // The console's Vulkan surface and device remain untouched.
            settingsWindow = CreateWindowEx(WS_EX_TOOLWINDOW, type.lpszClassName, "PX86 Settings",
                WS_POPUP, 0, 0, SettingsWidth, SettingsHeight, owner, IntPtr.Zero, instance, IntPtr.Zero);
        }

        private void ToggleSettingsOverlay()
        {
            if (livePending) return;
            if (settingsOpen) {
                bool same = liveOverlay == 0;
                HideSettingsOverlay();
                if (same) return;
            }
            if (settingsWindow == IntPtr.Zero || settingsUI == null) return;
            if (statePanelOpen) CloseStatePopup();
            HideVolumePopup();
            settingsUI.OpenInGameSettings(SaveStateConsoleName);
            settingsTab = 0;
            settingsHovered = -1;
            settingsPressed = -1;
            settingsOpen = true;
            DockSettingsOverlay();
            ShowWindow(settingsWindow, 5);
            SetForegroundWindow(settingsWindow);
            SetFocus(settingsWindow);
            InvalidateRect(settingsWindow, IntPtr.Zero, false);
        }

        private void HideSettingsOverlay(bool applied = false)
        {
            if (!settingsOpen) return;
            if (liveOverlay == 0 && !applied) settingsUI?.CancelInGameSettings();
            if (liveOverlay == GoLiveOverlay) settingsUI?.GoLive.Close();
            if (liveOverlay == CheatCodesOverlay) settingsUI?.CloseInGameCheats();
            liveOverlay = 0;
            settingsOpen = false;
            settingsHovered = -1;
            settingsPressed = -1;
            settingsUI?.ClearInGameSettingsFrame();
            if (GetCapture() == settingsWindow) ReleaseCapture();
            ShowWindow(settingsWindow, SW_HIDE);
            if (owner != IntPtr.Zero) SetForegroundWindow(owner);
        }

        private void SyncSettingsOverlay()
        {
            if (!visible && settingsOpen) HideSettingsOverlay();
            SyncPlatformRequests();
            if (livePending || (settingsOpen && liveOverlay == 2)) SyncLiveOverlay();
            if (!visible) { livePending = liveAnalogPending = false; liveResult = null; }
            if (settingsOpen) DockSettingsOverlay();
        }

        // Pages grow half as fast as the window: readable text without covering the game.
        private static float PageScale(int clientWidth, int clientHeight)
        {
            float fit = Math.Min(clientWidth / (float)SettingsWidth, clientHeight / (float)SettingsHeight);
            return fit <= 1 ? fit : 1 + (fit - 1) * 0.45f;
        }

        private void DockSettingsOverlay()
        {
            if (!settingsOpen || settingsWindow == IntPtr.Zero || owner == IntPtr.Zero) return;
            if (IsIconic(owner) || !GetClientRect(owner, out RECT client))
            {
                ShowWindow(settingsWindow, SW_HIDE);
                return;
            }
            POINT origin = new POINT { x = client.left, y = client.top };
            if (!ClientToScreen(owner, ref origin)) return;
            settingsScale = PageScale(client.right - client.left, client.bottom - client.top);
            bool goLive = liveOverlay == GoLiveOverlay && settingsUI != null;
            bool codes = liveOverlay == CheatCodesOverlay;
            int width = Math.Max(1, (int)((goLive ? Menus.GoLivePage.LayoutWidth : codes ? Menus.CheatCodesPanel.LayoutWidth : SettingsWidth) * settingsScale));
            int height = Math.Max(1, (int)((goLive ? settingsUI!.GoLive.LayoutHeight : codes ? Menus.CheatCodesPanel.LayoutHeight : SettingsHeight) * settingsScale));
            int x = origin.x + (client.right - client.left - width) / 2;
            if (codes)
            {
                // Beside the side panel, so the game stays in view.
                int inset = borderless ? expandedWidth : 0;
                x = dockRight ? origin.x + client.right - client.left - width - inset : origin.x + inset;
            }
            int y = origin.y + (client.bottom - client.top - height) / 2;
            if (settingsX != x || settingsY != y || settingsWidth != width || settingsHeight != height)
            {
                SetWindowPos(settingsWindow, IntPtr.Zero, x, y, width, height, SWP_NOACTIVATE);
                settingsX = x;
                settingsY = y;
                settingsWidth = width;
                settingsHeight = height;
                InvalidateRect(settingsWindow, IntPtr.Zero, false);
            }
            if (!IsWindowVisible(settingsWindow)) ShowWindow(settingsWindow, SW_SHOWNOACTIVATE);
        }

        private void DestroySettingsOverlay()
        {
            HideSettingsOverlay();
            ReleaseSettingsPaintBuffer();
            if (settingsWindow != IntPtr.Zero) DestroyWindow(settingsWindow);
            settingsWindow = IntPtr.Zero;
            settingsX = int.MinValue;
            settingsY = int.MinValue;
            settingsWidth = settingsHeight = 0;
            settingsUI = null;
        }

        private void ReleaseSettingsPaintBuffer()
        {
            if (settingsPaintDc != IntPtr.Zero && settingsOldBitmap != IntPtr.Zero)
                SelectObject(settingsPaintDc, settingsOldBitmap);
            if (settingsPaintBitmap != IntPtr.Zero) DeleteObject(settingsPaintBitmap);
            if (settingsPaintDc != IntPtr.Zero) DeleteDC(settingsPaintDc);
            settingsPaintDc = IntPtr.Zero;
            settingsPaintBitmap = IntPtr.Zero;
            settingsOldBitmap = IntPtr.Zero;
            settingsPaintWidth = settingsPaintHeight = 0;
        }

        private void EnsureSettingsPaintBuffer(IntPtr dc, int width, int height)
        {
            if (settingsPaintDc != IntPtr.Zero && settingsPaintWidth == width && settingsPaintHeight == height) return;
            ReleaseSettingsPaintBuffer();
            settingsPaintDc = CreateCompatibleDC(dc);
            settingsPaintBitmap = CreateCompatibleBitmap(dc, width, height);
            if (settingsPaintDc == IntPtr.Zero || settingsPaintBitmap == IntPtr.Zero)
            {
                ReleaseSettingsPaintBuffer();
                return;
            }
            settingsOldBitmap = SelectObject(settingsPaintDc, settingsPaintBitmap);
            settingsPaintWidth = width;
            settingsPaintHeight = height;
        }

        private void PaintSettingsOverlay()
        {
            if (settingsWindow == IntPtr.Zero) return;
            IntPtr dc = BeginPaint(settingsWindow, out PAINTSTRUCT ps);
            try
            {
                if (settingsUI == null || dc == IntPtr.Zero || !GetClientRect(settingsWindow, out RECT client)) return;
                int width = client.right - client.left;
                int height = client.bottom - client.top;
                if (width <= 0 || height <= 0) return;
                EnsureSettingsPaintBuffer(dc, width, height);
                if (settingsPaintDc == IntPtr.Zero) return;
                RECT full = new RECT { left = 0, top = 0, right = width, bottom = height };
                FillRect(settingsPaintDc, ref full, backgroundBrush);
                if (GdipCreateFromHDC(settingsPaintDc, out IntPtr graphics) == 0)
                {
                    try
                    {
                        UIVulkanCanvas commands = liveOverlay == 0 ? settingsUI.BuildInGameSettingsFrame(width, height, settingsTab, settingsHovered, settingsPressed) : BuildLiveOverlay(width, height);
                        DrawSettingsCommands(graphics, commands);
                    }
                    finally
                    {
                        GdipDeleteGraphics(graphics);
                    }
                }
                BitBlt(dc, 0, 0, width, height, settingsPaintDc, 0, 0, SRCCOPY_SETTINGS);
            }
            finally { EndPaint(settingsWindow, ref ps); }
        }

        // Draw the same UI command stream that the Vulkan UI renderer consumes,
        // using native GDI+ on the owned popup. SettingsPage has no renderer dependency.
        private static void DrawSettingsCommands(IntPtr graphics, UIVulkanCanvas canvas)
        {
            for (int i = 0; i < canvas.Commands.Count; i++)
            {
                UIDrawCommand command = canvas.Commands[i];
                int clipW = command.ClipRight - command.ClipLeft;
                int clipH = command.ClipBottom - command.ClipTop;
                if (clipW <= 0 || clipH <= 0) continue;
                GdipSetClipRectI(graphics, command.ClipLeft, command.ClipTop, clipW, clipH, 0);
                uint alpha = (uint)(Math.Clamp(command.Opacity, 0f, 1f) * 255);
                uint argb = (alpha << 24) | (command.Color & 0x00FFFFFF);
                if (command.Shape == UIShape.Rectangle)
                {
                    if (GdipCreateSolidFill(argb, out IntPtr brush) != 0) continue;
                    GdipFillRectangleI(graphics, brush, (int)command.X, (int)command.Y,
                        Math.Max(1, (int)command.Width), Math.Max(1, (int)command.Height));
                    GdipDeleteBrush(brush);
                }
                else if (command.Shape == UIShape.Ring)
                {
                    if (GdipCreatePen1(argb, Math.Max(1, command.Radius), 2, out IntPtr pen) != 0) continue;
                    GdipSetSmoothingMode(graphics, 4); // antialiased
                    GdipDrawEllipseI(graphics, pen, (int)command.X, (int)command.Y, (int)command.Width - 1, (int)command.Height - 1);
                    GdipSetSmoothingMode(graphics, 3);
                    GdipDeletePen(pen);
                }
                else if (command.Shape == UIShape.Line)
                {
                    if (GdipCreatePen1(argb, Math.Max(1, command.Radius), 2, out IntPtr pen) != 0) continue;
                    GdipDrawLineI(graphics, pen, (int)command.X, (int)command.Y,
                        (int)(command.X + command.Width), (int)(command.Y + command.Height));
                    GdipDeletePen(pen);
                }
                else if (command.Shape == UIShape.Texture && command.Texture >= 0 && command.Texture < canvas.Textures.Count)
                {
                    UIBitmap source = canvas.Textures[command.Texture];
                    int count = source.Width * source.Height;
                    if (count == 0 || count > source.Pixels.Length) continue;
                    int[] tinted = ArrayPool<int>.Shared.Rent(count);
                    int red = (int)((command.Color >> 16) & 255);
                    int green = (int)((command.Color >> 8) & 255);
                    int blue = (int)(command.Color & 255);
                    for (int p = 0; p < count; p++)
                    {
                        int pixel = source.Pixels[p];
                        int a = source.ForceOpaque ? 255 : (int)((uint)pixel >> 24);
                        a = a * (int)alpha / 255;
                        tinted[p] = (a << 24) |
                            (((pixel >> 16 & 255) * red / 255) << 16) |
                            (((pixel >> 8 & 255) * green / 255) << 8) |
                            ((pixel & 255) * blue / 255);
                    }
                    GCHandle handle = GCHandle.Alloc(tinted, GCHandleType.Pinned);
                    try
                    {
                        if (GdipCreateBitmapFromScan0(source.Width, source.Height, source.Width * 4, 0x26200A,
                            handle.AddrOfPinnedObject(), out IntPtr bitmap) != 0) continue;
                        int srcX = Math.Clamp((int)(command.U * source.Width), 0, source.Width - 1);
                        int srcY = Math.Clamp((int)(command.V * source.Height), 0, source.Height - 1);
                        int srcW = Math.Clamp((int)(command.UWidth * source.Width), 1, source.Width - srcX);
                        int srcH = Math.Clamp((int)(command.VHeight * source.Height), 1, source.Height - srcY);
                        GdipDrawImageRectRectI(graphics, bitmap, (int)command.X, (int)command.Y,
                            Math.Max(1, (int)command.Width), Math.Max(1, (int)command.Height),
                            srcX, srcY, srcW, srcH, 2, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero);
                        GdipDisposeImage(bitmap);
                    }
                    finally
                    {
                        handle.Free();
                        ArrayPool<int>.Shared.Return(tinted);
                    }
                }
            }
            GdipResetClip(graphics);
        }

        private IntPtr SettingsWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (settingsOpen && liveOverlay != 0 && LiveOverlayInput(message, wParam, lParam))
                return IntPtr.Zero;
            switch (message)
            {
                case WM_CLOSE_SETTINGS:
                    HideSettingsOverlay();
                    return IntPtr.Zero;
                case WM_PAINT:
                    PaintSettingsOverlay();
                    return IntPtr.Zero;
                case WM_ERASEBKGND:
                    return (IntPtr)1;
                case WM_LBUTTONDOWN_SETTINGS:
                {
                    if (settingsUI == null || !settingsOpen) return IntPtr.Zero;
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    UIRenderContext canvas = new(IntPtr.Zero, settingsWidth, settingsHeight);
                    settingsHovered = settingsUI.HitInGameSettingsControl(canvas, x, y);
                    settingsPressed = settingsHovered;
                    if (settingsPressed < 0)
                        settingsUI.InGameSettingsPointerDown(canvas, settingsTab, x, y);
                    if (settingsOpen)
                    {
                        SetCapture(settingsWindow);
                        InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;
                }
                case WM_MOUSEMOVE:
                {
                    if (settingsUI == null || !settingsOpen) return IntPtr.Zero;
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    UIRenderContext canvas = new(IntPtr.Zero, settingsWidth, settingsHeight);
                    int hovered = settingsUI.HitInGameSettingsControl(canvas, x, y);
                    bool dragging = GetCapture() == settingsWindow;
                    bool regionChanged = !dragging && settingsUI.InGameSettingsHover(canvas, settingsTab, hovered < 0 ? x : -1, y);
                    if (hovered != settingsHovered || regionChanged)
                    {
                        settingsHovered = hovered;
                        InvalidateRect(settingsWindow, IntPtr.Zero, false);
                        SettingsMouseTracking tracking = new()
                        {
                            Size = (uint)Marshal.SizeOf<SettingsMouseTracking>(),
                            Flags = TME_LEAVE_SETTINGS,
                            Window = settingsWindow
                        };
                        TrackSettingsMouse(ref tracking);
                    }
                    if (GetCapture() == settingsWindow && settingsPressed < 0)
                    {
                        settingsUI.InGameSettingsPointerMove(canvas, settingsTab, x, y);
                        InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;
                }
                case WM_MOUSELEAVE:
                    bool regionLeft = settingsUI?.InGameSettingsHover(new UIRenderContext(IntPtr.Zero, settingsWidth, settingsHeight), settingsTab, -1, -1) == true;
                    if (settingsOpen && (settingsHovered >= 0 || regionLeft))
                    {
                        settingsHovered = -1;
                        InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;
                case WM_CAPTURECHANGED:
                    if (settingsPressed >= 0)
                    {
                        settingsPressed = -1;
                        if (settingsOpen) InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    }
                    return IntPtr.Zero;
                case WM_LBUTTONUP_SETTINGS:
                {
                    if (settingsUI == null) return IntPtr.Zero;
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    UIRenderContext canvas = new(IntPtr.Zero, settingsWidth, settingsHeight);
                    int clicked = settingsPressed;
                    settingsPressed = -1;
                    settingsHovered = settingsUI.HitInGameSettingsControl(canvas, x, y);
                    if (GetCapture() == settingsWindow) ReleaseCapture();
                    if (clicked >= 0)
                    {
                        if (settingsHovered == clicked)
                        {
                            if (clicked <= UserInterface.SettingsTabSystem)
                            {
                                settingsTab = clicked;
                                settingsUI.InGameSettingsTabChanged(settingsTab);
                            }
                            else if (clicked == UserInterface.SettingsButtonApply)
                            {
                                if (settingsUI.ApplyInGameSettings(this)) HideSettingsOverlay(true);
                                else if (settingsUI.InGameSettingsBlocked) settingsTab = UserInterface.SettingsTabGame;
                            }
                            else if (clicked == UserInterface.SettingsButtonCancel)
                            {
                                if (!settingsUI.CancelInGameSettingsPage(settingsTab)) HideSettingsOverlay();
                            }
                        }
                    }
                    else settingsUI.InGameSettingsPointerUp(canvas, settingsTab, x, y);
                    if (settingsOpen) settingsUI.InGameSettingsHover(canvas, settingsTab, settingsHovered < 0 ? x : -1, y);
                    if (settingsOpen) InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    return IntPtr.Zero;
                }
                case WM_MOUSEWHEEL_SETTINGS:
                {
                    POINT corner = default;
                    ClientToScreen(settingsWindow, ref corner);
                    settingsUI?.InGameSettingsWheel(new UIRenderContext(IntPtr.Zero, settingsWidth, settingsHeight), settingsTab,
                        (short)(lParam.ToInt64() & 0xFFFF) - corner.x, (short)((lParam.ToInt64() >> 16) & 0xFFFF) - corner.y,
                        (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120);
                    // The content moved under the pointer; the next mouse move finds its region.
                    settingsUI?.InGameSettingsHover(new UIRenderContext(IntPtr.Zero, settingsWidth, settingsHeight), settingsTab, -1, -1);
                    InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    return IntPtr.Zero;
                }
                case WM_KEYDOWN_SETTINGS:
                    if (wParam.ToInt32() == 0x1B)
                    {
                        if (settingsUI?.InGameSettingsEscape(settingsTab) == true) InvalidateRect(settingsWindow, IntPtr.Zero, false);
                        else HideSettingsOverlay();
                        return IntPtr.Zero;
                    }
                    settingsUI?.InGameSettingsKeyDown(settingsTab, wParam.ToInt32(), (GetAsyncKeyState(0x11) & 0x8000) != 0);
                    InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    return IntPtr.Zero;
                case WM_KEYUP_SETTINGS:
                    settingsUI?.InGameSettingsKeyUp(settingsTab, wParam.ToInt32());
                    return IntPtr.Zero;
                case WM_CHAR_SETTINGS:
                    settingsUI?.InGameSettingsCharacter(settingsTab, (char)wParam.ToInt32());
                    InvalidateRect(settingsWindow, IntPtr.Zero, false);
                    return IntPtr.Zero;
            }
            return DefWindowProc(window, message, wParam, lParam);
        }
    }
}
