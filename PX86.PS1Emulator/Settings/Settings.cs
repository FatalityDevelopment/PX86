using PX86.Input;

namespace PX86.Menus.ConsoleSettings
{
    public sealed class Playstation1 : ConsoleSettingsPage
    {
        public const string Console = "Playstation 1";
        // Off: the replacement in PX86.PS1Emulator.HLE.NoBios. A user who had a BIOS before this setting
        // existed keeps it.
        public static bool UseBIOS => PX86.Settings.GetString("use_bios", Console) is { } choice ? choice == "1" :
            !string.IsNullOrWhiteSpace(PX86.Settings.GetString("bios_file", Console));

        // Full Boot and Boot BIOS run the console's own boot program, which only the file has.
        public static bool FullBoot => UseBIOS && !string.IsNullOrWhiteSpace(PX86.Settings.GetString("bios_file", Console));

        public const string DefaultSettings = """
        use_bios = 0
        bios_file =
        mc0_mode = Folder Mode
        mc0_path =
        mc1_mode = Folder Mode
        mc1_path =
        key_select = Backspace
        key_start = Enter
        key_dpad_up = Up
        key_dpad_right = Right
        key_dpad_down = Down
        key_dpad_left = Left
        key_l2 = Q
        key_r2 = O
        key_l1 = E
        key_r1 = U
        key_triangle = I
        key_circle = L
        key_cross = K
        key_square = J
        key_l3 = F
        key_r3 = H
        key_analog = VKDC
        left_stick_input_level = 100
        key_left_stick_up = W
        key_left_stick_down = S
        key_left_stick_left = A
        key_left_stick_right = D
        key_left_stick_partial = Shift
        left_stick_partial_level = 50
        right_stick_input_level = 100
        key_right_stick_up = Num5
        key_right_stick_down = Num2
        key_right_stick_left = Num1
        key_right_stick_right = Num3
        key_right_stick_partial = Shift
        right_stick_partial_level = 50
        controller_layout = Analog ON
        key_off_select = Backspace
        key_off_start = Enter
        key_off_dpad_up = W
        key_off_dpad_right = D
        key_off_dpad_down = S
        key_off_dpad_left = A
        key_off_l2 = Q
        key_off_r2 = O
        key_off_l1 = E
        key_off_r1 = U
        key_off_triangle = I
        key_off_circle = L
        key_off_cross = K
        key_off_square = J
        key_off_analog = VKDC
        left_stick_dpad = 0
        controller2_enabled = 0
        p2_key_select =
        p2_key_start =
        p2_key_dpad_up =
        p2_key_dpad_right =
        p2_key_dpad_down =
        p2_key_dpad_left =
        p2_key_l2 =
        p2_key_r2 =
        p2_key_l1 =
        p2_key_r1 =
        p2_key_triangle =
        p2_key_circle =
        p2_key_cross =
        p2_key_square =
        p2_key_l3 =
        p2_key_r3 =
        p2_key_analog =
        p2_left_stick_input_level = 100
        p2_key_left_stick_up =
        p2_key_left_stick_down =
        p2_key_left_stick_left =
        p2_key_left_stick_right =
        p2_key_left_stick_partial =
        p2_left_stick_partial_level = 50
        p2_right_stick_input_level = 100
        p2_key_right_stick_up =
        p2_key_right_stick_down =
        p2_key_right_stick_left =
        p2_key_right_stick_right =
        p2_key_right_stick_partial =
        p2_right_stick_partial_level = 50
        p2_controller_layout = Analog ON
        p2_key_off_select =
        p2_key_off_start =
        p2_key_off_dpad_up =
        p2_key_off_dpad_right =
        p2_key_off_dpad_down =
        p2_key_off_dpad_left =
        p2_key_off_l2 =
        p2_key_off_r2 =
        p2_key_off_l1 =
        p2_key_off_r1 =
        p2_key_off_triangle =
        p2_key_off_circle =
        p2_key_off_cross =
        p2_key_off_square =
        p2_key_off_analog =
        render_size = Native (No Scaling)
        fps_limiter_enabled = 1
        volume = 100
        """;

        private bool customizeKeys, customizeKeys2;

