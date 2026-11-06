using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    public sealed class ApplicationSettingsMenu : SettingsMenuBase
    {
        private readonly ApplicationSettingsPage settings;
        private readonly InternalDNSSettingsPage dns = new();
        private readonly UIButton applyButton;
        private readonly UIButton cancelButton;
        private readonly Action returnToLibrary;
        private bool dnsVisible;
        internal ApplicationSettingsPage Page => settings;
        internal InternalDNSSettingsPage DnsPage => dns;
        internal Action? OverlayDNSRequested;

        public ApplicationSettingsMenu(MainMenu mainMenu, Action returnToLibrary, Action<int, int> resizeWindow)
            : base("ApplicationSettingsMenu", "System Settings", mainMenu, returnToLibrary)
        {
            this.returnToLibrary = returnToLibrary;
            settings = new ApplicationSettingsPage(ShowDNS, resizeWindow);
            applyButton = new UIButton("Apply", new UIRect(500, 347, 108, 30), Apply) { MenuStyle = true };
            cancelButton = new UIButton("Cancel", new UIRect(500, 390, 108, 30), Cancel) { MenuStyle = true };
        }

        public override void OnShow()
        {
            dnsVisible = false;
            SelectPage(settings);
        }

        protected override void AddFooterButtons()
        {
            Add(applyButton);
            Add(cancelButton);
        }

        private void ShowDNS()
        {
            settings.FinishEditBeforeNavigation();
            if (OverlayDNSRequested != null)
            {
                OverlayDNSRequested();
                return;
            }
            dnsVisible = true;
            SelectPage(dns);
        }

        private void Apply()
        {
            if (dnsVisible)
            {
                if (!dns.Apply()) return;
                dnsVisible = false;
                SelectPage(settings, false);
                return;
            }
            if (settings.Apply()) returnToLibrary();
        }

        private void Cancel()
        {
            if (dnsVisible)
            {
                dnsVisible = false;
                SelectPage(settings, false);
                return;
            }
            returnToLibrary();
        }
    }

    public sealed class ApplicationSettingsPage : SettingsPage
    {
        public const string DefaultSettings = """
        ui_window_size = 1024 x 768
        ui_custom_width = 1024
        ui_custom_height = 768
        ui_animated_background = 1
        ui_wallpaper = Default
        ui_wallpaper_files =
        network_driver = Windows Socket
        sidepanel_size = Compact
        sidepanel_position = Left
        sidepanel_auto_hide = 1
        debug_metrics_enabled = 1
        debug_metrics_position = Right
        debug_ipc_port = 28011
        debug_ipc_enabled = 0
        """;

        private static readonly string[] WindowSizes =
        [
            "4:3", "640 x 480", "800 x 600", "1024 x 768",
            "5:4", "1280 x 1024",
            "16:9", "1280 x 720", "1366 x 768", "1920 x 1080", "2560 x 1440", "3840 x 2160",
            "16:10", "1280 x 800", "1440 x 900", "1680 x 1050", "1920 x 1200",
            "Special", "640 x 448", "960 x 672", "1280 x 896", "1600 x 1120", "Custom"
        ];

        private readonly Action showDns;
        private readonly Action<int, int> resizeWindow;
        private bool ipExpanded;
        private (Consoles Type, string Name)[] registeredConsoles = [];

        internal void RegisterConsoles()
        {
            if (registeredConsoles.Length != 0) return;
            registeredConsoles = GameConsole.RegisteredConsoles();
            (string Label, string Key)[] items = new (string, string)[registeredConsoles.Length];
            for (int i = 0; i < items.Length; i++)
                items[i] = (registeredConsoles[i].Name, GameConsole.PreInitKey(registeredConsoles[i].Type));
            SetCheckList("Pre-Init on startup:", items);
        }

        public ApplicationSettingsPage(Action showDns, Action<int, int> resizeWindow) : base(null, "System Settings")
        {
            this.showDns = showDns;
            this.resizeWindow = resizeWindow;
            Section("User Interface");
            Subsection("Window");
            Dropdown("ui_window_size", "Size", "1024 x 768", WindowSizes, ["4:3", "5:4", "16:9", "16:10", "Special"]);
            NumberPair("ui_custom_width", "ui_custom_height", "Custom Size", 1024, 768, () => Is("ui_window_size", "Custom"));
            Subsection("Background");
            Toggle("ui_animated_background", "Animated Background", true, enabled: () => Is("ui_wallpaper", "Default"));
            Dropdown("ui_wallpaper", "Wallpaper", "Default", WallpaperOptions, AddWallpaper, "Add", "ui_wallpaper_files");

            Section("Consoles");
            CheckList("Pre-Init on startup:", []);

            Section("Network");
            Dropdown("network_driver", "Driver", "Windows Socket", ["Windows Socket"], enabled: () => false);
            Button("Internal DNS", "Configure", showDns);
            Button("IP Config Override", "Configure", () => ipExpanded = !ipExpanded,
                captionWhen: () => ipExpanded ? "Collapse" : "Configure");
            IPv4Override("ip", "ip_enabled", "IP", () => ipExpanded);
            IPv4Override("mask", "mask_enabled", "Subnet Mask", () => ipExpanded);
            IPv4Override("gateway", "gateway_enabled", "Default Gateway", () => ipExpanded);

            Section("Side Panel");
            Choice("sidepanel_size", "Size", "Compact", ["Compact", "Full"]);
            Choice("sidepanel_position", "Position", "Left", ["Left", "Right"]);
            Toggle("sidepanel_auto_hide", "Auto-Hide", true);

            Section("Debugging");
            Toggle("debug_metrics_enabled", "System Metrics Window", true);
            Choice("debug_metrics_position", "Position", "Right", ["Left", "Right"], enabled: () => IsOn("debug_metrics_enabled"));
            NumberToggle("debug_ipc_port", "debug_ipc_enabled", "PINE Socket", false, "28011");
        }

        public override void OnSelected()
        {
            ipExpanded = false;
            LoadSettings(DefaultSettings);
            NetworkSettings.AddressOverride[] fields = NetworkSettings.Load();
            string[] names = ["ip", "mask", "gateway"];
            for (int i = 0; i < names.Length; i++)
            {
                string[] octets = fields[i].Address.Split('.');
                for (int j = 0; j < 4; j++) Set($"{names[i]}.{j}", octets[j], false);
                Set(names[i] + "_enabled", fields[i].Enabled ? "1" : "0", false);
            }
            DiscardPendingChanges();
        }

        // This page is transactional. Navigating away or closing without Apply
        // never persists staged changes to either configuration file.
        public override void OnDeselected() { }
        internal void FinishEditBeforeNavigation() => FinishSettingsEdit();

        internal bool Apply()
        {
            FinishSettingsEdit();
            string option = Value("ui_window_size");
            if (!ParseWindowSize(option, Value("ui_custom_width"), Value("ui_custom_height"), out int width, out int height))
            {
                ShowNotice("Invalid window size.");
                return false;
            }

            string[] names = ["ip", "mask", "gateway"];
            NetworkSettings.AddressOverride[] fields = new NetworkSettings.AddressOverride[3];
            for (int i = 0; i < names.Length; i++)
            {
                string address = string.Join(".", Enumerable.Range(0, 4).Select(j => Value($"{names[i]}.{j}")));
                if (!NetworkSettings.IsIPv4(address))
                {
                    ShowNotice("Invalid " + names[i] + " address.");
                    return false;
                }
                fields[i] = new NetworkSettings.AddressOverride(address, IsOn(names[i] + "_enabled"));
            }

            string pinePort = Value("debug_ipc_port");
            if (IsOn("debug_ipc_enabled") && !string.IsNullOrWhiteSpace(pinePort) &&
                (!int.TryParse(pinePort, NumberStyles.None, CultureInfo.InvariantCulture, out int selectedPort) ||
                selectedPort < 1 || selectedPort > 65535))
            {
                ShowNotice("PINE port must be between 1 and 65535.");
                return false;
            }

            Dictionary<string, string> values = new(StringComparer.Ordinal);
            foreach (string key in global::PX86.Settings.GetAllValuesFromString(DefaultSettings).Keys)
                values[key] = Value(key);
            foreach (var (type, _) in registeredConsoles)
            {
                string key = GameConsole.PreInitKey(type);
                values[key] = Value(key);
            }
            if (!NetworkSettings.Save(fields))
            {
                ShowNotice("Unable to save NetOverride.cfg.");
                return false;
            }
            if (!global::PX86.Settings.SetValues(values))
            {
                ShowNotice("Unable to save system settings.");
                return false;
            }
            global::PX86.Settings.DeleteValues(["network_internal_dns_enabled", "network_ip_override_enabled"]);
            resizeWindow(width, height);
            global::PX86.PINE.PINE.Configure();
            DiscardPendingChanges();
            return true;
        }

        public static (int Width, int Height) SavedWindowSize()
        {
            string? option = global::PX86.Settings.GetString("ui_window_size");
            string? customWidth = global::PX86.Settings.GetString("ui_custom_width");
            string? customHeight = global::PX86.Settings.GetString("ui_custom_height");
            return ParseWindowSize(option ?? "1024 x 768", customWidth ?? "1024", customHeight ?? "768", out int width, out int height)
                ? (width, height) : (1024, 768);
        }

        private static bool ParseWindowSize(string option, string customWidth, string customHeight, out int width, out int height)
        {
            width = height = 0;
            if (option == "Custom")
                return int.TryParse(customWidth, NumberStyles.None, CultureInfo.InvariantCulture, out width) &&
                    int.TryParse(customHeight, NumberStyles.None, CultureInfo.InvariantCulture, out height) &&
                    width >= 320 && height >= 200 && width <= 16384 && height <= 16384;
            if (!WindowSizes.Contains(option) || option == "4:3" || option == "5:4" || option == "16:9" || option == "16:10" || option == "Special") return false;
            string[] parts = option.Split('x', StringSplitOptions.TrimEntries);
            return parts.Length == 2 && int.TryParse(parts[0], out width) && int.TryParse(parts[1], out height);
        }

        private string[] WallpaperOptions()
        {
            List<string> options = ["Default"];
            string saved = Value("ui_wallpaper_files");
            foreach (string path in saved.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                if (!options.Contains(path, StringComparer.OrdinalIgnoreCase)) options.Add(path);
            string selected = Value("ui_wallpaper");
            if (!string.IsNullOrWhiteSpace(selected) && !options.Contains(selected, StringComparer.OrdinalIgnoreCase)) options.Add(selected);
            return options.ToArray();
        }

        private void AddWallpaper()
        {
            string? path = UserInterface.PickSettingsFile("Wallpaper");
            if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return;
            string ext = Path.GetExtension(path);
            if (!new[] { ".png", ".jpg", ".jpeg", ".bmp", ".gif" }.Contains(ext, StringComparer.OrdinalIgnoreCase))
            {
                ShowNotice("Choose a PNG, JPG, BMP or GIF wallpaper.");
                return;
            }
            string[] options = WallpaperOptions();
            if (!options.Contains(path, StringComparer.OrdinalIgnoreCase))
                Set("ui_wallpaper_files", string.Join("|", options.Skip(1).Append(path)));
            Set("ui_wallpaper", path);
        }
    }
}
