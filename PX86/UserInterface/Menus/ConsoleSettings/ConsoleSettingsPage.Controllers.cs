using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using PX86.Input;

namespace PX86.Menus.ConsoleSettings
{
    // Controller ports: the input-mode choice, one row per declared port, the device
    // picker and each port's binding layout. Pages declare ports with a ControllerLayout.
    public abstract partial class SettingsPage
    {
        private ControllerLayout? padLayout;
        private int configuringPort = -1;

        // Device picker: listed pads, the state each had when the list was read (a button
        // pressed after that picks the pad) and when the list is read again.
        private int pickerPort = -1;
        private List<HostGamepad> pickerDevices = new();
        private readonly List<(HostGamepads.Handle Handle, HostPadState Baseline, HostPadState Now)> pickerStates = new();
        private long pickerRefresh;

        // Binding capture from the port's pad.
        private int padCapturePort = -1, padCaptureControl = -1;
        private HostGamepads.Handle? padCaptureDevice;
        private readonly HostPadState padCaptureBaseline = new(), padCaptureNow = new();

        // Port rows use the standard input span: InputX to 463.
        private const float PortFieldWidth = 151, PortButtonWidth = 68, PortGap = 8;

        // Rows the page adds after InputMode; its keyboard layout is the template for each port's layout.
        private int padTemplateStart = -1;
        private bool bothInputs;

        // The input-mode choice at the top of a CONTROLLER section. Keyboard rows the page
        // adds after it should be visible only while KeyboardMode is true.
        protected void InputMode(ControllerLayout layout)
        {
            Choice(ControllerSettings.InputModeKey, "Input", ControllerSettings.KeyboardMode, [ControllerSettings.KeyboardMode, ControllerSettings.ControllersMode]);
            DeclarePorts(layout);
        }

        // For a page where the keyboard always works and a controller adds to it: no choice.
        private protected void KeyboardAndControllers(ControllerLayout layout)
        {
            bothInputs = true;
            DeclarePorts(layout);
        }

        private void DeclarePorts(ControllerLayout layout)
        {
            padLayout = layout;
            padTemplateStart = rows.Count;
            for (int port = 0; port < layout.Ports; port++)
            {
                Register(ControllerSettings.DeviceKey(port), string.Empty);
                Register(ControllerSettings.DeviceNameKey(port), string.Empty);
                Register(ControllerSettings.DeadZoneOffsetKey(port), "0");
                foreach (PadControl control in layout.Controls)
                    Register(ControllerSettings.BindingKey(port, control), string.Empty);
            }
        }

        // Every stored key of the declared ports, for a page that saves its keys explicitly.
        private protected IEnumerable<string> ControllerPortKeys()
        {
            if (padLayout == null) yield break;
            for (int port = 0; port < padLayout.Ports; port++)
            {
                yield return ControllerSettings.DeviceKey(port);
                yield return ControllerSettings.DeviceNameKey(port);
                foreach (PadControl control in padLayout.Controls)
                    yield return ControllerSettings.BindingKey(port, control);
            }
        }

        protected bool KeyboardMode => bothInputs || !ControllerSettings.IsControllers(Value(ControllerSettings.InputModeKey));
        protected bool ControllersMode => bothInputs || !KeyboardMode;

        // One row per declared port. Configure shows that port's layout below its row: the
        // page's own keyboard layout (same headings and positions) bound to the pad's inputs.
        // A keyboard key "key_<name>" binds the pad control whose key is "<name>".
        protected void ControllerPortRows()
        {
            if (padLayout == null || padTemplateStart < 0) throw new InvalidOperationException("InputMode must declare the controller layout first.");
            List<Row> template = rows.GetRange(padTemplateStart, rows.Count - padTemplateStart);
            for (int port = 0; port < padLayout.Ports; port++)
            {
                int index = port;
                AddRow(new Row { Type = Kind.ControllerPort, Label = $"Controller Port {port + 1}", DefaultNumber = port,
                    VisibleWhen = () => ControllersMode });
                Func<bool> visible = () => ControllersMode && configuringPort == index && PortDevice(index).Length > 0;
                PadLayoutRows(template, port, visible);
            }
        }

        // Only the choice of a controller, with its default layout: nothing to configure.
        private protected void ControllerRow(string label, Func<bool> visible) =>
            AddRow(new Row { Type = Kind.ControllerPort, Label = label, DefaultNumber = 0, PickOnly = true, VisibleWhen = visible });

