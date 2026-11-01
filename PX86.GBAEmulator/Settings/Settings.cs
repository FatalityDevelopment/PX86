using System;
using System.Collections.Generic;

namespace PX86.Menus.ConsoleSettings
{
    public sealed class GameBoyAdvance : ConsoleSettingsPage
    {
        public const string Console = "GameBoy Advance";
        public const string DefaultSettings = """
        use_bios = 0
        bios_file =
        fps_limiter_enabled = 1
        graphics_mode = None
        render_size = 240x160 (1x)
        output_size = Fit to Window
        volume = 100
        key_a = L
        key_b = K
        key_l = E
        key_r = U
        key_start = Enter
        key_select = Backspace
        key_dpad_up = W
        key_dpad_down = S
        key_dpad_left = A
        key_dpad_right = D
        """;

        private bool customizeKeys;

        private static readonly string[] RenderSizes =
        [
            "240x160 (1x)", "480x320 (2x)", "720x480 (3x)", "960x640 (4x)",
            "1200x800 (5x)", "1440x960 (6x)", "1680x1120 (7x)", "1920x1280 (8x)"
        ];

        private string[] OutputSizes()
        {
            (int width, int height) = GetWindowClientSize();
            var options = new List<string> { "Fit to Window" };
            for (int halfScale = 2; halfScale <= 80; halfScale++)
            {
                int scaledWidth = 120 * halfScale;
                int scaledHeight = 80 * halfScale;
                if (scaledWidth > width || scaledHeight > height)
                    break;

                string scale = halfScale % 2 == 0 ? $"{halfScale / 2}x" : $"{halfScale / 2}.5x";
                options.Add(halfScale == 2 ? "240x160" : $"{scaledWidth}x{scaledHeight} ({scale})");
            }
            return options.ToArray();
        }

        public GameBoyAdvance() : base(Console, "Game Boy Advance Settings")
        {
            Section("System");
            Toggle("use_bios", "Use BIOS");
            PathChoice("bios_file", "BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");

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
                ("A", "key_a", 300, 85),
                ("B", "key_b", 261, 125));

            Section("Graphics");
            Dropdown("render_size", "Render Size", "240x160 (1x)", RenderSizes);
            Note("Render Size: GBA PPU resolution (affine BGs and rotated sprites benefit)");
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Enhanced", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Note("Scaling Filter: final image filtering  |  Output Size: displayed resolution");
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);
            Toggle("fps_limiter_enabled", "FPS Limiter", true);

            Section("Audio");
            Slider("volume", "Volume", 100);
        }

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (Value("graphics_mode") == "Original" || Value("graphics_mode") == "Nearest")
                Set("graphics_mode", "None", false);
            else if (Value("graphics_mode") == "Smooth")
                Set("graphics_mode", "Bilinear", false);
        }
    }
}
