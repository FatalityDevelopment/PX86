using System;
using System.Collections.Generic;
using PX86.Menus.ConsoleSettings;

namespace PX86
{
    public sealed partial class UserInterface
    {
        private bool gameEditorOpen;
        private bool settingsOverlayOpen;
        private bool overlayDnsOpen;
        internal const int SettingsTabGame = 0;
        internal const int SettingsTabConsole = 1;
        internal const int SettingsTabSystem = 2;
        internal const int SettingsButtonApply = 3;
        internal const int SettingsButtonCancel = 4;
        private static readonly UIRect[] SettingsControls =
        [
            new(23, 12, 162, 32),
            new(191, 12, 162, 32),
            new(359, 12, 162, 32),
            new(419, 416, 96, 28),
            new(520, 416, 96, 28)
        ];
        private ConsoleSettingsPage? overlayConsolePage;
        private readonly UIVulkanCanvas settingsOverlayCanvas = new(640, 448) { NeutralColors = true };
        internal UIVulkanCanvas SettingsOverlayCanvas => settingsOverlayCanvas;

        private readonly List<UITarget> overlayTargets = new();
        private UITarget? overlayHover;

        private SettingsPage? OverlayPage(int tab) => tab == SettingsTabConsole ? overlayConsolePage :
            overlayDnsOpen ? appSettings.DnsPage : appSettings.Page;

        // Returns true when the highlighted region changed. A negative position clears it.
        internal bool InGameSettingsHover(UIRenderContext canvas, int tab, int x, int y)
        {
            UITarget? next = null;
            if (settingsOverlayOpen && x >= 0 && y >= 0)
            {
                overlayTargets.Clear();
                if (tab != SettingsTabGame) OverlayPage(tab)?.CollectSettingsTargets(overlayTargets);
                else if (gameEditorOpen) mainMenu.CollectOverlayTargets(overlayTargets);
                for (int i = overlayTargets.Count - 1; i >= 0 && next == null; i--)
                {
                    UITarget target = overlayTargets[i];
                    if ((target.Use & UITargetUse.Pointer) != 0 && canvas.HitTest(target.Bounds, x, y) &&
                        (target.Clip is not { } clip || canvas.HitTest(clip, x, y))) next = target;
                }
            }
            bool changed = next is { } now ? !now.Is(overlayHover?.Id) || now.Bounds.Y != overlayHover?.Bounds.Y : overlayHover != null;
            overlayHover = next;
            return changed;
        }

        // The controls below are the same instances used by the main-menu pages.
        // Their settings data lives independently of whichever window draws them.
        internal void OpenInGameSettings(string consoleName)
        {
            if (settingsOverlayOpen) return;
            settingsOverlayOpen = true;
            overlayHover = null;
            overlayDnsOpen = false;
            appSettings.OverlayDNSRequested = OpenOverlayDNS;
            appSettings.Page.InGame = true;
            string? activeFile;
            lock (stateLock) activeFile = activeGameFileName;
            gameEditorOpen = mainMenu.BeginOverlayGameSettings(activeFile);
            overlayConsolePage = consoleSettings.GetConsolePage(consoleName);
            overlayConsolePage?.OnSelected();
            appSettings.Page.OnSelected();
        }

        // True when the in-game System tab has a new account state to show.
        internal bool PollInGameSettings() => settingsOverlayOpen && appSettings.Page.PollAccount();

        private void OpenOverlayDNS()
        {
            if (!settingsOverlayOpen) return;
            appSettings.DnsPage.OnSelected();
            overlayDnsOpen = true;
        }

        internal void InGameSettingsTabChanged(int tab)
        {
            overlayHover = null;
            if (tab == SettingsTabSystem || !overlayDnsOpen) return;
            overlayDnsOpen = false;
            appSettings.DnsPage.OnSelected();
        }

        internal int HitInGameSettingsControl(UIRenderContext canvas, int x, int y)
        {
            for (int i = 0; i < SettingsControls.Length; i++)
                if (canvas.HitTest(SettingsControls[i], x, y)) return i;
            return -1;
        }