        // One layout for the keyboard and for the pad of the first port, at the same positions. The
        // names are controls of the declared ports; their keys are stored as "key_<name>".
        private protected void ControlLayoutRows(Func<bool> keyboard, Func<bool> pad, Func<bool> enabled, int height, params (string Label, string Key, int X, int Y)[] controls)
        {
            PositionedBindings(keyboard, height, Array.ConvertAll(controls, control => (control.Label, "key_" + control.Key, control.X, control.Y)));
            rows[^1].EnabledWhen = enabled;
            AddRow(new Row { Type = Kind.PositionedBindings, Positions = controls, Height = height, PadPort = 0, VisibleWhen = pad, EnabledWhen = enabled });
        }

        // The pad control that a keyboard key plays, by the part of its setting after "key_".
        protected virtual string PadControlOfKey(string name) => name;

        // Plays the console with this controller in its first port, or with the keyboard when there
        // is none, and saves that. The layout gives the input for each button position in XInput
        // terms (PadControl.Default), so it fits every console; null is the console's own default.
        internal bool UseControls(HostGamepad? device, Func<string, string>? layout)
        {
            if (padLayout == null || bothInputs) return true;
            OnSelected();
            pending.Clear(); // Only the controls are saved here.
            SetChanged(ControllerSettings.InputModeKey, device == null ? ControllerSettings.KeyboardMode : ControllerSettings.ControllersMode);
            if (device is { } pad)
            {
                AssignDevice(0, pad);
                if (layout != null)
                    foreach (PadControl control in padLayout.Controls)
                        if (control.Default.Length != 0) Set(ControllerSettings.BindingKey(0, control), layout(control.Default));
            }
            else UseKeys(layout);
            OnDeselected();
            return pending.Count == 0;
        }

        private void SetChanged(string key, string value)
        {
            if (Value(key) != value) Set(key, value);
        }

        private void UseKeys(Func<string, string>? layout)
        {
            // Also the keys that have no row on the page, such as a second player's.
            Dictionary<string, string> initial = global::PX86.Settings.GetAllValuesFromString(defaultText);
            string[] keys = [.. defaults.Keys.Union(initial.Keys).Where(key => key.StartsWith("key_", StringComparison.Ordinal))];
            string?[] stored = global::PX86.Settings.GetValues(keys, ConsoleName);
            string Initial(string key) => initial.GetValueOrDefault(key, string.Empty);
            string Current(string key) => stored[Array.IndexOf(keys, key)] ?? Initial(key);
            void Change(string key, string value)
            {
                if (Current(key) != value) Set(key, value);
            }
            if (layout == null)
            {
                foreach (string key in keys) Change(key, Initial(key));
                return;
            }
            // Without a stick the D-pad moves, so it takes the keys for moving.
            bool stick = Array.Exists(padLayout!.Controls, control => control.Default == "LS Up");
            HashSet<string> used = new(StringComparer.OrdinalIgnoreCase);
            List<string> others = [];
            foreach (string key in keys)
            {
                int control = ControlIndex(PadControlOfKey(key[4..]));
                string slot = control < 0 ? string.Empty : padLayout.Controls[control].Default;
                if (slot.Length == 0) { others.Add(key); continue; }
                if (!stick && slot.StartsWith("D-Pad ", StringComparison.Ordinal)) slot = "LS " + slot[6..];
                string value = layout(slot);
                if (value.Length != 0) used.Add(value);
                Change(key, value);
            }
            // A key of the layout has no second job on the same console.
            foreach (string key in others)
                if (used.Contains(Current(key))) Change(key, string.Empty);
        }

