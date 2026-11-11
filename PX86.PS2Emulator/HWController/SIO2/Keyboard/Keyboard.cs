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
        private static readonly Dictionary<PadControl, string[]> bindingKeys = new();
        private static string[] leftPartialKeys = ["Shift"];
        private static string[] rightPartialKeys = ["Shift"];
        private static string[] usbHotkey = ["Ctrl", "F12"];
        private static int leftLevel = 100, rightLevel = 100;
        private static int leftPartialLevel = 50, rightPartialLevel = 50;
        private static bool analogKeyHeld, usbHotkeyHeld;

        static KeyboardPad()
        {
            foreach ((PadControl control, string key) in bindings)
                bindingKeys[control] = ParseBinding(key);
        }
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
            analogKeyHeld = false;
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
                bool hotkeyActive = MatchKeys(usbHotkey, physicalKeys);
                if (hotkeyActive && !usbHotkeyHeld)
                    SetInputModeLocked(inputMode == KeyboardInputMode.Controller
                        ? KeyboardInputMode.UsbKeyboard : KeyboardInputMode.Controller);
                usbHotkeyHeld = hotkeyActive;
                if (hotkeyActive) return true;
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
            lock (Sync)
            {
                bindings = KeyboardPadBindings.CreateDefaults();
                bindingKeys.Clear();
                foreach ((PadControl control, string key) in bindings)
                    bindingKeys[control] = ParseBinding(key);
                analogKeyHeld = false;
            }
        }

        // Replaces this control's binding, including stick directions and Analog.
        // Pass null/empty to unbind the control.
        public static void Bind(PadControl control, string? key)
        {
            if (!Enum.IsDefined(control)) return;
            lock (Sync)
            {
                if (string.IsNullOrWhiteSpace(key))
                {
                    bindings.Remove(control);
                    bindingKeys.Remove(control);
                }
                else
                {
                    bindings[control] = key.Trim();
                    bindingKeys[control] = ParseBinding(key);
                }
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
            if (pressed) Down.Add(key);
            else Down.Remove(key);
            bool held = bindingKeys.TryGetValue(PadControl.AnalogButton, out string[]? analogKeys) &&
                MatchKeys(analogKeys, Down);
            if (held && !analogKeyHeld) analogToggleSequence++;
            analogKeyHeld = held;
        }

        public static void BindButton(string key, PadButton button)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            lock (Sync)
                foreach (PadButton single in Enum.GetValues<PadButton>())
                    if ((button & single) != 0)
                    {
                        bindings[(PadControl)single] = key.Trim();
                        bindingKeys[(PadControl)single] = ParseBinding(key);
                    }
        }

        public static void UnbindKey(string key)
        {
            if (string.IsNullOrWhiteSpace(key))
                return;

            lock (Sync)
                foreach (PadControl control in new List<PadControl>(bindings.Keys))
                    if (string.Equals(bindings[control], key.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        bindings.Remove(control);
                        bindingKeys.Remove(control);
                    }
        }

        public static void ClearPressed()
        {
            lock (Sync)
            {
                Down.Clear();
                analogKeyHeld = false;
                usbHotkeyHeld = false;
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
                foreach ((PadControl control, string[] keys) in bindingKeys)
                    if (MatchKeys(keys, Down)) pressed |= (uint)control;

                int ll = MatchKeys(leftPartialKeys, Down) ? leftPartialLevel : leftLevel;
                int rl = MatchKeys(rightPartialKeys, Down) ? rightPartialLevel : rightLevel;
                byte leftX = Axis(pressed, PadControl.LeftStickLeft, PadControl.LeftStickRight, ll);
                byte leftY = Axis(pressed, PadControl.LeftStickUp, PadControl.LeftStickDown, ll);
                byte rightX = Axis(pressed, PadControl.RightStickLeft, PadControl.RightStickRight, rl);
                byte rightY = Axis(pressed, PadControl.RightStickUp, PadControl.RightStickDown, rl);

                return new PadSnapshot(unchecked((ushort)~pressed), leftX, leftY, rightX, rightY,
                    analogToggleSequence);
            }
        }



        // Opposite directions cancel; releasing either key restores the held direction.
        // Full deflection is 127 either side of center (0x01 / 0xFF). 0x00 would be -128:
        // up-left then reads (-128,-128), whose squared length 32768 overflows a signed
        // 16-bit magnitude -- the diagonal was dropped and input wedged on it.
        private static byte Axis(uint pressed, PadControl negative, PadControl positive, int percent)
        {
            bool low = (pressed & (uint)negative) != 0;
            bool high = (pressed & (uint)positive) != 0;
            int deflection = (127 * percent + 50) / 100;
            return (byte)(low == high ? 128 : low ? 128 - deflection : 128 + deflection);
        }

        // Parse settings once when they are applied, not for every SIO2 pad poll.
        private static string[] ParseBinding(string binding)
        {
            if (string.IsNullOrWhiteSpace(binding)) return [];
            string normalized = binding.Trim().Replace("Num+", "Add", StringComparison.OrdinalIgnoreCase);
            string[] parts = normalized.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            for (int i = 0; i < parts.Length; i++)
            {
                string key = parts[i];
                if (key.StartsWith("VK", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(key.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int vk))
                    parts[i] = KeyboardPadKeyNames.FromWindowsKey(vk, 0, false) ?? key;
                else if (key.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && key.Length == 4 && char.IsDigit(key[3]))
                    parts[i] = "NumPad" + key[3];
                else
                    parts[i] = key switch
                    {
                        "\\" => "Backslash", "/" => "Slash", "-" => "Minus", "=" => "Equals",
                        ";" => "Semicolon", "," => "Comma", "." => "Period", "'" => "Quote",
                        "[" => "LeftBracket", "]" => "RightBracket", "`" => "Backquote",
                        "Esc" => "Escape", "Num Enter" => "NumPadEnter", "Num-" => "Subtract",
                        "Num*" => "Multiply", "Num/" => "Divide", "Num." => "Decimal",
                        "Left Win" => "LeftWindows", "Right Win" => "RightWindows", "Menu" => "Application",
                        _ => key
                    };
            }
            return parts;
        }

        private static bool MatchKeys(string[] keys, HashSet<string> held)
        {
            if (keys.Length == 0) return false;
            foreach (string key in keys)
            {
                if (held.Contains(key)) continue;
                if (key.Equals("Shift", StringComparison.OrdinalIgnoreCase) &&
                    (held.Contains("LeftShift") || held.Contains("RightShift"))) continue;
                if ((key.Equals("Ctrl", StringComparison.OrdinalIgnoreCase) ||
                    key.Equals("Control", StringComparison.OrdinalIgnoreCase)) &&
                    (held.Contains("LeftControl") || held.Contains("RightControl"))) continue;
                if (key.Equals("Alt", StringComparison.OrdinalIgnoreCase) &&
                    (held.Contains("LeftAlt") || held.Contains("RightAlt"))) continue;
                return false;
            }
            return true;
        }

        public static void ConfigureSticks(int left, int right, string leftPartial, int leftPartialPercent,
            string rightPartial, int rightPartialPercent, string modeHotkey)
        {
            lock (Sync)
            {
                leftLevel = Math.Clamp(left, 0, 100);
                rightLevel = Math.Clamp(right, 0, 100);
                leftPartialLevel = Math.Clamp(leftPartialPercent, 0, 100);
                rightPartialLevel = Math.Clamp(rightPartialPercent, 0, 100);
                leftPartialKeys = ParseBinding(leftPartial);
                rightPartialKeys = ParseBinding(rightPartial);
                usbHotkey = ParseBinding(modeHotkey);
                usbHotkeyHeld = false;
            }
        }

    }
}
