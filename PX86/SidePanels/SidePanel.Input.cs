using System;

namespace PX86
{
    public partial class SidePanel
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);

        private const int BorderlessIdleMs = 3000;
        private long lastInputTime;
        private POINT lastPointer;
        internal bool IsBorderlessIdle => borderless && visible && !expanded && !settingsOpen;
        // Opened by the Show/Hide shortcut: stays open until the shortcut (or a collapse) closes it.
        private bool shortcutOpen;

        // The Show/Hide shortcut. Returns false while no panel is shown, so the key reaches the game.
        internal bool ToggleFromShortcut()
        {
            if (hwnd == IntPtr.Zero || !visible) return false;
            // A windowed panel without auto-hide (or locked) is always open.
            if (!borderless && (!autoHide || Pinned)) return true;
            if (expanded)
            {
                SetExpanded(false);
                return true;
            }
            SetExpanded(true);
            shortcutOpen = true;
            return true;
        }

        // gameArea is set while the game uses the mouse: it hit-tests the rendered game image.
        internal void ObserveInput(IntPtr target, uint message, IntPtr lParam, Func<int, int, bool>? gameArea)
        {
            if (!visible || !borderless || target == IntPtr.Zero) return;
            bool gameUsesMouse = gameArea != null;
            bool mouse = message >= WM_MOUSEMOVE && message <= 0x020E;
            bool panelKey = message >= 0x0100 && message <= 0x0109 && target != owner;
            if (!mouse && !panelKey) return;
            if (target != owner && target != hwnd && target != volumeWindow && target != statePopupHwnd &&
                target != linkPopup && target != settingsWindow) return;

            if (message == WM_MOUSEMOVE)
            {
                // Windows also sends mouse moves when showing or hiding the
                // window under a stationary pointer. Don't reopen on those.
                if (!GetCursorPos(out POINT pointer) || (lastPointer.x == pointer.x && lastPointer.y == pointer.y)) return;
                lastPointer = pointer;
                // Aiming or drawing over the game image must neither reveal the
                // toolbar nor extend its timeout after leaving it. Motion over the
                // margins around the image, or along the docking edge, reveals it.
                if (gameUsesMouse && target == owner)
                {
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    if (!GetClientRect(owner, out RECT client)) return;
                    if (x != (dockRight ? client.right - 1 : client.left) && gameArea!(x, y)) return;
                }
                if (gameUsesMouse && !expanded && target != owner) return;
                SetExpanded(true);
            }
            else if (gameUsesMouse && target == owner) return;
            lastInputTime = Environment.TickCount64;
        }

        private IntPtr WindowProc(IntPtr handle, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (Window.ModalInputBlocked && (message == WM_MOUSEACTIVATE ||
                (message >= 0x0100 && message <= 0x0109) ||
                (message >= 0x0200 && message <= 0x020E)))
                return message == WM_MOUSEACTIVATE ? (IntPtr)3 : IntPtr.Zero;

            switch (message)
            {
                case WM_MOUSEACTIVATE:
                    return (IntPtr)3; // MA_NOACTIVATE: preserve game keyboard focus.

                case WM_MOUSEMOVE:
                    if (!borderless && !expanded && autoHide && visible)
                    {
                        SetExpanded(true);
                    }

                    int mouseX = (short)(lParam.ToInt64() & 0xFFFF);
                    int mouseY = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
                    UpdateHover(mouseX, mouseY);
                    RelayNativeTooltipMouse(message, wParam, lParam);
                    return IntPtr.Zero;

                case 0x020A: // WM_MOUSEWHEEL
                    if (IsCursorOverVolume()) AdjustVolumeWheel(wParam);
                    return IntPtr.Zero;

                case WM_LBUTTONUP:
                    int x = (short)(lParam.ToInt64() & 0xFFFF);
                    int y = (short)((lParam.ToInt64() >> 16) & 0xFFFF);

                    if (!expanded)
                    {
                        Open();
                        return IntPtr.Zero;
                    }

                    // The title is the lock: click it to toggle auto-collapse.
                    if (!borderless && IsTitleHit(x, y))
                    {
                        Locked = !Locked;
                        displayedLocked = Locked;
                        outsideTicks = 0;
                        InvalidateTitle();
                        return IntPtr.Zero;
                    }

                    int clicked = HitButton(x, y);

                    if (clicked >= 0)
                    {
                        HideTooltip();
                        try
                        {
                            displayedButtons[clicked].Callback?.Invoke();
                        }
                        catch (Exception ex)
                        {
                            System.Console.Error.WriteLine("[SidePanel] Button '" + displayedButtons[clicked].Name + "' failed: " + ex);
                        }
                    }

                    RelayNativeTooltipMouse(message, wParam, lParam);
                    return IntPtr.Zero;

                case WM_TIMER:
                    SyncPlatformRequests();
                    TimerTick();
                    return IntPtr.Zero;

                case WM_PAINT:
                    Paint();
                    return IntPtr.Zero;

                case WM_ERASEBKGND:
                    return (IntPtr)1;

                case WM_DESTROY:
                    return IntPtr.Zero;
            }

            return DefWindowProc(handle, message, wParam, lParam);
        }

        private void UpdateHover(int x, int y)
        {
            int next = expanded ? HitButton(x, y) : -1;

            volumePosition = displayedButtons.FindIndex(button => button.Name == "Volume");
            if (next == volumePosition || volumeDragging)
            {
                volumeOutsideTicks = 0;
                SyncVolumePopup();
            }
            // Do not close the popup in WM_MOUSEMOVE: the cursor may cross a
            // one-pixel gap between the toolbar and the independent popup HWND.
            // TimerTick closes it after checking both hover targets.
            if (next == hovered)
            {
                return;
            }

            int previous = hovered;
            hovered = next;

            // Only these two rows change appearance. The remaining icons and
            // the title don't need to be repainted on every hover transition.
            if (previous >= 0)
            {
                RECT oldBounds = displayedButtons[previous].Bounds;
                InvalidateRect(hwnd, ref oldBounds, false);
            }
            if (next >= 0)
            {
                RECT newBounds = displayedButtons[next].Bounds;
                InvalidateRect(hwnd, ref newBounds, false);
            }

            // WM_PAINT is low priority. The animated UI can keep the shared
            // message queue busy, making queued hover highlights feel delayed.
            // Paint the two changed rows now; Paint() copies cached bitmaps.
            RedrawWindow(hwnd, IntPtr.Zero, IntPtr.Zero, RDW_UPDATENOW);
        }

        private void InvalidateTitle()
        {
            paintCacheDirty = true;
            RECT header = new RECT { left = 0, top = 0, right = expandedWidth, bottom = IconOnlyTop };
            InvalidateRect(hwnd, ref header, false);
        }

        private bool IsTitleHit(int x, int y)
        {
            if (y < 0 || y >= IconOnlyTop) return false;

            string title = FullCaption ? Title ?? string.Empty : ShortTitle ?? string.Empty;
            if (title.Length == 0) return false;

            IntPtr dc = GetDC(hwnd);
            if (dc == IntPtr.Zero) return false;

            IntPtr previousFont = SelectObject(dc, titleFont);
            RECT measured = new RECT();
            int height = DrawText(dc, title, -1, ref measured, DT_SINGLELINE | DT_CALCRECT);
            SelectObject(dc, previousFont);
            ReleaseDC(hwnd, dc);

            if (height <= 0) return false;

            int width = Math.Min(expandedWidth - 8, measured.right - measured.left + 8);
            int left = (expandedWidth - width) / 2;
            return x >= left && x < left + width;
        }

        private void TimerTick()
        {
            if (hwnd == IntPtr.Zero || !visible)
            {
                return;
            }

            if (IsIconic(owner))
            {
                Dock();
                return;
            }

            // Locked is a public field; update its window state on the UI thread.
            if (borderless && !expanded) return;
            if (Pinned && !expanded)
            {
                SetExpanded(true);
            }

            if (displayedLocked != Pinned)
            {
                displayedLocked = Pinned;
                InvalidateTitle();
            }

            // Locked and FullCaption are public fields; the GS UI thread observes them.
            // Rebuild geometry and native tooltip regions when the display mode changes.
            if (displayedFullCaption != FullCaption)
            {
                displayedFullCaption = FullCaption;
                Dock(true);
            }
            else if (expanded && !string.Equals(measuredTitle, FullCaption ? Title ?? string.Empty : ShortTitle ?? string.Empty, StringComparison.Ordinal))
            {
                Dock(true);
            }

            UpdateLinkPopup();
            bool inside = linkVisible || stateDialogOpen || IsPointerInsideToolbar() ||
                (volumeVisible && (volumeDragging || IsCursorOverVolume()));
            // If capture is lost or the mouse button is no longer held, stop a
            // stranded drag. The popup must never remain pinned on the screen.
            if (volumeDragging && (GetAsyncKeyState(0x01) & 0x8000) == 0)
            {
                volumeDragging = false;
                if (GetCapture() == volumeWindow) ReleaseCapture();
                Settings.SetValue("volume", GameConsole.Audio.Volume.ToString(), volumeConsole);
            }
            if (volumeVisible && !volumeDragging)
            {
                if (IsCursorOverVolume()) volumeOutsideTicks = 0;
                else if (++volumeOutsideTicks >= 4) HideVolumePopup();
            }

            // A state popup is a dropdown, even if the toolbar is locked open:
            // leaving both surfaces closes it after a short hover grace period.
            if (statePanelOpen && !stateDialogOpen)
            {
                if (inside) stateOutsideTicks = 0;
                else if (++stateOutsideTicks >= 2) CloseStatePopup();
            }

            if (borderless)
            {
                // Merely hovering does not keep the overlay open. Give active
                // edits, drags and modal dialogs time to finish.
                long now = Environment.TickCount64;
                if (keepExpanded || shortcutOpen || stateDialogOpen || volumeDragging || linkEditing != 0 ||
                    Window.ModalInputBlocked || (inside && (GetAsyncKeyState(0x01) & 0x8000) != 0))
                    lastInputTime = now;
                else if (now - lastInputTime >= BorderlessIdleMs)
                    SetExpanded(false);
                if (!inside && expanded)
                {
                    HideTooltip();
                    UpdateHover(-1, -1);
                }
                return;
            }

            if (inside || keepExpanded || shortcutOpen || Pinned)
            {
                outsideTicks = 0;

                if (inside && autoHide && !expanded)
                {
                    SetExpanded(true);
                }

                return;
            }

            HideTooltip();
            UpdateHover(-1, -1);

            if (autoHide && expanded && ++outsideTicks >= CollapseDelayTicks)
            {
                SetExpanded(false);
            }
        }

        private bool IsPointerInsideToolbar()
        {
            if (!GetCursorPos(out POINT cursor))
            {
                return false;
            }

            if (GetWindowRect(hwnd, out RECT panelRect) && Contains(panelRect, cursor))
            {
                return true;
            }

            if (volumeVisible && volumeWindow != IntPtr.Zero && IsWindowVisible(volumeWindow) &&
                GetWindowRect(volumeWindow, out RECT volumeRect) && Contains(volumeRect, cursor))
                return true;
            if (statePanelOpen && statePopupHwnd != IntPtr.Zero && IsWindowVisible(statePopupHwnd) &&
                GetWindowRect(statePopupHwnd, out RECT stateRect) && Contains(stateRect, cursor))
                return true;

            // Native tooltips are informational, not part of the panel's hover area.
            return false;
        }

        private static bool Contains(RECT rect, POINT cursor)
        {
            return cursor.x >= rect.left && cursor.x < rect.right && cursor.y >= rect.top && cursor.y < rect.bottom;
        }
    }
}