        private void PadLayoutRows(List<Row> template, int port, Func<bool> visible)
        {
            if (padLayout == null) return;
            bool[] placed = new bool[padLayout.Controls.Length];
            string? heading = null;
            bool first = true;
            foreach (Row source in template)
            {
                if (source.Type == Kind.Heading) { heading = source.Label; continue; }
                if (source.Type != Kind.PositionedBindings) continue;
                List<(string Label, string Key, int X, int Y)> positions = new();
                foreach (var (label, key, x, y) in source.Positions)
                {
                    if (!key.StartsWith("key_", StringComparison.Ordinal)) continue;
                    int control = ControlIndex(key[4..]);
                    if (control < 0 || placed[control]) continue;
                    placed[control] = true;
                    positions.Add((label, padLayout.Controls[control].Key, x, y));
                }
                if (positions.Count == 0) continue;
                if (heading != null || first)
                    AddRow(new Row { Type = Kind.Heading, Label = first || heading == null ? "Controller Layout" : heading, Height = 28, VisibleWhen = visible });
                heading = null;
                first = false;
                AddRow(new Row { Type = Kind.PositionedBindings, Positions = positions.ToArray(), Height = source.Height,
                    PadPort = port, VisibleWhen = visible });
            }

            // PX86's own menus only use a stick as directions.
            if (padLayout.HasSticks && !bothInputs)
            {
                AddRow(new Row { Type = Kind.Slider, Key = ControllerSettings.DeadZoneOffsetKey(port), Label = "Dead Zone Offset",
                    Maximum = ControllerSettings.MaximumDeadZoneOffset, VisibleWhen = visible });
                AddRow(new Row { Type = Kind.Note, Label = "Raise this if turning a stick in a circle moves in a square.", Height = 24, VisibleWhen = visible });
                foreach (PadStick stick in padLayout.Sticks)
                {
                    Heading(stick.Name, visible);
                    Toggle(ControllerSettings.InvertXKey(port, stick), "Invert X-Axis", visible: visible);
                    Toggle(ControllerSettings.InvertYKey(port, stick), "Invert Y-Axis", visible: visible);
                }
            }
            AddRow(new Row { Type = Kind.Button, Label = "Default Bindings", Options = ["Restore"], VisibleWhen = visible,
                Callback = () => { CancelPadCapture(); ApplyPadDefaults(port); } });
        }

        private int ControlIndex(string key)
        {
            if (padLayout == null) return -1;
            for (int i = 0; i < padLayout.Controls.Length; i++)
                if (padLayout.Controls[i].Key == key) return i;
            return -1;
        }

        // Called after settings load: unknown stored mode words are read as their choice.
        private void NormalizeInputMode()
        {
            if (padLayout == null || bothInputs) return;
            string mode = Value(ControllerSettings.InputModeKey);
            string normalized = ControllerSettings.IsControllers(mode) ? ControllerSettings.ControllersMode : ControllerSettings.KeyboardMode;
            if (mode != normalized) Set(ControllerSettings.InputModeKey, normalized, false);
        }

        private void ResetControllerUI()
        {
            configuringPort = pickerPort = -1;
            pickerStates.Clear();
            CancelPadCapture();
        }

        private string PortDevice(int port) => Value(ControllerSettings.DeviceKey(port));

        private string PortCaption(int port)
        {
            if (PortDevice(port).Length == 0) return "Empty";
            string name = Value(ControllerSettings.DeviceNameKey(port));
            return name.Length > 0 ? name : "Controller";
        }

        private static UIRect PortField(float y) => new(InputX, y + 4, PortFieldWidth, 25);
        private static UIRect PortSetButton(float y) => new(InputX + PortFieldWidth + PortGap, y + 4, PortButtonWidth, 25);
        private static UIRect PortRemoveButton(float y) => new(InputX + PortFieldWidth + PortButtonWidth + PortGap * 2, y + 4, PortButtonWidth, 25);

        private void DrawControllerPort(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            int port = row.DefaultNumber;
            uint ink = enabled ? SecondaryText : MutedText;
            int labelFont = row.Label.Length >= 20 ? 9 : row.Label.Length >= 17 ? 10 : 11;
            canvas.DrawTextRight(row.Label + ":", LabelBounds(y), labelFont, false, ink);
            bool assigned = PortDevice(port).Length > 0;
            string caption = PortCaption(port);
            DrawField(canvas, PortField(y), caption, pickerPort == port, enabled && assigned, caption.Length > 20 ? 9 : 11);
            DrawSmallButton(canvas, PortSetButton(y), !assigned ? "Set" : row.PickOnly ? "Change" : configuringPort == port ? "Close" : "Configure", enabled);
            if (assigned) DrawSmallButton(canvas, PortRemoveButton(y), "Remove", enabled);
        }

        private void ControllerPortPressed(Row row, float x, float y, float rowY)
        {
            int port = row.DefaultNumber;
            CancelPadCapture();
            if (PortDevice(port).Length > 0 && Contains(PortRemoveButton(rowY), x, y))
            {
                Set(ControllerSettings.DeviceKey(port), string.Empty);
                Set(ControllerSettings.DeviceNameKey(port), string.Empty);
                if (configuringPort == port) configuringPort = -1;
                return;
            }
            if (!Contains(PortSetButton(rowY), x, y)) return;
            if (PortDevice(port).Length > 0 && !row.PickOnly)
                configuringPort = configuringPort == port ? -1 : port;
            else
                OpenPicker(port);
        }

        // ---- Device picker ----

        private void OpenPicker(int port)
        {
            pickerPort = port;
            pickerRefresh = 0;
            RefreshPicker();
        }

        private void ClosePicker()
        {
            pickerPort = -1;
            pickerStates.Clear();
        }

