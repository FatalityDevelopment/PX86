using PX86;
using ConsoleSettings = PX86.Menus.ConsoleSettings.SEGADreamcast;

namespace PX86.SEGADreamcastEmulator.HWController
{
    // Keyboard (1-Player Only) input for the port A controller.
    public sealed class MapleKeyboard
    {
        private readonly object inputSync = new();
        private readonly bool[] pressed = new bool[256];
        private readonly int[][] bindings = new int[Names.Length][];
        private volatile bool disabled;
        private int stickLevel = 100, stickPartial = 50, lPartial = 50, rPartial = 50;
        // Sampled pad: buttons (active high), stick, triggers.
        private uint buttons;
        private byte stickX = 128, stickY = 128, triggerL, triggerR;

        // Layout control order (ConsoleSettings.Pad) followed by the partial-input keys.
        private static readonly string[] Names =
        [
            "key_a", "key_b", "key_x", "key_y", "key_start",
            "key_dpad_up", "key_dpad_down", "key_dpad_left", "key_dpad_right",
            "key_stick_up", "key_stick_down", "key_stick_left", "key_stick_right",
            "key_l", "key_r", "key_stick_partial", "key_l_partial", "key_r_partial"
        ];
        private static readonly uint[] Buttons = [0x0004, 0x0002, 0x0400, 0x0200, 0x0008, 0x0010, 0x0020, 0x0040, 0x0080];
        private const int StickUp = 9, StickDown = 10, StickLeft = 11, StickRight = 12, TriggerL = 13, TriggerR = 14;
        private const int StickPartial = 15, LPartial = 16, RPartial = 17;

        public void LoadBindings()
        {
            lock (inputSync)
            {
                var defaults = Settings.GetAllValuesFromString(ConsoleSettings.DefaultSettings);
                var stored = Settings.GetAllValues(ConsoleSettings.Console);
                for (int i = 0; i < Names.Length; i++)
                {
                    string text = stored.TryGetValue(Names[i], out string? value) ? value :
                        defaults.TryGetValue(Names[i], out value) ? value : string.Empty;
                    bindings[i] = ParseBinding(text);
                }
                // In Controllers mode the host pads drive the ports, not the keyboard.
                disabled = PX86.Input.ControllerSettings.UsesControllers(ConsoleSettings.Console);
                stickLevel = ReadPercent(stored, "stick_input_level", 100);
                stickPartial = ReadPercent(stored, "stick_partial_level", 50);
                lPartial = ReadPercent(stored, "l_partial_level", 50);
                rPartial = ReadPercent(stored, "r_partial_level", 50);
                Array.Clear(pressed);
                UpdateState();
            }
        }

        public void KeyDown(int key, IntPtr lParam, bool control) => SetKey(key, true);
        public void KeyUp(int key, IntPtr lParam) => SetKey(key, false);

        public void InputLost()
        {
            lock (inputSync)
            {
                Array.Clear(pressed);
                UpdateState();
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
                UpdateState();
            }
        }

        private void UpdateState()
        {
            uint active = 0;
            uint next = 0;
            for (int i = 0; i < bindings.Length; i++)
            {
                int[] keys = bindings[i];
                if (keys == null || keys.Length == 0) continue;
                bool held = true;
                for (int j = 0; j < keys.Length; j++)
                    if (!pressed[keys[j]]) { held = false; break; }
                if (!held) continue;
                active |= 1u << i;
                if (i < Buttons.Length) next |= Buttons[i];
            }
            int percent = (active & (1u << StickPartial)) != 0 ? stickPartial : stickLevel;
            buttons = next;
            stickX = Axis(active, StickLeft, StickRight, percent);
            stickY = Axis(active, StickUp, StickDown, percent);
            triggerL = ((active & (1u << TriggerL)) == 0 ? (byte)0 : (active & (1u << LPartial)) != 0 ? (byte)((255 * lPartial + 50) / 100) : (byte)255);
            triggerR = ((active & (1u << TriggerR)) == 0 ? (byte)0 : (active & (1u << RPartial)) != 0 ? (byte)((255 * rPartial + 50) / 100) : (byte)255);
        }

        public void Sample(out uint held, out byte x, out byte y, out byte l, out byte r)
        {
            lock (inputSync)
            {
                held = buttons;
                x = stickX; y = stickY; l = triggerL; r = triggerR;
            }
        }

        // Opposite directions cancel; 127 units of deflection either way.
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
