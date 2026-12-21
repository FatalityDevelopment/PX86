using System;
using System.Runtime.InteropServices;
using PX86;

namespace PX86.SEGASaturnEmulator.HWController
{
    public sealed class Keyboard
    {
        private readonly SMPC controller;
        private readonly object inputSync = new();
        private readonly bool[] pressed = new bool[256];
        private readonly int[][] bindingKeys = new int[13][];
        private IntPtr hostWindow;
        private ushort eventButtons, sampledButtons;
        private uint keyEvents;
        internal string InputMetrics => $"KEYS={Volatile.Read(ref keyEvents)} HOST={Volatile.Read(ref eventButtons):X4}/{Volatile.Read(ref sampledButtons):X4}";

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        internal void BindHostWindow(IntPtr window)
        {
            lock (inputSync) hostWindow = window;
        }

        // Window key events own the keyboard state. Physical sampling is a
        // supplementary source for held keys (for example, a key held at boot).
        // It must not erase state delivered by the shared window callbacks.
        internal void SampleHostButtons()
        {
            lock (inputSync)
            {
                if (hostWindow == IntPtr.Zero || !OperatingSystem.IsWindows() || GetForegroundWindow() != hostWindow)
                {
                    Volatile.Write(ref sampledButtons, (ushort)0);
                    controller.SetPadButtons(eventButtons);
                    return;
                }
                ushort state = 0;
                for (int i = 0; i < bindingKeys.Length; i++)
                {
                    int[] keys = bindingKeys[i];
                    if (keys == null || keys.Length == 0) continue;
                    bool active = true;
                    foreach (int key in keys)
                    {
                        if ((GetAsyncKeyState(NormalizeKey(key)) & 0x8000) != 0) continue;
                        active = false;
                        break;
                    }
                    if (active) state |= Buttons[i];
                }
                Volatile.Write(ref sampledButtons, state);
                controller.SetPadButtons((ushort)(eventButtons | state));
            }
        }

        private static readonly string[] BindingNames =
        [
            "key_dpad_right", "key_dpad_left", "key_dpad_down", "key_dpad_up", "key_start", "key_a", "key_c", "key_b",
            "key_r", "key_x", "key_y", "key_z", "key_l"
        ];
        private static readonly string[] DefaultKeys = ["D", "A", "S", "W", "Enter", "J", "L", "K", "E", "U", "I", "O", "Q"];
        private static readonly ushort[] Buttons = [0x8000, 0x4000, 0x2000, 0x1000, 0x800, 0x400, 0x200, 0x100, 0x80, 0x40, 0x20, 0x10, 8];

        public Keyboard(SMPC controller)
        {
            this.controller = controller;
        }

        public void LoadBindings()
        {
            lock (inputSync)
            {
                string[] bindingNames = BindingNames;
                string?[] values = Settings.GetValues(bindingNames, "SEGA Saturn");
                Array.Clear(bindingKeys);

                for (int i = 0; i < bindingNames.Length; i++)
                {
                    string binding = values[i] ?? DefaultKeys[i];
                    binding = binding.Replace("Num+", "NumAdd", StringComparison.OrdinalIgnoreCase);
                    string[] keys = binding.Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                    int[] resolved = new int[keys.Length];
                    bool valid = keys.Length > 0;

                    for (int k = 0; k < keys.Length; k++)
                    {
                        resolved[k] = ParseKey(keys[k]);
                        if ((uint)resolved[k] >= (uint)pressed.Length)
                            valid = false;
                    }

                    bindingKeys[i] = valid ? resolved : Array.Empty<int>();
                }
                // In Controllers mode the host pads drive the ports, not the keyboard.
                if (PX86.Input.ControllerSettings.UsesControllers("SEGA Saturn"))
                    Array.Clear(bindingKeys);
                PublishButtons();
            }
        }

        public void KeyDown(int key, IntPtr lParam, bool control)
        {
            SetKey(key, true);
        }

        public void KeyUp(int key, IntPtr lParam)
        {
            SetKey(key, false);
        }

        public void InputLost()
        {
            lock (inputSync)
            {
                Array.Clear(pressed);
                Volatile.Write(ref eventButtons, (ushort)0);
                Volatile.Write(ref sampledButtons, (ushort)0);
                controller.SetPadButtons(0);
            }
        }

