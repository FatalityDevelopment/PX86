using System;
using PX86;

namespace PX86.SEGAGenesisEmulator.HWController
{
    public sealed class Keyboard
    {
        private readonly Controller controller;
        private readonly bool[] pressed = new bool[256];
        private readonly int[][] bindingKeys = new int[12][];

        private static readonly string[] SixButtonBindingNames =
        [
            "key_a", "key_b", "key_c", "key_start",
            "key_dpad_up", "key_dpad_down", "key_dpad_left", "key_dpad_right",
            "key_mode", "key_x", "key_y", "key_z"
        ];

        private static readonly string[] ThreeButtonBindingNames =
        [
            "key_3_a", "key_3_b", "key_3_c", "key_3_start",
            "key_3_dpad_up", "key_3_dpad_down", "key_3_dpad_left", "key_3_dpad_right"
        ];

        private static readonly string[] DefaultKeys =
        [
            "J", "K", "L", "Enter", "W", "S", "A", "D", "Backspace", "U", "I", "O"
        ];

        private static readonly ushort[] Buttons =
        [
            Controller.A, Controller.B, Controller.C, Controller.Start,
            Controller.Up, Controller.Down, Controller.Left, Controller.Right,
            Controller.Mode, Controller.X, Controller.Y, Controller.Z
        ];

        public Keyboard(Controller controller)
        {
            this.controller = controller;
        }

        public void LoadBindings()
        {
            Array.Clear(pressed);
            controller.SetButtons(0, 0);

            string[] bindingNames = Settings.GetString("pad_type", "SEGA Genesis") == "Three Button"
                ? ThreeButtonBindingNames : SixButtonBindingNames;
            string?[] values = Settings.GetValues(bindingNames, "SEGA Genesis");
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
            controller.SetButtons(0, 0);
        }

        private void SetKey(int key, bool down)
        {
            key = NormalizeKey(key);
            if ((uint)key >= (uint)pressed.Length)
                return;

            pressed[key] = down;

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

            controller.SetButtons(0, buttons);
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

