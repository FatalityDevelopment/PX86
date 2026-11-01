using System;
namespace PX86.Menus.ConsoleSettings
{
    public sealed class Nintendo64 : ConsoleSettingsPage
    {
        public const string Console = "Nintendo 64";
        public const string DefaultSettings = """
        fps_limiter_enabled = 1
        graphics_mode = None
        output_size = Fit to Window
        volume = 100
        key_a = K
        key_b = J
        key_z = Space
        key_start = Enter
        key_l = E
        key_r = U
        key_dpad_up = Up
        key_dpad_down = Down
        key_dpad_left = Left
        key_dpad_right = Right
        key_analog_up = W
        key_analog_down = S
        key_analog_left = A
        key_analog_right = D
        key_c_up = Num5
        key_c_down = Num2
        key_c_left = Num1
        key_c_right = Num3
        """;

        private bool customizeKeys;
        private readonly Func<(int Width, int Height)> nativeSize;

        private string[] OutputSizes()
        {
            (int width, int height) = nativeSize();
            return BuildOutputSizes(width, height);
        }

        public Nintendo64(Func<(int Width, int Height)> nativeSize) : base(Console, "Nintendo 64 Settings")
        {
            this.nativeSize = nativeSize;
            Section("Controller");
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize");
            Heading("Controller Layout", () => customizeKeys);
            PositionedBindings(() => customizeKeys, 370,
                ("L", "key_l", 55, 5),
                ("R", "key_r", 365, 5),
                ("Start", "key_start", 211, 45),
                ("D-Up", "key_dpad_up", 80, 90),
                ("D-Left", "key_dpad_left", 16, 130),
                ("D-Right", "key_dpad_right", 144, 130),
                ("D-Down", "key_dpad_down", 80, 170),
                ("C-Up", "key_c_up", 325, 90),
                ("C-Left", "key_c_left", 260, 130),
                ("C-Right", "key_c_right", 385, 130),
                ("C-Down", "key_c_down", 325, 170),
                ("B", "key_b", 210, 175),
                ("A", "key_a", 270, 215),
                ("Stick Up", "key_analog_up", 190, 245),
                ("Stick Left", "key_analog_left", 125, 285),
                ("Stick Right", "key_analog_right", 255, 285),
                ("Stick Down", "key_analog_down", 190, 325),
                ("Z", "key_z", 365, 285));
            Section("Graphics");
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Note("None: original pixels  |  Bilinear: soft  |  Other filters: GPU reconstruction");
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);
            Toggle("fps_limiter_enabled", "FPS Limiter", true);
            Section("Audio");
            Slider("volume", "Volume", 100);
        }

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (Value("graphics_mode") == "Nearest" || Value("graphics_mode") == "Original")
                Set("graphics_mode", "None", false);
        }
    }
}
