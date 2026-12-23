using System.Buffers.Binary;

namespace PX86.XBOXEmulator.HWController
{
    // Host keyboard bindings follow the GameCube controller implementation.
    // USB samples the controller state, not the host keyboard or guest RAM.
    internal sealed class XidController
    {
        private readonly object inputSync = new();
        private readonly bool[] pressed = new bool[256];
        private readonly int[][] bindings = new int[28][];
        private uint active, pending;
        private int leftLevel = 100, rightLevel = 100, leftPartial = 50, rightPartial = 50, lPartial = 50, rPartial = 50;
        private static readonly string[] Names = [
            "key_dpad_up", "key_dpad_down", "key_dpad_left", "key_dpad_right", "key_start", "key_back", "key_l3", "key_r3",
            "key_a", "key_b", "key_x", "key_y", "key_black", "key_white", "key_l", "key_r",
            "key_left_stick_up", "key_left_stick_down", "key_left_stick_left", "key_left_stick_right",
            "key_right_stick_up", "key_right_stick_down", "key_right_stick_left", "key_right_stick_right",
            "key_left_stick_partial", "key_right_stick_partial", "key_l_partial", "key_r_partial"];
        private static readonly string[] Defaults = ["Up","Down","Left","Right","Enter","Backspace","F","H",
            "K","L","J","I","O","Q","E","U","W","S","A","D","Num5","Num2","Num1","Num3","Shift","Shift","Shift","Shift"];

        internal void LoadBindings(IReadOnlyDictionary<string,string> stored)
        {
            lock (inputSync)
            {
                Array.Clear(pressed); active = pending = 0;
                for (int i = 0; i < Names.Length; i++)
                    bindings[i] = ParseBinding(stored.TryGetValue(Names[i], out string? value) ? value : Defaults[i]);
                leftLevel = ReadPercent(stored,"left_stick_input_level",100);
                rightLevel = ReadPercent(stored,"right_stick_input_level",100);
                leftPartial = ReadPercent(stored,"left_stick_partial_level",50);
                rightPartial = ReadPercent(stored,"right_stick_partial_level",50);
                lPartial = ReadPercent(stored,"l_partial_level",50);
                rPartial = ReadPercent(stored,"r_partial_level",50);
            }
        }
        internal void KeyDown(int key, IntPtr lParam, bool control) => SetKey(key,true);
        internal void KeyUp(int key, IntPtr lParam) => SetKey(key,false);
        internal void InputLost()
        {
            lock (inputSync) { Array.Clear(pressed); active = pending = 0; }
        }
        private void SetKey(int key, bool down)
        {
            key = key switch { 0xA0 or 0xA1 => 0x10, 0xA2 or 0xA3 => 0x11, 0xA4 or 0xA5 => 0x12, _ => key };
            if ((uint)key >= 256) return;
            lock (inputSync)
            {
                if (pressed[key] == down) return;
                pressed[key] = down;
                uint next = 0;
                for (int i = 0; i < bindings.Length; i++)
                {
                    int[] keys = bindings[i];
                    if (keys == null || keys.Length == 0) continue;
                    bool held = true;
                    foreach (int k in keys) if (!pressed[k]) { held = false; break; }
                    if (held) next |= 1u << i;
                }
                pending |= next & ~active & 0xFFFF;
                active = next;
            }
        }
        // Host pads in the four controller ports (Controllers input mode); the keyboard drives port 1 otherwise.
        internal static readonly PX86.Input.ControllerPorts Pads = new(PX86.Menus.ConsoleSettings.Xbox.Console, PX86.Menus.ConsoleSettings.Xbox.Pad);
        // Digital-button bits for each layout control, in Xbox.Pad order (analog buttons, sticks and triggers have none).
        private static readonly uint[] PadDigital = [0, 0, 0, 0, 0, 0, 0x20, 0x10, 0x40, 0x80, 0x01, 0x02, 0x04, 0x08];
        private const int LeftUp = 14, LeftDown = 15, LeftLeft = 16, LeftRight = 17, RightUp = 18, RightDown = 19, RightLeft = 20, RightRight = 21, TriggerL = 22, TriggerR = 23;
        private readonly int port;

        internal XidController(int port = 0) => this.port = port;

        private static short StickAxis(int port, int negative, int positive) =>
            (short)Math.Clamp((int)MathF.Round(Pads.Axis(port, negative, positive) * 32767f), -32768, 32767);

