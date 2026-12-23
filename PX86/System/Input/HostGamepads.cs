using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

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
    public static class HostKeyboard
    {
        public static string NameOf(int virtualKey) => $"VK{virtualKey:X2}";

        public static int Parse(string? value)
        {
            if (value == null || value.Length != 4 || !value.StartsWith("VK", StringComparison.OrdinalIgnoreCase)) return 0;
            return int.TryParse(value.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int key) && key is > 0 and < 256 ? key : 0;
        }

        // Keys count only while one of this process's windows has the focus.
        public static bool HasFocus()
        {
            if (!OperatingSystem.IsWindows()) return false;
            IntPtr window = GetForegroundWindow();
            return window != IntPtr.Zero && GetWindowThreadProcessId(window, out uint process) != 0 && process == (uint)Environment.ProcessId;
        }

        public static bool IsDown(int virtualKey) => OperatingSystem.IsWindows() && (GetAsyncKeyState(virtualKey) & 0x8000) != 0;

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);

        [DllImport("user32.dll")]
        private static extern short GetAsyncKeyState(int key);
    }

    public static class HostGamepads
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

        // ---- Enumeration ----

        // Lists the connected pads. This probes every XInput slot and WinMM joystick id,
        // so it is for settings screens, not for per-frame input.
        public static List<HostGamepad> Enumerate()
        {
            List<HostGamepad> devices = new();
            if (!OperatingSystem.IsWindows()) return devices;
            HashSet<uint> xinputIds = new();
            for (int slot = 0; slot < 4; slot++)
            {
                if (!XInput.Connected(slot)) continue;
                devices.Add(new HostGamepad(XInputPrefix + slot, $"Xbox Controller {slot + 1} (XInput)"));
                if (XInput.TryGetVendorProduct(slot, out ushort vendor, out ushort product))
                    xinputIds.Add((uint)vendor << 16 | product);
            }
            Dictionary<uint, int> instances = new();
            for (int id = 0; id < WinMM.MaxJoysticks; id++)
            {
                if (!WinMM.TryGetDevice(id, out ushort vendor, out ushort product, out string name)) continue;
                uint vidPid = (uint)vendor << 16 | product;
                int instance = instances.GetValueOrDefault(vidPid);
                instances[vidPid] = instance + 1;
                // XInput pads also appear as WinMM joysticks (with merged triggers). Skip that view.
                if (xinputIds.Contains(vidPid) || (xinputIds.Count > 0 && !XInput.HasVendorQuery && name.Contains("XBOX", StringComparison.OrdinalIgnoreCase)))
                    continue;
                // Windows calls every Sony pad "Wireless Controller".
                name = JoystickKind(vendor, product) switch
                {
                    HostDeviceKind.DualShock4 => "PS4 Controller",
                    HostDeviceKind.DualSense => "PS5 Controller",
                    _ => name
                };
                if (instance > 0) name += $" {instance + 1}";
                devices.Add(new HostGamepad($"{WinMMPrefix}{vendor:X4}:{product:X4}:{instance}", name));
            }
            return devices;
        }

        // ---- Polling ----

        // A resolved device handle, kept by the caller so a poll does not re-enumerate.
        public sealed class Handle
        {
            public readonly string Id;
            public readonly HostDeviceKind Kind;
            private readonly int slot;
            private readonly ushort vendor, product;
            private readonly int instance;
            private int joystick = -1;
            private long retryAt;

            public Handle(string id)
            {
                Id = id;
                Kind = KindOf(id);
                if (Kind == HostDeviceKind.XInput)
                    slot = int.TryParse(id.AsSpan(XInputPrefix.Length), out int parsed) ? Math.Clamp(parsed, 0, 3) : 0;
                else if (Kind != HostDeviceKind.None)
                    (vendor, product, instance) = JoystickId(id);
            }

            public void Poll(HostPadState state)
            {
                if (!OperatingSystem.IsWindows()) { state.Clear(); return; }
                if (Kind == HostDeviceKind.XInput)
                {
                    XInput.Poll(slot, state);
                    return;
                }
                if (Kind == HostDeviceKind.None) { state.Clear(); return; }
                if (joystick >= 0 && PollJoystick(state)) return;
                // The joystick id of a device changes when pads are plugged in or removed.
                // Look it up again, at most twice a second while it is missing.
                state.Clear();
                long now = Environment.TickCount64;
                if (now < retryAt) return;
                retryAt = now + 500;
                joystick = WinMM.Find(vendor, product, instance);
                if (joystick >= 0) PollJoystick(state);
            }

            private bool PollJoystick(HostPadState state)
            {
                if (!WinMM.Poll(joystick, state)) return false;
                if (IsSony(Kind)) triggersSwapped = SonyTriggers(state, triggersSwapped);
                return true;
            }

            // R2 before L2, until a pull shows otherwise.
            private bool triggersSwapped = true;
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

        // ---- XInput ----
        private static unsafe class XInput
        {
            [StructLayout(LayoutKind.Sequential)]
            private struct State
            {
                public uint Packet;
                public ushort Buttons;
                public byte LeftTrigger, RightTrigger;
                public short LX, LY, RX, RY;
                // XInputGetStateEx writes one more DWORD than XInputGetState.
                public uint Reserved;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct CapabilitiesEx
            {
                public byte Type, SubType;
                public ushort Flags;
                public fixed byte Gamepad[12];
                public fixed byte Vibration[4];
                public ushort VendorId, ProductId, Revision;
                public uint Unknown;
            }

            // XInputGetStateEx (ordinal 100) is XInputGetState plus the Guide button (0x0400).
            private static readonly delegate* unmanaged[Stdcall]<uint, State*, uint> getState;
            private static readonly delegate* unmanaged[Stdcall]<uint, uint, uint, CapabilitiesEx*, uint> getCapabilitiesEx;

            static XInput()
            {
                if (!OperatingSystem.IsWindows()) return;
                foreach (string name in new[] { "xinput1_4.dll", "xinput1_3.dll", "xinput9_1_0.dll" })
                {
                    if (!NativeLibrary.TryLoad(name, out IntPtr library)) continue;
                    IntPtr stateEx = name == "xinput9_1_0.dll" ? IntPtr.Zero : GetProcAddress(library, (IntPtr)100);
                    if (stateEx != IntPtr.Zero)
                        getState = (delegate* unmanaged[Stdcall]<uint, State*, uint>)stateEx;
                    else if (NativeLibrary.TryGetExport(library, "XInputGetState", out IntPtr state))
                        getState = (delegate* unmanaged[Stdcall]<uint, State*, uint>)state;
                    // Ordinal 108 of xinput1_4 is XInputGetCapabilitiesEx, which reports USB ids.
                    if (name == "xinput1_4.dll")
                    {
                        IntPtr ex = GetProcAddress(library, (IntPtr)108);
                        if (ex != IntPtr.Zero) getCapabilitiesEx = (delegate* unmanaged[Stdcall]<uint, uint, uint, CapabilitiesEx*, uint>)ex;
                    }
                    if (getState != null) break;
                }
            }

            public static bool HasVendorQuery => getCapabilitiesEx != null;

            public static bool Connected(int slot)
            {
                if (getState == null) return false;
                State state;
                return getState((uint)slot, &state) == 0;
            }

            public static bool TryGetVendorProduct(int slot, out ushort vendor, out ushort product)
            {
                vendor = product = 0;
                if (getCapabilitiesEx == null) return false;
                CapabilitiesEx caps;
                if (getCapabilitiesEx(1, (uint)slot, 0, &caps) != 0) return false;
                vendor = caps.VendorId;
                product = caps.ProductId;
                return true;
            }

            public static void Poll(int slot, HostPadState pad)
            {
                State state;
                if (getState == null || getState((uint)slot, &state) != 0) { pad.Clear(); return; }
                ushort b = state.Buttons;
                pad.Connected = true;
                pad.Hat = (b & 0x0001) | (b & 0x0002) | (b & 0x0004) | (b & 0x0008);
                uint buttons = 0;
                if ((b & 0x1000) != 0) buttons |= 1u << 0;   // A
                if ((b & 0x2000) != 0) buttons |= 1u << 1;   // B
                if ((b & 0x4000) != 0) buttons |= 1u << 2;   // X
                if ((b & 0x8000) != 0) buttons |= 1u << 3;   // Y
                if ((b & 0x0100) != 0) buttons |= 1u << 4;   // LB
                if ((b & 0x0200) != 0) buttons |= 1u << 5;   // RB
                if ((b & 0x0020) != 0) buttons |= 1u << 6;   // Back
                if ((b & 0x0010) != 0) buttons |= 1u << 7;   // Start
                if ((b & 0x0040) != 0) buttons |= 1u << 8;   // LS click
                if ((b & 0x0080) != 0) buttons |= 1u << 9;   // RS click
                if ((b & 0x0400) != 0) buttons |= 1u << 10;  // Guide
                pad.Buttons = buttons;
                pad.Axes[0] = state.LX / 32767f;
                pad.Axes[1] = state.LY / 32767f;
                pad.Axes[2] = state.RX / 32767f;
                pad.Axes[3] = state.RY / 32767f;
                pad.Axes[4] = state.LeftTrigger / 255f;
                pad.Axes[5] = state.RightTrigger / 255f;
            }

            [DllImport("kernel32.dll")]
            private static extern IntPtr GetProcAddress(IntPtr module, IntPtr ordinal);
        }

        // ---- WinMM joysticks ----
        private static unsafe class WinMM
        {
            public const int MaxJoysticks = 16;

            [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
            private struct JoyCaps
            {
                public ushort Mid, Pid;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
                public uint XMin, XMax, YMin, YMax, ZMin, ZMax;
                public uint NumButtons, PeriodMin, PeriodMax;
                public uint RMin, RMax, UMin, UMax, VMin, VMax;
                public uint Caps, MaxAxes, NumAxes, MaxButtons;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string RegKey;
                [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string OemVxD;
            }

            [StructLayout(LayoutKind.Sequential)]
            private struct JoyInfoEx
            {
                public uint Size, Flags, X, Y, Z, R, U, V, Buttons, ButtonNumber, Pov, Reserved1, Reserved2;
            }

            // Axis ranges per joystick id, read with the device caps.
            private static readonly uint[][] ranges = new uint[MaxJoysticks][];
            private static readonly bool[] triggerAxes = new bool[MaxJoysticks];
            private const uint HasUAndV = 0x4 | 0x8;

            public static bool TryGetDevice(int id, out ushort vendor, out ushort product, out string name)
            {
                vendor = product = 0;
                name = string.Empty;
                JoyInfoEx info = new() { Size = (uint)sizeof(JoyInfoEx), Flags = 0xFF };
                if (joyGetPosEx((uint)id, ref info) != 0) return false;
                JoyCaps caps = default;
                if (joyGetDevCapsW((UIntPtr)id, ref caps, (uint)Marshal.SizeOf<JoyCaps>()) != 0) return false;
                vendor = caps.Mid;
                product = caps.Pid;
                ranges[id] = [caps.XMin, caps.XMax, caps.YMin, caps.YMax, caps.ZMin, caps.ZMax,
                    caps.RMin, caps.RMax, caps.UMin, caps.UMax, caps.VMin, caps.VMax];
                triggerAxes[id] = (caps.Caps & HasUAndV) == HasUAndV;
                name = OemName(vendor, product) ?? (string.IsNullOrWhiteSpace(caps.Name) ? "Game Controller" : caps.Name.Trim());
                return true;
            }

            public static int Find(ushort vendor, ushort product, int instance)
            {
                for (int id = 0; id < MaxJoysticks; id++)
                {
                    if (!TryGetDevice(id, out ushort v, out ushort p, out _) || v != vendor || p != product) continue;
                    if (instance-- == 0) return id;
                }
                return -1;
            }

            public static bool Poll(int id, HostPadState pad)
            {
                JoyInfoEx info = new() { Size = (uint)sizeof(JoyInfoEx), Flags = 0xFF };
                if (joyGetPosEx((uint)id, ref info) != 0) return false;
                if (ranges[id] == null && !TryGetDevice(id, out _, out _, out _)) return false;
                uint[] range = ranges[id];
                pad.Connected = true;
                pad.HasTriggerAxes = triggerAxes[id];
                pad.Buttons = info.Buttons;
                pad.Axes[0] = Normalize(info.X, range[0], range[1]);
                pad.Axes[1] = Normalize(info.Y, range[2], range[3]);
                pad.Axes[2] = Normalize(info.Z, range[4], range[5]);
                pad.Axes[3] = Normalize(info.R, range[6], range[7]);
                pad.Axes[4] = Normalize(info.U, range[8], range[9]);
                pad.Axes[5] = Normalize(info.V, range[10], range[11]);
                int hat = 0;
                if (info.Pov <= 36000)
                {
                    uint angle = info.Pov;
                    if (angle >= 31500 || angle <= 4500) hat |= 1;
                    if (angle >= 13500 && angle <= 22500) hat |= 2;
                    if (angle >= 22500 && angle <= 31500) hat |= 4;
                    if (angle >= 4500 && angle <= 13500) hat |= 8;
                }
                pad.Hat = hat;
                return true;
            }

            private static float Normalize(uint value, uint min, uint max)
            {
                if (max <= min) return 0f;
                return Math.Clamp((value - (float)min) * 2f / (max - min) - 1f, -1f, 1f);
            }

            // The product name Windows records for the pad's USB ids.
            private static string? OemName(ushort vendor, ushort product)
            {
                if (!OperatingSystem.IsWindows()) return null;
                string path = $@"System\CurrentControlSet\Control\MediaProperties\PrivateProperties\Joystick\OEM\VID_{vendor:X4}&PID_{product:X4}";
                try
                {
                    foreach (Microsoft.Win32.RegistryKey root in new[] { Microsoft.Win32.Registry.CurrentUser, Microsoft.Win32.Registry.LocalMachine })
                    {
                        using Microsoft.Win32.RegistryKey? key = root.OpenSubKey(path);
                        if (key?.GetValue("OEMName") is string name && name.Trim().Length > 0) return name.Trim();
                    }
                }
                catch (System.Security.SecurityException) { }
                catch (UnauthorizedAccessException) { }
                return null;
            }

            [DllImport("winmm.dll")]
            private static extern uint joyGetPosEx(uint id, ref JoyInfoEx info);

            [DllImport("winmm.dll", CharSet = CharSet.Unicode)]
            private static extern uint joyGetDevCapsW(UIntPtr id, ref JoyCaps caps, uint size);
        }
    }
}
