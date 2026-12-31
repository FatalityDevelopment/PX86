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
    }
}
