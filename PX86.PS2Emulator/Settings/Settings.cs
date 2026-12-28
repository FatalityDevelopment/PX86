using PX86.Input;

namespace PX86.Menus.ConsoleSettings
{
    // The shared settings core owns layout, scrolling, input and persistence.
    public sealed class Playstation2 : ConsoleSettingsPage
    {
        // Matches ConsoleLibrary's name in Consoles.gdb and the Settings.cfg directory.
        public const string Console = "Playstation 2";
        public const string DefaultSettings = """
        bios_file = Devices/Consoles/Playstation 2/BIOS/px86_ps2bios.bin
        console_id_override = 
        console_id_override_enabled = 0
        ilink_id_override = 
        ilink_id_override_enabled = 0
        expansion_packs_enabled = 0
        bios_expansion_pack_file = 
        input_mode = Keyboard (1-Player Only)
        key_l1 = E
        key_l2 = Q
        key_l3 = F
        key_r1 = U
        key_r2 = O
        key_r3 = H
        key_dpad_up = Up
        key_dpad_right = Right
        key_dpad_down = Down
        key_dpad_left = Left
        key_triangle = I
        key_circle = L
        key_cross = K
        key_square = J
        key_select = Backspace
        key_start = Enter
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
        fps_limiter_enabled = 1
        volume = 100
        usb_keyboard_enabled = 1
        usb_keyboard_mode = Hot-Key Swap Inputs
        usb_keyboard_hotkey = Ctrl+F12
        usb_headset_enabled = 0
        usb_storage_mode = Folder Mode
        usb_storage_path = Devices/Consoles/Playstation 2/Mass_Storage/mass0
        usb_storage_size = 1 GB
        usb_storage_read_only = 0
        dev9_network_enabled = 1
        dev9_hdd_mode = Folder Mode
        dev9_hdd_path = Devices/Consoles/Playstation 2/HardDrives/hdd0
        dev9_hdd_size = 40 GB
        mc0_mode = Folder Mode
        mc0_path = Devices/Consoles/Playstation 2/MemoryCards/mc0
        mc1_mode = Folder Mode
        mc1_path = Devices/Consoles/Playstation 2/MemoryCards/mc1
        host_path = Devices/Consoles/Playstation 2/Host/host0
        ee_execution = Recompiler
        vu0_execution = Recompiler
        vu0_recompiler = smartV2
        vu0_chain_from_ee = 0
        vu1_threaded = 0
        vu1_execution = Recompiler
        vu1_recompiler = smartV2
        vu1_chain_from_ee = 0
        vu_fast_math = 0
        iop_execution = Recompiler
        spu2_execution = Native
        vif_execution = Native
        gif_execution = Native
        fast_disc_seek = 1
        disc_seek_time = 100
        render_size = Native (No Scaling)
        """;

        private bool customizeKeys;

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

        private static readonly string[] RenderSizeGroups = ["Dimensional", "Standard", "Pixel Count"];

        // The same three families the N64 offers. The picture's size is the game's (its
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
        public static float RenderScaleOf(string value)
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
        public static int RenderLinesOf(string value)
        {
            if (string.IsNullOrEmpty(value)) return 0;
            if (value.StartsWith("HD (", System.StringComparison.Ordinal)) return 720;
            if (value.StartsWith("FHD (", System.StringComparison.Ordinal)) return 1080;
            if (value.StartsWith("QHD (", System.StringComparison.Ordinal)) return 1440;
            if (value.StartsWith("UHD (", System.StringComparison.Ordinal)) return 2160;
            return 0;
        }

        // What a folder used as a stick or as a hard drive says it holds. An image has its own
        // size.
        public static readonly string[] StickSizes = ["128 MB", "256 MB", "512 MB", "1 GB"];
        public static readonly string[] DiskSizes = ["8 GB", "20 GB", "40 GB", "80 GB"];

        // The bytes one of these names; anything else counts as the other size given, 0 for none.
        public static ulong SizeOf(string value, string otherwise)
        {
            foreach (string known in (System.ReadOnlySpan<string>)[value, otherwise])
                if (System.Array.IndexOf(StickSizes, known) >= 0 || System.Array.IndexOf(DiskSizes, known) >= 0)
                    return ulong.Parse(known.AsSpan(0, known.Length - 3)) << (known[^2] == 'G' ? 30 : 20);
            return 0;
        }

