using PX86;

namespace PX86.GCEmulator.HWController
{
    public sealed class Keyboard
    {
        private readonly Controller controller;
        private readonly object inputSync = new();
        private readonly bool[] pressed = new bool[256];
        private readonly int[][] bindings = new int[24][];
        private volatile bool disabled;
        private int leftStickLevel = 100;
        private int rightStickLevel = 100;
        private int leftStickPartial = 50;
        private int rightStickPartial = 50;
        private int leftTriggerPartial = 50;
        private int rightTriggerPartial = 50;

        private static readonly string[] Names =
        [
            "key_a", "key_b", "key_x", "key_y", "key_start", "key_z", "key_l", "key_r",
            "key_dpad_up", "key_dpad_down", "key_dpad_left", "key_dpad_right",
            "key_left_stick_up", "key_left_stick_down", "key_left_stick_left", "key_left_stick_right",
            "key_right_stick_up", "key_right_stick_down", "key_right_stick_left", "key_right_stick_right",
            "key_left_stick_partial", "key_right_stick_partial", "key_l_partial", "key_r_partial"
        ];
        private static readonly string[] Defaults =
        [
            "L", "K", "I", "J", "Enter", "Space", "E", "U",
            "Up", "Down", "Left", "Right", "W", "S", "A", "D",
            "Num5", "Num2", "Num1", "Num3", "Shift", "Shift", "Shift", "Shift"
        ];
        private static readonly string?[] PreviousNames =
        [
            null, null, null, null, null, null, null, null,
            null, null, null, null,
            "key_analog_up", "key_analog_down", "key_analog_left", "key_analog_right",
            "key_c_up", "key_c_down", "key_c_left", "key_c_right",
            "key_partial", "key_partial", "key_partial", "key_partial"
        ];
        private static readonly ushort[] Buttons =
        [
            0x0100, 0x0200, 0x0400, 0x0800, 0x1000, 0x0010, 0x0040, 0x0020,
            0x0008, 0x0004, 0x0001, 0x0002
        ];

        public Keyboard(Controller controller)
        {
            this.controller = controller;
        }

        public void LoadBindings()
        {
            lock (inputSync)
            {
                Array.Clear(pressed);
                Interlocked.Exchange(ref controller.PendingButtons, 0);
                Volatile.Write(ref controller.State, 0x0000808080800000);
                var stored = Settings.GetAllValues("GameCube");
                for (int i = 0; i < Names.Length; i++)
                {
                    string text = stored.TryGetValue(Names[i], out string? value) ? value :
                        PreviousNames[i] is string previous && stored.TryGetValue(previous, out value) ? value : Defaults[i];
                    bindings[i] = ParseBinding(text);
                }
                // In Controllers mode the host pads drive the ports, not the keyboard.
                disabled = PX86.Input.ControllerSettings.UsesControllers("GameCube");
                leftStickLevel = ReadPercent(stored, "left_stick_input_level", 100);
                rightStickLevel = ReadPercent(stored, "right_stick_input_level", 100);
                leftStickPartial = ReadPercent(stored, "left_stick_partial_level", 50);
                rightStickPartial = ReadPercent(stored, "right_stick_partial_level", 50);
                leftTriggerPartial = ReadPercent(stored, "l_partial_level", 50);
                rightTriggerPartial = ReadPercent(stored, "r_partial_level", 50);
            }
        }

        public void KeyDown(int key, IntPtr lParam, bool control) => SetKey(key, true);
        public void KeyUp(int key, IntPtr lParam) => SetKey(key, false);

        public void InputLost()
        {
            lock (inputSync)
            {
                Array.Clear(pressed);
                Interlocked.Exchange(ref controller.PendingButtons, 0);
                Volatile.Write(ref controller.State, 0x0000808080800000);
            }
        }

        private void SetKey(int key, bool down)
        {
            key = key switch { 0xA0 or 0xA1 => 0x10, 0xA2 or 0xA3 => 0x11, 0xA4 or 0xA5 => 0x12, _ => key };
            if ((uint)key >= (uint)pressed.Length || disabled) return;
            lock (inputSync)
            {
                if (pressed[key] == down) return;
                pressed[key] = down;
                if (SystemMetrics.Enabled)
                {
                    if (down) Interlocked.Increment(ref SystemMetrics.SiHostKeyDowns);
                    else Interlocked.Increment(ref SystemMetrics.SiHostKeyUps);
                }
                UpdateState();
            }
        }

