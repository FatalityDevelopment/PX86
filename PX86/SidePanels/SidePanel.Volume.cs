using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace PX86
{
    public partial class SidePanel
    {
        internal Action? DebuggerToggle;
        private IntPtr volumeWindow;
        private NativeWindowProc? volumeWindowProc;
        private bool volumeVisible;
        private bool volumeDragging;
        private int volumeOutsideTicks;
        private string volumeConsole = string.Empty;
        private int volumePosition = -1;
        private const int VolumePopupWidth = 212;
        private const int VolumePopupHeight = 60;
        private const uint WM_LBUTTONDOWN = 0x0201;
        private const uint WM_MOUSEWHEEL = 0x020A;
        private const uint WM_MOUSELEAVE = 0x02A3;
        private const uint WM_CAPTURECHANGED = 0x0215;
        private const uint WM_CANCELMODE = 0x001F;
        private const uint VolumeColor = 0x00EFB06A;

        [DllImport("user32.dll")]
        private static extern IntPtr SetCapture(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern bool ReleaseCapture();
        [DllImport("user32.dll")]
        private static extern IntPtr GetCapture();

        // All consoles use the same panel control and shared, host-owned PCM gain.
        public void AddConsoleButtons(string console)
        {
            volumeConsole = console;
            GameConsole.Audio.SetConsoleVolume(console);
            AddStateButton("Volume", [
                new ButtonState("\uE767", "Volume", () => ToggleVolumeMute()),
                new ButtonState("\uE74F", "Muted", () => ToggleVolumeMute())
            ], 0, 0, Alignment.Center);
            AddButton("Screenshot", "\uE722", "Screenshot", 1, Alignment.Center, () => CaptureScreenshot());
            AddStateButton("Record", [
                new ButtonState("Resources/SidePanel/RecordStart.png", "Record", () => ToggleCapture(false)),
                new ButtonState("Resources/SidePanel/RecordStop.png", "Stop Recording", () => ToggleCapture(false))
            ], 0, 2, Alignment.Center);
            AddStateButton("Stream", [
                new ButtonState("Resources/SidePanel/StreamStart.png", "Stream", () => ToggleCapture(true)),
                new ButtonState("Resources/SidePanel/StreamStop.png", "Live", () => ToggleCapture(true))
            ], 0, 3, Alignment.Center);
            if (console is "GameBoy" or "GameBoy Color" or "GameBoy Advance")
                AddStateButton("GameLink", [
                    new ButtonState("Resources/SidePanel/CableDisconnected.png", "Game Link disconnected", ToggleLinkPopup),
                    new ButtonState("Resources/SidePanel/CableConnected.png", "Game Link connected", ToggleLinkPopup)
                ], 0, 4, Alignment.Center);
            // Bottom group, top to bottom: a console's own Metrics toggle (position 0),
            // FPS Limit, Memory Dump, Debugger, Cheat Codes, Settings.
            AddStateButton("FpsLimit", [
                new ButtonState("Resources/SidePanel/LimiterOff.png", "FPS Limit: Off", () => SetFpsLimit(true)),
                new ButtonState("Resources/SidePanel/LimiterOn.png", "FPS Limit: On", () => SetFpsLimit(false)),
                new ButtonState("Resources/SidePanel/Turbo.png", "Turbo"),
                new ButtonState("Resources/SidePanel/Turtle.png", "Turtle")
            ], 1, 1, Alignment.Bottom);
            ShowLimiter(Settings.GetString("fps_limiter_enabled", console) != "0");
            AddButton("MemoryDump", "\uE950", "Memory Dump", 2, Alignment.Bottom, () =>
            {
                try
                {
                    string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", volumeConsole, "MemoryDumps");
                    Directory.CreateDirectory(directory);
                    string path = Path.Combine(directory, DateTime.Now.ToString("yyyyMMdd_HHmmss_fff") + ".bin");
                    if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.MemoryDump, path))
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Memory dump not started: another game command is pending.");
                }
                catch (IOException ex)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Memory dump failed: " + ex.Message);
                }
                catch (UnauthorizedAccessException ex)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Memory dump access denied: " + ex.Message);
                }
            });
            // This is a native in-game popup like Volume and Save States.
            // Never pause the console or transfer its Vulkan swapchain.
            AddStateButton("Debugger", [
                new ButtonState("\uEBE8", "Show Debugger", () => DebuggerToggle?.Invoke()),
                new ButtonState("\uEBE8", "Hide Debugger", () => DebuggerToggle?.Invoke())
            ], 0, 3, Alignment.Bottom);
            AddButton("CheatCodes", "Resources/SidePanel/CheatsPatches.png", "Cheat Codes", 4, Alignment.Bottom, () => ShowLiveOverlay(CheatCodesOverlay));
            AddButton("Settings", "\uE713", "Settings", 5, Alignment.Bottom, ToggleSettingsOverlay);
        }

        // The running session's FPS limiter. The console setting is left as it is: the
        // settings page owns that.
        private void SetFpsLimit(bool enabled)
        {
            GameConsole.ActiveConsole?.SetFpsLimit(enabled);
            ShowLimiter(enabled);
        }

        private volatile bool limiterOn = true;
        internal bool LimiterOn => limiterOn;

        internal void ShowLimiter(bool enabled)
        {
            limiterOn = enabled;
            if (!enabled) Turbo.Stop();
            ShowLimiter();
        }

        // The button only shows the speed while Turbo has the limiter.
        internal void ShowLimiter()
        {
            int speed = Turbo.Speed;
            bool turtle = speed is > 0 and < 100;
            if (!limiterOn || !Turbo.On)
            {
                SetButtonState("FpsLimit", limiterOn ? 1 : 0);
                return;
            }
            SetButtonState("FpsLimit", turtle ? 3 : 2,
                (turtle ? "Turtle: " : "Turbo: ") + (speed == Turbo.Unlimited ? "Unlimited" : speed + "%"));
        }

        private void ToggleVolumeMute()
        {
            GameConsole.Audio.Muted = !GameConsole.Audio.Muted;
            SetButtonState("Volume", GameConsole.Audio.Muted ? 1 : 0);
            if (volumeWindow != IntPtr.Zero) InvalidateRect(volumeWindow, IntPtr.Zero, false);
        }

        private void CreateVolumePopup(IntPtr instance)
        {
            volumeWindowProc = VolumeWindowProc;
            WNDCLASS type = new WNDCLASS
            {
                lpfnWndProc = volumeWindowProc,
                hInstance = instance,
                lpszClassName = "PX86Volume_" + Interlocked.Increment(ref windowClassSerial),
                hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512)
            };
            if (RegisterClass(ref type) == 0) return;
            volumeWindow = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, type.lpszClassName,
                "Volume", WS_POPUP, 0, 0, VolumePopupWidth, VolumePopupHeight, owner, IntPtr.Zero, instance, IntPtr.Zero);
        }

        private void HideVolumePopup()
        {
            if (volumeDragging)
            {
                volumeDragging = false;
                if (GetCapture() == volumeWindow) ReleaseCapture();
                Settings.SetValue("volume", GameConsole.Audio.Volume.ToString(), volumeConsole);
            }
            if (volumeWindow != IntPtr.Zero && IsWindowVisible(volumeWindow))
                ShowWindow(volumeWindow, SW_HIDE);
            volumeVisible = false;
            volumePosition = -1;
            volumeOutsideTicks = 0;
        }

        private void DestroyVolumePopup()
        {
            volumeDragging = false;
            HideVolumePopup();
            if (volumeWindow != IntPtr.Zero) DestroyWindow(volumeWindow);
            volumeWindow = IntPtr.Zero;
        }

        private void SyncVolumePopup()
        {
            if (volumeWindow == IntPtr.Zero) return;
            if (!visible || !expanded || volumePosition < 0 || statePanelOpen ||
                volumePosition >= displayedButtons.Count || !IsWindowVisible(hwnd))
            {
                HideVolumePopup();
                return;
            }
            if (!GetWindowRect(hwnd, out RECT bounds))
            {
                HideVolumePopup();
                return;
            }
            if (!volumeVisible && !volumeDragging && GetCursorPos(out POINT pointer))
            {
                RECT iconBounds = displayedButtons[volumePosition].Bounds;
                if (pointer.x < bounds.left + iconBounds.left || pointer.x >= bounds.left + iconBounds.right ||
                    pointer.y < bounds.top + iconBounds.top || pointer.y >= bounds.top + iconBounds.bottom)
                {
                    HideVolumePopup();
                    return;
                }
            }
            RECT cell = displayedButtons[volumePosition].Bounds;
            int x = dockRight ? bounds.left - VolumePopupWidth : bounds.right;
            int y = bounds.top + cell.top - 14;
            SetWindowPos(volumeWindow, hwnd, x, y, VolumePopupWidth, VolumePopupHeight, SWP_NOACTIVATE);
            if (!IsWindowVisible(volumeWindow)) ShowWindow(volumeWindow, SW_SHOWNOACTIVATE);
            volumeVisible = true;
            InvalidateRect(volumeWindow, IntPtr.Zero, false);
        }

        private bool IsCursorOverVolume()
        {
            if (!GetCursorPos(out POINT cursor)) return false;
            if (volumeWindow != IntPtr.Zero && IsWindowVisible(volumeWindow) &&
                GetWindowRect(volumeWindow, out RECT slider) && Contains(slider, cursor)) return true;
            if (volumePosition < 0 || volumePosition >= displayedButtons.Count || hwnd == IntPtr.Zero ||
                !GetWindowRect(hwnd, out RECT toolbar)) return false;
            RECT icon = displayedButtons[volumePosition].Bounds;
            // Include the short bridge to the slider, not the entire toolbar.
            int left = toolbar.left + icon.left;
            int right = toolbar.left + icon.right;
            if (volumeWindow != IntPtr.Zero && GetWindowRect(volumeWindow, out RECT popup))
            {
                left = Math.Min(left, popup.left);
                right = Math.Max(right, popup.right);
            }
            return cursor.x >= left && cursor.x < right &&
                cursor.y >= toolbar.top + icon.top - 14 && cursor.y < toolbar.top + icon.bottom + 14;
        }

        internal bool HandleVolumeWheel(IntPtr parameter)
        {
            if (!volumeVisible && !IsCursorOverVolume()) return false;
            if (!IsCursorOverVolume()) return false;
            AdjustVolumeWheel(parameter);
            return true;
        }

        private void AdjustVolumeWheel(IntPtr parameter)
        {
            int delta = (short)((parameter.ToInt64() >> 16) & 0xFFFF);
            if (delta == 0) return;
            int next = Math.Clamp(GameConsole.Audio.Volume + (delta / 120 == 0 ? Math.Sign(delta) : delta / 120) * 5, 0, 100);
            GameConsole.Audio.Volume = next;
            if (GameConsole.Audio.Muted)
            {
                GameConsole.Audio.Muted = false;
                SetButtonState("Volume", 0);
            }
            Settings.SetValue("volume", next.ToString(), volumeConsole);
            if (volumeWindow != IntPtr.Zero) InvalidateRect(volumeWindow, IntPtr.Zero, false);
            volumeOutsideTicks = 0;
        }

        private void UpdateVolumeFromPointer(int x)
        {
            int next = Math.Clamp((x - 17) * 100 / 157, 0, 100);
            GameConsole.Audio.Volume = next;
            if (GameConsole.Audio.Muted)
            {
                GameConsole.Audio.Muted = false;
                SetButtonState("Volume", 0);
            }
            if (volumeWindow != IntPtr.Zero) InvalidateRect(volumeWindow, IntPtr.Zero, false);
        }

        private IntPtr VolumeWindowProc(IntPtr window, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (Window.ModalInputBlocked && (message == WM_MOUSEACTIVATE ||
                (message >= 0x0100 && message <= 0x0109) ||
                (message >= 0x0200 && message <= 0x020E)))
                return message == WM_MOUSEACTIVATE ? (IntPtr)3 : IntPtr.Zero;
            switch (message)
            {
                case WM_MOUSEACTIVATE: return (IntPtr)3;
                case WM_LBUTTONDOWN:
                    volumeDragging = true;
                    SetCapture(window);
                    UpdateVolumeFromPointer((short)(lParam.ToInt64() & 0xFFFF));
                    return IntPtr.Zero;
                case WM_MOUSEWHEEL:
                    AdjustVolumeWheel(wParam);
                    return IntPtr.Zero;
                case WM_MOUSEMOVE:
                    volumeOutsideTicks = 0;
                    if (volumeDragging) UpdateVolumeFromPointer((short)(lParam.ToInt64() & 0xFFFF));
                    return IntPtr.Zero;
                case WM_LBUTTONUP:
                    if (volumeDragging)
                    {
                        UpdateVolumeFromPointer((short)(lParam.ToInt64() & 0xFFFF));
                        volumeDragging = false;
                        if (GetCapture() == window) ReleaseCapture();
                        Settings.SetValue("volume", GameConsole.Audio.Volume.ToString(), volumeConsole);
                    }
                    return IntPtr.Zero;
                case WM_PAINT:
                    IntPtr dc = BeginPaint(window, out PAINTSTRUCT paint);
                    if (dc != IntPtr.Zero)
                    {
                        RECT bounds = new RECT { left = 0, top = 0, right = VolumePopupWidth, bottom = VolumePopupHeight };
                        FillRect(dc, ref bounds, backgroundBrush);
                        IntPtr brush = CreateSolidBrush(0x00666666);
                        RECT rail = new RECT { left = 17, top = 30, right = 174, bottom = 35 };
                        FillRect(dc, ref rail, brush);
                        DeleteObject(brush);
                        brush = CreateSolidBrush(VolumeColor);
                        RECT current = new RECT { left = 17, top = 30, right = 17 + GameConsole.Audio.Volume * 157 / 100, bottom = 35 };
                        FillRect(dc, ref current, brush);
                        RECT thumb = new RECT { left = current.right - 4, top = 25, right = current.right + 5, bottom = 40 };
                        FillRect(dc, ref thumb, brush);
                        DeleteObject(brush);
                        SelectObject(dc, captionFont);
                        SetBkMode(dc, 1);
                        SetTextColor(dc, ColorForeground);
                        RECT label = new RECT { left = 10, top = 4, right = 199, bottom = 24 };
                        string messageText = "Volume  " + GameConsole.Audio.Volume + "%";
                        DrawText(dc, messageText, -1, ref label, DT_SINGLELINE | DT_VCENTER);
                        EndPaint(window, ref paint);
                    }
                    return IntPtr.Zero;
                case WM_CAPTURECHANGED:
                    if (volumeDragging) HideVolumePopup();
                    return IntPtr.Zero;
                case WM_CANCELMODE:
                    HideVolumePopup();
                    return IntPtr.Zero;
                case WM_ERASEBKGND: return (IntPtr)1;
            }
            return DefWindowProc(window, message, wParam, lParam);
        }
    }
}