        public Playstation2() : base(Console,"PlayStation 2 Settings")
        {
            // All controller coordinates are relative to the same 456-unit content pane.
            // Center complete groups, then space their individual 64-unit key fields.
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
            PathChoice("bios_file","BIOS",fileNameOnly: true,defaultFolder: "BIOS");
            HexOverride("console_id_override","console_id_override_enabled","Console ID Override");
            HexOverride("ilink_id_override","ilink_id_override_enabled","iLink ID Override");
            Toggle("expansion_packs_enabled","Expansion Packs");
            PathChoice("bios_expansion_pack_file","BIOS Expansion Pack",fileNameOnly: true,enabled: () => IsOn("expansion_packs_enabled"),expansionPack: true,defaultFolder: "Expansion");

            Section("Controller");
            InputMode(Pad);
            Button("Keybindings","Customize",() => customizeKeys = !customizeKeys,captionWhen: () => customizeKeys ? "Close" : "Customize",visible: () => KeyboardMode);

            Heading("Controller Layout",ShowKeys);
            PositionedBindings(ShowKeys,240,("L2", "key_l2", shoulderLeft, 5),("R2", "key_r2", shoulderRight, 5),("L1", "key_l1", shoulderLeft, 43),("R1", "key_r1", shoulderRight, 43),("Select", "key_select", selectLeft, 47),("Start", "key_start", selectRight, 47),("Up", "key_dpad_up", dpadCenterKey, 86),("Triangle", "key_triangle", faceCenterKey, 86),("Analog", "key_analog", centerKey, 86),("Left", "key_dpad_left", dpadCenterKey - crossSpacing, 125),("Right", "key_dpad_right", dpadCenterKey + crossSpacing, 125),("Square", "key_square", faceCenterKey - crossSpacing, 125),("Circle", "key_circle", faceCenterKey + crossSpacing, 125),("Down", "key_dpad_down", dpadCenterKey, 164),("Cross", "key_cross", faceCenterKey, 164),("L3", "key_l3", stickLeft, 190),("R3", "key_r3", stickRight, 190));

            DualStickLevels("left_stick_input_level","right_stick_input_level",ShowKeys);
            // Two 208-unit groups, symmetrically centered in the 456-unit pane.
            const int leftStickCenter = (paneWidth / 4) - keyWidth / 2;
            const int rightStickCenter = (paneWidth * 3 / 4) - keyWidth / 2;
            const int stickSide = crossSpacing;
            PositionedBindings(ShowKeys,128,("Up", "key_left_stick_up", leftStickCenter, 2),("Up", "key_right_stick_up", rightStickCenter, 2),("Left", "key_left_stick_left", leftStickCenter - stickSide, 41),("Right", "key_left_stick_right", leftStickCenter + stickSide, 41),("Left", "key_right_stick_left", rightStickCenter - stickSide, 41),("Right", "key_right_stick_right", rightStickCenter + stickSide, 41),("Down", "key_left_stick_down", leftStickCenter, 80),("Down", "key_right_stick_down", rightStickCenter, 80));
            DualStickPartials("key_left_stick_partial","left_stick_partial_level","key_right_stick_partial","right_stick_partial_level",ShowKeys);
            ControllerPortRows();
            Section("Graphics");
            Toggle("fps_limiter_enabled","FPS Limiter",true);
            Dropdown("render_size","Render Size","Native (No Scaling)",RenderSizes,RenderSizeGroups);
            Note("Internal resolution; changes take effect at the next frame.");

            Section("Audio");
            Slider("volume","Volume",100);

            Section("USB");
            Toggle("usb_keyboard_enabled","Keyboard");
            Choice("usb_keyboard_mode","Keyboard Mode","Hot-Key Swap Inputs",["Virtual Keyboard", "Hot-Key Swap Inputs"],() => IsOn("usb_keyboard_enabled"));
            Key("usb_keyboard_hotkey","Hotkey","Ctrl+F12",() => IsOn("usb_keyboard_enabled") && Is("usb_keyboard_mode","Hot-Key Swap Inputs"));
            Toggle("usb_headset_enabled","Headset",enabled: () => false);
            Choice("usb_storage_mode","Mass Storage Mode","Folder Mode",["Folder Mode", "Image Mode"]);
            PathChoice("usb_storage_path","Mass Storage","usb_storage_mode",defaultFolder: "Mass_Storage");
            Dropdown("usb_storage_size","Mass Storage Size","1 GB",StickSizes,enabled: () => Is("usb_storage_mode","Folder Mode"),width: 80);
            Toggle("usb_storage_read_only","Mass Storage Write Protection");

            Section("DEV9");
            Toggle("dev9_network_enabled","Network Adapter");
            Note("Internal DNS is set up for every console in System Settings, under Network.");
            Button("Network Configuration","Configure",() => OpenNetworkConfigurator(new PX86.PS2Emulator.NetworkCards(Value)),() => !PX86.PS2Emulator.Program.InUse);
            Note("Close the game to change the network configurations on the memory cards.",() => PX86.PS2Emulator.Program.InUse);
            Choice("dev9_hdd_mode","Hard Drive Mode","Folder Mode",["Folder Mode", "Image Mode"]);
            PathChoice("dev9_hdd_path","Hard Drive","dev9_hdd_mode",defaultFolder: "HardDrives");
            Dropdown("dev9_hdd_size","Hard Drive Size","40 GB",DiskSizes,enabled: () => Is("dev9_hdd_mode","Folder Mode"),width: 80);

            Section("Memory Cards");
            Choice("mc0_mode","Slot 1 Mode","Folder Mode",["Folder Mode", "Image Mode"]);
            PathChoice("mc0_path","Slot 1","mc0_mode",defaultFolder: "MemoryCards");
            Choice("mc1_mode","Slot 2 Mode","Folder Mode",["Folder Mode", "Image Mode"]);
            PathChoice("mc1_path","Slot 2","mc1_mode",defaultFolder: "MemoryCards");

            Section("Advanced Settings");
            FolderChoice("host_path","Host Directory","Devices/Consoles/Playstation 2/Host/host0");

            Subsection("Debugging");

            Subsection("Processors");
            Heading("Emotion Engine (EE)");
            Choice("ee_execution","Execution Mode","Recompiler",["Recompiler", "Interpreter"]);

            Heading("Vector Unit 0");
            Choice("vu0_execution","Execution Mode","Recompiler",["Recompiler", "Interpreter"]);
            Choice("vu0_recompiler","Recompiler Mode","smartV2",["Cycle Dependant", "smartV2"],() => Is("vu0_execution","Recompiler"));
            Toggle("vu0_chain_from_ee","Chain From EE",enabled: () => Is("vu0_execution","Recompiler"),hint: "Chaining disables VU metrics");

            Heading("Vector Unit 1");
            Toggle("vu1_threaded","Threaded Mode");
            Choice("vu1_execution","Execution Mode","Recompiler",["Recompiler", "Interpreter"]);
            Choice("vu1_recompiler","Recompiler Mode","smartV2",["Cycle Dependant", "smartV2"],() => Is("vu1_execution","Recompiler"));
            Toggle("vu1_chain_from_ee","Chain From EE",enabled: () => !IsOn("vu1_threaded") && Is("vu1_execution","Recompiler"),hint: "Chaining disables VU metrics");
            Toggle("vu_fast_math","Fast VU Math (inexact)",
                enabled: () => Is("vu0_recompiler","smartV2") || Is("vu1_recompiler","smartV2"),
                hint: "smartV2 VU0/VU1: skips the PS2 adder alignment and operand clamps. Faster; some games may misrender");

            Heading("Input Output Processor (IOP)");
            Choice("iop_execution","Execution Mode","Recompiler",["Recompiler", "Interpreter"]);
            Heading("Sound Processing Unit 2 (SPU2)");
            Choice("spu2_execution","Execution Mode","Native",["Native", "Managed"]);
            Heading("Vector Interface (VIF)");
            Choice("vif_execution","Execution Mode","Native",["Native", "Managed"]);
            Heading("Graphics Interface (GIF)");
            Choice("gif_execution","Execution Mode","Native",["Native", "Managed"]);

            Subsection("Disc Drive");
            Toggle("fast_disc_seek","Fast Disc Seek",true,hint: "Leaves out the laser's travel time");
            Number("disc_seek_time","Seek Time (ms)",100,1000,() => !IsOn("fast_disc_seek"),"Long seek; short ones take 30%");
        }

