namespace PX86.Menus.ConsoleSettings
{
    public sealed class SuperNintendo : ConsoleSettingsPage
    {
        public const string Console = "Super Nintendo";
        public const string DefaultSettings = """
        key_a = L
        key_b = K
        key_x = I
        key_y = J
        key_l = E
        key_r = U
        key_start = Enter
        key_select = Backspace
        key_dpad_up = W
        key_dpad_down = S
        key_dpad_left = A
        key_dpad_right = D
        fps_limiter_enabled = 1
        graphics_mode = None
        output_size = Fit to Window
        volume = 100
        """;

        private bool customizeKeys;

        private string[] OutputSizes() => BuildOutputSizes(512, 478);

        public SuperNintendo() : base(Console, "Super Nintendo Settings")
        {
            Section("Controller");
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys, captionWhen: () => customizeKeys ? "Close" : "Customize");
            Heading("Controller Layout", () => customizeKeys);
            PositionedBindings(() => customizeKeys, 218,
                ("L", "key_l", 65, 5),
                ("R", "key_r", 327, 5),
                ("Select", "key_select", 152, 43),
                ("Start", "key_start", 240, 43),
                ("Up", "key_dpad_up", 105, 85),
                ("Left", "key_dpad_left", 66, 125),
                ("Right", "key_dpad_right", 144, 125),
                ("Down", "key_dpad_down", 105, 165),
                ("X", "key_x", 300, 85),
                ("Y", "key_y", 261, 125),
                ("A", "key_a", 339, 125),
                ("B", "key_b", 300, 165));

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