        // Two controller ports, each with an analog controller.
        public static readonly ControllerLayout Pad = new("DualShock", 2,
            new PadControl("Cross", "cross", "Buttons", "A", true),
            new PadControl("Circle", "circle", "Buttons", "B", true),
            new PadControl("Square", "square", "Buttons", "X", true),
            new PadControl("Triangle", "triangle", "Buttons", "Y", true),
            new PadControl("L1", "l1", "Buttons", "LB", true),
            new PadControl("R1", "r1", "Buttons", "RB", true),
            new PadControl("L2", "l2", "Buttons", "LT", true),
            new PadControl("R2", "r2", "Buttons", "RT", true),
            new PadControl("Select", "select", "Buttons", "Back"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("L3", "l3", "Buttons", "LS Click"),
            new PadControl("R3", "r3", "Buttons", "RS Click"),
            new PadControl("Analog", "analog", "Buttons", ""),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up", true),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down", true),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left", true),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right", true),
            new PadControl("Up", "left_stick_up", "Left Stick", "LS Up", true),
            new PadControl("Down", "left_stick_down", "Left Stick", "LS Down", true),
            new PadControl("Left", "left_stick_left", "Left Stick", "LS Left", true),
            new PadControl("Right", "left_stick_right", "Left Stick", "LS Right", true),
            new PadControl("Up", "right_stick_up", "Right Stick", "RS Up", true),
            new PadControl("Down", "right_stick_down", "Right Stick", "RS Down", true),
            new PadControl("Left", "right_stick_left", "Right Stick", "RS Left", true),
            new PadControl("Right", "right_stick_right", "Right Stick", "RS Right", true))
        { StickRange = ControllerLayout.DualShockRange };

