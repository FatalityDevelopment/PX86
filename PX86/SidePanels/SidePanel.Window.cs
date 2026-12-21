using System;
using System.Threading;

namespace PX86
{
    public partial class SidePanel
    {
        private bool shapedSquareLeft;
        private bool borderless;
        private bool Pinned => !borderless && Locked;
        private const int CollapsedWidth = 8;
        private const int IconOnlyExpandedWidth = 48;
        private const int MinimumCaptionWidth = 112;
        private const int TitleHorizontalPadding = 24;
        private const int ShortTitleHorizontalPadding = 14;
        private const int ButtonHorizontalPadding = 8;
        private const int ButtonTextGap = 8;
        private const int CaptionRightPadding = 12;
        private int expandedWidth = IconOnlyExpandedWidth;
        private int dockedX = int.MinValue;
        private int dockedY = int.MinValue;
        private int dockedWidth = -1;
        private int dockedHeight = -1;
        private bool displayedFullCaption;
        private string measuredTitle = string.Empty;
        private IntPtr captionFont;
        private const int CaptionIconTop = 26;
        // Both modes reserve a title row above the buttons.
        private const int IconOnlyTop = 26;
        private const int IconPitch = 42;
        private const int IconSize = 32;
        private const int FooterInset = 12;
        private const int BottomCornerClearance = 9;
        private const int CornerRadius = 8;
        private const int CollapseDelayTicks = 3;
        private const uint TimerInterval = 100;
        private static int windowClassSerial;

