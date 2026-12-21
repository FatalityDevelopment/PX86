using PX86.Input;

﻿using System;
namespace PX86.Menus.ConsoleSettings
{
    public sealed class Nintendo64 : ConsoleSettingsPage
    {
        public const string Console = "Nintendo 64";
        public const string DefaultSettings = """
        fps_limiter_enabled = 1
        vr4300_execution = Recompiler
        rsp_execution = Recompiler
        rdp_execution = Interpreter
        expansion_pak_enabled = 1
        controller_1_pak = None
        graphics_mode = None
        render_size = Native (No Scaling)
        output_size = Fit to Window
        volume = 100
        key_a = K
        key_b = J
        key_z = Space
        key_start = Enter
        key_l = E
        key_r = U
        key_dpad_up = Up
        key_dpad_down = Down
        key_dpad_left = Left
        key_dpad_right = Right
        key_analog_up = W
        key_analog_down = S
        key_analog_left = A
        key_analog_right = D
        analog_input_level = 100
        key_analog_partial = Shift
        analog_partial_level = 50
        key_c_up = Num5
        key_c_down = Num2
        key_c_left = Num1
        key_c_right = Num3
        """;

        private bool customizeKeys;

        // Four controller ports, each with a standard controller.
        public static readonly ControllerLayout Pad = new("N64 Controller", 4,
            new PadControl("A", "a", "Buttons", "A"),
            new PadControl("B", "b", "Buttons", "X"),
            new PadControl("Z", "z", "Buttons", "LT"),
            new PadControl("Start", "start", "Buttons", "Start"),
            new PadControl("L", "l", "Buttons", "LB"),
            new PadControl("R", "r", "Buttons", "RB"),
            new PadControl("C-Up", "c_up", "C Buttons", "RS Up"),
            new PadControl("C-Down", "c_down", "C Buttons", "RS Down"),
            new PadControl("C-Left", "c_left", "C Buttons", "RS Left"),
            new PadControl("C-Right", "c_right", "C Buttons", "RS Right"),
            new PadControl("Up", "dpad_up", "D-Pad", "D-Pad Up"),
            new PadControl("Down", "dpad_down", "D-Pad", "D-Pad Down"),
            new PadControl("Left", "dpad_left", "D-Pad", "D-Pad Left"),
            new PadControl("Right", "dpad_right", "D-Pad", "D-Pad Right"),
            new PadControl("Up", "analog_up", "Analog Stick", "LS Up", true),
            new PadControl("Down", "analog_down", "Analog Stick", "LS Down", true),
            new PadControl("Left", "analog_left", "Analog Stick", "LS Left", true),
            new PadControl("Right", "analog_right", "Analog Stick", "LS Right", true));
        private readonly Func<(int Width, int Height)> nativeSize;

        private static readonly string[] RenderSizeGroups = ["Dimensional", "Standard", "Pixel Count"];

        private string[] RenderSizes()
        {
            (int width, int height) = nativeSize();
            if (width <= 0 || height <= 0)
            {
                width = 320;
                height = 240;
            }

            var sizes = new System.Collections.Generic.List<string> { "Native (No Scaling)", "Dimensional" };
            for (int scale = 2; scale <= 8; scale++)
                sizes.Add($"{scale}x ({width * scale}x{height * scale})");

            sizes.Add("Standard");
            (string Name, int Height)[] standards = [("HD", 720), ("FHD", 1080), ("QHD", 1440), ("UHD", 2160)];
            foreach ((string name, int targetHeight) in standards)
            {
                // Preserve the original image aspect ratio. 720p/1080p/etc
                // describe the vertical resolution, not a forced 16:9 stretch.
                int targetWidth = (int)Math.Ceiling((double)width * targetHeight / height);
                sizes.Add($"{name} ({targetWidth}x{targetHeight}, {targetHeight}p)");
            }

            sizes.Add("Pixel Count");
            for (int count = 2; count <= 8; count++)
            {
                double factor = Math.Sqrt(count);
                sizes.Add($"{count}x Pixels ({(int)Math.Ceiling(width * factor)}x{(int)Math.Ceiling(height * factor)})");
            }
            return sizes.ToArray();
        }

        private string[] OutputSizes()
        {
            (int width, int height) = nativeSize();
            return BuildOutputSizes(width, height);
        }