        private void SetKey(int key, bool down)
        {
            key = NormalizeKey(key);
            if ((uint)key >= (uint)pressed.Length)
                return;

            lock (inputSync)
            {
                pressed[key] = down;
                Volatile.Write(ref keyEvents, unchecked(keyEvents + 1));
                PublishButtons();
            }
        }

        private void PublishButtons()
        {
            ushort buttons = 0;
            for (int i = 0; i < bindingKeys.Length; i++)
            {
                int[] keys = bindingKeys[i];
                if (keys == null || keys.Length == 0)
                    continue;

                bool active = true;
                for (int k = 0; k < keys.Length; k++)
                {
                    if (!pressed[NormalizeKey(keys[k])])
                    {
                        active = false;
                        break;
                    }
                }

                if (active)
                    buttons |= Buttons[i];
            }

            // A key release or binding change must not leave a stale physical
            // sample published until the next SMPC acquisition.
            Volatile.Write(ref eventButtons, buttons);
            Volatile.Write(ref sampledButtons, (ushort)0);
            controller.SetPadButtons(buttons);
        }

        private static int NormalizeKey(int key)
        {
            return key switch
            {
                0xA0 or 0xA1 => 0x10,
                0xA2 or 0xA3 => 0x11,
                0xA4 or 0xA5 => 0x12,
                _ => key
            };
        }

        private static int ParseKey(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
                return -1;

            name = name.Trim().ToUpperInvariant();
            if (name.Length == 1)
            {
                char ch = name[0];
                if (ch is >= 'A' and <= 'Z' or >= '0' and <= '9')
                    return ch;
            }

            if (name.StartsWith("VK") && name.Length == 4 &&
                int.TryParse(name.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int code))
                return code;

            if (name.StartsWith("KEY 0X") &&
                int.TryParse(name.AsSpan(6), System.Globalization.NumberStyles.HexNumber, null, out code))
                return code;

            if (name.StartsWith("F") && int.TryParse(name.AsSpan(1), out int function) && function is >= 1 and <= 24)
                return function + 111;

            if (name.StartsWith("NUM") && name.Length == 4 && name[3] is >= '0' and <= '9')
                return 0x60 + name[3] - '0';

            return name switch
            {
                "BACKSPACE" => 0x08,
                "TAB" => 0x09,
                "ENTER" => 0x0D,
                "SHIFT" => 0x10,
                "CTRL" => 0x11,
                "ALT" => 0x12,
                "PAUSE" => 0x13,
                "CAPSLOCK" => 0x14,
                "ESC" => 0x1B,
                "SPACE" => 0x20,
                "PAGEUP" => 0x21,
                "PAGEDOWN" => 0x22,
                "END" => 0x23,
                "HOME" => 0x24,
                "LEFT" => 0x25,
                "UP" => 0x26,
                "RIGHT" => 0x27,
                "DOWN" => 0x28,
                "INSERT" => 0x2D,
                "DELETE" => 0x2E,
                "LEFT WIN" => 0x5B,
                "RIGHT WIN" => 0x5C,
                "MENU" => 0x5D,
                "NUM*" => 0x6A,
                "NUM+" or "NUMADD" => 0x6B,
                "NUM ENTER" => 0x6C,
                "NUM-" => 0x6D,
                "NUM." => 0x6E,
                "NUM/" => 0x6F,
                "NUMLOCK" => 0x90,
                "SCROLLLOCK" => 0x91,
                "MUTE" => 0xAD,
                "VOLUME DOWN" => 0xAE,
                "VOLUME UP" => 0xAF,
                "NEXT TRACK" => 0xB0,
                "PREVIOUS TRACK" => 0xB1,
                "STOP MEDIA" => 0xB2,
                "PLAY/PAUSE" => 0xB3,
                "PRINT SCREEN" => 0x2C,
                "HELP" => 0x2F,
                ";" => 0xBA,
                "=" => 0xBB,
                "," => 0xBC,
                "-" => 0xBD,
                "." => 0xBE,
                "/" => 0xBF,
                "`" => 0xC0,
                "[" => 0xDB,
                "\\" => 0xDC,
                "]" => 0xDD,
                "'" => 0xDE,
                _ => -1
            };
        }
    }
}