        // The port's host pad as an XID report: analog face buttons and triggers keep their levels.
        private void ReadPadReport(Span<byte> report)
        {
            Pads.Poll();
            report.Clear(); report[1] = 20;
            report[2] = (byte)Pads.Buttons(port, PadDigital);
            for (int i = 0; i < 6; i++) report[4 + i] = Pads.LevelByte(port, i);
            report[10] = Pads.LevelByte(port, TriggerL);
            report[11] = Pads.LevelByte(port, TriggerR);
            BinaryPrimitives.WriteInt16LittleEndian(report[12..], StickAxis(port, LeftLeft, LeftRight));
            BinaryPrimitives.WriteInt16LittleEndian(report[14..], StickAxis(port, LeftDown, LeftUp));
            BinaryPrimitives.WriteInt16LittleEndian(report[16..], StickAxis(port, RightLeft, RightRight));
            BinaryPrimitives.WriteInt16LittleEndian(report[18..], StickAxis(port, RightDown, RightUp));
        }

        // Controls a debugger holds (CDP Input), in Grpc.Controls order: bit i of InjectedMask
        // overrides control i with InjectedValues (buttons 0..255; sticks 0..255, 128 centred).
        // LastReport is what each port reported last, for the debugger to read.
        internal static readonly uint[] InjectedMask = new uint[4];
        internal static readonly byte[,] InjectedValues = new byte[4, 20];
        internal static readonly byte[][] LastReport = [new byte[20], new byte[20], new byte[20], new byte[20]];

        internal void ReadReport(Span<byte> report)
        {
            ReadHostReport(report);
            uint mask = (uint)port < 4 ? InjectedMask[port] : 0;
            if (mask != 0)
            {
                for (int i = 0; i < 8; i++)
                    if ((mask & (1u << i)) != 0)
                        report[2] = InjectedValues[port, i] != 0 ? (byte)(report[2] | (1 << i)) : (byte)(report[2] & ~(1 << i));
                for (int i = 8; i < 16; i++)
                    if ((mask & (1u << i)) != 0) report[4 + i - 8] = InjectedValues[port, i];
                for (int i = 16; i < 20; i++)
                    if ((mask & (1u << i)) != 0)
                        BinaryPrimitives.WriteInt16LittleEndian(report[(12 + (i - 16) * 2)..],
                            (short)Math.Clamp((InjectedValues[port, i] - 128) * 256 * (i is 17 or 19 ? -1 : 1), -32768, 32767));
            }
            if ((uint)port < 4) report[..Math.Min(20, report.Length)].CopyTo(LastReport[port]);
        }

        private void ReadHostReport(Span<byte> report)
        {
            if (Pads.Active) { ReadPadReport(report); return; }
            lock (inputSync)
            {
                uint state = active | pending; pending = 0;
                report.Clear(); report[1] = 20; report[2] = (byte)state;
                for (int i = 0; i < 6; i++) report[4+i] = (state & (1u << (8+i))) != 0 ? (byte)255 : (byte)0;
                report[10] = (state & (1u << 14)) != 0 ? (byte)((state & (1u << 26)) != 0 ? (255*lPartial+50)/100 : 255) : (byte)0;
                report[11] = (state & (1u << 15)) != 0 ? (byte)((state & (1u << 27)) != 0 ? (255*rPartial+50)/100 : 255) : (byte)0;
                int l = (state & (1u << 24)) != 0 ? leftPartial : leftLevel;
                int r = (state & (1u << 25)) != 0 ? rightPartial : rightLevel;
                BinaryPrimitives.WriteInt16LittleEndian(report[12..], Axis(state,18,19,l));
                BinaryPrimitives.WriteInt16LittleEndian(report[14..], Axis(state,17,16,l));
                BinaryPrimitives.WriteInt16LittleEndian(report[16..], Axis(state,22,23,r));
                BinaryPrimitives.WriteInt16LittleEndian(report[18..], Axis(state,21,20,r));
            }
        }
        private static short Axis(uint state, int negative, int positive, int percent)
        {
            bool lo = (state & (1u << negative)) != 0, hi = (state & (1u << positive)) != 0;
            return (short)(lo == hi ? 0 : lo ? -(32768*percent+50)/100 : (32767*percent+50)/100);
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
