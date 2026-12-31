using System;
using System.IO;
using System.Linq;

namespace PX86
{
    public partial class SidePanel
    {
        // Reuse the same owned popup, paint buffer and UIRenderContext as Settings.
        private int liveOverlay; // 0 = Settings, 1 = Swap Disc, 2 = Controller Pad State, 3 = Go Live, 4 = Cheat Codes
        private (string Name, string File)[] liveDiscs = [];
        private int liveScroll, liveSelected = -1;
        private string liveFile = string.Empty;
        private bool liveInserted;
        private bool liveAnalogMode, liveAnalogConnected, liveAnalogPending;
        private int livePort = 1;
        private string liveError = string.Empty;
        private volatile bool livePending;
        // null while awaiting a result; empty string means successful completion.
        private volatile string? liveResult;
        private const int LiveRows = 9;
        private static readonly UIRect LiveTab1 = new(23, 12, 162, 32);
        private static readonly UIRect LiveTab2 = new(191, 12, 162, 32);
        private static readonly UIRect LiveSecond = new(367, 416, 120, 28);
        private static readonly UIRect LiveInsert = new(22, 416, 112, 28);
        private static readonly UIRect LiveEject = new(139, 416, 112, 28);
        private static readonly UIRect LiveSwap = new(256, 416, 132, 28);
        private static readonly UIRect LiveHotSwap = new(393, 416, 112, 28);
        private static readonly UIRect LiveCancel = new(520, 416, 96, 28);
        private static readonly UIRect LiveBrowse = new(550, 93, 60, 32);
        private static readonly UIRect LiveCheck = new(32, 92, 184, 32);
        private static readonly UIRect LivePort1 = new(32, 150, 160, 32);
        private static readonly UIRect LivePort2 = new(205, 150, 160, 32);
        private static readonly UIRect LiveAnalog = new(32, 244, 350, 32);
        private static readonly UIRect LiveUp = new(580, 72, 30, 28);
        private static readonly UIRect LiveDown = new(580, 350, 30, 28);

        public void ShowDiscSwap() => ShowLiveOverlay(1);
        public void ShowControllerPadState() => ShowLiveOverlay(2);

        private void ShowLiveOverlay(int kind)
        {
            if (settingsWindow == IntPtr.Zero || settingsUI == null || livePending) return;
            if (settingsOpen)
            {
                bool same = liveOverlay == kind;
                HideSettingsOverlay();
                if (same) return;
            }
            if (statePanelOpen) CloseStatePopup();
            HideVolumePopup();
            liveOverlay = kind;
            settingsTab = 0;
            settingsHovered = settingsPressed = -1;
            liveError = string.Empty;
            liveResult = null;
            liveAnalogPending = false;
            if (kind == 1)
            {
                liveDiscs = settingsUI.DiscLibrary(GameConsole.ActiveType).Where(d => IsDiscFile(d.File) || IsDiscFor(d.File)).ToArray();
                liveSelected = -1;
                liveScroll = 0;
                liveFile = string.Empty;
            }
            else if (kind == CheatCodesOverlay)
                settingsUI.OpenInGameCheats(SaveStateConsoleName, stateGameFileName, () => HideSettingsOverlay());
            else if (kind == GoLiveOverlay)
                settingsUI.GoLive.Open(settingsUI.ActiveGameName, GameConsole.ActiveType, SignalHost);
            else
            {
                (liveInserted, livePort) = GameConsole.ActiveConsole.ControllerPadState;
                if (GameConsole.ActiveType == Consoles.PS1)
                {
                    liveAnalogMode = GameConsole.ActiveConsole.ControllerAnalogMode;
                    liveAnalogConnected = liveInserted;
                }
            }
            settingsOpen = true;
            DockSettingsOverlay();
            ShowWindow(settingsWindow, 5);
            SetForegroundWindow(settingsWindow);
            SetFocus(settingsWindow);
            InvalidateRect(settingsWindow, IntPtr.Zero, false);
        }

