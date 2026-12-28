using System;
using System.Collections.Generic;
using System.IO;

namespace PX86
{
    public partial class SidePanel
    {
        public enum Alignment
        {
            Top,
            Center,
            Tools, // Centered between the middle and the bottom group.
            Bottom
        }

        // One logical button may have several visual/action states. The emulator
        // chooses the active state; clicking does not implicitly advance it.
        public struct ButtonState
        {
            public object Icon;
            public string Caption;
            public Action? Callback;

            public ButtonState(object icon, string caption, Action? callback = null)
            {
                Icon = icon;
                Caption = caption;
                Callback = callback;
            }
        }

        // Icon accepts a Segoe MDL2 glyph, an embedded image resource path,
        // a normal image-file path, or an HICON IntPtr.
        private sealed class PanelButton
        {
            public string Name;
            public object Icon;
            public string Caption;
            public int Position;
            public Alignment Alignment;
            public Action? Callback;
            public ButtonState[]? States;
            public int StateIndex;
            public int Order;
            public IntPtr NativeImage;
            public IntPtr NativeStream;
            public IntPtr NativeIcon;
            public RECT Bounds;
            public bool Disabled => States != null && Callback == null;

            public PanelButton Clone()
            {
                return (PanelButton)MemberwiseClone();
            }
        }

        public void AddButton(string name, object icon, string caption, int position, Alignment alignment, Action? callback)
        {
            ValidateButton(name, icon, position, alignment, callback);

            lock (stateLock)
            {
                ThrowIfDisposed();

                if (buttons.Exists(item => string.Equals(item.Name, name, StringComparison.Ordinal)))
                {
                    throw new ArgumentException("A button with this name already exists: " + name, nameof(name));
                }

                buttons.Add(new PanelButton { Name = name, Icon = icon, Caption = caption ?? string.Empty, Position = position, Alignment = alignment, Callback = callback, Order = buttonSequence++ });
            }

            SignalHost();
        }

        public bool AddStateButton(string name, ButtonState[] states, int initialState, int position, Alignment alignment)
        {
            if (string.IsNullOrWhiteSpace(name) || states == null || states.Length == 0 || initialState < 0 || initialState >= states.Length || position < 0 || !Enum.IsDefined(typeof(Alignment), alignment)) return false;

            foreach (ButtonState state in states)
            {
                if (state.Icon is not IntPtr && state.Icon is not string) return false;
                if (state.Icon is string text && string.IsNullOrWhiteSpace(text)) return false;
            }

            lock (stateLock)
            {
                if (disposed || buttons.Exists(item => string.Equals(item.Name, name, StringComparison.Ordinal))) return false;

                ButtonState active = states[initialState];
                buttons.Add(new PanelButton { Name = name, Icon = active.Icon, Caption = active.Caption ?? string.Empty, Callback = active.Callback, Position = position, Alignment = alignment, States = (ButtonState[])states.Clone(), StateIndex = initialState, Order = buttonSequence++ });
            }

            SignalHost();
            return true;
        }

        public bool SetButtonState(string name, int stateIndex, string? caption = null)
        {
            lock (stateLock)
            {
                PanelButton? button = buttons.Find(item => string.Equals(item.Name, name, StringComparison.Ordinal));
                if (disposed || button == null || button.States == null || stateIndex < 0 || stateIndex >= button.States.Length) return false;
                ButtonState state = button.States[stateIndex];
                caption ??= state.Caption ?? string.Empty;
                if (button.StateIndex == stateIndex && button.Caption == caption) return true;

                button.StateIndex = stateIndex;
                button.Icon = state.Icon;
                button.Caption = caption;
                button.Callback = state.Callback;
            }

            SignalHost();
            return true;
        }

        public bool RemoveButton(string name)
        {
            bool removed;

            lock (stateLock)
            {
                ThrowIfDisposed();
                removed = buttons.RemoveAll(item => string.Equals(item.Name, name, StringComparison.Ordinal)) != 0;
            }

            if (removed)
            {
                SignalHost();
            }

            return removed;
        }

        // The name identifies the button and is intentionally never modified.
        public void EditButton(string name, object icon, string caption, int position, Alignment alignment, Action? callback)
        {
            ValidateButton(name, icon, position, alignment, callback);

            lock (stateLock)
            {
                ThrowIfDisposed();
                PanelButton button = buttons.Find(item => string.Equals(item.Name, name, StringComparison.Ordinal));

                if (button == null)
                {
                    throw new KeyNotFoundException("Side-panel button not found: " + name);
                }

                button.Icon = icon;
                button.Caption = caption ?? string.Empty;
                button.Position = position;
                button.Alignment = alignment;
                button.Callback = callback;
                button.States = null;
            }

            SignalHost();
        }

        private static void ValidateButton(string name, object icon, int position, Alignment alignment, Action? callback)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("Button name is required.", nameof(name));
            }

