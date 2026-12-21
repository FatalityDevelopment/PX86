using System;
using System.Diagnostics;
using PX86.Menus;

namespace PX86.Input
{
    // Input for PX86's own menus, configured in System Settings. The keyboard always
    // works; a controller in the port works beside it.
    internal sealed class MenuInput
    {
        // Ordered as NavigationCommand. The stick moves the same way as the D-pad.
        private const int Commands = 6, Directions = 4;
        public static readonly ControllerLayout Pad = new("Menu", 1,
            new PadControl("Up", "menu_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "menu_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "menu_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "menu_right", "D-Pad", "D-Pad Right"),
            new PadControl("Select", "menu_select", "Buttons", "A"),
            new PadControl("Back", "menu_back", "Buttons", "B"),
            new PadControl("Up", "menu_stick_up", "Stick", "LS Up", true),
            new PadControl("Down", "menu_stick_down", "Stick", "LS Down", true),
            new PadControl("Left", "menu_stick_left", "Stick", "LS Left", true),
            new PadControl("Right", "menu_stick_right", "Stick", "LS Right", true));

        private static readonly long RepeatDelay = Stopwatch.Frequency * 2 / 5, RepeatInterval = Stopwatch.Frequency / 9;

        private readonly ControllerPorts ports = new(null, Pad);
        private readonly int[] keys = new int[Commands];
        private uint previous;
        private bool awaitRelease = true;
        private int held = -1;
        private long repeatAt;

        public MenuInput()
        {
            LoadKeys();
            Settings.SystemInputUpdated += LoadKeys;
        }

        private void LoadKeys()
        {
            string[] names = new string[Commands];
            for (int i = 0; i < Commands; i++) names[i] = "key_" + Pad.Controls[i].Key;
            string?[] stored = Settings.GetValues(names);
            string?[] initial = Settings.GetValuesFromString(names, ApplicationSettingsPage.DefaultSettings);
            for (int i = 0; i < Commands; i++) keys[i] = HostKeyboard.Parse(stored[i] ?? initial[i]);
        }

        public NavigationCommand FromKey(int key)
        {
            if (key == 0) return NavigationCommand.None;
            int index = Array.IndexOf(keys, key);
            if (index >= 0) return NavigationCommand.Up + index;
            return key switch
            {
                0x21 => NavigationCommand.PageUp,
                0x22 => NavigationCommand.PageDown,
                0x24 => NavigationCommand.First,
                0x23 => NavigationCommand.Last,
                0x09 => HostKeyboard.IsDown(0x10) ? NavigationCommand.PreviousArea : NavigationCommand.NextArea,
                _ => NavigationCommand.None
            };
        }

        // The command that starts now, or the held direction when it repeats.
        public NavigationCommand Poll(bool suspended)
        {
            if (!ports.Connected(0)) return NavigationCommand.None;
            ports.Poll();
            ulong raw = ports.Pressed(0);
            uint pressed = (uint)(raw & ((1u << Commands) - 1) | raw >> Commands & ((1u << Directions) - 1));
            return Step(pressed, suspended || !HostKeyboard.HasFocus(), Stopwatch.GetTimestamp());
        }

        // While suspended (a binding capture or another program has the pad) nothing
        // counts until every button is released again.
        internal NavigationCommand Step(uint pressed, bool suspended, long now)
        {
            if (suspended) awaitRelease = true;
            if (awaitRelease)
            {
                previous = pressed;
                held = -1;
                if (!suspended && pressed == 0) awaitRelease = false;
                return NavigationCommand.None;
            }
            uint started = pressed & ~previous;
            previous = pressed;
            if (started != 0)
            {
                // A button wins over a direction that starts with it.
                int index = System.Numerics.BitOperations.TrailingZeroCount(started >> Directions != 0
                    ? started >> Directions << Directions : started);
                held = index < Directions ? index : -1;
                repeatAt = now + RepeatDelay;
                return NavigationCommand.Up + index;
            }
            if (held < 0) return NavigationCommand.None;
            if ((pressed >> held & 1) == 0)
            {
                held = -1;
                return NavigationCommand.None;
            }
            if (now < repeatAt) return NavigationCommand.None;
            repeatAt = now + RepeatInterval;
            return NavigationCommand.Up + held;
        }
    }
}