        private static bool IsDiscFor(string path) =>
            GameDatabase.GameDB.ConsoleOf(path) == GameConsole.ActiveType && GameFile.KindOf(path) != GameFileKind.Executable;

        private static bool IsDiscFile(string path)
        {
            string ext = Path.GetExtension(path).ToLowerInvariant();
            if (GameConsole.ActiveType == Consoles.Xbox) return ext is ".iso" or ".xiso";
            if (GameConsole.ActiveType == Consoles.PS1) return ext is ".iso" or ".bin" or ".img" or ".cue" or ".chd";
            if (GameConsole.ActiveType == Consoles.PS2) return ext is ".iso" or ".bin" or ".img" or ".cue";
            if (GameConsole.ActiveType == Consoles.GameCube) return ext is ".iso" or ".gcm" or ".rvz";
            if (GameConsole.ActiveType == Consoles.Saturn) return ext is ".iso" or ".cue" or ".chd";
            if (GameConsole.ActiveType == Consoles.Dreamcast) return ext is ".iso" or ".cue" or ".gdi" or ".chd";
            return ext is ".iso" or ".bin" or ".img";
        }

        private string SelectedDisc => settingsTab == 0 ?
            (liveSelected >= 0 && liveSelected < liveDiscs.Length ? liveDiscs[liveSelected].File : string.Empty) : liveFile;

        // 2 Eject + Swap, 3 Hot-Swap, 5 Insert Disc, 6 Eject Disc
        private bool DiscActionEnabled(int action)
        {
            if (livePending) return false;
            bool inserted = !string.IsNullOrEmpty(GameConsole.ActiveConsole.MountedDiscPath);
            bool selected = SelectedDisc.Length != 0;
            return action == 6 ? inserted : selected && inserted == (action != 5);
        }

        private static UIRect DiscRow(int row) => new(30, 72 + row * 34, 540, 32);

