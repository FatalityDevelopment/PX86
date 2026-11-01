using System;
namespace PX86.Menus.ConsoleSettings
{
    public sealed class GameBoy : ConsoleSettingsPage
    {
        public const string Console = "GameBoy";
        public const string DefaultSettings = """
        use_bios = 0
        bios_file =
        color_bios_file =
        fps_limiter_enabled = 1
        graphics_mode = Nearest
        output_size = Fit to Window
        volume = 100
        key_a = L
        key_b = K
        key_start = Enter
        key_select = Backspace
        key_dpad_up = W
        key_dpad_down = S
        key_dpad_left = A
        key_dpad_right = D
        """;

        private bool customizeKeys;
        private readonly Func<(int Width, int Height)> clientSize;

        private string[] OutputSizes() => BuildOutputSizes(clientSize, 160, 144);

        public GameBoy(Func<(int Width, int Height)> clientSize) : base(Console, "Game Boy / Color Settings")
        {
            this.clientSize = clientSize;
            Section("System");
            Toggle("use_bios", "Use BIOS");
            PathChoice("bios_file", "Game Boy BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            PathChoice("color_bios_file", "Game Boy Color BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");

            Section("Controller");
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys, captionWhen: () => customizeKeys ? "Close" : "Customize");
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

            Section("Graphics");
            Dropdown("graphics_mode", "Scaling Filter", "Nearest", ["Nearest", "Bilinear"]);
            Note("Nearest: pixel-perfect  |  Bilinear: smooth");
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);
            Toggle("fps_limiter_enabled", "FPS Limiter", true);

            Section("Audio");
            Slider("volume", "Volume", 100);
        }

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
        }
    }
}