        internal bool ApplyInGameSettings(SidePanel panel)
        {
            if (!settingsOverlayOpen) return true;
            if (overlayDnsOpen)
            {
                if (!appSettings.DnsPage.Apply()) return false;
                overlayDnsOpen = false;
                return false;
            }
            if (gameEditorOpen && !mainMenu.ApplyOverlayGameSettings()) return false;
            if (overlayConsolePage != null && !overlayConsolePage.ApplyOverlaySettings()) return false;
            if (!appSettings.Page.Apply()) return false;
            UnifiedMemory.Commit();
            GameConsole.ActiveConsole?.ApplyMetricsSettings();
            if (gameEditorOpen) GameConsole.ActiveConsole?.ApplyPatches();
            if (overlayConsolePage != null)
            {
                GameConsole.ActiveConsole.ApplyLiveSettings(overlayConsolePage.FpsLimiterEnabled);
                panel.ShowLimiter(overlayConsolePage.FpsLimiterEnabled);
            }
            panel.ApplySystemSettings();
            mainMenu.ResetOverlayGameSettings();
            settingsOverlayOpen = false;
            overlayDnsOpen = false;
            appSettings.OverlayDNSRequested = null;
            appSettings.Page.InGame = false;
            gameEditorOpen = false;
            overlayConsolePage = null;
            return true;
        }

        // A cheat / patch popup on the Game tab is waiting for an answer.
        internal bool InGameSettingsBlocked => settingsOverlayOpen && gameEditorOpen && mainMenu.PatchPopupOpen;

        // Escape inside Cheats / Patches leaves a field, popup or page, not the whole window.
        internal bool InGameSettingsEscape(int tab)
        {
            if (tab != SettingsTabGame || !gameEditorOpen || !mainMenu.EditingPatches) return false;
            mainMenu.OnHostKeyDown(0x1B, false);
            return true;
        }

        internal bool CancelInGameSettingsPage(int tab)
        {
            if (tab == SettingsTabGame && gameEditorOpen && mainMenu.StepBackFromPatches()) return true;
            if (!overlayDnsOpen) return false;
            overlayDnsOpen = false;
            appSettings.DnsPage.OnSelected();
            return true;
        }

        internal void CancelInGameSettings()
        {
            if (!settingsOverlayOpen) return;
            if (overlayDnsOpen) appSettings.DnsPage.OnSelected();
            if (gameEditorOpen) mainMenu.CancelOverlayGameSettings();
            overlayConsolePage?.CancelOverlaySettings();
            appSettings.Page.CancelOverlaySettings();
            settingsOverlayOpen = false;
            overlayDnsOpen = false;
            appSettings.OverlayDNSRequested = null;
            appSettings.Page.InGame = false;
            gameEditorOpen = false;
            overlayConsolePage = null;
        }

        internal void ClearInGameSettingsFrame()
        {
            settingsOverlayCanvas.Reset(1, 1);
            UIRasterCache.ClearArtwork();
        }

        internal UIVulkanCanvas BuildInGameSettingsFrame(int width, int height, int tab, int hoveredControl, int pressedControl)
        {
            settingsOverlayCanvas.Reset(width, height);
            UIRenderContext canvas = new(settingsOverlayCanvas, width, height);
            canvas.Fill(new UIRect(0, 0, 640, 448), 0x00231B14);
            canvas.Fill(new UIRect(2, 2, 636, 444), 0x002C241E);
            canvas.Fill(SettingsControls[tab], 0x005A402B, 5);
            for (int i = SettingsTabGame; i <= SettingsTabSystem; i++)
            {
                if (hoveredControl == i && tab != i)
                    canvas.Tint(SettingsControls[i], 0x00BE8954, 85);
                if (pressedControl == i && hoveredControl == i)
                    canvas.Tint(SettingsControls[i], 0x00D6AD7A, 130);
            }
            canvas.DrawText("Game", new UIRect(23, 12, 162, 30), 15, true);
            canvas.DrawText("Console", new UIRect(191, 12, 162, 30), 15, true);
            canvas.DrawText("System", new UIRect(359, 12, 162, 30), 15, true);
            canvas.DrawLine(20, 47, 619, 47, 0x0066503A);
            if (tab == 0)
                mainMenu.DrawOverlayGameSettings(canvas);
            else
            {
                // Both settings tabs reuse their registered page controls.
                SettingsPage? page = tab == SettingsTabConsole ? (SettingsPage?)overlayConsolePage :
                    overlayDnsOpen ? appSettings.DnsPage : appSettings.Page;
                if (page == null)
                    canvas.DrawText("Console Settings Unavailable", new UIRect(34, 206, 425, 30), 16, false);
                else
                {
                    // The popup redraws on interaction, not on the menu animation timer.
                    for (int i = 0; i < 8; i++) page.OnSettingsAnimationFrame(0.1);
                    page.DrawSettings(canvas);
                    page.Draw(canvas);
                    page.DrawSettingsOverlay(canvas);
                }
            }
            if (overlayHover is { } hover) canvas.DrawHighlight(hover.Bounds, hover.Clip, 1, false);
            // Both tabs share Apply and Cancel, not separate autosave buttons.
            canvas.Fill(new UIRect(19, 413, 604, 33), 0x002C241E); // Rows scroll out of sight here.
            canvas.DrawLine(22, 413, 618, 413, 0x0066503A);
            canvas.DrawButton("Apply", SettingsControls[SettingsButtonApply], hoveredControl == SettingsButtonApply, true, UIRenderContext.PanelButton);
            canvas.DrawButton("Cancel", SettingsControls[SettingsButtonCancel], hoveredControl == SettingsButtonCancel, true, UIRenderContext.PanelButton);
            if (pressedControl == SettingsButtonApply && hoveredControl == SettingsButtonApply)
                canvas.Tint(SettingsControls[SettingsButtonApply], 0x00B99B7C, 125);
            if (pressedControl == SettingsButtonCancel && hoveredControl == SettingsButtonCancel)
                canvas.Tint(SettingsControls[SettingsButtonCancel], 0x00B99B7C, 125);
            return settingsOverlayCanvas;
        }