        private UIVulkanCanvas BuildLiveOverlay(int width, int height)
        {
            if (liveOverlay == CheatCodesOverlay) return settingsUI!.BuildCheatCodesFrame(width, height, settingsScale);
            if (liveOverlay == GoLiveOverlay) return settingsUI!.BuildGoLiveFrame(width, height, settingsScale, settingsHovered);
            UIVulkanCanvas liveCanvas = settingsUI!.SettingsOverlayCanvas;
            liveCanvas.Reset(width, height);
            UIRenderContext canvas = new(liveCanvas, width, height);
            canvas.Fill(new UIRect(0, 0, 640, 448), 0x00231B14);
            canvas.Fill(new UIRect(2, 2, 636, 444), 0x002C241E);
            canvas.Fill(settingsTab == 0 ? LiveTab1 : LiveTab2, 0x005A402B, 5);
            bool disc = liveOverlay == 1;
            canvas.DrawText(disc ? "From Library" : "Controller 1", LiveTab1, 15, true);
            canvas.DrawText(disc ? "From File" : "Controller 2", LiveTab2, 15, true, disc ? 0x00F5F5F5u : 0x008A8A8Au);
            canvas.DrawLine(20, 47, 619, 47, 0x0066503A);
            if (disc && settingsTab == 0)
            {
                if (liveDiscs.Length == 0)
                    canvas.DrawText("No game discs in this library.", new UIRect(30, 100, 580, 32), 16);
                for (int i = 0; i < LiveRows && i + liveScroll < liveDiscs.Length; i++)
                {
                    int index = i + liveScroll;
                    UIRect bounds = DiscRow(i);
                    canvas.Fill(bounds, index == liveSelected ? 0x005A402Bu : settingsHovered == 100 + i ? 0x00473728u : 0x00342A22u, 4);
                    int clip = canvas.PushClip(bounds);
                    canvas.DrawText(liveDiscs[index].Name, new UIRect(bounds.X + 9, bounds.Y, bounds.Width - 18, bounds.Height), 15, index == liveSelected, 0x00F5F5F5, true);
                    canvas.PopClip(clip);
                }
                canvas.DrawButton("▲", LiveUp, settingsHovered == 20, liveScroll > 0);
                canvas.DrawButton("▼", LiveDown, settingsHovered == 21, liveScroll + LiveRows < liveDiscs.Length);
            }
            else if (disc)
            {
                canvas.DrawText("Disc file", new UIRect(30, 65, 500, 25), 15, true, 0x00F5F5F5, true);
                canvas.Fill(new UIRect(30, 93, 510, 32), 0x0036281C, 4);
                canvas.DrawText(liveFile.Length == 0 ? "Select a disc image…" : Path.GetFileName(liveFile), new UIRect(40, 93, 490, 32), 15, false, 0x00F5F5F5, true);
                canvas.DrawButton("[...]", LiveBrowse, settingsHovered == 10, !livePending);
            }
            else
            {
                canvas.Fill(new UIRect(35, 98, 20, 20), liveInserted ? 0x00BE8954u : 0x0036281Cu, 3);
                if (liveInserted) canvas.DrawText("✓", new UIRect(35, 98, 20, 20), 16, true);
                canvas.DrawText("Inserted", new UIRect(65, 92, 150, 32), 16, false, 0x00F5F5F5, true);
                canvas.DrawButton((livePort == 1 ? "●  " : "○  ") + "Port 1", LivePort1, settingsHovered == 12, !livePending);
                canvas.DrawButton((livePort == 2 ? "●  " : "○  ") + "Port 2", LivePort2, settingsHovered == 13, !livePending);
                canvas.DrawText("Controller 2 is unavailable.", new UIRect(32, 200, 570, 28), 14, false, 0x008A8A8A, true);
                if (GameConsole.ActiveType == Consoles.PS1)
                {
                    bool analogEnabled = liveAnalogConnected && !livePending;
                    UIRect box = new(35, 250, 20, 20);
                    canvas.Fill(box, liveAnalogMode ? 0x00BE8954u : 0x0036281Cu, 3);
                    if (liveAnalogMode) canvas.DrawText("✓", box, 16, true);
                    canvas.DrawText("DualShock Analog Mode", new UIRect(65, 244, 310, 32), 16, false,
                        analogEnabled ? 0x00F5F5F5u : 0x008A8A8Au, true);
                }
            }
            canvas.DrawText(livePending ? "Applying…" : liveError, new UIRect(28, 384, 584, 25), 13, false, 0x00EFB06A, true);
            canvas.DrawLine(22, 413, 618, 413, 0x0066503A);
            if (disc)
            {
                canvas.DrawButton("Insert Disc", LiveInsert, settingsHovered == 5, DiscActionEnabled(5), UIRenderContext.PanelButton);
                canvas.DrawButton("Eject Disc", LiveEject, settingsHovered == 6, DiscActionEnabled(6), UIRenderContext.PanelButton);
                canvas.DrawButton("Eject + Swap", LiveSwap, settingsHovered == 2, DiscActionEnabled(2), UIRenderContext.PanelButton);
                canvas.DrawButton("Hot-Swap", LiveHotSwap, settingsHovered == 3, DiscActionEnabled(3), UIRenderContext.PanelButton);
            }
            else canvas.DrawButton("Apply", LiveSecond, settingsHovered == 3, !livePending, UIRenderContext.PanelButton);
            canvas.DrawButton("Cancel", LiveCancel, settingsHovered == 4, !livePending, UIRenderContext.PanelButton);
            return liveCanvas;
        }

