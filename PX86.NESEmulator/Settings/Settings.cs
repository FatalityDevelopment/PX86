using System;
namespace PX86.Menus.ConsoleSettings
{
    public sealed class Nintendo : ConsoleSettingsPage
    {
        public const string Console = "Nintendo";
        public const string DefaultSettings = """
        key_a = K
        key_b = J
        key_start = Enter
        key_select = Backspace
        key_dpad_up = W
        key_dpad_down = S
        key_dpad_left = A
        key_dpad_right = D
        key_p2_a = Num2
        key_p2_b = Num3
        key_p2_start = Num9
        key_p2_select = Num7
        key_p2_dpad_up = Up
        key_p2_dpad_down = Down
        key_p2_dpad_left = Left
        key_p2_dpad_right = Right
        fps_limiter_enabled = 1
        graphics_mode = None
        output_size = Fit to Window
        volume = 100
        zapper_enabled = 0
        """;
        private bool customizeKeys;

        private string[] OutputSizes() => BuildOutputSizes(256, 240);

        public Nintendo() : base(Console, "Nintendo Settings")
        {
            Section("Controller");
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize");
            Heading("Controller Layout", () => customizeKeys);
            PositionedBindings(() => customizeKeys, 218,
                ("Select", "key_select", 152, 43),
                ("Start", "key_start", 240, 43),
                ("Up", "key_dpad_up", 105, 85),
                ("Left", "key_dpad_left", 66, 125),
                ("Right", "key_dpad_right", 144, 125),
                ("Down", "key_dpad_down", 105, 165),
                ("A", "key_a", 300, 85),
                ("B", "key_b", 261, 125));
            Toggle("zapper_enabled", "Zapper (Both Ports)");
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
