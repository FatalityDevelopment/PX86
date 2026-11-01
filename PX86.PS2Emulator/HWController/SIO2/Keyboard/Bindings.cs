using PX86;
using System.Collections.Generic;

namespace PX86.PS2Emulator.HWController.SIO2
{
    // Digital controls retain the protocol's button bits. Stick directions and
    // the Analog button are host actions, not additional protocol buttons.
    public enum PadControl : uint
    {
        Select = (uint)PadButton.Select,
        L3 = (uint)PadButton.L3,
        R3 = (uint)PadButton.R3,
        Start = (uint)PadButton.Start,
        DPadUp = (uint)PadButton.Up,
        DPadRight = (uint)PadButton.Right,
        DPadDown = (uint)PadButton.Down,
        DPadLeft = (uint)PadButton.Left,
        L2 = (uint)PadButton.L2,
        R2 = (uint)PadButton.R2,
        L1 = (uint)PadButton.L1,
        R1 = (uint)PadButton.R1,
        Triangle = (uint)PadButton.Triangle,
        Circle = (uint)PadButton.Circle,
        Cross = (uint)PadButton.Cross,
        Square = (uint)PadButton.Square,
        LeftStickUp = 1u << 16,
        LeftStickDown = 1u << 17,
        LeftStickLeft = 1u << 18,
        LeftStickRight = 1u << 19,
        RightStickUp = 1u << 20,
        RightStickDown = 1u << 21,
        RightStickLeft = 1u << 22,
        RightStickRight = 1u << 23,
        AnalogButton = 1u << 24,
    }

    public static class KeyboardPadBindings
    {
        // Customize defaults here. Names are case-insensitive; one key can drive
        // multiple controls. Runtime changes: KeyboardPad.Bind(control, key).
        public static Dictionary<PadControl, string> CreateDefaults() => new()
        {
            [PadControl.Triangle] = "I",
            [PadControl.Square] = "J",
            [PadControl.Cross] = "K",
            [PadControl.Circle] = "L",

            [PadControl.R1] = "U",
            [PadControl.R2] = "O",
            [PadControl.R3] = "H",
            [PadControl.L1] = "E",
            [PadControl.L2] = "Q",
            [PadControl.L3] = "F",

            [PadControl.LeftStickUp] = "W",
            [PadControl.LeftStickDown] = "S",
            [PadControl.LeftStickLeft] = "A",
            [PadControl.LeftStickRight] = "D",
            [PadControl.RightStickUp] = "NumPad5",
            [PadControl.RightStickDown] = "NumPad2",
            [PadControl.RightStickLeft] = "NumPad1",
            [PadControl.RightStickRight] = "NumPad3",

            [PadControl.Start] = "Enter",
            [PadControl.Select] = "Backspace",
            [PadControl.AnalogButton] = "Home",

            [PadControl.DPadUp] = "Up",
            [PadControl.DPadDown] = "Down",
            [PadControl.DPadLeft] = "Left",
            [PadControl.DPadRight] = "Right",
        };
    }
}