        private int HitLiveOverlay(UIRenderContext canvas, int x, int y)
        {
            if (livePending) return -1;
            if (canvas.HitTest(LiveTab1, x, y)) return 0;
            if (liveOverlay == 1 && canvas.HitTest(LiveTab2, x, y)) return 1;
            if (canvas.HitTest(LiveCancel, x, y)) return 4;
            if (liveOverlay == 1)
            {
                if (canvas.HitTest(LiveInsert, x, y)) return DiscActionEnabled(5) ? 5 : -1;
                if (canvas.HitTest(LiveEject, x, y)) return DiscActionEnabled(6) ? 6 : -1;
                if (canvas.HitTest(LiveSwap, x, y)) return DiscActionEnabled(2) ? 2 : -1;
                if (canvas.HitTest(LiveHotSwap, x, y)) return DiscActionEnabled(3) ? 3 : -1;
                if (settingsTab == 1) return canvas.HitTest(LiveBrowse, x, y) ? 10 : -1;
                if (canvas.HitTest(LiveUp, x, y)) return 20;
                if (canvas.HitTest(LiveDown, x, y)) return 21;
                for (int i = 0; i < LiveRows && i + liveScroll < liveDiscs.Length; i++)
                    if (canvas.HitTest(DiscRow(i), x, y)) return 100 + i;
            }
            else
            {
                if (canvas.HitTest(LiveSecond, x, y)) return 3;
                if (canvas.HitTest(LiveCheck, x, y)) return 11;
                if (canvas.HitTest(LivePort1, x, y)) return 12;
                if (canvas.HitTest(LivePort2, x, y)) return 13;
                if (GameConsole.ActiveType == Consoles.PS1 && liveAnalogConnected && canvas.HitTest(LiveAnalog, x, y)) return 14;
            }
            return -1;
        }

        private void ScrollLiveDiscs(int delta) => liveScroll = Math.Clamp(liveScroll + delta, 0, Math.Max(0, liveDiscs.Length - LiveRows));

        private void ClickLiveOverlay(int clicked)
        {
            if (livePending) return;
            if (clicked is 0 or 1) settingsTab = clicked;
            else if (clicked == 4) HideSettingsOverlay();
            else if (clicked == 10)
            {
                string? file = UserInterface.PickDiscFile(settingsWindow, GameConsole.ActiveType,
                    liveFile.Length == 0 ? null : Path.GetDirectoryName(liveFile));
                if (file != null && (IsDiscFile(file) || IsDiscFor(file))) { liveFile = file; liveError = string.Empty; }
            }
            else if (clicked == 20) ScrollLiveDiscs(-1);
            else if (clicked == 21) ScrollLiveDiscs(1);
            else if (clicked >= 100) { liveSelected = liveScroll + clicked - 100; liveError = string.Empty; }
            else if (clicked == 11) liveInserted = !liveInserted;
            else if (clicked == 12 || clicked == 13) livePort = clicked - 11;
            else if (clicked == 14)
            {
                string value = GameConsole.ActiveConsole.ControllerAnalogMode ? "0" : "1";
                liveResult = null;
                liveError = string.Empty;
                liveAnalogPending = livePending = true;
                bool sent = GameConsole.ActiveConsole.LiveControlsPaused
                    ? CrossThreadCMD.SendUI("controller_analog_mode", value)
                    : CrossThreadCMD.SendGame(CrossThreadCMD.CMD.ControllerAnalogMode, value);
                if (!sent)
                {
                    liveAnalogPending = livePending = false;
                    liveError = "Another console command is pending.";
                }
            }
            else if (clicked is 2 or 3 or 5 or 6)
            {
                bool disc = liveOverlay == 1;
                bool hotSwap = clicked == 3; // the others open the tray
                string value = clicked == 6 ? string.Empty : disc ? SelectedDisc : (liveInserted ? "1" : "0") + livePort;
                if (disc && clicked != 6 && (!File.Exists(value) || !IsDiscFile(value) && !IsDiscFor(value))) { liveError = "Disc image not found or unsupported."; return; }
                var command = disc ? (hotSwap ? CrossThreadCMD.CMD.HotSwapDisc : CrossThreadCMD.CMD.EjectSwapDisc) : CrossThreadCMD.CMD.ControllerPadState;
                liveResult = null;
                livePending = true;
                bool sent = GameConsole.ActiveConsole.LiveControlsPaused
                    ? CrossThreadCMD.SendUI(disc ? (hotSwap ? "hot_swap_disc" : "eject_swap_disc") : "controller_pad_state", value)
                    : CrossThreadCMD.SendGame(command, value);
                if (!sent) { livePending = false; liveError = "Another console command is pending."; }
            }
        }

