using System;
using System.Runtime.InteropServices;

namespace PX86
{
    public partial class SidePanel
    {
        private const int CheatCodesOverlay = 4; // liveOverlay value

        private bool CheatCodesInput(uint message, IntPtr wParam, IntPtr lParam)
        {
            UserInterface ui = settingsUI!;
            int x = (short)(lParam.ToInt64() & 0xFFFF), y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            switch (message)
            {
                case WM_LBUTTONDOWN_SETTINGS:
                    SetCapture(settingsWindow);
                    ui.CheatCodesPress(settingsWidth, settingsHeight, x, y);
                    if (!settingsOpen) return true;
                    break;
                case WM_LBUTTONUP_SETTINGS:
                    if (GetCapture() == settingsWindow) ReleaseCapture();
                    ui.CheatCodesRelease(settingsWidth, settingsHeight, x, y);
                    break;
                case WM_MOUSEMOVE:
                    if (!ui.CheatCodesPointer(settingsWidth, settingsHeight, x, y, GetCapture() == settingsWindow)) return true;
                    SettingsMouseTracking tracking = new() { Size = (uint)Marshal.SizeOf<SettingsMouseTracking>(), Flags = TME_LEAVE_SETTINGS, Window = settingsWindow };
                    TrackSettingsMouse(ref tracking);
                    break;
                case WM_MOUSELEAVE:
                    ui.CheatCodesPointer(settingsWidth, settingsHeight, -1, -1, false);
                    break;
                case WM_MOUSEWHEEL_SETTINGS:
                    POINT corner = default;
                    ClientToScreen(settingsWindow, ref corner);
                    ui.CheatCodesWheel(settingsWidth, settingsHeight, x - corner.x, y - corner.y, (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120);
                    break;
                case WM_CLOSE_SETTINGS:
                    HideSettingsOverlay();
                    return true;
                case WM_KEYDOWN_SETTINGS:
                    ui.CheatCodesKey(settingsWidth, settingsHeight, wParam.ToInt32(), (GetAsyncKeyState(0x11) & 0x8000) != 0);
                    break;
                case WM_KEYUP_SETTINGS: return true;
                case WM_CHAR_SETTINGS:
                    ui.CheatCodesCharacter((char)wParam.ToInt32());
                    break;
                default: return false;
            }
            if (settingsOpen) InvalidateRect(settingsWindow, IntPtr.Zero, false);
            return true;
        }
    }
}