        internal void InGameSettingsPointerDown(UIRenderContext canvas, int tab, int x, int y)
        {
            if (tab == 0)
            {
                if (gameEditorOpen) mainMenu.OverlayGameSettingsPointerDown(canvas, x, y);
            }
            else (tab == SettingsTabConsole ? (SettingsPage?)overlayConsolePage :
                overlayDnsOpen ? appSettings.DnsPage : appSettings.Page)?.OnSettingsPointerDown(canvas, x, y);
        }

        internal void InGameSettingsPointerMove(UIRenderContext canvas, int tab, int x, int y)
        {
            if (tab == 0)
            {
                if (gameEditorOpen) mainMenu.OnPointerMove(canvas, x, y);
            }
            else (tab == SettingsTabConsole ? (SettingsPage?)overlayConsolePage :
                overlayDnsOpen ? appSettings.DnsPage : appSettings.Page)?.OnSettingsPointerMove(canvas, x, y);
        }

        internal void InGameSettingsPointerUp(UIRenderContext canvas, int tab, int x, int y)
        {
            if (tab == 0)
            {
                if (gameEditorOpen) mainMenu.OnPointerUp(canvas, x, y);
            }
            else (tab == SettingsTabConsole ? (SettingsPage?)overlayConsolePage :
                overlayDnsOpen ? appSettings.DnsPage : appSettings.Page)?.OnSettingsPointerUp(canvas, x, y);
        }

        internal void InGameSettingsWheel(UIRenderContext canvas, int tab, int x, int y, int steps)
        {
            if (tab == SettingsTabGame)
            {
                if (gameEditorOpen) mainMenu.OverlayWheel(steps);
            }
            else if (tab == SettingsTabConsole) overlayConsolePage?.OnSettingsWheel(canvas, x, y, steps);
            else if (tab == SettingsTabSystem)
                (overlayDnsOpen ? (SettingsPage)appSettings.DnsPage : appSettings.Page).OnSettingsWheel(canvas, x, y, steps);
        }

        internal void InGameSettingsKeyDown(int tab, int key, bool control)
        {
            if (tab == 0)
            {
                if (gameEditorOpen) mainMenu.OnHostKeyDown(key, control);
            }
            else (tab == SettingsTabConsole ? (SettingsPage?)overlayConsolePage :
                overlayDnsOpen ? appSettings.DnsPage : appSettings.Page)?.OnSettingsKeyDown(key, control);
        }

        internal void InGameSettingsKeyUp(int tab, int key)
        {
            if (tab == 0)
            {
                if (gameEditorOpen) mainMenu.OnHostKeyUp(key);
            }
            else (tab == SettingsTabConsole ? (SettingsPage?)overlayConsolePage :
                overlayDnsOpen ? appSettings.DnsPage : appSettings.Page)?.OnSettingsKeyUp(key);
        }

        internal void InGameSettingsCharacter(int tab, char character)
        {
            if (tab == 0)
            {
                if (gameEditorOpen) mainMenu.OnHostCharacter(character);
            }
            else (tab == SettingsTabConsole ? (SettingsPage?)overlayConsolePage :
                overlayDnsOpen ? appSettings.DnsPage : appSettings.Page)?.OnSettingsCharacter(character);
        }
    }
}
