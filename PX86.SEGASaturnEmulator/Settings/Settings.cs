using PX86.Input;

namespace PX86.Menus.ConsoleSettings
{
    public sealed class SEGASaturn : ConsoleSettingsPage
    {
        public const string Console = "SEGA Saturn";
        // Off: the replacement in PX86.SEGASaturnEmulator.HLE.NoBios. A user who had a BIOS before this
        // setting existed keeps it.
        public static bool UseBIOS => PX86.Settings.GetString("use_bios", Console) is { } choice ? choice == "1" :
            !string.IsNullOrWhiteSpace(PX86.Settings.GetString("bios_file", Console));

        // Full Boot and Boot BIOS run the console's own boot program, which only the file has.
        public static bool FullBoot => UseBIOS && !string.IsNullOrWhiteSpace(PX86.Settings.GetString("bios_file", Console));

        public const string DefaultSettings = """
        use_bios = 0
        bios_file =
        hardware_region = Automatic (Disc)
        expansion_ram = Automatic (Disc)
        backup_ram = Shared
        key_a = J
        key_b = K
        key_c = L
        key_x = U
        key_y = I
        key_z = O
        key_l = Q
        key_r = E
        key_start = Enter
        key_dpad_up = W
        key_dpad_left = A
        key_dpad_right = D
        key_dpad_down = S
        fps_limiter_enabled = 1
        graphics_mode = None
        render_size = Native (No Scaling)
        output_size = Fit to Window
        volume = 100
        """;

        private bool customizeKeys;

        // Two controller ports, each with a standard digital pad.
        public static readonly ControllerLayout Pad = new("Saturn Control Pad", 2,
            new PadControl("A", "a", "Buttons", "A"),
            new PadControl("B", "b", "Buttons", "B"),
            new PadControl("C", "c", "Buttons", "RB"),
            new PadControl("X", "x", "Buttons", "X"),
            new PadControl("Y", "y", "Buttons", "Y"),
            new PadControl("Z", "z", "Buttons", "LB"),
            new PadControl("L", "l", "Buttons", "LT"),
            new PadControl("R", "r", "Buttons", "RT"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"));

        private string[] OutputSizes() => BuildOutputSizes(320, 240);

        public SEGASaturn() : base(Console, "SEGA Saturn Settings")
        {
            Section("System");
            Toggle("use_bios", "Use BIOS");
            PathChoice("bios_file", "BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            Note("Off: PX86's own replacement starts games directly, no file needed. The Saturn menu and Full Boot need the BIOS.");
            Dropdown("hardware_region", "Hardware Region", "Automatic (Disc)", ["Automatic (Disc)", "Japan", "Asia NTSC", "North America", "Europe PAL"]);
            Dropdown("expansion_ram", "Expansion RAM Cartridge", "Automatic (Disc)", ["Automatic (Disc)", "None", "1 MB", "4 MB"]);
            Dropdown("backup_ram", "Backup RAM", "Shared", ["Shared", "Per Game"]);

            Section("Controller");
            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller Layout", ShowKeys);
            PositionedBindings(ShowKeys, 180,
                ("L", "key_l", 20, 3),
                ("R", "key_r", 372, 3),
                ("X", "key_x", 244, 63),
                ("Y", "key_y", 316, 53),
                ("Z", "key_z", 388, 43),
                ("A", "key_a", 244, 111),
                ("B", "key_b", 316, 101),
                ("C", "key_c", 388, 91),
                ("Start", "key_start", 166, 67),
                ("Up", "key_dpad_up", 56, 45),
                ("Left", "key_dpad_left", 19, 87),
                ("Right", "key_dpad_right", 93, 87),
                ("Down", "key_dpad_down", 56, 129));
            ControllerPortRows();

            Section("Graphics");
            Toggle("fps_limiter_enabled", "FPS Limiter", true);
            Dropdown("render_size", "Render Size", "Native (No Scaling)", RenderSizes, RenderSizeGroups);
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);

            Section("Audio");
            Slider("volume", "Volume", 100);
        }

        private bool ShowKeys() => customizeKeys && KeyboardMode;

        private static readonly string[] RenderSizeGroups = ["Dimensional", "Standard", "Pixel Count"];

        // Use the same render-size families as the other consoles. The picture's size is the game's (its
        // display mode), so a choice names a factor or a video height, not pixels:
        // Dimensional (width and height times N), Standard (a fixed video-height output with a persistent raster grid) and Pixel Count (N times the pixels).
        private static string[] RenderSizes()
        {
            var sizes = new System.Collections.Generic.List<string> { "Native (No Scaling)", "Dimensional" };
            for (int scale = 2; scale <= 8; scale++)
                sizes.Add($"{scale}x (width and height x{scale})");
            sizes.Add("Standard");
            (string Name, int Height)[] standards = [("HD", 720), ("FHD", 1080), ("QHD", 1440), ("UHD", 2160)];
            foreach ((string name, int targetHeight) in standards)
                sizes.Add($"{name} ({targetHeight}p, aspect kept)");
            sizes.Add("Pixel Count");
            for (int count = 2; count <= 8; count++)
                sizes.Add($"{count}x Pixels ({count}x the pixel count)");
            return sizes.ToArray();
        }

        // The fixed internal resolution scale a render_size value names: Dimensional N, Pixel
        // Count sqrt(N), 1 for native. A Standard size has no fixed scale (RenderLinesOf).
        public static float RenderScaleOf(string? value)
        {
            float factor = 1f;
            if (!string.IsNullOrEmpty(value) && RenderLinesOf(value) == 0)
            {
                if (value.Contains("x Pixels", System.StringComparison.Ordinal) && value[0] >= '2' && value[0] <= '8')
                    factor = System.MathF.Sqrt(value[0] - '0');
                else if (value[0] >= '2' && value[0] <= '8') factor = value[0] - '0';
            }
            return System.Math.Clamp(factor, 1f, 8f);
        }

        // Standard output height (0 for the other families). The enhanced VRAM
        // lattice uses a stable 240-line reference, independently of VDP2 display mode.
        public static int RenderLinesOf(string? value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            if (value.StartsWith("HD (", System.StringComparison.Ordinal)) return 720;
            if (value.StartsWith("FHD (", System.StringComparison.Ordinal)) return 1080;
            if (value.StartsWith("QHD (", System.StringComparison.Ordinal)) return 1440;
            if (value.StartsWith("UHD (", System.StringComparison.Ordinal)) return 2160;
            return 0;
        }

        // What First Boot asks for.
        protected override string[] SetupFiles => ["bios_file"];

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (PX86.Settings.GetString("use_bios", Console) == null) Set("use_bios", UseBIOS ? "1" : "0");
        }
    }
}