        // Called by the GS host exclusively on its existing Win32 UI thread.
        internal void Attach(IntPtr parentWindow, Action hostNotifier, bool borderless)
        {
            if (hwnd != IntPtr.Zero)
            {
                Detach();
            }

            if (parentWindow == IntPtr.Zero)
            {
                return;
            }

            this.borderless = borderless;
            lock (stateLock)
            {
                ThrowIfDisposed();
                owner = parentWindow;
                notifyHost = hostNotifier;
            }

            WNDCLASS windowClass = new WNDCLASS();
            windowClass.lpfnWndProc = windowProc;
            windowClass.hInstance = GetModuleHandle(null);
            windowClass.lpszClassName = "PX86SidePanel_" + Interlocked.Increment(ref windowClassSerial);
            windowClass.hCursor = LoadCursor(IntPtr.Zero, (IntPtr)32512);

            if (RegisterClass(ref windowClass) == 0)
            {
                throw new InvalidOperationException("Could not register the side-panel window class.");
            }

            backgroundBrush = CreateSolidBrush(ColorBackground);
            hoverBrush = CreateSolidBrush(ColorHighlight);
            underlineBrush = CreateSolidBrush(ColorMuted);
            glyphFont = CreateFont(-29, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe MDL2 Assets");
            titleFont = CreateFont(-10, 0, 0, 0, 600, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");
            captionFont = CreateFont(-12, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 0, 0, "Segoe UI");

            GdiplusStartupInput gdiplusInput = new GdiplusStartupInput { GdiplusVersion = 1 };
            GdiplusStartup(out gdiplusToken, ref gdiplusInput, IntPtr.Zero);

            hwnd = CreateWindowEx(WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE, windowClass.lpszClassName, "SidePanel", WS_POPUP, 0, 0, CollapsedWidth, 100, owner, IntPtr.Zero, windowClass.hInstance, IntPtr.Zero);

            if (hwnd == IntPtr.Zero)
            {
                throw new InvalidOperationException("Could not create the side-panel window.");
            }

            // Use the standard Windows tooltip control, only in icon-only mode.
            CreateNativeTooltip(windowClass.hInstance);
            CreateStatePopupWindow(windowClass.hInstance);
            CreateVolumePopup(windowClass.hInstance);
            if (buttons.Exists(button => button.Name == "GameLink"))
                CreateLinkPopup(windowClass.hInstance);
            CreateSettingsOverlay(windowClass.hInstance);
            Settings.SidePanelSettingsUpdated += ApplySystemSettings;
            ApplySystemSettings();
            displayedFullCaption = FullCaption;
            SetTimer(hwnd, (UIntPtr)1, TimerInterval, IntPtr.Zero);
            Sync();
        }

        internal void SetBorderless(bool enabled)
        {
            if (borderless == enabled) return;
            borderless = enabled;
            GetCursorPos(out lastPointer);
            SetExpanded(false);
            Sync();
        }

        // Snapshot model changes only on the UI thread. Do not do this from a draw or EE thread.
        internal void Sync()
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            bool nextVisible;
            bool nextAutoHide;
            bool nextPopupOpen;
            bool nextStatePanel;
            int expansion;

            lock (stateLock)
            {
                nextVisible = requestedVisible;
                nextAutoHide = requestedAutoHide;
                nextPopupOpen = requestedPopupOpen;
                nextStatePanel = requestedStatePanel;
                expansion = requestedExpansion;
                requestedExpansion = 0;
                SnapshotButtons();
            }

            bool wasPopupOpen = keepExpanded;
            if (borderless && visible != nextVisible)
            {
                GetCursorPos(out lastPointer);
                SetExpanded(false);
            }
            visible = nextVisible;
            autoHide = nextAutoHide;
            keepExpanded = nextPopupOpen;
            statePanelOpen = visible && nextStatePanel;

            // Locking the panel keeps it expanded even when auto-hide is enabled.
            // Visibility is independent: Hide() still removes the entire panel.
            if (Pinned || (!borderless && !autoHide))
            {
                SetExpanded(true);
            }
            else if (expansion > 0)
            {
                SetExpanded(true);
            }
            else if (expansion < 0)
            {
                SetExpanded(false);
            }
            else if (keepExpanded && !wasPopupOpen)
            {
                SetExpanded(true);
            }

            if (statePanelOpen) SetExpanded(true);

            Dock(true);
            SyncStatePopup();
            SyncSettingsOverlay();
        }

        // Dock to the GS *client* rectangle, not the DWM window frame/title bar.
        internal void Dock(bool refreshContent = false)
        {
            if (hwnd == IntPtr.Zero)
            {
                return;
            }

            // In full screen the idle toolbar has no strip or hit target.
            // The independent settings dialog must survive its timeout.
            bool idle = borderless && !expanded;
            POINT origin = default;
            if (!visible || idle || owner == IntPtr.Zero || IsIconic(owner) ||
                !GetClientRect(owner, out RECT client) || !ClientToScreen(owner, ref origin))
            {
                if (IsWindowVisible(hwnd)) ShowWindow(hwnd, SW_HIDE);
                HideVolumePopup();
                if (idle && linkVisible) HideLinkPopup();
                else if (linkPopup != IntPtr.Zero) ShowWindow(linkPopup, SW_HIDE);
                HideStatePopupWindow();
                if (idle && visible) DockSettingsOverlay();
                else HideSettingsOverlay();
                ClearNativeTooltips();
                return;
            }

            // Measure the title used by the active display mode. In full-caption
            // mode the width also accounts for the longest button caption.
            if (expanded)
            {
                MeasureContentWidth();
            }

            int width = expanded ? expandedWidth : CollapsedWidth;
            int height = Math.Max(1, client.bottom - client.top - BottomCornerClearance);
            int x = dockRight ? origin.x + client.right - client.left : origin.x - width;
            if (borderless) x += dockRight ? -width : width;
            int y = origin.y;
            bool resized = width != dockedWidth || height != dockedHeight;
            bool moved = x != dockedX || y != dockedY;

            if (moved || resized)
            {
                SetWindowPos(hwnd, IntPtr.Zero, x, y, width, height, SWP_NOZORDER | SWP_NOACTIVATE);
                dockedX = x;
                dockedY = y;
                dockedWidth = width;
                dockedHeight = height;
            }

            if (resized || refreshContent)
            {
                paintCacheDirty = true;
                UpdateRoundedCorners(width, height);
                LayoutButtons(height);
                RefreshNativeTooltips();
                InvalidateRect(hwnd, IntPtr.Zero, false);
            }

            if (!IsWindowVisible(hwnd)) ShowWindow(hwnd, SW_SHOWNOACTIVATE);
            DockStatePopup();
            SyncVolumePopup();
            DockLinkPopup();
            DockSettingsOverlay();
        }

        // Measure with the exact GDI fonts used by Paint(). Never guess width
        // from character count: proportional text such as "GameCube Panel" and
        // "Network Configuration" must fit without truncation.
        private void MeasureContentWidth()
        {
            int width = FullCaption ? MinimumCaptionWidth : IconOnlyExpandedWidth;
            IntPtr dc = GetDC(hwnd);

            if (dc == IntPtr.Zero)
            {
                return;
            }

            IntPtr originalFont = SelectObject(dc, titleFont);
            string title = FullCaption ? Title ?? string.Empty : ShortTitle ?? string.Empty;
            RECT titleRect = new RECT();

            if (title.Length > 0 && DrawText(dc, title, -1, ref titleRect, DT_SINGLELINE | DT_CALCRECT) > 0)
            {
                int padding = FullCaption ? TitleHorizontalPadding : ShortTitleHorizontalPadding;
                width = Math.Max(width, titleRect.right - titleRect.left + padding);
            }

            if (FullCaption)
            {
                SelectObject(dc, captionFont);

                foreach (PanelButton button in displayedButtons)
                {
                    string caption = button.Caption ?? string.Empty;

                    if (caption.Length == 0)
                    {
                        continue;
                    }

                    RECT captionRect = new RECT();

                    if (DrawText(dc, caption, -1, ref captionRect, DT_SINGLELINE | DT_CALCRECT) > 0)
                    {
                        int buttonWidth = ButtonHorizontalPadding + IconSize + ButtonTextGap + captionRect.right - captionRect.left + CaptionRightPadding;
                        width = Math.Max(width, buttonWidth);
                    }
                }
            }

            SelectObject(dc, originalFont);
            ReleaseDC(hwnd, dc);

            expandedWidth = width;
            measuredTitle = title;
        }

        private void SetExpanded(bool value)
        {
            if (expanded == value)
            {
                return;
            }

            expanded = value;
            if (!value) shortcutOpen = false;
            if (borderless)
            {
                if (value) lastInputTime = Environment.TickCount64;
                else GetCursorPos(out lastPointer);
            }
            outsideTicks = 0;
            hovered = -1;
            HideTooltip();
            if (!value && statePanelOpen) CloseStatePopup();
            Dock(true);
        }

        // Round the outer corners, and keep the edge against the host square.
        private void UpdateRoundedCorners(int width, int height)
        {
            bool squareLeft = dockRight != borderless;
            if (width == shapedWidth && height == shapedHeight && squareLeft == shapedSquareLeft)
            {
                return;
            }

            IntPtr region = CreateRoundRectRgn(0, 0, width + 1, height + 1, CornerRadius * 2, CornerRadius * 2);

            if (region == IntPtr.Zero)
            {
                return;
            }

            IntPtr squareEdge = squareLeft ? CreateRectRgn(0, 0, CornerRadius, height) : CreateRectRgn(width - CornerRadius, 0, width, height);

            if (squareEdge == IntPtr.Zero)
            {
                DeleteObject(region);
                return;
            }

            int combined = CombineRgn(region, region, squareEdge, RGN_OR);
            DeleteObject(squareEdge);

            if (combined == 0 || SetWindowRgn(hwnd, region, true) == 0)
            {
                DeleteObject(region);
                return;
            }

            // Windows owns the region after SetWindowRgn succeeds.
            shapedWidth = width;
            shapedHeight = height;
            shapedSquareLeft = squareLeft;
        }

        // Called on the GS UI thread when the host is closing or replaces the panel.
        internal void Detach()
        {
            Settings.SidePanelSettingsUpdated -= ApplySystemSettings;
            lock (stateLock)
            {
                notifyHost = null;
            }

            if (hwnd != IntPtr.Zero)
            {
                KillTimer(hwnd, (UIntPtr)1);
            }

            DestroyNativeTooltip();
            DestroyStatePopupWindow();
            DestroyVolumePopup();
            DestroyLinkPopup();
            DestroySettingsOverlay();

            if (hwnd != IntPtr.Zero)
            {
                DestroyWindow(hwnd);
                hwnd = IntPtr.Zero;
            }

            foreach (PanelButton button in displayedButtons)
            {
                ReleaseImage(button);
            }

            displayedButtons.Clear();
            ReleasePaintBuffer();
            ReleaseGdiResources();
            owner = IntPtr.Zero;
            visible = false;
            statePanelOpen = false;
            expanded = false;
            shapedWidth = -1;
            shapedHeight = -1;
            dockedX = int.MinValue;
            dockedY = int.MinValue;
            dockedWidth = -1;
            dockedHeight = -1;
        }

        private void ReleaseGdiResources()
        {
            if (glyphFont != IntPtr.Zero) DeleteObject(glyphFont);
            if (titleFont != IntPtr.Zero) DeleteObject(titleFont);
            if (captionFont != IntPtr.Zero) DeleteObject(captionFont);
            if (backgroundBrush != IntPtr.Zero) DeleteObject(backgroundBrush);
            if (hoverBrush != IntPtr.Zero) DeleteObject(hoverBrush);
            if (underlineBrush != IntPtr.Zero) DeleteObject(underlineBrush);

            glyphFont = IntPtr.Zero;
            titleFont = IntPtr.Zero;
            captionFont = IntPtr.Zero;
            backgroundBrush = IntPtr.Zero;
            hoverBrush = IntPtr.Zero;
            underlineBrush = IntPtr.Zero;

            if (gdiplusToken != IntPtr.Zero)
            {
                GdiplusShutdown(gdiplusToken);
                gdiplusToken = IntPtr.Zero;
            }
        }
    }
}