        public Playstation1() : base(Console, "Playstation 1 Settings")
        {
            const int paneWidth = 456;
            const int keyWidth = 64;
            const int centerKey = (paneWidth - keyWidth) / 2;
            const int dpadCenterKey = centerKey - 108;
            const int faceCenterKey = centerKey + 108;
            const int crossSpacing = 38;
            const int shoulderLeft = (paneWidth - keyWidth * 2 - 256) / 2;
            const int shoulderRight = shoulderLeft + keyWidth + 256;
            const int selectLeft = (paneWidth - keyWidth * 2 - 24) / 2;
            const int selectRight = selectLeft + keyWidth + 24;

            const int stickLeft = (paneWidth - keyWidth * 2 - 56) / 2;
            const int stickRight = stickLeft + keyWidth + 56;

            Section("System");
            Toggle("use_bios", "Use BIOS");
            PathChoice("bios_file", "BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            Note("Off: PX86's own replacement starts games directly, no file needed. The PlayStation menu and Full Boot need the BIOS.");

            Section("Controller");
            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Choice("controller_layout", "Controller Layout", "Analog ON", ["Analog ON", "Analog OFF"], visible: ShowKeys);
            PositionedBindings(ShowAnalogKeys, 240,
                ("L2", "key_l2", shoulderLeft, 5), ("R2", "key_r2", shoulderRight, 5),
                ("L1", "key_l1", shoulderLeft, 43), ("R1", "key_r1", shoulderRight, 43),
                ("Select", "key_select", selectLeft, 47), ("Start", "key_start", selectRight, 47),
                ("Up", "key_dpad_up", dpadCenterKey, 86), ("Triangle", "key_triangle", faceCenterKey, 86),
                ("Analog", "key_analog", centerKey, 86),
                ("Left", "key_dpad_left", dpadCenterKey - crossSpacing, 125),
                ("Right", "key_dpad_right", dpadCenterKey + crossSpacing, 125),
                ("Square", "key_square", faceCenterKey - crossSpacing, 125),
                ("Circle", "key_circle", faceCenterKey + crossSpacing, 125),
                ("Down", "key_dpad_down", dpadCenterKey, 164), ("Cross", "key_cross", faceCenterKey, 164),
                ("L3", "key_l3", stickLeft, 190), ("R3", "key_r3", stickRight, 190));
            PositionedBindings(ShowDigitalKeys, 210,
                ("L2", "key_off_l2", shoulderLeft, 5), ("R2", "key_off_r2", shoulderRight, 5),
                ("L1", "key_off_l1", shoulderLeft, 43), ("R1", "key_off_r1", shoulderRight, 43),
                ("Select", "key_off_select", selectLeft, 47), ("Start", "key_off_start", selectRight, 47),
                ("Up", "key_off_dpad_up", dpadCenterKey, 86), ("Triangle", "key_off_triangle", faceCenterKey, 86),
                ("Analog", "key_off_analog", centerKey, 86),
                ("Left", "key_off_dpad_left", dpadCenterKey - crossSpacing, 125),
                ("Right", "key_off_dpad_right", dpadCenterKey + crossSpacing, 125),
                ("Square", "key_off_square", faceCenterKey - crossSpacing, 125),
                ("Circle", "key_off_circle", faceCenterKey + crossSpacing, 125),
                ("Down", "key_off_dpad_down", dpadCenterKey, 164), ("Cross", "key_off_cross", faceCenterKey, 164));

            DualStickLevels("left_stick_input_level", "right_stick_input_level", ShowAnalogKeys);
            const int leftStickCenter = paneWidth / 4 - keyWidth / 2;
            const int rightStickCenter = paneWidth * 3 / 4 - keyWidth / 2;
            PositionedBindings(ShowAnalogKeys, 128,
                ("Up", "key_left_stick_up", leftStickCenter, 2), ("Up", "key_right_stick_up", rightStickCenter, 2),
                ("Left", "key_left_stick_left", leftStickCenter - crossSpacing, 41),
                ("Right", "key_left_stick_right", leftStickCenter + crossSpacing, 41),
                ("Left", "key_right_stick_left", rightStickCenter - crossSpacing, 41),
                ("Right", "key_right_stick_right", rightStickCenter + crossSpacing, 41),
                ("Down", "key_left_stick_down", leftStickCenter, 80), ("Down", "key_right_stick_down", rightStickCenter, 80));
            DualStickPartials("key_left_stick_partial", "left_stick_partial_level",
                "key_right_stick_partial", "right_stick_partial_level", ShowAnalogKeys);
            ControllerPortRows();
            Toggle("left_stick_dpad", "Digital Mode: Analog to D-Pad", false, visible: () => ControllersMode);
            Note("Works while Analog is off, for games that do not know the analog controller.", () => ControllersMode);

            // Keyboard player 2. In Controllers mode both ports are set under Controller.
            Section("Controller 2");
            Note("Controller ports are set in the Controller section.", () => ControllersMode);
            Toggle("controller2_enabled", "Connected", false, visible: () => KeyboardMode);
            Button("Keybindings", "Customize", () => customizeKeys2 = !customizeKeys2,
                captionWhen: () => customizeKeys2 ? "Close" : "Customize", visible: () => KeyboardMode);
            Choice("p2_controller_layout", "Controller Layout", "Analog ON", ["Analog ON", "Analog OFF"], visible: ShowKeys2);
            PositionedBindings(ShowAnalogKeys2, 240,
                ("L2", "p2_key_l2", shoulderLeft, 5), ("R2", "p2_key_r2", shoulderRight, 5),
                ("L1", "p2_key_l1", shoulderLeft, 43), ("R1", "p2_key_r1", shoulderRight, 43),
                ("Select", "p2_key_select", selectLeft, 47), ("Start", "p2_key_start", selectRight, 47),
                ("Up", "p2_key_dpad_up", dpadCenterKey, 86), ("Triangle", "p2_key_triangle", faceCenterKey, 86),
                ("Analog", "p2_key_analog", centerKey, 86),
                ("Left", "p2_key_dpad_left", dpadCenterKey - crossSpacing, 125),
                ("Right", "p2_key_dpad_right", dpadCenterKey + crossSpacing, 125),
                ("Square", "p2_key_square", faceCenterKey - crossSpacing, 125),
                ("Circle", "p2_key_circle", faceCenterKey + crossSpacing, 125),
                ("Down", "p2_key_dpad_down", dpadCenterKey, 164), ("Cross", "p2_key_cross", faceCenterKey, 164),
                ("L3", "p2_key_l3", stickLeft, 190), ("R3", "p2_key_r3", stickRight, 190));
            PositionedBindings(ShowDigitalKeys2, 210,
                ("L2", "p2_key_off_l2", shoulderLeft, 5), ("R2", "p2_key_off_r2", shoulderRight, 5),
                ("L1", "p2_key_off_l1", shoulderLeft, 43), ("R1", "p2_key_off_r1", shoulderRight, 43),
                ("Select", "p2_key_off_select", selectLeft, 47), ("Start", "p2_key_off_start", selectRight, 47),
                ("Up", "p2_key_off_dpad_up", dpadCenterKey, 86), ("Triangle", "p2_key_off_triangle", faceCenterKey, 86),
                ("Analog", "p2_key_off_analog", centerKey, 86),
                ("Left", "p2_key_off_dpad_left", dpadCenterKey - crossSpacing, 125),
                ("Right", "p2_key_off_dpad_right", dpadCenterKey + crossSpacing, 125),
                ("Square", "p2_key_off_square", faceCenterKey - crossSpacing, 125),
                ("Circle", "p2_key_off_circle", faceCenterKey + crossSpacing, 125),
                ("Down", "p2_key_off_dpad_down", dpadCenterKey, 164), ("Cross", "p2_key_off_cross", faceCenterKey, 164));

            DualStickLevels("p2_left_stick_input_level", "p2_right_stick_input_level", ShowAnalogKeys2);
            PositionedBindings(ShowAnalogKeys2, 128,
                ("Up", "p2_key_left_stick_up", leftStickCenter, 2), ("Up", "p2_key_right_stick_up", rightStickCenter, 2),
                ("Left", "p2_key_left_stick_left", leftStickCenter - crossSpacing, 41),
                ("Right", "p2_key_left_stick_right", leftStickCenter + crossSpacing, 41),
                ("Left", "p2_key_right_stick_left", rightStickCenter - crossSpacing, 41),
                ("Right", "p2_key_right_stick_right", rightStickCenter + crossSpacing, 41),
                ("Down", "p2_key_left_stick_down", leftStickCenter, 80), ("Down", "p2_key_right_stick_down", rightStickCenter, 80));
            DualStickPartials("p2_key_left_stick_partial", "p2_left_stick_partial_level",
                "p2_key_right_stick_partial", "p2_right_stick_partial_level", ShowAnalogKeys2);

            Section("Memory Cards");
            Choice("mc0_mode", "Slot 1 Mode", "Folder Mode", ["Folder Mode", "Image Mode"]);
            PathChoice("mc0_path", "Slot 1", "mc0_mode", defaultFolder: "MemoryCards");
            Choice("mc1_mode", "Slot 2 Mode", "Folder Mode", ["Folder Mode", "Image Mode"]);
            PathChoice("mc1_path", "Slot 2", "mc1_mode", defaultFolder: "MemoryCards");

            Section("Graphics");
            Toggle("fps_limiter_enabled", "FPS Limiter", true);
            Dropdown("render_size", "Render Size", "Native (No Scaling)", RenderSizes, RenderSizeGroups);
            Note("Internal resolution; Standard uses a stable 240-line raster reference and the selected output height.");

            Section("Audio");
            Slider("volume", "Volume", 100);
        }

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
        // lattice uses a stable 240-line reference, independently of GP1 crops.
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
        private bool ShowAnalogKeys() => ShowKeys() && Is("controller_layout", "Analog ON");
        private bool ShowDigitalKeys() => ShowKeys() && !Is("controller_layout", "Analog ON");

        private bool ShowKeys2() => customizeKeys2 && KeyboardMode;
        private bool ShowAnalogKeys2() => ShowKeys2() && Is("p2_controller_layout", "Analog ON");
        private bool ShowDigitalKeys2() => ShowKeys2() && !Is("p2_controller_layout", "Analog ON");

        // With analog off, the D-pad has the keys of the stick.
        protected override string PadControlOfKey(string name) => !name.StartsWith("off_", StringComparison.Ordinal) ? name :
            name.StartsWith("off_dpad_", StringComparison.Ordinal) ? "left_stick_" + name[9..] : name[4..];

        // What First Boot asks for.
        protected override string[] SetupFiles => ["bios_file"];

        public override void OnSelected()
        {
            customizeKeys = customizeKeys2 = false;
            LoadSettings(DefaultSettings);
            if (PX86.Settings.GetString("use_bios", Console) == null) Set("use_bios", UseBIOS ? "1" : "0");
        }
    }
}
