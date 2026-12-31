using System;
using System.Collections.Generic;

namespace PX86.Input
{
    // Host gamepads, read through the two APIs Windows ships with every install:
    // XInput (Xbox-layout pads, and pads that present as one) and WinMM joysticks
    // (every other HID game controller). A WinMM joystick that XInput already
    // reports is left out, so one physical pad is listed once. Sony's PS4 and PS5
    // pads are WinMM joysticks with a known layout: their inputs carry the names
    // printed on the pad, and L2/R2 give their travel.
    public readonly record struct HostGamepad(string Id, string Name);

    public enum HostInputType : byte { None, Button, AxisPositive, AxisNegative, Hat }

    // One readable input of a host device: a button, one direction of an axis, or a hat direction.
    public readonly record struct HostInput(HostInputType Type, byte Index)
    {
        public bool IsNone => Type == HostInputType.None;
    }

    // A polled device in a device-neutral form. Axes are -1..1 (triggers 0..1);
    // hat bits are Up=1, Down=2, Left=4, Right=8.
    public sealed class HostPadState
    {
        public const int AxisCount = 6;
        public bool Connected;
        public uint Buttons;
        public int Hat;
        public readonly float[] Axes = new float[AxisCount];
        // The joystick has the last two axes.
        internal bool HasTriggerAxes;

        public void Clear()
        {
            Connected = false;
            Buttons = 0;
            Hat = 0;
            Array.Clear(Axes);
        }

        public void CopyFrom(HostPadState other)
        {
            Connected = other.Connected;
            Buttons = other.Buttons;
            Hat = other.Hat;
            other.Axes.AsSpan().CopyTo(Axes);
        }

        // Stick dead zones are radial: the stick's X/Y vector (axis pairs 0/1,
        // 2/3, 4/5) loses a small dead zone from its length and is rescaled past
        // it, keeping its direction, so a diagonal reads as the same diagonal
        // and small deflections are not swallowed. Triggers are single axes.
        private const float StickDeadZone = 0.08f, TriggerDeadZone = 0.04f;
        private float StickAxis(int index)
        {
            float x = Axes[index], y = Axes[index ^ 1];
            float length = MathF.Sqrt(x * x + y * y);
            if (length <= StickDeadZone) return 0f;
            float scaled = MathF.Min(1f, (length - StickDeadZone) / (1f - StickDeadZone));
            return Math.Clamp(x * scaled / length, -1f, 1f);
        }

        // 0..1 per direction. Buttons and hats are 0 or 1.
        public float Value(HostInput input, bool trigger)
        {
            switch (input.Type)
            {
                case HostInputType.Button:
                    return (Buttons >> input.Index & 1) != 0 ? 1f : 0f;
                case HostInputType.Hat:
                    return (Hat >> input.Index & 1) != 0 ? 1f : 0f;
                case HostInputType.AxisPositive:
                case HostInputType.AxisNegative:
                    if (input.Index >= AxisCount) return 0f;
                    if (trigger)
                    {
                        float pull = input.Type == HostInputType.AxisPositive ? Axes[input.Index] : -Axes[input.Index];
                        return pull <= TriggerDeadZone ? 0f : MathF.Min(1f, (pull - TriggerDeadZone) / (1f - TriggerDeadZone));
                    }
                    float axis = StickAxis(input.Index);
                    return MathF.Max(0f, input.Type == HostInputType.AxisPositive ? axis : -axis);
                default:
                    return 0f;
            }
        }
    }

    public enum HostDeviceKind { None, XInput, WinMM, DualShock4, DualSense }

    // Keyboard keys a pad control can also be bound to (for a control the pad lacks).
    // Stored as "VKxx", the same form keyboard bindings use for a virtual-key code.
    public static partial class HostKeyboard
    {
        public static string NameOf(int virtualKey) => $"VK{virtualKey:X2}";

        public static int Parse(string? value)
        {
            if (value == null || value.Length != 4 || !value.StartsWith("VK", StringComparison.OrdinalIgnoreCase)) return 0;
            return int.TryParse(value.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int key) && key is > 0 and < 256 ? key : 0;
        }
    }

