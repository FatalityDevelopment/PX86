using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace PX86.Input
{
    // One input of an emulated controller. Default names a host input in XInput terms
    // (see HostGamepads); a generic HID pad gets the translated default. Analog controls
    // keep their 0..1 level; every control also reads as pressed at half travel.
    public sealed record PadControl(string Label, string Key, string Group, string Default, bool Analog = false);

    // An analog stick of an emulated controller: its name, its settings key and the
    // layout indexes of its four direction controls.
    public sealed record PadStick(string Name, string Key, int Up, int Down, int Left, int Right);

    // A console's controller ports: how many, and the controller plugged into each.
    // Declared once per console beside its settings page; the settings UI, the stored
    // settings and the emulator's input path are all built from it.
    public sealed class ControllerLayout
    {
        public readonly string Name;
        public readonly int Ports;
        public readonly PadControl[] Controls;
        public readonly PadStick[] Sticks;

        // How far a stick's axes run past a round host stick's. 1 = the console's stick
        // reports the same circle. A DualShock's axes reach their end before the stick
        // reaches its rim, so a full diagonal reads full on both axes: DualShockRange.
        public float StickRange { get; init; } = 1f;
        public const float DualShockRange = 1.41421356f;

        public ControllerLayout(string name, int ports, params PadControl[] controls)
        {
            if (ports < 1 || ports > 8) throw new ArgumentOutOfRangeException(nameof(ports));
            if (controls.Length == 0 || controls.Length > 64) throw new ArgumentOutOfRangeException(nameof(controls));
            Name = name;
            Ports = ports;
            Controls = controls;
            List<PadStick> sticks = new();
            foreach (var (host, key) in new[] { ("LS", "left_stick"), ("RS", "right_stick") })
            {
                int Direction(string name) => Array.FindIndex(controls, control => control.Analog && control.Default == host + " " + name);
                int up = Direction("Up"), down = Direction("Down"), left = Direction("Left"), right = Direction("Right");
                if (up >= 0 && down >= 0 && left >= 0 && right >= 0)
                    sticks.Add(new PadStick(controls[up].Group, key, up, down, left, right));
            }
            Sticks = sticks.ToArray();
        }

        public bool HasSticks => Sticks.Length != 0;

        public int IndexOf(string key)
        {
            for (int i = 0; i < Controls.Length; i++)
                if (Controls[i].Key == key) return i;
            throw new ArgumentException($"Unknown pad control '{key}'.", nameof(key));
        }
    }

    // Settings keys and values shared by the settings page and the emulator.
    public static class ControllerSettings
    {
        public const string InputModeKey = "input_mode";
        public const string KeyboardMode = "Keyboard (1-Player Only)";
        public const string ControllersMode = "Controllers";

        public const int MaximumDeadZoneOffset = 50;

        public static string DeviceKey(int port) => $"pad{port + 1}_device";
        public static string DeviceNameKey(int port) => $"pad{port + 1}_name";
        public static string DeadZoneOffsetKey(int port) => $"pad{port + 1}_dead_zone_offset";
        public static string InvertXKey(int port, PadStick stick) => $"pad{port + 1}_{stick.Key}_invert_x";
        public static string InvertYKey(int port, PadStick stick) => $"pad{port + 1}_{stick.Key}_invert_y";
        public static string BindingKey(int port, PadControl control) => $"pad{port + 1}_{control.Key}";

        // Earlier pages stored other words for these choices; anything but Controllers is keyboard.
        public static bool IsControllers(string? mode) =>
            string.Equals(mode, ControllersMode, StringComparison.Ordinal) || string.Equals(mode, "Controller", StringComparison.Ordinal);

        public static bool UsesControllers(string console) =>
            IsControllers(Settings.GetString(InputModeKey, console));
    }

    // The emulator side: reads the port settings, polls the plugged-in host pads and
    // gives each port's controls as a pressed mask and 0..1 levels, indexed like
    // ControllerLayout.Controls. Settings are re-read when the console's settings are saved.
    public sealed class ControllerPorts
    {
        private sealed class Port
        {
            public HostGamepads.Handle? Device;
            public HostInput[] Inputs = [];
            public bool[] Triggers = [];
            public int[] Keys = [];
            public readonly HostPadState Host = new();
            public ulong Pressed;
            public float[] Values = [];
            public float DeadZoneOffset;
        }

        private sealed class Config
        {
            public bool Controllers;
            public Port[] Ports = [];
            public bool Keys;
        }

        private readonly string? console;
        public readonly ControllerLayout Layout;
        private volatile Config config = new();
        private long nextPoll;
        private static readonly long PollInterval = Stopwatch.Frequency / 1000;

        // A null console reads the system settings (PX86's own menus), whose ports work
        // beside the keyboard instead of replacing it.
        public ControllerPorts(string? console, ControllerLayout layout)
        {
            this.console = console;
            Layout = layout;
            Load();
            if (console == null)
            {
                Settings.SystemInputUpdated += Load;
                return;
            }
            Settings.ConsoleSettingsUpdated += name =>
            {
                if (string.Equals(name, this.console, StringComparison.OrdinalIgnoreCase)) Load();
            };
        }

        public int Count => Layout.Ports;

        // Controllers mode: the keyboard does not drive the pad, the ports do.
        public bool Active => config.Controllers;

        public bool Connected(int port)
        {
            Config current = config;
            return current.Controllers && (uint)port < (uint)current.Ports.Length && current.Ports[port].Device != null;
        }

        public void Load()
        {
            Dictionary<string, string> stored = Settings.GetAllValues(console);
            Config next = new()
            {
                Controllers = console == null || ControllerSettings.IsControllers(stored.GetValueOrDefault(ControllerSettings.InputModeKey)),
                Ports = new Port[Layout.Ports]
            };
            for (int port = 0; port < Layout.Ports; port++)
            {
                Port state = new() { Values = new float[Layout.Controls.Length] };
                next.Ports[port] = state;
                string device = stored.GetValueOrDefault(ControllerSettings.DeviceKey(port), string.Empty);
                HostDeviceKind kind = HostGamepads.KindOf(device);
                if (kind == HostDeviceKind.None) continue;
                state.Device = new HostGamepads.Handle(device);
                state.DeadZoneOffset = int.TryParse(stored.GetValueOrDefault(ControllerSettings.DeadZoneOffsetKey(port)), out int offset)
                    ? Math.Clamp(offset, 0, ControllerSettings.MaximumDeadZoneOffset) / 100f : 0f;
                state.Inputs = new HostInput[Layout.Controls.Length];
                state.Triggers = new bool[Layout.Controls.Length];
                state.Keys = new int[Layout.Controls.Length];
                for (int i = 0; i < Layout.Controls.Length; i++)
                {
                    PadControl control = Layout.Controls[i];
                    string name = stored.TryGetValue(ControllerSettings.BindingKey(port, control), out string? value)
                        ? value : HostGamepads.DefaultFor(kind, control.Default);
                    state.Keys[i] = HostKeyboard.Parse(name);
                    if (state.Keys[i] != 0) { next.Keys = true; continue; }
                    state.Inputs[i] = HostGamepads.Parse(kind, name);
                    state.Triggers[i] = HostGamepads.IsTriggerAxis(kind, state.Inputs[i]);
                }
                // An inverted axis: its two directions trade inputs.
                foreach (PadStick stick in Layout.Sticks)
                {
                    if (stored.GetValueOrDefault(ControllerSettings.InvertXKey(port, stick)) == "1") Swap(state, stick.Left, stick.Right);
                    if (stored.GetValueOrDefault(ControllerSettings.InvertYKey(port, stick)) == "1") Swap(state, stick.Up, stick.Down);
                }
            }
            config = next;
            Interlocked.Exchange(ref nextPoll, 0);
        }

        private static void Swap(Port port, int first, int second)
        {
            (port.Inputs[first], port.Inputs[second]) = (port.Inputs[second], port.Inputs[first]);
            (port.Triggers[first], port.Triggers[second]) = (port.Triggers[second], port.Triggers[first]);
            (port.Keys[first], port.Keys[second]) = (port.Keys[second], port.Keys[first]);
        }

        // Reads the plugged-in pads. Call where the emulated hardware samples its
        // controllers; repeated calls within a millisecond reuse the last reading.
        public void Poll()
        {
            Config current = config;
            if (!current.Controllers) return;
            long now = Stopwatch.GetTimestamp();
            long due = Volatile.Read(ref nextPoll);
            if (now < due || Interlocked.CompareExchange(ref nextPoll, now + PollInterval, due) != due) return;
            bool keys = current.Keys && HostKeyboard.HasFocus();
            foreach (Port port in current.Ports)
            {
                if (port.Device == null) continue;
                port.Device.Poll(port.Host);
                ulong pressed = 0;
                for (int i = 0; i < port.Values.Length; i++)
                {
                    float value = port.Keys[i] != 0 ? (keys && HostKeyboard.IsDown(port.Keys[i]) ? 1f : 0f) :
                        port.Host.Connected ? port.Host.Value(port.Inputs[i], port.Triggers[i]) : 0f;
                    port.Values[i] = value;
                    if (value >= 0.5f) pressed |= 1UL << i;
                }
                Volatile.Write(ref port.Pressed, pressed);
            }
        }

        // Control bits (by layout index) held on this port; 0 for an empty port.
        public ulong Pressed(int port)
        {
            Config current = config;
            return current.Controllers && (uint)port < (uint)current.Ports.Length ? Volatile.Read(ref current.Ports[port].Pressed) : 0;
        }

        public bool IsPressed(int port, int control) => (Pressed(port) >> control & 1) != 0;

        // A control's 0..1 level.
        public float Value(int port, int control)
        {
            Config current = config;
            if (!current.Controllers || (uint)port >= (uint)current.Ports.Length) return 0f;
            float[] values = current.Ports[port].Values;
            return (uint)control < (uint)values.Length ? values[control] : 0f;
        }

        // A stick axis from its two direction controls, -1..1. A game that drops the start
        // of each axis on its own flattens a stick's circle into a square; the port's dead
        // zone offset starts every deflected axis past that point instead.
        public float Axis(int port, int negative, int positive)
        {
            float axis = Math.Clamp((Value(port, positive) - Value(port, negative)) * Layout.StickRange, -1f, 1f);
            Config current = config;
            float offset = (uint)port < (uint)current.Ports.Length ? current.Ports[port].DeadZoneOffset : 0f;
            return offset == 0f || axis == 0f ? axis : MathF.CopySign(offset + (1f - offset) * MathF.Abs(axis), axis);
        }

        // A stick axis as a centered byte: 0x80 at rest, 0x01..0xFF at full deflection.
        public byte AxisByte(int port, int negative, int positive)
        {
            float axis = Axis(port, negative, positive);
            return (byte)Math.Clamp(128 + (int)MathF.Round(axis * 127f), 1, 255);
        }

        // A 0..1 level as a byte.
        public byte LevelByte(int port, int control) => (byte)Math.Clamp((int)MathF.Round(Value(port, control) * 255f), 0, 255);

        // Maps the pressed controls to a console's button bits: buttons[i] is the bit for control i.
        public uint Buttons(int port, ReadOnlySpan<uint> buttons)
        {
            ulong pressed = Pressed(port);
            uint result = 0;
            while (pressed != 0)
            {
                int index = System.Numerics.BitOperations.TrailingZeroCount(pressed);
                pressed &= pressed - 1;
                if (index < buttons.Length) result |= buttons[index];
            }
            return result;
        }
    }
}
