using System;
using PX86.Input;
namespace PX86.Menus.ConsoleSettings
{
    public sealed class SEGAGenesis : ConsoleSettingsPage
    {
        public const string Console = "SEGA Genesis";
        public const string DefaultSettings = """
        key_a = J
        key_b = K
        key_c = L
        key_x = U
        key_y = I
        key_z = O
        key_mode = Backspace
        key_start = Enter
        key_dpad_up = W
        key_dpad_down = S
        key_dpad_left = A
        key_dpad_right = D
        key_3_a = J
        key_3_b = K
        key_3_c = L
        key_3_start = Enter
        key_3_dpad_up = W
        key_3_dpad_down = S
        key_3_dpad_left = A
        key_3_dpad_right = D
        pad_type = Six Button
        fps_limiter_enabled = 1
        graphics_mode = None
        output_size = Fit to Window
        volume = 100
        """;
        private bool customizeKeys;

        // Two controller ports. Pad Type picks a three- or six-button pad for both.
        public static readonly ControllerLayout Pad = new("Genesis Control Pad", 2,
            new PadControl("A", "a", "Buttons", "X"),
            new PadControl("B", "b", "Buttons", "A"),
            new PadControl("C", "c", "Buttons", "B"),
            new PadControl("X", "x", "Buttons", "LB"),
            new PadControl("Y", "y", "Buttons", "Y"),
            new PadControl("Z", "z", "Buttons", "RB"),
            new PadControl("Mode", "mode", "Buttons", "Back"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"));

        private string[] OutputSizes() => BuildOutputSizes(320, 240);

        public SEGAGenesis() : base(Console, "SEGA Genesis Settings")
        {
            const int dpadCenter = 56;
            const int dpadSpacing = 37;
            const int startKey = 166;
            const int faceLeft = 244;
            const int faceSpacing = 72;
            const int faceRise = 10;

            Section("Controller");
            InputMode(Pad);
            Dropdown("pad_type", "Controller Type", "Six Button", ["Three Button", "Six Button"]);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller Layout", () => customizeKeys && KeyboardMode);
            PositionedBindings(ShowSixButtonKeys, 140,
                ("Mode", "key_mode", startKey, 8),
                ("Start", "key_start", startKey, 50),
                ("Up", "key_dpad_up", dpadCenter, 8),
                ("Left", "key_dpad_left", dpadCenter - dpadSpacing, 50),
                ("Right", "key_dpad_right", dpadCenter + dpadSpacing, 50),
                ("Down", "key_dpad_down", dpadCenter, 92),
                ("X", "key_x", faceLeft, 35),
                ("Y", "key_y", faceLeft + faceSpacing, 35 - faceRise),
                ("Z", "key_z", faceLeft + faceSpacing * 2, 35 - faceRise * 2),
                ("A", "key_a", faceLeft, 83),
                ("B", "key_b", faceLeft + faceSpacing, 83 - faceRise),
                ("C", "key_c", faceLeft + faceSpacing * 2, 83 - faceRise * 2));
            PositionedBindings(ShowThreeButtonKeys, 140,
                ("Start", "key_3_start", startKey, 50),
                ("Up", "key_3_dpad_up", dpadCenter, 8),
                ("Left", "key_3_dpad_left", dpadCenter - dpadSpacing, 50),
                ("Right", "key_3_dpad_right", dpadCenter + dpadSpacing, 50),
                ("Down", "key_3_dpad_down", dpadCenter, 92),
                ("A", "key_3_a", faceLeft, 60),
                ("B", "key_3_b", faceLeft + faceSpacing, 60 - faceRise),
                ("C", "key_3_c", faceLeft + faceSpacing * 2, 60 - faceRise * 2));
            ControllerPortRows();
            Section("Graphics");
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Note("None: original pixels  |  Bilinear: soft  |  Other filters: GPU reconstruction");
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);
            Toggle("fps_limiter_enabled", "FPS Limiter", true);
            Section("Audio");
            Slider("volume", "Volume", 100);
        }
        private bool ShowSixButtonKeys() => customizeKeys && KeyboardMode && !Is("pad_type", "Three Button");
        private bool ShowThreeButtonKeys() => customizeKeys && KeyboardMode && Is("pad_type", "Three Button");

        protected override string PadControlOfKey(string name) => name.StartsWith("3_", StringComparison.Ordinal) ? name[2..] : name;

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (Value("graphics_mode") == "Nearest" || Value("graphics_mode") == "Original")
                Set("graphics_mode", "None", false);
        }
    }
}