    public static partial class HostGamepads
    {
        public const string XInputPrefix = "xinput:";
        public const string WinMMPrefix = "winmm:";

        // ---- Input names. Bindings are stored by these names. ----
        private static readonly string[] XInputButtons =
            ["A", "B", "X", "Y", "LB", "RB", "Back", "Start", "LS Click", "RS Click", "Guide"];
        private static readonly (string Positive, string Negative)[] XInputAxes =
            [("LS Right", "LS Left"), ("LS Up", "LS Down"), ("RS Right", "RS Left"), ("RS Up", "RS Down"), ("LT", ""), ("RT", "")];
        private static readonly string[] XInputHat = ["D-Pad Up", "D-Pad Down", "D-Pad Left", "D-Pad Right"];
        private static readonly string[] WinMMAxisNames = ["X", "Y", "Z", "R", "U", "V"];
        private static readonly string[] WinMMHat = ["POV Up", "POV Down", "POV Left", "POV Right"];

        // XInput names translated for a generic HID pad, in the layout most DirectInput
        // pads report (face buttons 1-4 = West/South/East/North, shoulders 5-8,
        // Select/Start 9-10, stick clicks 11-12, right stick on Z/R, d-pad on the POV hat).
        private static readonly Dictionary<string, string> WinMMDefaults = new(StringComparer.Ordinal)
        {
            ["A"] = "Button 2", ["B"] = "Button 3", ["X"] = "Button 1", ["Y"] = "Button 4",
            ["LB"] = "Button 5", ["RB"] = "Button 6", ["LT"] = "Button 7", ["RT"] = "Button 8",
            ["Back"] = "Button 9", ["Start"] = "Button 10", ["LS Click"] = "Button 11", ["RS Click"] = "Button 12",
            ["D-Pad Up"] = "POV Up", ["D-Pad Down"] = "POV Down", ["D-Pad Left"] = "POV Left", ["D-Pad Right"] = "POV Right",
            ["LS Right"] = "X+", ["LS Left"] = "X-", ["LS Up"] = "Y-", ["LS Down"] = "Y+",
            ["RS Right"] = "Z+", ["RS Left"] = "Z-", ["RS Up"] = "R-", ["RS Down"] = "R+",
        };

        // ---- PS4 and PS5 pads ----
        // Buttons in the order the pads report them. L2 and R2 (6 and 7) are read as axes.
        private static readonly string[] DualShock4Buttons =
            ["Square", "Cross", "Circle", "Triangle", "L1", "R1", "", "", "Share", "Options", "L3", "R3", "PS", "Touchpad"];
        private static readonly string[] DualSenseButtons =
            ["Square", "Cross", "Circle", "Triangle", "L1", "R1", "", "", "Create", "Options", "L3", "R3", "PS", "Touchpad", "Mute"];
        // As WinMM gives them: a stick's down is positive.
        private static readonly (string Positive, string Negative)[] SonyAxes =
            [("LS Right", "LS Left"), ("LS Down", "LS Up"), ("RS Right", "RS Left"), ("RS Down", "RS Up"), ("L2", ""), ("R2", "")];
        private const int SonyL2Button = 6, SonyR2Button = 7;

        private static bool IsSony(HostDeviceKind kind) => kind is HostDeviceKind.DualShock4 or HostDeviceKind.DualSense;
        private static string[] SonyButtons(HostDeviceKind kind) => kind == HostDeviceKind.DualSense ? DualSenseButtons : DualShock4Buttons;

        private static HostDeviceKind JoystickKind(ushort vendor, ushort product) => (vendor, product) switch
        {
            (0x054C, 0x05C4 or 0x09CC or 0x0BA0) => HostDeviceKind.DualShock4, // Both models and the USB wireless adapter.
            (0x054C, 0x0CE6 or 0x0DF2) => HostDeviceKind.DualSense,            // DualSense and DualSense Edge.
            _ => HostDeviceKind.WinMM
        };

