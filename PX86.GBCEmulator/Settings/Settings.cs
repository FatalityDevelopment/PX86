using PX86.Input;
using System;
namespace PX86.Menus.ConsoleSettings
{
    public sealed class GameBoyColor : ConsoleSettingsPage
    {
        public const string Console = "GameBoy Color";
        public const string DefaultSettings = """
        fps_limiter_enabled = 1
        graphics_mode = None
        output_size = Fit to Window
        volume = 100
        key_a = K
        key_b = J
        key_start = Enter
        key_select = Backspace
        key_dpad_up = W
        key_dpad_down = S
        key_dpad_left = A
        key_dpad_right = D
        """;

        private bool customizeKeys;

        // The handheld's built-in controls, as one port.
        public static readonly ControllerLayout Pad = new("Built-in Controls", 1,
            new PadControl("A", "a", "Buttons", "B"),
            new PadControl("B", "b", "Buttons", "A"),
            new PadControl("Select", "select", "Buttons", "Back"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"));

        private string[] OutputSizes() => BuildOutputSizes(160, 144);

        public GameBoyColor() : base(Console, "Game Boy Color Settings")
        {
            Section("Controller");
            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys, captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller Layout", () => customizeKeys && KeyboardMode);
            PositionedBindings(() => customizeKeys && KeyboardMode, 218,
                ("Select", "key_select", 152, 43),
                ("Start", "key_start", 240, 43),
                ("Up", "key_dpad_up", 105, 85),
                ("Left", "key_dpad_left", 66, 125),
                ("Right", "key_dpad_right", 144, 125),
                ("Down", "key_dpad_down", 105, 165),
                ("A", "key_a", 300, 85),
                ("B", "key_b", 261, 125));

            ControllerPortRows();
            Section("Graphics");
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Note("None: original pixels  |  Bilinear: soft  |  Other filters: GPU reconstruction");
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);
            Toggle("fps_limiter_enabled", "FPS Limiter", true);

            Section("Audio");
            Slider("volume", "Volume", 100);
        }

        // Chosen keys are never taken for the old defaults, which Keyboard replaces.
        protected override void AfterChange(string key)
        {
            if (key.StartsWith("key_", StringComparison.Ordinal)) Set("keybindings_version", "2");
        }

        public override void OnSelected()
        {
            PX86.GBCEmulator.HWController.Keyboard.MigrateDefaultBindings();
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (Value("graphics_mode") == "Nearest" || Value("graphics_mode") == "Original")
                Set("graphics_mode", "None", false);
        }
    }
}

