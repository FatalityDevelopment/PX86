using PX86;
using System;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    public enum KeyboardInputMode { Controller, UsbKeyboard }
    /// <summary>
    /// Keyboard-backed DualShock state. Defaults live in KeyboardPadBindings.cs.
    ///
    /// PS2 pad button bits are active-low:
    /// bit = 1 means released
    /// bit = 0 means pressed
    ///
    /// Your window/input layer should call:
    ///     KeyboardPad.SetKey("A", true);  // key down
    ///     KeyboardPad.SetKey("A", false); // key up
    ///
    /// The string key names are intentionally generic so this works with WinForms,
    /// WPF, SDL, OpenTK, Silk.NET, Raylib, etc. Map your framework's key enum
    /// to these names once at the UI boundary.
    /// </summary>
    public static partial class KeyboardPad
    {
        private static readonly object Sync = new();

        private static readonly HashSet<string> Down = new(StringComparer.OrdinalIgnoreCase);

        private static Dictionary<PadControl, string> bindings = KeyboardPadBindings.CreateDefaults();
        private static ulong analogToggleSequence;
        internal static UsbKeyboard UsbKeyboard { get; } = new();
        private static KeyboardInputMode inputMode;
        private static readonly HashSet<string> physicalKeys = new(StringComparer.OrdinalIgnoreCase);
        private static readonly HashSet<string> suppressedKeys = new(StringComparer.OrdinalIgnoreCase);

        public static KeyboardInputMode InputMode { get { lock (Sync) return inputMode; } }

        public static void SetInputMode(KeyboardInputMode mode)
        {
            if (mode is not (KeyboardInputMode.Controller or KeyboardInputMode.UsbKeyboard)) return;
            lock (Sync) SetInputModeLocked(mode);
        }

        private static void SetInputModeLocked(KeyboardInputMode mode)
        {
            if (mode == inputMode) return;
            Down.Clear();
            UsbKeyboard.ReleaseAll();
            suppressedKeys.UnionWith(physicalKeys);
            inputMode = mode;
            ConsoleOutput.PrintLine(ConsoleColor.Cyan, mode == KeyboardInputMode.UsbKeyboard
                ? "[INPUT] USB Keyboard" : "[INPUT] Controller");
        }

        // True means the input belongs to USB or the mode-switch chord, so the
        // window must not execute its emulator/debug shortcuts for this key.
        public static bool RouteHostKey(string key, bool pressed)
        {
            lock (Sync)
            {
                bool first = pressed ? physicalKeys.Add(key) : physicalKeys.Remove(key);
                if (pressed && key.Equals("F12", StringComparison.OrdinalIgnoreCase) &&
                    (physicalKeys.Contains("LeftControl") || physicalKeys.Contains("RightControl")))
                {
                    if (first) SetInputModeLocked(inputMode == KeyboardInputMode.Controller
                        ? KeyboardInputMode.UsbKeyboard : KeyboardInputMode.Controller);
                    return true;
                }
                if (suppressedKeys.Contains(key))
                {
                    if (!pressed) suppressedKeys.Remove(key);
                    return true;
                }
                SetKeyLocked(key, pressed);
                return inputMode == KeyboardInputMode.UsbKeyboard;
            }
        }

        public static ulong AnalogToggleSequence { get { lock (Sync) return analogToggleSequence; } }

        public static IReadOnlyDictionary<PadControl, string> GetBindings()
        {
            lock (Sync)
                return new System.Collections.ObjectModel.ReadOnlyDictionary<PadControl, string>(new Dictionary<PadControl, string>(bindings));
        }

        public static void ResetBindings()
        {
            lock (Sync) bindings = KeyboardPadBindings.CreateDefaults();
        }

        // Replaces this control's binding, including stick directions and Analog.
        // Pass null/empty to unbind the control.
        public static void Bind(PadControl control, string? key)
        {
            if (!Enum.IsDefined(control)) return;
            lock (Sync)
            {
                if (string.IsNullOrWhiteSpace(key)) bindings.Remove(control);
                else bindings[control] = key.Trim();
            }
        }

        public static void SetKey(string key, bool pressed)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            lock (Sync)
                SetKeyLocked(key.Trim(), pressed);
        }

        private static void SetKeyLocked(string key, bool pressed)
        {
            if (inputMode == KeyboardInputMode.UsbKeyboard)
            {
                UsbKeyboard.SetKey(key, pressed);
                return;
            }
            if (!pressed) { Down.Remove(key); return; }
            if (Down.Add(key) && bindings.TryGetValue(PadControl.AnalogButton, out string? analogKey) &&
                string.Equals(key, analogKey, StringComparison.OrdinalIgnoreCase))
                analogToggleSequence++;
        }

        public static void BindButton(string key, PadButton button)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            lock (Sync)
                foreach (PadButton single in Enum.GetValues<PadButton>())
                    if ((button & single) != 0) bindings[(PadControl)single] = key.Trim();
        }

        public static void UnbindKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            lock (Sync)
                foreach (PadControl control in new List<PadControl>(bindings.Keys))
                    if (string.Equals(bindings[control], key.Trim(), StringComparison.OrdinalIgnoreCase))
                        bindings.Remove(control);
        }

        public static void ClearPressed()
        {
            lock (Sync)
            {
                Down.Clear();
                physicalKeys.Clear();
                suppressedKeys.Clear();
                UsbKeyboard.ReleaseAll();
            }
        }

        // Resolve a host key name to the PS2 control it drives, for diagnostics.
        // Returns the digital button name, the analog axis name, or null if the
        // key isn't bound to anything.
        public static string DescribeBinding(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return null;

            lock (Sync)
            {
                var names = new List<string>();
                foreach (var pair in bindings)
                    if (string.Equals(pair.Value, key.Trim(), StringComparison.OrdinalIgnoreCase))
                        names.Add(pair.Key.ToString());
                return names.Count == 0 ? null : string.Join(", ", names);
            }
        }

        public static PadSnapshot GetSnapshot()
        {
            lock (Sync)
            {

                uint pressed = 0;
                foreach (var pair in bindings)
                    if (Down.Contains(pair.Value)) pressed |= (uint)pair.Key;

                byte leftX = Axis(pressed, PadControl.LeftStickLeft, PadControl.LeftStickRight);
                byte leftY = Axis(pressed, PadControl.LeftStickUp, PadControl.LeftStickDown);
                byte rightX = Axis(pressed, PadControl.RightStickLeft, PadControl.RightStickRight);
                byte rightY = Axis(pressed, PadControl.RightStickUp, PadControl.RightStickDown);

                return new PadSnapshot(unchecked((ushort)~pressed), leftX, leftY, rightX, rightY,
                    analogToggleSequence);
            }
        }



        // Opposite directions cancel; releasing either key restores the held direction.
        // Full deflection is 127 either side of center (0x01 / 0xFF). 0x00 would be -128:
        // up-left then reads (-128,-128), whose squared length 32768 overflows a signed
        // 16-bit magnitude -- SOCOM dropped A+W's diagonal and wedged its input on it.
        private static byte Axis(uint pressed, PadControl negative, PadControl positive)
        {
            bool low = (pressed & (uint)negative) != 0;
            bool high = (pressed & (uint)positive) != 0;
            return low == high ? (byte)0x80 : low ? (byte)0x01 : (byte)0xFF;
        }

    }
}