        private static string SonyDefault(HostDeviceKind kind, string xinputName) => xinputName switch
        {
            "A" => "Cross", "B" => "Circle", "X" => "Square", "Y" => "Triangle",
            "LB" => "L1", "RB" => "R1", "LT" => "L2", "RT" => "R2",
            "Back" => SonyButtons(kind)[8], "Start" => "Options", "LS Click" => "L3", "RS Click" => "R3", "Guide" => "PS",
            _ => xinputName
        };

        public static HostDeviceKind KindOf(string? id)
        {
            if (id == null) return HostDeviceKind.None;
            if (id.StartsWith(XInputPrefix, StringComparison.Ordinal)) return HostDeviceKind.XInput;
            if (!id.StartsWith(WinMMPrefix, StringComparison.Ordinal)) return HostDeviceKind.None;
            var (vendor, product, _) = JoystickId(id);
            return JoystickKind(vendor, product);
        }

        private static (ushort Vendor, ushort Product, int Instance) JoystickId(string id)
        {
            string[] parts = id[WinMMPrefix.Length..].Split(':');
            if (parts.Length != 3) return default;
            _ = ushort.TryParse(parts[0], System.Globalization.NumberStyles.HexNumber, null, out ushort vendor);
            _ = ushort.TryParse(parts[1], System.Globalization.NumberStyles.HexNumber, null, out ushort product);
            _ = int.TryParse(parts[2], out int instance);
            return (vendor, product, instance);
        }

        // Defaults are declared with XInput names; a generic pad gets the translated name.
        public static string DefaultFor(HostDeviceKind kind, string xinputName) =>
            kind == HostDeviceKind.WinMM ? WinMMDefaults.GetValueOrDefault(xinputName, string.Empty) :
            IsSony(kind) ? SonyDefault(kind, xinputName) :
            kind == HostDeviceKind.XInput ? xinputName : string.Empty;

        public static bool IsTriggerAxis(HostDeviceKind kind, HostInput input) =>
            (kind == HostDeviceKind.XInput || IsSony(kind)) && input.Type == HostInputType.AxisPositive && input.Index >= 4;

        public static string NameOf(HostDeviceKind kind, HostInput input)
        {
            switch (input.Type)
            {
                case HostInputType.Button:
                    if (kind == HostDeviceKind.XInput) return input.Index < XInputButtons.Length ? XInputButtons[input.Index] : string.Empty;
                    if (IsSony(kind) && input.Index < SonyButtons(kind).Length) return SonyButtons(kind)[input.Index];
                    return "Button " + (input.Index + 1);
                case HostInputType.Hat:
                    return input.Index < 4 ? (kind == HostDeviceKind.WinMM ? WinMMHat : XInputHat)[input.Index] : string.Empty;
                case HostInputType.AxisPositive:
                case HostInputType.AxisNegative:
                    if (input.Index >= HostPadState.AxisCount) return string.Empty;
                    bool positive = input.Type == HostInputType.AxisPositive;
                    if (kind == HostDeviceKind.XInput) return positive ? XInputAxes[input.Index].Positive : XInputAxes[input.Index].Negative;
                    if (IsSony(kind)) return positive ? SonyAxes[input.Index].Positive : SonyAxes[input.Index].Negative;
                    return WinMMAxisNames[input.Index] + (positive ? "+" : "-");
                default:
                    return string.Empty;
            }
        }

