namespace PX86.PS2Emulator.HWController.SIO2
{
    // Shared by all Win32 renderer windows. Physical numpad keys keep their
    // names with Num Lock off and never become D-pad arrows or Analog/Home.
    public static class KeyboardPadKeyNames
    {
        public static string? FromWindowsKey(int virtualKey, int scanCode, bool extended)
        {
            if (!extended)
            {
                string? numpad = scanCode switch
                {
                    0x52 => "NumPad0", 0x4F => "NumPad1", 0x50 => "NumPad2",
                    0x51 => "NumPad3", 0x4B => "NumPad4", 0x4C => "NumPad5",
                    0x4D => "NumPad6", 0x47 => "NumPad7", 0x48 => "NumPad8",
                    0x49 => "NumPad9", 0x53 => "Decimal", _ => null,
                };
                if (numpad != null) return numpad;
            }
            if (virtualKey >= 'A' && virtualKey <= 'Z' || virtualKey >= '0' && virtualKey <= '9')
                return ((char)virtualKey).ToString();
            if (virtualKey >= 0x60 && virtualKey <= 0x69) return "NumPad" + (virtualKey - 0x60);
            if (virtualKey >= 0x70 && virtualKey <= 0x87) return "F" + (virtualKey - 0x6F);
            return virtualKey switch
            {
                0x08 => "Backspace", 0x09 => "Tab", 0x0D => extended ? "NumPadEnter" : "Enter",
                0x10 => scanCode == 0x36 ? "RightShift" : "LeftShift",
                0x11 => extended ? "RightControl" : "LeftControl",
                0x12 => extended ? "RightAlt" : "LeftAlt",
                0x1B => "Escape", 0x20 => "Space", 0x21 => "PageUp", 0x22 => "PageDown",
                0x23 => "End", 0x24 => "Home", 0x25 => "Left", 0x26 => "Up",
                0x27 => "Right", 0x28 => "Down", 0x2D => "Insert", 0x2E => "Delete",
                0x6A => "Multiply", 0x6B => "Add", 0x6D => "Subtract",
                0x6E => "Decimal", 0x6F => "Divide",
                0xA0 => "LeftShift", 0xA1 => "RightShift",
                0xA2 => "LeftControl", 0xA3 => "RightControl",
                0xA4 => "LeftAlt", 0xA5 => "RightAlt",
                0x14 => "CapsLock", 0x90 => "NumLock", 0x91 => "ScrollLock",
                0x13 => "Pause", 0x2C => "PrintScreen",
                0x5B => "LeftWindows", 0x5C => "RightWindows", 0x5D => "Application",
                0xBA => "Semicolon", 0xBB => "Equals", 0xBC => "Comma", 0xBD => "Minus",
                0xBE => "Period", 0xBF => "Slash", 0xC0 => "Backquote", 0xDB => "LeftBracket",
                0xDC => "Backslash", 0xDD => "RightBracket", 0xDE => "Quote", 0xE2 => "NonUsBackslash",
                _ => null,
            };
        }
    }
}
