using PX86.Input;

namespace PX86.Menus.ConsoleSettings
{
    // The shared PX86 settings page owns layout, keyboard capture, scrolling and persistence.
    public sealed class GameCube : ConsoleSettingsPage
    {
        public const string Console = "GameCube";
        // Off: the replacements in PX86.GCEmulator.HLE.NoBios. A user who had files before this setting
        // existed keeps them.
        public static bool UseBIOS => PX86.Settings.GetString("use_bios", Console) is { } choice ? choice == "1" :
            !string.IsNullOrWhiteSpace(PX86.Settings.GetString("ipl_file", Console)) ||
            !string.IsNullOrWhiteSpace(PX86.Settings.GetString("dsp_rom_file", Console)) ||
            !string.IsNullOrWhiteSpace(PX86.Settings.GetString("dsp_coef_file", Console));

        // Full Boot and Boot BIOS run the console's own boot program, which only the file has.
        public static bool FullBoot => UseBIOS && !string.IsNullOrWhiteSpace(PX86.Settings.GetString("ipl_file", Console));

        public const string DefaultSettings = """
        use_bios = 0
        ipl_file =
        dsp_rom_file =
        dsp_coef_file =
        fps_limiter_enabled = 1
        render_size = Native (No Scaling)
        gekko_execution = Recompiler
        dsp_execution = Recompiler
        mc0_mode = Folder Mode
        mc0_path = Devices/Consoles/GameCube/MemoryCards/mc0
        mc1_mode = Folder Mode
        mc1_path = Devices/Consoles/GameCube/MemoryCards/mc1
        volume = 100
        key_a = L
        key_b = K
        key_x = I
        key_y = J
        key_start = Enter
        key_z = Space
        key_l = E
        key_r = U
        key_dpad_up = Up
        key_dpad_down = Down
        key_dpad_left = Left
        key_dpad_right = Right
        key_left_stick_up = W
        key_left_stick_down = S
        key_left_stick_left = A
        key_left_stick_right = D
        key_right_stick_up = Num5
        key_right_stick_down = Num2
        key_right_stick_left = Num1
        key_right_stick_right = Num3
        left_stick_input_level = 100
        right_stick_input_level = 100
        key_left_stick_partial = Shift
        left_stick_partial_level = 50
        key_right_stick_partial = Shift
        right_stick_partial_level = 50
        key_l_partial = Shift
        l_partial_level = 50
        key_r_partial = Shift
        r_partial_level = 50
        """;

        private bool customizeKeys;

