using PX86.Input;

namespace PX86.Menus.ConsoleSettings
{
    public sealed class SEGADreamcast : ConsoleSettingsPage
    {
        public const string Console = "SEGA Dreamcast";
        // Off: the replacements in PX86.SEGADreamcastEmulator.HLE.NoBios. A user who had a BIOS before this
        // setting existed keeps it.
        public static bool UseBIOS => PX86.Settings.GetString("use_bios", Console) is { } choice ? choice == "1" :
            !string.IsNullOrWhiteSpace(PX86.Settings.GetString("bios_file", Console));

        // Full Boot and Boot BIOS run the console's own boot program, which only the file has.
        public static bool FullBoot => UseBIOS && !string.IsNullOrWhiteSpace(PX86.Settings.GetString("bios_file", Console));

        public const string DefaultSettings = """
        use_bios = 0
        bios_file =
        video_cable = Composite
        console_region = Automatic
        broadcast = Automatic
        language = English
        vmu = Controller 1
        key_a = K
        key_b = L
        key_x = J
        key_y = I
        key_l = Q
        key_r = E
        key_stick_up = W
        key_stick_left = A
        key_stick_right = D
        key_stick_down = S
        key_start = Enter
        key_dpad_up = Up
        key_dpad_left = Left
        key_dpad_right = Right
        key_dpad_down = Down
        stick_input_level = 100
        key_stick_partial = Shift
        stick_partial_level = 50
        key_l_partial = Shift
        l_partial_level = 50
        key_r_partial = Shift
        r_partial_level = 50
        sh4_execution = Recompiler
        arm7_execution = Recompiler
        fps_limiter_enabled = 1
        render_size = Native (No Scaling)
        graphics_mode = None
        output_size = Fit to Window
        volume = 100
        """;

        private bool customizeKeys;
        private bool ShowKeys() => customizeKeys && KeyboardMode;

        // Four controller ports, each with a standard controller.
        public static readonly ControllerLayout Pad = new("Dreamcast Controller", 4,
            new PadControl("A", "a", "Buttons", "A"),
            new PadControl("B", "b", "Buttons", "B"),
            new PadControl("X", "x", "Buttons", "X"),
            new PadControl("Y", "y", "Buttons", "Y"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"),
            new PadControl("Up", "stick_up", "Analog Stick", "LS Up", true),
            new PadControl("Down", "stick_down", "Analog Stick", "LS Down", true),
            new PadControl("Left", "stick_left", "Analog Stick", "LS Left", true),
            new PadControl("Right", "stick_right", "Analog Stick", "LS Right", true),
            new PadControl("L", "l", "Triggers", "LT", true),
            new PadControl("R", "r", "Triggers", "RT", true));

        private string[] OutputSizes() => BuildOutputSizes(640, 480);

        public SEGADreamcast() : base(Console, "SEGA Dreamcast Settings")
        {
            Section("System");
            Toggle("use_bios", "Use BIOS");
            PathChoice("bios_file", "BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            Note("Off: PX86's own replacement starts games directly, no file needed. The Dreamcast menu and Full Boot need the BIOS.");
            Dropdown("video_cable", "Video Cable", "Composite", ["Composite", "RGB", "VGA"]);
            Dropdown("console_region", "Region", "Automatic", ["Automatic", "Japan", "USA", "Europe"]);
            Dropdown("broadcast", "Broadcast", "Automatic", ["Automatic", "NTSC", "PAL", "PAL-M", "PAL-N"]);
            Dropdown("language", "Language", "English", Languages);
            Note("Games read the region to decide whether they may run. Automatic is USA and NTSC unless the disc is only for Japan or Europe. The language here also replaces the one set in the Dreamcast menu.");
            Dropdown("vmu", "VMU (Expansion Slot 1)", "Controller 1", ["None", "Controller 1", "All Controllers"]);
            Note("VMU contents are kept per controller port; save states need a mounted disc.");

            Section("Controller");

            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller Layout", ShowKeys);
            PositionedBindings(ShowKeys, 205,
                ("L Trigger", "key_l", 55, 5), ("R Trigger", "key_r", 333, 5),
                ("Start", "key_start", 196, 44),
                ("Up", "key_dpad_up", 81, 86),
                ("Left", "key_dpad_left", 42, 125), ("Right", "key_dpad_right", 120, 125),
                ("Down", "key_dpad_down", 81, 164),
                ("Y", "key_y", 333, 86), ("X", "key_x", 294, 125),
                ("B", "key_b", 372, 125), ("A", "key_a", 333, 164));

            Heading("Analog Stick", ShowKeys);
            Slider("stick_input_level", "Analog Stick Input", 100, visible: ShowKeys);
            PositionedBindings(ShowKeys, 128,
                ("Up", "key_stick_up", 196, 2),
                ("Left", "key_stick_left", 158, 41), ("Right", "key_stick_right", 234, 41),
                ("Down", "key_stick_down", 196, 80));
            PartialStick("key_stick_partial", "stick_partial_level", ShowKeys);

            Heading("Analog Triggers", ShowKeys);
            Key("key_l_partial", "L Partial (hold)", "Shift", visible: ShowKeys);
            Slider("l_partial_level", "L Partial Input", 50, visible: ShowKeys);
            Key("key_r_partial", "R Partial (hold)", "Shift", visible: ShowKeys);
            Slider("r_partial_level", "R Partial Input", 50, visible: ShowKeys);

            ControllerPortRows();
            Section("Graphics");
            Toggle("fps_limiter_enabled", "FPS Limiter", true);
            Dropdown("render_size", "Render Size", "Native (No Scaling)", RenderSizes, RenderSizeGroups);
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);

            Section("Audio");
            Slider("volume", "Volume", 100);

            Section("Advanced Settings");
            Subsection("Processors");
            Heading("SH4");
            Choice("sh4_execution", "Execution Mode", "Recompiler", ["Recompiler", "Interpreter"]);
            Heading("ARM7 (Sound)");
            Choice("arm7_execution", "Execution Mode", "Recompiler", ["Recompiler", "Interpreter"]);
        }

        // In the order of the console's own numbers for them.
        public static readonly string[] Languages = ["Japanese", "English", "German", "French", "Spanish", "Italian"];

        private static readonly string[] RenderSizeGroups = ["Dimensional", "Standard", "Pixel Count"];

        // Same render-size families as the other consoles. Native keeps the exact
        // software PVR output; the others also draw each frame on the GPU at that size.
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

        // Fixed internal scale of a render_size value: Dimensional N, Pixel Count sqrt(N), 1 for native.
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

        // Standard output height (0 for the other families), relative to 480 lines.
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
            // The earlier name of the choice.
            foreach (string key in new[] { "console_region", "broadcast" })
                if (PX86.Settings.GetString(key, Console) == "Flash ROM") Set(key, "Automatic");
        }
    }
}
