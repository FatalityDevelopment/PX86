using PX86.Input;
using System;
using System.Collections.Generic;

namespace PX86.Menus.ConsoleSettings
{
    public sealed class NintendoDS : ConsoleSettingsPage
    {
        public const string Console = "Nintendo DS";
        // Off: the replacements in PX86.NDSEmulator.HLE.NoBios. A user who had files before this setting
        // existed keeps them.
        public static bool UseBIOS => PX86.Settings.GetString("use_bios", Console) is { } choice ? choice == "1" :
            !string.IsNullOrWhiteSpace(PX86.Settings.GetString("bios9_file", Console)) ||
            System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", Console, "BIOS", "bios9.bin"));

        // Full Boot and Boot BIOS run the console's own boot program, which only the files have.
        public static bool FullBoot => UseBIOS && new[] { "bios9_file", "bios7_file", "firmware_file" }.All(file => !string.IsNullOrWhiteSpace(PX86.Settings.GetString(file, Console)));

        public const string DefaultSettings = """
        use_bios = 0
        bios9_file =
        bios7_file =
        firmware_file =
        backup_type = Automatic
        fps_limiter_enabled = 1
        graphics_mode = None
        screen_orientation = Vertical: [1] above [2]
        render_size = Native (No Scaling)
        output_size = Fit to Window
        volume = 100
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
        """;

        private bool customizeKeys;

        // The handheld's built-in buttons, as one port. The touch screen stays on the mouse.
        public static readonly ControllerLayout Pad = new("Built-in Controls", 1,
            new PadControl("A", "a", "Buttons", "B"),
            new PadControl("B", "b", "Buttons", "A"),
            new PadControl("X", "x", "Buttons", "Y"),
            new PadControl("Y", "y", "Buttons", "X"),
            new PadControl("L", "l", "Buttons", "LB"),
            new PadControl("R", "r", "Buttons", "RB"),
            new PadControl("Select", "select", "Buttons", "Back"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"));

        private static readonly string[] RenderSizeGroups = ["Dimensional", "Standard", "Pixel Count"];
        private static string[] RenderSizes()
        {
            var sizes = new List<string> { "Native (No Scaling)", "Dimensional" };
            for (int i = 2; i <= 8; i++) sizes.Add($"{i}x (width and height x{i})");
            sizes.Add("Standard");
            sizes.AddRange(["HD (720p, aspect kept)", "FHD (1080p, aspect kept)", "QHD (1440p, aspect kept)", "UHD (2160p, aspect kept)"]);
            sizes.Add("Pixel Count");
            for (int i = 2; i <= 8; i++) sizes.Add($"{i}x Pixels ({i}x the pixel count)");
            return sizes.ToArray();
        }

        public static int RenderLinesOf(string? value)
        {
            if (string.IsNullOrEmpty(value)) return 192;
            if (value.StartsWith("HD (", StringComparison.Ordinal)) return 720;
            if (value.StartsWith("FHD (", StringComparison.Ordinal)) return 1080;
            if (value.StartsWith("QHD (", StringComparison.Ordinal)) return 1440;
            if (value.StartsWith("UHD (", StringComparison.Ordinal)) return 2160;
            if (value[0] >= '2' && value[0] <= '8' && value.Length > 1 && value[1] == 'x')
                return (int)Math.Round(192 * (value.Contains("x Pixels", StringComparison.Ordinal) ? Math.Sqrt(value[0] - '0') : value[0] - '0'));
            // Existing NDS settings used explicit per-screen dimensions.
            int sep = value.IndexOf('x');
            if (sep > 0 && int.TryParse(value.AsSpan(0, sep), out int width) && width >= 256 && width <= 2048 && width % 256 == 0)
                return 192 * (width / 256);
            return 192;
        }

        private static readonly string[] ScreenOrientations =
        [
            "Vertical: [1] above [2]",
            "Horizontal: [1][2]",
            "Horizontal: [2][1]",
            "Vertical: [2] above [1]"
        ];

        private string[] OutputSizes()
        {
            return Value("screen_orientation") is "Horizontal: [1][2]" or "Horizontal: [2][1]"
                ? BuildOutputSizes(512, 192)
                : BuildOutputSizes(256, 384);
        }

        protected override void AfterChange(string key)
        {
            if (key == "screen_orientation" && Array.IndexOf(OutputSizes(), Value("output_size")) < 0)
                Set("output_size", "Fit to Window");
        }

        public NintendoDS() : base(Console, "Nintendo DS Settings")
        {
            Section("System");
            Toggle("use_bios", "Use BIOS");
            PathChoice("bios9_file", "ARM9 BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            PathChoice("bios7_file", "ARM7 BIOS", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            PathChoice("firmware_file", "Firmware", fileNameOnly: true, enabled: () => IsOn("use_bios"), defaultFolder: "BIOS");
            Note("Off: PX86's own replacement starts games directly, no files needed. The DS menu, Full Boot and encrypted game dumps need the files.");

            Dropdown("backup_type", "Cartridge Backup", "Automatic", PX86.NDSEmulator.HWController.Backup.Types);
            Note("Automatic identifies backup hardware from the four-character ROM header code. Unknown devices require manual selection. Manual selection overrides detection on restart. Each device type and capacity has its own RomData file. Save states restore their recorded hardware.");

            Section("Controller");

            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller Layout", () => customizeKeys && KeyboardMode);
            PositionedBindings(() => customizeKeys && KeyboardMode, 238,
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


            ControllerPortRows();
            Section("Graphics");
            ScreenLayout("screen_orientation", "Screen Orientation", ScreenOrientations[0], ScreenOrientations,
                [(false, false), (true, false), (true, true), (false, true)]);
            Note("1: upper screen. 2: lower touchscreen.");
            Dropdown("render_size", "Render Size", "Native (No Scaling)", RenderSizes, RenderSizeGroups);
            Note("Render Size: internal 3D raster resolution per screen. 2D layers and guest display capture retain native sampling.");
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Enhanced", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);
            Note("Output Size: combined upper and lower screens.");
            Toggle("fps_limiter_enabled", "FPS Limiter", true);

            Section("Audio");
            Slider("volume", "Volume", 100);
        }

        // What First Boot asks for.
        protected override string[] SetupFiles => ["bios9_file", "bios7_file", "firmware_file"];

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (PX86.Settings.GetString("use_bios", Console) == null) Set("use_bios", UseBIOS ? "1" : "0");
        }
    }
}