        public static HostInput Parse(HostDeviceKind kind, string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return default;
            name = name.Trim();
            if (kind == HostDeviceKind.XInput)
            {
                int button = Array.IndexOf(XInputButtons, name);
                if (button >= 0) return new HostInput(HostInputType.Button, (byte)button);
                int hat = Array.IndexOf(XInputHat, name);
                if (hat >= 0) return new HostInput(HostInputType.Hat, (byte)hat);
                for (int i = 0; i < XInputAxes.Length; i++)
                {
                    if (XInputAxes[i].Positive == name) return new HostInput(HostInputType.AxisPositive, (byte)i);
                    if (XInputAxes[i].Negative.Length > 0 && XInputAxes[i].Negative == name) return new HostInput(HostInputType.AxisNegative, (byte)i);
                }
                return default;
            }
            if (IsSony(kind))
            {
                // "Share" and "Create" are the same button of the two pads.
                int button = name is "Share" or "Create" ? 8 : Array.IndexOf(SonyButtons(kind), name);
                if (button >= 0) return new HostInput(HostInputType.Button, (byte)button);
                int hat = Array.IndexOf(XInputHat, name);
                if (hat >= 0) return new HostInput(HostInputType.Hat, (byte)hat);
                for (int i = 0; i < SonyAxes.Length; i++)
                {
                    if (SonyAxes[i].Positive == name) return new HostInput(HostInputType.AxisPositive, (byte)i);
                    if (SonyAxes[i].Negative.Length > 0 && SonyAxes[i].Negative == name) return new HostInput(HostInputType.AxisNegative, (byte)i);
                }
                // Bindings stored before these pads had their own layout use the general names below.
                if (name == "Button 7") return new HostInput(HostInputType.AxisPositive, 4);
                if (name == "Button 8") return new HostInput(HostInputType.AxisPositive, 5);
            }
            if (kind == HostDeviceKind.WinMM || IsSony(kind))
            {
                if (name.StartsWith("Button ", StringComparison.Ordinal) && int.TryParse(name.AsSpan(7), out int number) && number is >= 1 and <= 32)
                    return new HostInput(HostInputType.Button, (byte)(number - 1));
                int hat = Array.IndexOf(WinMMHat, name);
                if (hat >= 0) return new HostInput(HostInputType.Hat, (byte)hat);
                if (name.Length == 2 && (name[1] == '+' || name[1] == '-'))
                {
                    int axis = Array.IndexOf(WinMMAxisNames, name[..1]);
                    if (axis >= 0) return new HostInput(name[1] == '+' ? HostInputType.AxisPositive : HostInputType.AxisNegative, (byte)axis);
                }
            }
            return default;
        }

        // The input that a capture should take: the strongest input now active that was
        // not active when the capture began.
        public static HostInput FindNewlyActive(HostDeviceKind kind, HostPadState now, HostPadState baseline)
        {
            if (!now.Connected) return default;
            uint buttons = now.Buttons & ~baseline.Buttons;
            if (buttons != 0) return new HostInput(HostInputType.Button, (byte)System.Numerics.BitOperations.TrailingZeroCount(buttons));
            int hat = now.Hat & ~baseline.Hat;
            if (hat != 0) return new HostInput(HostInputType.Hat, (byte)System.Numerics.BitOperations.TrailingZeroCount(hat));
            HostInput best = default;
            float strongest = 0.6f;
            for (int i = 0; i < HostPadState.AxisCount; i++)
            {
                float moved = now.Axes[i] - baseline.Axes[i];
                if (MathF.Abs(now.Axes[i]) < 0.6f || MathF.Abs(moved) < 0.5f || MathF.Abs(now.Axes[i]) <= strongest) continue;
                strongest = MathF.Abs(now.Axes[i]);
                best = new HostInput(now.Axes[i] > 0 ? HostInputType.AxisPositive : HostInputType.AxisNegative, (byte)i);
            }
            return best;
        }

        // Turns the last two axes into L2 and R2 travel, 0..1. The pads also report both
        // triggers as buttons, which tells which axis is which trigger: a pull of one alone
        // moves only its own axis. The result is the order to use from then on.
        internal static bool SonyTriggers(HostPadState state, bool swapped)
        {
            const float Moved = 0.02f;
            bool left = (state.Buttons >> SonyL2Button & 1) != 0, right = (state.Buttons >> SonyR2Button & 1) != 0;
            float first = (state.Axes[4] + 1f) * 0.5f, second = (state.Axes[5] + 1f) * 0.5f;
            if (!state.HasTriggerAxes)
            {
                first = left ? 1f : 0f;
                second = right ? 1f : 0f;
                swapped = false;
            }
            else if (left != right && first > Moved != second > Moved)
                swapped = left != first > Moved;
            state.Axes[4] = swapped ? second : first;
            state.Axes[5] = swapped ? first : second;
            state.Buttons &= ~(1u << SonyL2Button | 1u << SonyR2Button);
            return swapped;
        }
    }
}