        // The console/host thread owns all hardware mutations, then publishes the result.
        public void CompleteLiveOperation(bool success, string error = "")
        {
            liveResult = success ? string.Empty : (string.IsNullOrEmpty(error) ? "Operation failed." : error);
            SignalHost();
        }

        private void SyncLiveOverlay()
        {
            string? result = liveResult;
            if (livePending && result != null)
            {
                liveResult = null;
                livePending = false;
                bool analog = liveAnalogPending;
                liveAnalogPending = false;
                if (!settingsOpen || liveOverlay == 0) return;
                if (!analog && result.Length == 0) { HideSettingsOverlay(true); return; }
                liveError = result;
                InvalidateRect(settingsWindow, IntPtr.Zero, false);
            }
            if (settingsOpen && liveOverlay == 2 && GameConsole.ActiveType == Consoles.PS1)
            {
                bool mode = GameConsole.ActiveConsole.ControllerAnalogMode;
                bool connected = GameConsole.ActiveConsole.ControllerPadState.Inserted;
                if (mode != liveAnalogMode || connected != liveAnalogConnected)
                {
                    liveAnalogMode = mode;
                    liveAnalogConnected = connected;
                    InvalidateRect(settingsWindow, IntPtr.Zero, false);
                }
            }
        }

        private bool LiveOverlayInput(uint message, IntPtr wParam, IntPtr lParam)
        {
            if (liveOverlay == CheatCodesOverlay) return CheatCodesInput(message, wParam, lParam);
            if (liveOverlay == GoLiveOverlay) return GoLiveInput(message, wParam, lParam);
            int x = (short)(lParam.ToInt64() & 0xFFFF), y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
            switch (message)
            {
                case WM_LBUTTONDOWN_SETTINGS:
                    settingsPressed = HitLiveOverlay(new UIRenderContext(IntPtr.Zero, settingsWidth, settingsHeight), x, y);
                    SetCapture(settingsWindow);
                    break;
                case WM_LBUTTONUP_SETTINGS:
                    int clicked = settingsPressed;
                    settingsPressed = -1;
                    if (GetCapture() == settingsWindow) ReleaseCapture();
                    if (clicked >= 0 && clicked == HitLiveOverlay(new UIRenderContext(IntPtr.Zero, settingsWidth, settingsHeight), x, y)) ClickLiveOverlay(clicked);
                    break;
                case WM_MOUSEMOVE:
                    int hovered = HitLiveOverlay(new UIRenderContext(IntPtr.Zero, settingsWidth, settingsHeight), x, y);
                    if (hovered == settingsHovered) return true;
                    settingsHovered = hovered;
                    SettingsMouseTracking tracking = new() { Size = (uint)System.Runtime.InteropServices.Marshal.SizeOf<SettingsMouseTracking>(), Flags = TME_LEAVE_SETTINGS, Window = settingsWindow };
                    TrackSettingsMouse(ref tracking);
                    break;
                case WM_MOUSEWHEEL_SETTINGS:
                    if (!livePending && liveOverlay == 1 && settingsTab == 0) ScrollLiveDiscs(-3 * ((short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120));
                    break;
                case WM_CLOSE_SETTINGS:
                    if (!livePending) HideSettingsOverlay();
                    return true;
                case WM_KEYDOWN_SETTINGS:
                    if (!livePending && wParam.ToInt32() == 0x1B) HideSettingsOverlay();
                    else if (!livePending && liveOverlay == 1 && settingsTab == 0)
                    {
                        if (wParam.ToInt32() == 0x26) ScrollLiveDiscs(-1);
                        else if (wParam.ToInt32() == 0x28) ScrollLiveDiscs(1);
                        else if (wParam.ToInt32() == 0x21) ScrollLiveDiscs(-LiveRows);
                        else if (wParam.ToInt32() == 0x22) ScrollLiveDiscs(LiveRows);
                    }
                    break;
                case WM_KEYUP_SETTINGS:
                case WM_CHAR_SETTINGS: return true;
                default: return false;
            }
            if (settingsOpen) InvalidateRect(settingsWindow, IntPtr.Zero, false);
            return true;
        }
    }
}