            if (position < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(position));
            }

            if (!Enum.IsDefined(typeof(Alignment), alignment))
            {
                throw new ArgumentOutOfRangeException(nameof(alignment));
            }

            if (icon is not string && icon is not IntPtr)
            {
                throw new ArgumentException("Icon must be a glyph string, image-file path, or HICON handle.", nameof(icon));
            }

            if (icon is string text && string.IsNullOrWhiteSpace(text))
            {
                throw new ArgumentException("Button icon cannot be empty.", nameof(icon));
            }

        }

        private void SnapshotButtons()
        {
            // Preserve already-decoded native icons when only captions, actions,
            // or another button's state changed. Decoding every PNG on each
            // model update introduces an avoidable stall on the UI thread.
            List<PanelButton> previous = new List<PanelButton>(displayedButtons);
            displayedButtons.Clear();

            foreach (PanelButton button in buttons)
            {
                PanelButton copy = button.Clone();
                copy.NativeImage = IntPtr.Zero;
                copy.NativeStream = IntPtr.Zero;
                copy.NativeIcon = IntPtr.Zero;

                PanelButton? old = previous.Find(item => string.Equals(item.Name, copy.Name, StringComparison.Ordinal));

                if (old != null && Equals(old.Icon, copy.Icon))
                {
                    copy.NativeImage = old.NativeImage;
                    copy.NativeStream = old.NativeStream;
                    copy.NativeIcon = old.NativeIcon;

                    // The new snapshot owns these handles from now on.
                    old.NativeImage = IntPtr.Zero;
                    old.NativeStream = IntPtr.Zero;
                    old.NativeIcon = IntPtr.Zero;
                }
                else
                {
                    LoadImage(copy);
                }

                displayedButtons.Add(copy);
            }

            foreach (PanelButton button in previous)
            {
                ReleaseImage(button);
            }

            // Alignment takes priority over index: Top / Center / Tools / Bottom.
            // Index sorting is independent within each group, insertion order breaks ties.
            displayedButtons.Sort((a, b) =>
            {
                int group = a.Alignment.CompareTo(b.Alignment);

                if (group != 0)
                {
                    return group;
                }

                int index = a.Position.CompareTo(b.Position);
                return index != 0 ? index : a.Order.CompareTo(b.Order);
            });

        }

        private void LayoutButtons(int panelHeight)
        {
            int topCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Top).Count;
            int centerCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Center).Count;
            int toolsCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Tools).Count;
            int bottomCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Bottom).Count;
            int topStart = FullCaption ? CaptionIconTop : IconOnlyTop;
            int available = panelHeight - FooterInset - topStart;
            // Keep the capture controls accessible in a 480-line window too.
            int pitch = Math.Clamp(available / Math.Max(1, displayedButtons.Count), 28, IconPitch);
            int rowHeight = Math.Min(IconSize, pitch);
            int topEnd = topStart + topCount * pitch;
            int bottomStart = Math.Max(topEnd, panelHeight - FooterInset - bottomCount * pitch);
            // The same space above, between and below the two groups in the middle.
            int gap = Math.Max(0, (bottomStart - topEnd - (centerCount + toolsCount) * pitch) / (toolsCount == 0 ? 2 : 3));
            int centerStart = topEnd + gap;
            int toolsStart = centerStart + centerCount * pitch + gap;
            int topIndex = 0;
            int centerIndex = 0;
            int toolsIndex = 0;
            int bottomIndex = 0;

            foreach (PanelButton button in displayedButtons)
            {
                int y = button.Alignment switch
                {
                    Alignment.Top => topStart + topIndex++ * pitch,
                    Alignment.Center => centerStart + centerIndex++ * pitch,
                    Alignment.Tools => toolsStart + toolsIndex++ * pitch,
                    _ => bottomStart + bottomIndex++ * pitch
                };

                if (button.Alignment is Alignment.Center or Alignment.Tools && y + rowHeight > bottomStart)
                {
                    y = panelHeight;
                }

                // Full-caption rows are wide and left-aligned. Icon-only buttons
                // remain 32px and are centered beneath the short title.
                if (FullCaption)
                {
                    button.Bounds = new RECT { left = ButtonHorizontalPadding, top = y, right = expandedWidth - ButtonHorizontalPadding, bottom = y + rowHeight };
                }
                else
                {
                    int left = (expandedWidth - IconSize) / 2;
                    button.Bounds = new RECT { left = left, top = y, right = left + IconSize, bottom = y + rowHeight };
                }
            }
        }

        private int HitButton(int x, int y)
        {
            for (int i = 0; i < displayedButtons.Count; i++)
            {
                RECT bounds = displayedButtons[i].Bounds;

                if (x >= bounds.left && x < bounds.right && y >= bounds.top && y < bounds.bottom)
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
