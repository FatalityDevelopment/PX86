namespace PX86
{
    public partial class SidePanel
    {
        private const int GoLiveOverlay = 3; // liveOverlay value

        internal void ToggleCapture(bool stream)
        {
            if (!stream) GameConsole.Recorder.ToggleRecording(volumeConsole);
            else if (settingsOpen && liveOverlay == GoLiveOverlay || GameConsole.Recorder.Streaming || GameConsole.Recorder.CanStart())
                ShowLiveOverlay(GoLiveOverlay);
        }

        internal void SyncCapture()
        {
            SetButtonState("Record", GameConsole.Recorder.Recording ? 1 : 0);
            SetButtonState("Stream", GameConsole.Recorder.Streaming ? 1 : 0);
        }

        // Applies finished platform requests, and starts the stream once it is confirmed.
        private void SyncPlatformRequests()
        {
            if (!settingsOpen || settingsUI == null) return;
            if (liveOverlay == 0 && settingsUI.PollInGameSettings()) InvalidateRect(settingsWindow, IntPtr.Zero, false);
            if (liveOverlay == CheatCodesOverlay && settingsUI.PollInGameCheats()) InvalidateRect(settingsWindow, IntPtr.Zero, false);
            if (liveOverlay != GoLiveOverlay) return;
            bool changed = settingsUI.GoLive.Poll();
            if (settingsUI.GoLive.Destination is StreamDestination destination)
            {
                HideSettingsOverlay();
                GameConsole.Recorder.StartStream(destination);
            }
            else if (changed)
            {
                DockSettingsOverlay(); // The panel fits its rows.
                InvalidateRect(settingsWindow, IntPtr.Zero, false);
            }
        }

        private bool GoLiveInput(uint message, IntPtr wParam, IntPtr lParam)
        {
            UserInterface ui = settingsUI!;
            var page = ui.GoLive;
            int x = (short)(lParam.ToInt64() & 0xFFFF), y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            UIRenderContext canvas = UserInterface.GoLiveContext(null, settingsScale);
            switch (message)
            {
                case WM_LBUTTONDOWN_SETTINGS:
                    settingsPressed = ui.HitGoLiveButton(canvas, x, y);
                    if (settingsPressed < 0) page.OnSettingsPointerDown(canvas, x, y);
                    SetCapture(settingsWindow);
                    break;
                case WM_LBUTTONUP_SETTINGS:
                    int clicked = settingsPressed;
                    settingsPressed = -1;
                    if (GetCapture() == settingsWindow) ReleaseCapture();
                    if (clicked < 0) page.OnSettingsPointerUp(canvas, x, y);
                    else if (clicked == ui.HitGoLiveButton(canvas, x, y))
                    {
                        if (ui.PressGoLiveButton(clicked)) { HideSettingsOverlay(); return true; }
                        SyncPlatformRequests();
                    }
                    break;
                case WM_MOUSEMOVE:
                    if (GetCapture() == settingsWindow && settingsPressed < 0) page.OnSettingsPointerMove(canvas, x, y);
                    int hovered = ui.HitGoLiveButton(canvas, x, y);
                    if (!ui.GoLivePointer(canvas, hovered < 0 ? x : -1, y) && hovered == settingsHovered && GetCapture() != settingsWindow) return true;
                    settingsHovered = hovered;
                    SettingsMouseTracking tracking = new() { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<SettingsMouseTracking>(), Flags = TME_LEAVE_SETTINGS, Window = settingsWindow };
                    TrackSettingsMouse(ref tracking);
                    break;
                case WM_MOUSELEAVE:
                    settingsHovered = -1;
                    ui.GoLivePointer(canvas, -1, -1);
                    break;
                case WM_MOUSEWHEEL_SETTINGS:
                    page.OnSettingsWheel((short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120);
                    ui.GoLivePointer(canvas, -1, -1);
                    break;
                case WM_CLOSE_SETTINGS:
                    HideSettingsOverlay();
                    return true;
                case WM_KEYDOWN_SETTINGS:
                    // Escape leaves a field first; Enter only ends an edit, so typing never goes live.
                    if (wParam.ToInt32() == 0x1B && !page.CapturesSettingsKeyboard()) { HideSettingsOverlay(); return true; }
                    page.OnSettingsKeyDown(wParam.ToInt32(), (GetAsyncKeyState(0x11) & 0x8000) != 0);
                    break;
                case WM_KEYUP_SETTINGS:
                    page.OnSettingsKeyUp(wParam.ToInt32());
                    return true;
                case WM_CHAR_SETTINGS:
                    page.OnSettingsCharacter((char)wParam.ToInt32());
                    break;
                default: return false;
            }
            if (settingsOpen) InvalidateRect(settingsWindow, IntPtr.Zero, false);
            return true;
        }
    }
}