        // Enumeration probes every device id (tens of ms), so the list is read once a second, not per frame.
        private void RefreshPicker()
        {
            long now = Stopwatch.GetTimestamp();
            if (now < pickerRefresh) return;
            pickerRefresh = now + Stopwatch.Frequency;
            List<HostGamepad> devices = HostGamepads.Enumerate();
            List<(HostGamepads.Handle, HostPadState, HostPadState)> states = new();
            foreach (HostGamepad device in devices)
            {
                var previous = pickerStates.Find(state => state.Handle.Id == device.Id);
                if (previous.Handle != null) { states.Add(previous); continue; }
                HostGamepads.Handle handle = new(device.Id);
                HostPadState baseline = new();
                handle.Poll(baseline);
                states.Add((handle, baseline, new HostPadState()));
            }
            pickerDevices = devices;
            pickerStates.Clear();
            pickerStates.AddRange(states);
        }

        private int PickerPortOf(string id)
        {
            if (padLayout == null) return -1;
            for (int port = 0; port < padLayout.Ports; port++)
                if (PortDevice(port) == id) return port;
            return -1;
        }

        private void AssignDevice(int port, HostGamepad device)
        {
            if (padLayout == null) return;
            // A pad lives in one port: picking it for another port moves it.
            int previous = PickerPortOf(device.Id);
            if (previous >= 0 && previous != port)
            {
                Set(ControllerSettings.DeviceKey(previous), string.Empty);
                Set(ControllerSettings.DeviceNameKey(previous), string.Empty);
                if (configuringPort == previous) configuringPort = -1;
            }
            Set(ControllerSettings.DeviceKey(port), device.Id);
            Set(ControllerSettings.DeviceNameKey(port), device.Name);
            ApplyPadDefaults(port);
            ClosePicker();
        }

        private void ApplyPadDefaults(int port)
        {
            if (padLayout == null) return;
            HostDeviceKind kind = HostGamepads.KindOf(PortDevice(port));
            Set(ControllerSettings.DeadZoneOffsetKey(port), "0");
            foreach (PadControl control in padLayout.Controls)
                Set(ControllerSettings.BindingKey(port, control), HostGamepads.DefaultFor(kind, control.Default));
        }

        private UIRect PickerBounds()
        {
            Row? row = rows.Find(item => item.Type == Kind.ControllerPort && item.DefaultNumber == pickerPort);
            float rowY = row == null || row.Top < 0 ? ContentBounds.Y : ContentBounds.Y + row.Top - displayedScroll;
            int lines = Math.Max(1, Math.Min(pickerDevices.Count, 6));
            float height = lines * 25;
            float top = rowY + 31;
            if (top + height > ContentBounds.Y + ContentBounds.Height) top = rowY - height - 2;
            top = Math.Clamp(top, ContentBounds.Y, ContentBounds.Y + ContentBounds.Height - height);
            return new UIRect(InputX, top, 303, height);
        }

        private void DrawPicker(UIRenderContext canvas)
        {
            UIRect bounds = PickerBounds();
            canvas.Fill(bounds, Field, 5);
            canvas.DrawLine(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y, Accent);
            canvas.DrawLine(bounds.X, bounds.Y + bounds.Height - 1, bounds.X + bounds.Width, bounds.Y + bounds.Height - 1, Divider);
            if (pickerDevices.Count == 0)
            {
                canvas.DrawText("  No controllers detected", new UIRect(bounds.X + 7, bounds.Y + 3, bounds.Width - 14, 20), 10, false, MutedText, true);
                return;
            }
            for (int i = 0; i < Math.Min(pickerDevices.Count, 6); i++)
            {
                float y = bounds.Y + i * 25;
                HostGamepad device = pickerDevices[i];
                int owner = PickerPortOf(device.Id);
                bool active = i < pickerStates.Count && pickerStates[i].Now.Connected &&
                    HostGamepads.FindNewlyActive(pickerStates[i].Handle.Kind, pickerStates[i].Now, pickerStates[i].Baseline).Type != HostInputType.None;
                if (active) canvas.Tint(new UIRect(bounds.X + 2, y + 1, bounds.Width - 4, 23), Accent, 63);
                canvas.DrawText("  " + device.Name, new UIRect(bounds.X + 7, y + 3, bounds.Width - 90, 20), 10, false, owner == pickerPort ? MainText : SecondaryText, true);
                if (owner >= 0)
                    canvas.DrawTextRight(owner == pickerPort ? "This port" : $"Port {owner + 1}", new UIRect(bounds.X + bounds.Width - 86, y + 3, 78, 20), 9, false, MutedText);
            }
        }