        // Four controller ports, each with a standard controller.
        public static readonly ControllerLayout Pad = new("GameCube Controller", 4,
            new PadControl("A", "a", "Buttons", "A"),
            new PadControl("B", "b", "Buttons", "X"),
            new PadControl("X", "x", "Buttons", "B"),
            new PadControl("Y", "y", "Buttons", "Y"),
            new PadControl("Z", "z", "Buttons", "RB"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"),
            new PadControl("Up", "left_stick_up", "Main Stick", "LS Up", true),
            new PadControl("Down", "left_stick_down", "Main Stick", "LS Down", true),
            new PadControl("Left", "left_stick_left", "Main Stick", "LS Left", true),
            new PadControl("Right", "left_stick_right", "Main Stick", "LS Right", true),
            new PadControl("Up", "right_stick_up", "C-Stick", "RS Up", true),
            new PadControl("Down", "right_stick_down", "C-Stick", "RS Down", true),
            new PadControl("Left", "right_stick_left", "C-Stick", "RS Left", true),
            new PadControl("Right", "right_stick_right", "C-Stick", "RS Right", true),
            new PadControl("L", "l", "Triggers", "LT", true),
            new PadControl("R", "r", "Triggers", "RT", true));

        // Existing GameCube profiles used these names before the PX86 stick layout.
        private static readonly (string Current, string Previous)[] LegacyBindings =
        [
            ("key_left_stick_up", "key_analog_up"),
            ("key_left_stick_down", "key_analog_down"),
            ("key_left_stick_left", "key_analog_left"),
            ("key_left_stick_right", "key_analog_right"),
            ("key_right_stick_up", "key_c_up"),
            ("key_right_stick_down", "key_c_down"),
            ("key_right_stick_left", "key_c_left"),
            ("key_right_stick_right", "key_c_right"),
            ("key_left_stick_partial", "key_partial"),
            ("key_right_stick_partial", "key_partial"),
            ("key_l_partial", "key_partial"),
            ("key_r_partial", "key_partial")
        ];

        public GameCube() : base(Console, "GameCube Settings")
        {
            Section("System");
            Toggle("use_bios", "Use BIOS");
            PathChoice("ipl_file", "IPL ROM", enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            PathChoice("dsp_rom_file", "DSP Instruction ROM", enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            PathChoice("dsp_coef_file", "DSP Coefficient ROM", enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            Note("Off: PX86's own replacements start games directly, no files needed. The GameCube menu and Full Boot need the IPL ROM. A file left empty is replaced as well.");

            Section("Memory Cards");
            Choice("mc0_mode", "Slot 1 Mode", "Folder Mode", ["Folder Mode", "Image Mode"]);
            PathChoice("mc0_path", "Slot 1", "mc0_mode", defaultFolder: "MemoryCards");
            Choice("mc1_mode", "Slot 2 Mode", "Folder Mode", ["Folder Mode", "Image Mode"]);
            PathChoice("mc1_path", "Slot 2", "mc1_mode", defaultFolder: "MemoryCards");

            Section("Controller");

            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller Layout", ShowKeys);
            PositionedBindings(ShowKeys, 215,
                ("L", "key_l", 55, 5), ("R", "key_r", 333, 5),
                ("Z", "key_z", 379, 44), ("Start", "key_start", 196, 44),
                ("Up", "key_dpad_up", 81, 86),
                ("Left", "key_dpad_left", 42, 125), ("Right", "key_dpad_right", 120, 125),
                ("Down", "key_dpad_down", 81, 164),
                ("Y", "key_y", 290, 86), ("X", "key_x", 369, 86),
                ("B", "key_b", 290, 164), ("A", "key_a", 369, 164));

            Heading("Main Stick / C-Stick", ShowKeys);
            DualStickLevels("left_stick_input_level", "right_stick_input_level", ShowKeys);
            PositionedBindings(ShowKeys, 128,
                ("Up", "key_left_stick_up", 92, 2), ("Up", "key_right_stick_up", 306, 2),
                ("Left", "key_left_stick_left", 54, 41), ("Right", "key_left_stick_right", 130, 41),
                ("Left", "key_right_stick_left", 268, 41), ("Right", "key_right_stick_right", 344, 41),
                ("Down", "key_left_stick_down", 92, 80), ("Down", "key_right_stick_down", 306, 80));
            DualStickPartials("key_left_stick_partial", "left_stick_partial_level",
                "key_right_stick_partial", "right_stick_partial_level", ShowKeys);

            Heading("Analog Triggers", ShowKeys);
            Key("key_l_partial", "L Partial (hold)", "Shift", visible: ShowKeys);
            Slider("l_partial_level", "L Partial Input", 50, visible: ShowKeys);
            Key("key_r_partial", "R Partial (hold)", "Shift", visible: ShowKeys);
            Slider("r_partial_level", "R Partial Input", 50, visible: ShowKeys);


            ControllerPortRows();
            Section("Graphics");
            Toggle("fps_limiter_enabled", "FPS Limiter", true);
            Dropdown("render_size", "Render Size", "Native (No Scaling)", RenderSizes, RenderSizeGroups);
            Note("Internal resolution; Standard follows the active display height.");

            Section("Audio");
            Slider("volume", "Volume", 100);

            Section("Advanced Settings");
            Subsection("Processors");
            Heading("Gekko (CPU)");
            Choice("gekko_execution", "Execution Mode", "Recompiler", ["Recompiler", "Interpreter"]);
            Heading("DSP (Processor)");
            Choice("dsp_execution", "Execution Mode", "Recompiler", ["Recompiler", "Interpreter"]);
            Note("Execution-mode changes apply on the next game start.");
        }

        private static readonly string[] RenderSizeGroups = ["Dimensional", "Standard", "Pixel Count"];

        // The same render-size families as the other consoles. The picture's size is the game's (its
        // display mode), so a choice names a factor or a video height, not pixels:
        // Dimensional (width and height times N), Standard (the shown picture rendered at a
        // video height, its own aspect kept) and Pixel Count (N times the pixels).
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

        // The video height a Standard render_size value names (0 for the other families): the
        // shown picture is rendered at exactly that many lines. The scale is the height over
        // the picture's own lines, so it follows the game's display mode.
        public static int RenderLinesOf(string? value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            if (value.StartsWith("HD (", System.StringComparison.Ordinal)) return 720;
            if (value.StartsWith("FHD (", System.StringComparison.Ordinal)) return 1080;
            if (value.StartsWith("QHD (", System.StringComparison.Ordinal)) return 1440;
            if (value.StartsWith("UHD (", System.StringComparison.Ordinal)) return 2160;
            return 0;
        }

        private bool ShowKeys() => customizeKeys && KeyboardMode;

        // What First Boot asks for.
        protected override string[] SetupFiles => ["ipl_file", "dsp_rom_file", "dsp_coef_file"];
        protected override bool SetupNeedsEveryFile => false;

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (PX86.Settings.GetString("use_bios", Console) == null) Set("use_bios", UseBIOS ? "1" : "0");

            // Reuse saved keys from the earlier UI. Normal OnDeselected persists the
            // migrated settings through the shared settings system; no extra file API.
            var stored = PX86.Settings.GetAllValues(Console);
            foreach ((string current, string previous) in LegacyBindings)
                if (!stored.ContainsKey(current) && stored.TryGetValue(previous, out string? value))
                    Set(current, value);
        }
    }
}