        public Nintendo64(Func<(int Width, int Height)> nativeSize) : base(Console, "Nintendo 64 Settings")
        {
            this.nativeSize = nativeSize;
            Section("Controller");
            InputMode(Pad);
            Button("Keybindings", "Customize", () => customizeKeys = !customizeKeys,
                captionWhen: () => customizeKeys ? "Close" : "Customize", visible: () => KeyboardMode);
            Heading("Controller Layout", () => customizeKeys && KeyboardMode);
            PositionedBindings(() => customizeKeys && KeyboardMode, 370,
                ("L", "key_l", 55, 5),
                ("R", "key_r", 365, 5),
                ("Start", "key_start", 211, 45),
                ("D-Up", "key_dpad_up", 80, 90),
                ("D-Left", "key_dpad_left", 16, 130),
                ("D-Right", "key_dpad_right", 144, 130),
                ("D-Down", "key_dpad_down", 80, 170),
                ("C-Up", "key_c_up", 325, 90),
                ("C-Left", "key_c_left", 260, 130),
                ("C-Right", "key_c_right", 385, 130),
                ("C-Down", "key_c_down", 325, 170),
                ("B", "key_b", 210, 175),
                ("A", "key_a", 270, 215),
                ("Stick Up", "key_analog_up", 190, 245),
                ("Stick Left", "key_analog_left", 125, 285),
                ("Stick Right", "key_analog_right", 255, 285),
                ("Stick Down", "key_analog_down", 190, 325),
                ("Z", "key_z", 365, 285));
            Slider("analog_input_level", "Analog Stick Input", 100, visible: () => customizeKeys && KeyboardMode);
            PartialStick("key_analog_partial", "analog_partial_level", () => customizeKeys && KeyboardMode);
            ControllerPortRows();
            Section("Hardware");
            Toggle("expansion_pak_enabled", "Expansion Pak (8 MB)", true);
            Dropdown("controller_1_pak", "Controller 1 Accessory", "None", ["None", "Controller Pak"]);
            Note("4 MB standard / 8 MB with Expansion Pak; applies on restart.");
            Section("Graphics");
            Dropdown("render_size", "Render Size", "Native (No Scaling)", RenderSizes, RenderSizeGroups);
            Dropdown("graphics_mode", "Scaling Filter", "None", ["None", "Bilinear", "Sharp Bilinear", "Bicubic (Mitchell)", "Bicubic (Catmull-Rom)", "Lanczos 2", "Lanczos 3", "Edge-Aware", "Adaptive Sharpen"]);
            Note("None: original pixels  |  Bilinear: soft  |  Other filters: GPU reconstruction");
            Dropdown("output_size", "Output Size", "Fit to Window", OutputSizes);
            Toggle("fps_limiter_enabled", "FPS Limiter", true);
            Section("Audio");
            Slider("volume", "Volume", 100);
            Section("Advanced Settings");
            Subsection("Processors");
            Heading("VR4300 (CPU)");
            Choice("vr4300_execution", "Execution Mode", "Recompiler", ["Recompiler", "Interpreter"]);
            Heading("Reality Signal Processor (RSP)");
            Choice("rsp_execution", "Execution Mode", "Recompiler", ["Recompiler", "Interpreter"]);
            Heading("Reality Display Processor (RDP)");
            Choice("rdp_execution", "Execution Mode", "Interpreter", ["Recompiler", "Interpreter"], disabledOptions: ["Recompiler"]);
            Note("RDP commands are decoded in software; rasterization remains on Vulkan.");
            Note("Processor execution-mode changes apply when starting a game.");
        }

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            // There is no RDP recompiler. Keep its unavailable choice visible but reject old configuration values.
            if (Value("rdp_execution") != "Interpreter") Set("rdp_execution", "Interpreter", false);
            string current = Value("render_size");
            string[] options = RenderSizes();
            string name = current.Split('(')[0].Trim();
            if (name == "1x" || name == "1x Native") name = "Native";
            string selected = "Native (No Scaling)";
            foreach (string option in options)
            {
                if (option.StartsWith(name + " (", StringComparison.Ordinal) ||
                    (name == "Native" && option == "Native (No Scaling)"))
                {
                    selected = option;
                    break;
                }
            }
            Set("render_size", selected, false);
            if (Value("graphics_mode") == "Nearest" || Value("graphics_mode") == "Original")
                Set("graphics_mode", "None", false);
        }
    }
}