        private bool PickerPointerDown(float x, float y)
        {
            UIRect bounds = PickerBounds();
            if (!Contains(bounds, x, y)) { ClosePicker(); return true; }
            int index = (int)((y - bounds.Y) / 25);
            if (index >= 0 && index < Math.Min(pickerDevices.Count, 6))
                AssignDevice(pickerPort, pickerDevices[index]);
            return true;
        }

        // A press on a listed pad picks it, so the player can choose by the pad in hand.
        private void PollPicker()
        {
            RefreshPicker();
            for (int i = 0; i < pickerStates.Count && i < pickerDevices.Count; i++)
            {
                var (handle, baseline, now) = pickerStates[i];
                handle.Poll(now);
                if (!now.Connected) continue;
                uint pressed = now.Buttons & ~baseline.Buttons;
                if (pressed != 0 || (now.Hat & ~baseline.Hat) != 0) { AssignDevice(pickerPort, pickerDevices[i]); return; }
                // Release a button that was held when the list was read, so it can pick later.
                baseline.Buttons &= now.Buttons;
                baseline.Hat &= now.Hat;
            }
        }

        // ---- Binding capture ----

        private bool PadCapturing(int port, string key) => padCapturePort == port && padCaptureControl == ControlIndex(key);

        private string PadBindingCaption(int port, string key)
        {
            int control = ControlIndex(key);
            if (padLayout == null || control < 0) return string.Empty;
            if (padCapturePort == port && padCaptureControl == control)
            {
                long remaining = Math.Max(0, captureDeadline - Stopwatch.GetTimestamp());
                return $"Press... {Math.Max(1, (int)Math.Ceiling(remaining / (double)Stopwatch.Frequency))}s";
            }
            string value = Value(ControllerSettings.BindingKey(port, padLayout.Controls[control]));
            // A keyboard key bound to a pad control shows its key name.
            return value.Length == 0 ? "[none]" : HostKeyboard.Parse(value) != 0 ? KeyCaption(value) : value;
        }

        private void BeginPadCapture(int port, string key)
        {
            int control = ControlIndex(key);
            if (control < 0) return;
            editing = null;
            capturing = null;
            padCapturePort = port;
            padCaptureControl = control;
            padCaptureDevice = new HostGamepads.Handle(PortDevice(port));
            padCaptureDevice.Poll(padCaptureBaseline);
            captureDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 5;
        }

        private void CancelPadCapture()
        {
            padCapturePort = padCaptureControl = -1;
            padCaptureDevice = null;
        }

        private void PollPadCapture()
        {
            if (padCaptureDevice == null || padLayout == null) return;
            if (Stopwatch.GetTimestamp() >= captureDeadline) { CancelPadCapture(); return; }
            padCaptureDevice.Poll(padCaptureNow);
            if (!padCaptureNow.Connected) return;
            HostInput input = HostGamepads.FindNewlyActive(padCaptureDevice.Kind, padCaptureNow, padCaptureBaseline);
            if (input.Type == HostInputType.None)
            {
                // Inputs held when the capture began count once they are released.
                padCaptureBaseline.Buttons &= padCaptureNow.Buttons;
                padCaptureBaseline.Hat &= padCaptureNow.Hat;
                for (int i = 0; i < HostPadState.AxisCount; i++)
                    if (MathF.Abs(padCaptureNow.Axes[i] - padCaptureBaseline.Axes[i]) < 0.1f || MathF.Abs(padCaptureNow.Axes[i]) < 0.2f)
                        padCaptureBaseline.Axes[i] = padCaptureNow.Axes[i];
                return;
            }
            Set(ControllerSettings.BindingKey(padCapturePort, padLayout.Controls[padCaptureControl]), HostGamepads.NameOf(padCaptureDevice.Kind, input));
            CancelPadCapture();
        }

        // While capturing, a pad input or a keyboard key binds the control, so a control
        // the pad lacks can still be played. Escape cancels; Backspace or Delete clears it.
        private bool PadCaptureKey(int key)
        {
            if (padCaptureDevice == null || padLayout == null) return false;
            string binding = ControllerSettings.BindingKey(padCapturePort, padLayout.Controls[padCaptureControl]);
            if (key == 8 || key == 46) Set(binding, string.Empty);
            else if (key != 27 && key is > 0 and < 256) Set(binding, HostKeyboard.NameOf(key));
            CancelPadCapture();
            return true;
        }

        private void PollControllerUI()
        {
            if (pickerPort >= 0) PollPicker();
            if (padCaptureDevice != null) PollPadCapture();
        }
    }
}
