using PX86.Input;

namespace PX86.Menus.ConsoleSettings
{
    public sealed class Xbox : ConsoleSettingsPage
    {
        public const string Console = "Xbox";
        public const string DefaultSettings = """
        bios_file = Devices/Consoles/Xbox/BIOS/px86_xboxbios.bin
        mcpx_rom_file = Devices/Consoles/Xbox/BIOS/px86_xboxmcpx.bin
        dsp_execution = Recompiler
        logical_dvd_compatibility = 1
        hdd_mode = Folder Mode
        hdd_path = Devices/Consoles/Xbox/HDD
        fps_limiter_enabled = 1
        render_size = Native (No Scaling)
        volume = 100
        key_a = K
        key_b = L
        key_x = J
        key_y = I
        key_black = O
        key_white = Q
        key_back = Backspace
        key_start = Enter
        key_l = E
        key_r = U
        key_l3 = F
        key_r3 = H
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
        public static readonly ControllerLayout Pad = new("Xbox Controller", 4,
            new PadControl("A", "a", "Buttons", "A", true),
            new PadControl("B", "b", "Buttons", "B", true),
            new PadControl("X", "x", "Buttons", "X", true),
            new PadControl("Y", "y", "Buttons", "Y", true),
            new PadControl("Black", "black", "Buttons", "RB", true),
            new PadControl("White", "white", "Buttons", "LB", true),
            new PadControl("Back", "back", "Buttons", "Back"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("LS Click", "l3", "Buttons", "LS Click"),
            new PadControl("RS Click", "r3", "Buttons", "RS Click"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"),
            new PadControl("Up", "left_stick_up", "Left Stick", "LS Up", true),
            new PadControl("Down", "left_stick_down", "Left Stick", "LS Down", true),
            new PadControl("Left", "left_stick_left", "Left Stick", "LS Left", true),
            new PadControl("Right", "left_stick_right", "Left Stick", "LS Right", true),
            new PadControl("Up", "right_stick_up", "Right Stick", "RS Up", true),
            new PadControl("Down", "right_stick_down", "Right Stick", "RS Down", true),
            new PadControl("Left", "right_stick_left", "Right Stick", "RS Left", true),
            new PadControl("Right", "right_stick_right", "Right Stick", "RS Right", true),
            new PadControl("Left", "l", "Triggers", "LT", true),
            new PadControl("Right", "r", "Triggers", "RT", true));

        public Xbox() : base(Console, "Xbox Settings")
        {
            Section("System");
            PathChoice("bios_file", "BIOS", fileNameOnly: true, defaultFolder: "BIOS");
            PathChoice("mcpx_rom_file", "MCPX Boot ROM", fileNameOnly: true, defaultFolder: "BIOS");

            Section("Controller");

            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller 1", ShowKeys);
            PositionedBindings(ShowKeys, 286,
                ("L Trigger", "key_l", 55, 5), ("R Trigger", "key_r", 333, 5),
                ("Back", "key_back", 136, 43), ("Start", "key_start", 256, 43),
                ("Up", "key_dpad_up", 81, 86),
                ("Left", "key_dpad_left", 42, 125), ("Right", "key_dpad_right", 120, 125),
                ("Down", "key_dpad_down", 81, 164),
                ("Y", "key_y", 333, 86), ("X", "key_x", 294, 125),
                ("B", "key_b", 372, 125), ("A", "key_a", 333, 164),
                ("L3", "key_l3", 136, 205), ("R3", "key_r3", 214, 205),
                ("White", "key_white", 292, 244), ("Black", "key_black", 370, 244));

            Heading("Left Stick / Right Stick", ShowKeys);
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

            Section("Storage");
            Toggle("logical_dvd_compatibility", "ISO Boot Compatibility", true);
            Note("For logical Xbox disc images, permits verified retail 3944 kernel media classification in RAM only. Off preserves strict physical authentication. Applies on next start.");
            Choice("hdd_mode", "Hard Disk Mode", "Folder Mode", ["Folder Mode", "Image Mode"]);
            PathChoice("hdd_path", "Hard Disk", "hdd_mode", defaultFolder: "HDD");
            Note("Folder Mode uses C and E subfolders; X, Y and Z, the games' caches, are image files. Place retail dashboard files in C. Storage changes apply on next start.");

            Section("Advanced Settings");
            Subsection("Processors");
            Heading("DSP (Processor)");
            Choice("dsp_execution", "Execution Mode", "Recompiler", ["Recompiler", "Interpreter"]);
            Note("Execution-mode changes apply on the next game start.");
        }

        private static readonly string[] RenderSizeGroups = ["Dimensional", "Standard", "Pixel Count"];

        // Use the same render-size families as the other consoles. The picture's size is the game's (its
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
        // shown picture is rendered at exactly that many lines, its width following at the
        // picture's own aspect. The scale is the height over the picture's content lines,
        // so it follows the game's display mode.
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

        // What First Boot asks for. The two files belong together.
        protected override string[] SetupFiles => ["bios_file", "mcpx_rom_file"];
        private static readonly System.Collections.Generic.Dictionary<string, string> Provided = PX86.Settings.GetAllValuesFromString(DefaultSettings);
        protected override bool UsesOwnSystem => System.Array.Exists(SetupFiles, file => !Is(file, Provided[file]));
        protected override void UseOwnSystem(bool own) { foreach (string file in SetupFiles) Set(file, own ? "" : Provided[file]); }
        protected override string SetupIntroduction => "PX86 comes with an Xbox BIOS and MCPX boot ROM of its own. You can also use those of your own console.";
        protected override string ProvidedSystemHelp => "There is nothing else to do. It starts your games.";

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);

            var stored = PX86.Settings.GetAllValues(Console);
            if (!stored.ContainsKey("hdd_path") && stored.TryGetValue("hdd_file", out string? legacyHdd) && !string.IsNullOrWhiteSpace(legacyHdd))
            {
                Set("hdd_path", legacyHdd);
                Set("hdd_mode", "Image Mode");
            }
        }
    }
}