        private void UpdateState()
        {
            uint active = 0;
            ushort buttons = 0;
            for (int i = 0; i < bindings.Length; i++)
            {
                int[] keys = bindings[i];
                if (keys == null || keys.Length == 0) continue;
                bool held = true;
                for (int j = 0; j < keys.Length; j++)
                    if (!pressed[keys[j]]) { held = false; break; }
                if (!held) continue;
                active |= 1u << i;
                if (i < Buttons.Length) buttons |= Buttons[i];
            }

            int mainPercent = (active & (1u << 20)) != 0 ? leftStickPartial : leftStickLevel;
            int cPercent = (active & (1u << 21)) != 0 ? rightStickPartial : rightStickLevel;
            byte mainX = Axis(active, 14, 15, mainPercent);
            byte mainY = Axis(active, 13, 12, mainPercent);
            byte cX = Axis(active, 18, 19, cPercent);
            byte cY = Axis(active, 17, 16, cPercent);

            bool lPartial = (active & (1u << 22)) != 0;
            bool rPartial = (active & (1u << 23)) != 0;
            byte triggerL = (buttons & 0x40) != 0 ? (byte)(lPartial ? (255 * leftTriggerPartial + 50) / 100 : 255) : (byte)0;
            byte triggerR = (buttons & 0x20) != 0 ? (byte)(rPartial ? (255 * rightTriggerPartial + 50) / 100 : 255) : (byte)0;
            if (lPartial) buttons = (ushort)(buttons & ~0x40);
            if (rPartial) buttons = (ushort)(buttons & ~0x20);

            ulong snapshot = ((ulong)buttons << 48) | ((ulong)mainX << 40) | ((ulong)mainY << 32) |
                ((ulong)cX << 24) | ((ulong)cY << 16) | ((ulong)triggerL << 8) | triggerR;
            ulong previous = unchecked((ulong)Volatile.Read(ref controller.State));
            ulong newlyPressed = (snapshot & ~previous) & 0xFFFF000000000000UL;
            if (newlyPressed != 0)
                Interlocked.Or(ref controller.PendingButtons, unchecked((long)newlyPressed));
            Volatile.Write(ref controller.State, unchecked((long)snapshot));
        }

        // Opposite directions cancel. The 127-unit deflection avoids the -128
        // diagonal overflow while allowing a real 100% keyboard analog input.
        private static byte Axis(uint active, int negative, int positive, int percent)
        {
            bool low = (active & (1u << negative)) != 0;
            bool high = (active & (1u << positive)) != 0;
            int deflection = (127 * percent + 50) / 100;
            return (byte)(low == high ? 128 : low ? 128 - deflection : 128 + deflection);
        }

        private static int ReadPercent(System.Collections.Generic.IReadOnlyDictionary<string, string> stored, string key, int fallback) =>
            stored.TryGetValue(key, out string? value) && int.TryParse(value, out int result) ?
                Math.Clamp(result, 0, 100) : fallback;

        private static int[] ParseBinding(string binding)
        {
            if (string.IsNullOrWhiteSpace(binding)) return [];
            string[] keys = binding.Replace("Num+", "NumAdd", StringComparison.OrdinalIgnoreCase)
                .Split('+', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            if (keys.Length == 0) return [];
            int[] codes = new int[keys.Length];
            for (int i = 0; i < codes.Length; i++)
            {
                int code = ParseKey(keys[i]);
                if ((uint)code >= 256) return [];
                codes[i] = code;
            }
            return codes;
        }

        private static int ParseKey(string key)
        {
            key = key.Trim().ToUpperInvariant();
            if (key.Length == 1 && char.IsAsciiLetterOrDigit(key[0])) return key[0];
            if (key.StartsWith("VK", StringComparison.Ordinal) &&
                int.TryParse(key.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int code)) return code;
            if (key.StartsWith("KEY 0X", StringComparison.Ordinal) &&
                int.TryParse(key.AsSpan(6), System.Globalization.NumberStyles.HexNumber, null, out code)) return code;
            if (key.Length >= 2 && key[0] == 'F' && int.TryParse(key.AsSpan(1), out int function) &&
                function is >= 1 and <= 24) return 111 + function;
            if (key.Length == 4 && key.StartsWith("NUM", StringComparison.Ordinal) && key[3] is >= '0' and <= '9')
                return 96 + key[3] - '0';
            return key switch
            {
                "ENTER" => 13, "SPACE" => 32, "SHIFT" => 16, "CTRL" => 17, "ALT" => 18,
                "LEFT" => 37, "UP" => 38, "RIGHT" => 39, "DOWN" => 40,
                "TAB" => 9, "BACKSPACE" => 8, "ESC" => 27, "PAUSE" => 19,
                "CAPSLOCK" => 20, "PAGEUP" => 33, "PAGEDOWN" => 34,
                "END" => 35, "HOME" => 36, "INSERT" => 45, "DELETE" => 46,
                "NUM*" => 106, "NUMADD" => 107, "NUM ENTER" => 108,
                "NUM-" => 109, "NUM." => 110, "NUM/" => 111,
                "NUMLOCK" => 144, "SCROLLLOCK" => 145,
                "LEFT WIN" => 91, "RIGHT WIN" => 92, "MENU" => 93,
                "MUTE" => 173, "VOLUME DOWN" => 174, "VOLUME UP" => 175,
                "NEXT TRACK" => 176, "PREVIOUS TRACK" => 177, "STOP MEDIA" => 178,
                "PLAY/PAUSE" => 179, "PRINT SCREEN" => 44, "HELP" => 47,
                ";" => 186, "=" => 187, "," => 188, "-" => 189, "." => 190,
                "/" => 191, "`" => 192, "[" => 219, "\\" => 220, "]" => 221, "'" => 222,
                _ => -1
            };
        }
    }
}
