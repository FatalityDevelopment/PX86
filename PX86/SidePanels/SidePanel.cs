using System;
using System.Collections.Generic;

namespace PX86
{
    /// <summary>
    /// Independent Win32 toolbar hosted on an existing UI thread. All public methods
    /// can be called from the emulator thread; only Attach/Sync/Dock/Detach touch HWNDs.
    /// </summary>
    public partial class SidePanel
    {
        // The full title appears in full-caption mode; the short title appears in icon-only mode.
        public string Title;
        public string ShortTitle;

        // Lock the panel open without displaying an on-panel pin.
        // The Win32 UI timer observes assignments made from the emulator thread.
        public volatile bool Locked = false;

        // False: compact icons with native Windows tooltips. True: show title and captions.
        // The existing GS UI timer observes changes to this field without a setter.
        public volatile bool FullCaption = false;
        private volatile bool dockRight;

        // Public configuration and native window state must be kept separate.
        private readonly object stateLock = new();
        private readonly NativeWindowProc windowProc;
        private readonly List<PanelButton> buttons = new();
        private readonly List<PanelButton> displayedButtons = new();
        private Action notifyHost;
        private IntPtr owner;
        private IntPtr hwnd;
        private IntPtr tooltip;
        private IntPtr glyphFont;
        private IntPtr titleFont;
        private IntPtr backgroundBrush;
        private IntPtr hoverBrush;
        private IntPtr underlineBrush;
        private IntPtr gdiplusToken;

        private bool requestedVisible;
        private bool requestedAutoHide = true;
        private bool requestedPopupOpen;
        private bool requestedStatePanel;
        private int requestedExpansion;
        private bool visible;
        private bool autoHide = true;
        private bool keepExpanded;
        private bool statePanelOpen;
        private bool expanded;
        private bool disposed;
        private int hovered = -1;
        private int outsideTicks;
        private bool displayedLocked;
        private int shapedWidth = -1;
        private int shapedHeight = -1;
        private int buttonSequence;
        private string paintedTitle = string.Empty;

        public SidePanel() : this("Side Panel", "Panel")
        {
        }

        public SidePanel(string fullTitle, string shortTitle)
        {
            if (string.IsNullOrWhiteSpace(fullTitle))
            {
                throw new ArgumentException("A full panel title is required.", nameof(fullTitle));
            }

            if (string.IsNullOrWhiteSpace(shortTitle))
            {
                throw new ArgumentException("A short panel title is required.", nameof(shortTitle));
            }

            Title = fullTitle;
            ShortTitle = shortTitle;
            windowProc = WindowProc;
        }

        // Visibility and collapse are independent states.
        public void Show()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedVisible = true;
            }

            SignalHost();
        }

        public void Hide()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedVisible = false;
            }

            SignalHost();
        }

        public void Open()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedExpansion = 1;
            }

            SignalHost();
        }

        public void Collapse()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedExpansion = -1;
            }

            SignalHost();
        }

        // Settings are read only on initialization or when the user presses
        // Apply. The Win32 toolbar then observes the new values in Sync().
        internal void ApplySystemSettings()
        {
            string?[] values = Settings.GetValues(["sidepanel_size", "sidepanel_position", "sidepanel_auto_hide"]);
            FullCaption = string.Equals(values[0], "Full", StringComparison.OrdinalIgnoreCase);
            dockRight = string.Equals(values[1], "Right", StringComparison.OrdinalIgnoreCase);
            SetAutoHide(values[2] != "0");
        }

        public void SetAutoHide(bool enabled)
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedAutoHide = enabled;
            }

            SignalHost();
        }

        // Keep the panel open while an icon's own menu or dialog is active.
        public void SetPopupOpen(bool open)
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedPopupOpen = open;
            }

            SignalHost();
        }

        // The state selector belongs to this toolbar, not to UserInterface.
        // Its popup is a separate native window owned by the GS host HWND.
        public void ShowStatePanel()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedStatePanel = true;
                requestedExpansion = 1;
            }

            SignalHost();
        }

        public void HideStatePanel()
        {
            lock (stateLock)
            {
                ThrowIfDisposed();
                requestedStatePanel = false;
            }

            SignalHost();
        }

        private void ThrowIfDisposed()
        {
            if (disposed)
            {
                throw new ObjectDisposedException(nameof(SidePanel));
            }
        }

        internal void SignalHost()
        {
            Action notifier;

            lock (stateLock)
            {
                notifier = notifyHost;
            }

            notifier?.Invoke();
        }
    }
}
