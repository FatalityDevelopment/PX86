using System;
using PX86;

namespace PX86.N64Emulator.HWController
{
    public sealed class Keyboard
    {
        private readonly Controller controller;
        private readonly bool[] pressed = new bool[256];
        private readonly int[][] bindingKeys = new int[19][];
        private int analogInputLevel = 100;
        private int analogPartialLevel = 50;

        private static readonly string[] BindingNames =
        [
            "key_a", "key_b", "key_z", "key_start", "key_l", "key_r",
            "key_dpad_up", "key_dpad_down", "key_dpad_left", "key_dpad_right",
            "key_analog_up", "key_analog_down", "key_analog_left", "key_analog_right",
            "key_c_up", "key_c_down", "key_c_left", "key_c_right",
            "key_analog_partial"
        ];

        private static readonly string[] DefaultKeys =
        [
            "K", "J", "Space", "Enter", "E", "U",
            "Up", "Down", "Left", "Right",
            "W", "S", "A", "D", "Num5", "Num2", "Num1", "Num3", "Shift"
        ];

        private static readonly ushort[] Buttons =
        [
            Controller.A, Controller.B, Controller.Z, Controller.Start,
            Controller.L, Controller.R, Controller.Up, Controller.Down,
            Controller.Left, Controller.Right,
            0, 0, 0, 0,
            Controller.CUp, Controller.CDown, Controller.CLeft, Controller.CRight, 0
        ];

        public Keyboard(Controller controller)
        {
            this.controller = controller;
        }

        public void LoadBindings()
        {
            Array.Clear(pressed);
            controller.Reset();

            string?[] values = Settings.GetValues(BindingNames, "Nintendo 64");

            for (int i = 0; i < BindingNames.Length; i++)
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

            analogInputLevel = ReadPercent("analog_input_level", 100);
            analogPartialLevel = ReadPercent("analog_partial_level", 50);
        }

        private static int ReadPercent(string key, int defaultPercent)
        {
            string value = Settings.GetString(key, "Nintendo 64");
            return int.TryParse(value, out int percent) ? Math.Clamp(percent, 0, 100) : defaultPercent;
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
            Array.Clear(pressed);
            controller.Reset();
        }

        private void SetKey(int key, bool down)
        {
            key = NormalizeKey(key);
            if ((uint)key >= (uint)pressed.Length)
                return;

            pressed[key] = down;
            UpdateState();
        }

        private void UpdateState()
        {
            ushort buttons = 0;
            int analogX = 0;
            int analogY = 0;
            bool partialHeld = false;
            for (int i = 0; i < bindingKeys.Length; i++)
            {
                int[] keys = bindingKeys[i];
                if (keys == null || keys.Length == 0)
                    continue;

                bool active = true;
                for (int k = 0; k < keys.Length; k++)
                {
                    int key = NormalizeKey(keys[k]);
                    if (!pressed[key])
                    {
                        active = false;
                        break;
                    }
                }

                if (!active)
                    continue;
                if (i == 18)
                {
                    partialHeld = true;
                    continue;
                }
                buttons |= Buttons[i];
                switch (i)
                {
                    case 10: analogY++; break;
                    case 11: analogY--; break;
                    case 12: analogX--; break;
                    case 13: analogX++; break;
                }
            }

            // The N64 stick's keyboard maximum is 80 units per axis.
            // Holding the partial-input binding reduces deflection only while held;
            // opposite directions cancel and releasing the modifier restores full input.
            int strength = (80 * (partialHeld ? analogPartialLevel : analogInputLevel) + 50) / 100;
            controller.SetState(buttons, (sbyte)(analogX * strength), (sbyte)(analogY * strength));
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