        private bool ShowKeys() => customizeKeys && KeyboardMode;

        // What First Boot asks for.
        protected override string[] SetupFiles => ["bios_file"];
        private static readonly string ProvidedBios = PX86.Settings.GetAllValuesFromString(DefaultSettings)["bios_file"];
        protected override bool UsesOwnSystem => !Is("bios_file", ProvidedBios);
        protected override void UseOwnSystem(bool own) => Set("bios_file", own ? "" : ProvidedBios);
        protected override string SetupIntroduction => "PX86 comes with a PlayStation 2 BIOS of its own. You can also use the BIOS of your own console.";
        protected override string ProvidedSystemHelp => "There is nothing else to do. It starts your games, and has menus for memory cards, files, network and settings.";

        public override void OnSelected()
        {
            customizeKeys = false;
            LoadSettings(DefaultSettings);
            if (IsOn("usb_headset_enabled")) Set("usb_headset_enabled","0");
            if (!Is("vu0_execution","Recompiler") && IsOn("vu0_chain_from_ee")) Set("vu0_chain_from_ee","0");
            if ((!Is("vu1_execution","Recompiler") || IsOn("vu1_threaded")) && IsOn("vu1_chain_from_ee")) Set("vu1_chain_from_ee","0");
            // A value saved under an older label: keep its family and step.
            string current = Value("render_size");
            string name = current.Split('(')[0].Trim();
            string selected = "Native (No Scaling)";
            foreach (string option in RenderSizes())
            {
                if (option.StartsWith(name + " (", System.StringComparison.Ordinal) ||
                    (name == "Native" && option == "Native (No Scaling)"))
                {
                    selected = option;
                    break;
                }
            }
            if (selected != current) Set("render_size", selected, false);
        }

        protected override void AfterChange(string key)
        {
            if (key == "vu0_execution" && !Is("vu0_execution","Recompiler") && IsOn("vu0_chain_from_ee")) Set("vu0_chain_from_ee","0");
            if ((key == "vu1_execution" || key == "vu1_threaded") && (!Is("vu1_execution","Recompiler") || IsOn("vu1_threaded")) && IsOn("vu1_chain_from_ee")) Set("vu1_chain_from_ee","0");
        }
    }
}



