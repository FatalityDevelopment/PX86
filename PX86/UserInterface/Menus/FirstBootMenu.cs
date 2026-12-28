using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using PX86.GameDatabase;
using PX86.Input;
using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    // The questions of First Boot. Nothing is saved before Finish, so Use Defaults and
    // Cancel leave everything as it was.
    internal sealed class FirstBootPage : SettingsPage
    {
        internal enum Step { Welcome, Screen, Library, Graphics, Controls, Layout, Sticks, SidePanel, Capture, Updates, Consoles, Console, Pipelines, Ready }

        // 1 until First Boot was finished or skipped. An installation from before First
        // Boot has settings without the key, and is not asked.
        private const string DueKey = "first_boot";
        private const string PlayKey = "first_boot_play", LayoutKey = "first_boot_layout",
            GraphicsKey = "first_boot_graphics", ConsolesKey = "first_boot_consoles", PipelinesKey = "first_boot_pipelines", UpdatesKey = "first_boot_updates";
        private const string ScreenshotFolder = "gameplay_screenshot_folder", RecordingFolder = "gameplay_recording_folder";
        private static readonly string[] SavedKeys = ["ui_display_mode", "ui_window_size", "sidepanel_size", "sidepanel_position",
            "sidepanel_auto_hide", ScreenshotFolder, RecordingFolder];

        private const string KeepGraphics = "Keep the Current Settings";
        private static readonly (string Name, int Lines)[] GraphicsLevels =
            [("Default (Best Performance)", 0), ("HD (720p)", 720), ("Full HD (1080p)", 1080), ("Quad HD (1440p)", 1440), ("Ultra HD (2160p)", 2160)];

        // The button layout needs more room for its rows; they start higher then.
        internal bool TallRows => Current == Step.Layout;
        protected override int ContentHeight => TallRows ? 282 : 256;

        // Every button of an XInput pad with its key, placed as in the settings of the consoles: known
        // by where it is. The sticks have their own step, as they have their own heading there.
        private static readonly (string Label, string Input, string Key, int X, int Y)[] Buttons =
        [
            ("LT", "LT", "Q", 36, 0), ("RT", "RT", "O", 356, 0), ("LB", "LB", "E", 36, 38), ("RB", "RB", "U", 356, 38),
            ("Back", "Back", "Backspace", 152, 38), ("Start", "Start", "Enter", 240, 38),
            ("Up", "D-Pad Up", "Up", 88, 81), ("Left", "D-Pad Left", "Left", 50, 120), ("Right", "D-Pad Right", "Right", 126, 120), ("Down", "D-Pad Down", "Down", 88, 159),
            ("Y", "Y", "I", 304, 81), ("X", "X", "J", 266, 120), ("B", "B", "L", 342, 120), ("A", "A", "K", 304, 159),
            ("L3", "LS Click", "F", 136, 195), ("R3", "RS Click", "H", 256, 195)
        ];
        private static readonly (string Label, string Input, string Key, int X, int Y)[] Sticks =
        [
            ("Up", "LS Up", "W", 82, 2), ("Left", "LS Left", "A", 44, 41), ("Right", "LS Right", "D", 120, 41), ("Down", "LS Down", "S", 82, 80),
            ("Up", "RS Up", "Num5", 310, 2), ("Left", "RS Left", "Num1", 272, 41), ("Right", "RS Right", "Num3", 348, 41), ("Down", "RS Down", "Num2", 310, 80)
        ];
        private static readonly (string Label, string Input, string Key, int X, int Y)[] Inputs = [.. Buttons, .. Sticks];
        private static string NameOf(string input) => "play_" + input.Replace(' ', '_').Replace('-', '_').ToLowerInvariant();
        private static readonly ControllerLayout Pad = new("PX86", 1, Array.ConvertAll(Inputs, button =>
            new PadControl(button.Label, NameOf(button.Input), "Buttons", button.Input)));
        private static string PadKey(string input) => $"pad1_{NameOf(input)}";
        private static string KeyboardKey(string input) => "key_" + NameOf(input);

        private (Step Step, Consoles Console)[] steps = [(Step.Welcome, default)];
        private int index;
        internal Step Current => steps[index].Step;
        internal bool First => Current == Step.Welcome;
        internal bool Second => index == 1;
        internal bool Only => steps.Length == 1;
        internal bool Last => index == steps.Length - 1;

        // The console whose settings are open, shown by its own page.
        internal ConsoleSettingsPage? ConsolePage => Current == Step.Console ? PageFor(steps[index].Console) : null;

        // The consoles that are walked through count as one step.
        private static bool Listed(Step step) => step is not (Step.Welcome or Step.Console);
        internal string Progress
        {
            get
            {
                if (Only) return "";
                if (Current != Step.Console)
                    return $"Step {steps.Take(index + 1).Count(item => Listed(item.Step))} of {steps.Count(item => Listed(item.Step))}";
                int first = Array.FindIndex(steps, item => item.Step == Step.Console);
                return $"Console {index - first + 1} of {steps.Count(item => item.Step == Step.Console)}";
            }
        }

        // The steps after the welcome, and which of them is open.
        internal IEnumerable<(string Name, int State)> Steps
        {
            get
            {
                Step open = Current == Step.Console ? Step.Consoles : Current;
                return steps.Where(item => Listed(item.Step)).Select(item => (NameOf(item.Step), item.Step.CompareTo(open)));
            }
        }

        private static IEnumerable<(Consoles Console, ConsoleSettingsPage Page)> Pages =>
            Enum.GetValues<Consoles>().Distinct().Select(console => (console, PageFor(console)!)).Where(item => item.Item2 != null)
                .OrderBy(item => Array.FindIndex(GameConsole.RegisteredConsoles(), console => console.Type == item.Item1)); // As in the library.

        // Some steps depend on what is installed and on the answers.
        private void SelectSteps(Step current)
        {
            List<(Step, Consoles)> next = [];
            foreach (Step step in Enum.GetValues<Step>())
            {
                if (step == Step.Console)
                {
                    if (Is(ConsolesKey, "Yes"))
                        next.AddRange(Pages.Where(item => item.Page.HasSetup).Select(item => (step, item.Console)));
                }
                else if (step switch
                {
                    Step.Graphics => Pages.Any(item => item.Page.HasRenderSize),
                    Step.Layout or Step.Sticks => WithKeyboard || WithController,
                    Step.Consoles => Pages.Any(item => item.Page.HasSetup),
                    _ => true
                }) next.Add((step, default));
            }
            steps = next.ToArray();
            index = Math.Max(0, Array.FindIndex(steps, item => item.Step == current));
        }
        internal string Status { get; private set; } = "";

        internal string Caption => ConsolePage?.ConsoleName ?? NameOf(Current);
        private static string NameOf(Step step) => step switch
        {
            Step.Screen => "Screen",
            Step.Library => "Game Library",
            Step.Graphics => "Graphics",
            Step.Controls => "Controls",
            Step.Layout => "Button Layout",
            Step.Sticks => "Stick Layout",
            Step.SidePanel => "Side Panel",
            Step.Capture => "Screenshots & Video",
            Step.Updates => "Updates",
            Step.Consoles or Step.Console => "Your Consoles",
            Step.Ready => "Your First Game",
            _ => "Build Pipelines"
        };

        // What the step is about, above its options.
        internal string Introduction => Current switch
        {
            Step.Screen => "PX86 and your games share one window. Choose how much of your screen it takes.",
            Step.Library => "Do you have any games you'd like to add? Choose a console and add as many as you like.",
            Step.Graphics => "To improve your gaming experience, you can choose to increase the graphics for applicable consoles, " +
                "or keep them at their default level for better performance.",
            Step.Controls => "How are you playing, with a controller or with the keyboard? Your answer is used for every console.",
            Step.Layout => "What layout would you like to use? It goes to every console, and each button lands in the closest place.",
            Step.Sticks => "The same layout, for the two sticks. On a console without sticks, the left one plays the D-pad when you use the keyboard.",
            Step.SidePanel => "The side panel is your toolbar during a game, with buttons for screenshots, save states and settings.",
            Step.Capture => "Keep your best moments. PX86 takes screenshots and records video while you play.",
            Step.Updates => "PX86 keeps getting fixes and new features. Would you like it to check for a new version automatically?",
            Step.Consoles => "Some consoles start with system software, and PX86 has its own for each of them. Would you like to set up each one now?",
            Step.Console => ConsolePage?.SetupText ?? "",
            Step.Ready => "PX86 is set up. This is how you start your first game:",
            _ => PipelinesStarted ? "Graphics pipelines are required to play. PX86 builds them for your graphics card, one console after another."
                : "Graphics pipelines are required to play. PX86 builds them once for your graphics card. Would you like to build them now, or later?"
        };

        // The games to add, each with its console.
        private readonly List<(Consoles Console, string Path)> games = [];
        internal IReadOnlyList<(Consoles Console, string Path)> Games => games;
        // Executables that Add Folder came across. The library asks about them.
        private readonly HashSet<string> programs = new(StringComparer.OrdinalIgnoreCase);
        internal IReadOnlyCollection<string> Programs => programs;

        // The consoles of the Game Library step in the order of the library, and the one that is open.
        internal (Consoles Type, string Name)[] LibraryConsoles { get; private set; } = [];
        internal int LibraryConsole;
        internal string[] GamesOf(int console) => games.Where(game => game.Console == LibraryConsoles[console].Type)
            .Select(game => Path.GetFileNameWithoutExtension(game.Path)).ToArray();

        internal void PickGames()
        {
            var (type, name) = LibraryConsoles[LibraryConsole];
            string[] files = UserInterface.PickLibraryFiles(new ConsoleLibrary.ConsoleEntry { ConsoleType = (byte)type, Name = name });
            if (files.Length != 0) Search(_ => GameDB.WithoutTracks(files), false);
        }

        // The search goes on beside the page. Stopping it keeps what was found.
        private Task<List<(byte Console, string Path, bool Program)>>? search;
        private bool searchingFolder;
        private CancellationTokenSource? searchStop;
        private int searchFound;
        internal bool Searching => search != null;
        internal int SearchFound => Volatile.Read(ref searchFound);

        internal void PickFolder()
        {
            if (search != null) { searchStop!.Cancel(); return; }
            if (UserInterface.PickSettingsFolder("a folder with games") is { } folder) SearchFolder(folder);
        }

        internal void SearchFolder(string folder) => Search(stop => GameDB.GameFilesIn(folder, stop), true);

        private void Search(Func<CancellationToken, string[]> files, bool folder)
        {
            searchingFolder = folder;
            searchFound = 0;
            Status = "";
            CancellationToken stop = (searchStop = new()).Token;
            search = Task.Run(() => GameDB.IdentifyConsolesAsync(files(stop), stop, count => Volatile.Write(ref searchFound, count)));
        }

        internal void PollSearch()
        {
            if (search is not { IsCompleted: true } done) return;
            search = null;
            searchStop!.Dispose();
            var found = done.IsCompletedSuccessfully ? done.Result : [];
            int asked = 0;
            if (searchingFolder)
            {
                string[] executables = found.Where(game => game.Program && Array.Exists(LibraryConsoles, item => (byte)item.Type == game.Console) &&
                    !games.Exists(chosen => string.Equals(chosen.Path, game.Path, StringComparison.OrdinalIgnoreCase))).Select(game => game.Path).ToArray();
                programs.UnionWith(executables);
                asked = executables.Length;
                found.RemoveAll(game => executables.Contains(game.Path));
            }
            int before = games.Count, usable = found.Count(game => Array.Exists(LibraryConsoles, item => (byte)item.Type == game.Console));
            foreach (var console in found.GroupBy(game => (Consoles)game.Console).Where(group => Array.Exists(LibraryConsoles, item => item.Type == group.Key)))
                AddGames(console.Key, console.Select(game => game.Path).ToArray());
            // Show a console that got some.
            if (found.Count != 0 && !found.Exists(game => (Consoles)game.Console == LibraryConsoles[LibraryConsole].Type))
                LibraryConsole = Math.Max(0, Array.FindIndex(LibraryConsoles, item => found.Exists(game => (Consoles)game.Console == item.Type)));
            string added = usable > games.Count - before ? MainMenu.AddedText(games.Count - before, usable - (games.Count - before)) + " " : "";
            if (asked != 0) Status = added + $"{asked} executable {(asked == 1 ? "file" : "files")} found. The library asks which to add.";
            else if (usable == 0) Status = "No games for the consoles here were found.";
            else if (added.Length != 0) Status = added.TrimEnd();
        }

        internal void RemoveGames() => games.RemoveAll(game => game.Console == LibraryConsoles[LibraryConsole].Type);

        internal void AddGames(Consoles console, string[] paths)
        {
            foreach (string path in paths)
                if (!games.Exists(game => string.Equals(game.Path, path, StringComparison.OrdinalIgnoreCase))) games.Add((console, path));
        }

        internal string[] Text => Current != Step.Ready ? [] :
        [
            "1.  Choose a console at the top of the library.",
            games.Count != 0 ? "2.  Your chosen games are added now. Press Add for more." : "2.  Press Add and select your games, or Add Folder for all games in a folder.",
            "3.  Pick a game and start it.",
            "Want to change the picture, sound or controls? Console Settings has them for each console."
        ];

        // The hotkeys the texts name; they are set in System Settings.
        private Dictionary<string, string> hotkeys = [];
        private string Key(string key) => KeyCaption(hotkeys.GetValueOrDefault(key, string.Empty));

        internal FirstBootPage() : base(null, "First Boot")
        {
            Func<bool> At(Step step) => () => Current == step;

            Spacer(4);
            Dropdown("ui_display_mode", "Display Mode", "Window", ["Window", ApplicationSettingsPage.BorderlessMode], visible: At(Step.Screen));
            Dropdown("ui_window_size", "Window Size", "1024 x 768", ApplicationSettingsPage.WindowSizes.Where(size => size != "Custom").ToArray(),
                ApplicationSettingsPage.WindowSizeGroups, () => Is("ui_display_mode", "Window"), visible: At(Step.Screen));
            Note(() => Is("ui_display_mode", "Window")
                ? "A window leaves room for your other programs. Pick a size that fits well on your screen."
                : "PX86 fills the whole screen, and you can still switch to other programs with Alt+Tab.", At(Step.Screen));
            Note(() => $"Press {Key("ui_fullscreen_key")} at any time to change between a window and full screen.", At(Step.Screen));

            Dropdown(GraphicsKey, "Graphics", GraphicsLevels[0].Name, () => again ? [KeepGraphics, .. GraphicsLevels.Select(level => level.Name)] :
                GraphicsLevels.Select(level => level.Name).ToArray(), () => true, At(Step.Graphics));
            Note(() => Is(GraphicsKey, KeepGraphics) ? "Every console keeps the graphics it has now."
                : Is(GraphicsKey, GraphicsLevels[0].Name) ? "Games are drawn at the size of the original console, which every computer handles best."
                : "Games are drawn with more detail. The higher the level, the more your graphics card has to do. Choose a lower one if games run slowly.", At(Step.Graphics));
            Note(() => "Used for: " + string.Join(", ", Pages.Where(item => item.Page.HasRenderSize).Select(item => item.Page.ConsoleName)) + ".", At(Step.Graphics));

            KeyboardAndControllers(Pad);
            Choice(PlayKey, "Play With", "Keyboard", ["Controller", "Keyboard"], visible: At(Step.Controls));
            ControllerRow("Controller", () => Current == Step.Controls && Is(PlayKey, "Controller"));
            Note(() => Is(PlayKey, "Keyboard") ? "The keyboard is always there, with nothing to connect. The next step shows its keys."
                : WithController ? "Your controller is ready. It also works in the PX86 menus."
                : Is(PlayKey, "Controller") ? "Connect your controller and press Set, then press any button on it. Until then the keyboard is used."
                : "Your controls stay as they are. Choose one of the two to set up every console again.", At(Step.Controls));
            Note("Each console can still have its own controls later, in Console Settings.", At(Step.Controls));

            Func<bool> custom = () => Is(LayoutKey, "Customize");
            Choice(LayoutKey, "Layout", "Default", ["Default", "Customize"], visible: () => Current is Step.Layout or Step.Sticks);
            ControlLayoutRows(() => Current == Step.Layout && WithKeyboard, () => Current == Step.Layout && WithController, custom, 234,
                Array.ConvertAll(Buttons, button => (button.Label, NameOf(button.Input), button.X, button.Y)));
            Spacer(8, At(Step.Sticks));
            Heading("Left Stick / Right Stick", At(Step.Sticks));
            ControlLayoutRows(() => Current == Step.Sticks && WithKeyboard, () => Current == Step.Sticks && WithController, custom, 124,
                Array.ConvertAll(Sticks, button => (button.Label, NameOf(button.Input), button.X, button.Y)));

            Choice("sidepanel_position", "Position", "Left", ["Left", "Right"], visible: At(Step.SidePanel));
            Choice("sidepanel_size", "Size", "Compact", ["Compact", "Full"], visible: At(Step.SidePanel));
            Toggle("sidepanel_auto_hide", "Auto-Hide", true, () => Is("ui_display_mode", "Window"), At(Step.SidePanel));
            Note(() => Is("sidepanel_size", "Full") ? "Full shows the name beside each button." : "Compact shows only the icons, and leaves more room for the game.", At(Step.SidePanel));
            Note(() => !Is("ui_display_mode", "Window") ? $"In full screen the panel stays out of the way. Press {Key("sidepanel_toggle_key")} to show or hide it."
                : IsOn("sidepanel_auto_hide")
                ? $"The panel slides away while you play. Move the mouse to the {Value("sidepanel_position").ToLowerInvariant()} edge or press {Key("sidepanel_toggle_key")} to see it."
                : "The panel stays open beside the game.", At(Step.SidePanel));

            FolderChoice(ScreenshotFolder, "Screenshots", "Screenshots", visible: At(Step.Capture));
            FolderChoice(RecordingFolder, "Recordings", "Recordings", visible: At(Step.Capture));
            Note(() => $"During a game, press {Key("gameplay_screenshot_key")} for a screenshot. Press {Key("gameplay_record_key")} to start a recording and again to stop it.", At(Step.Capture));
            Note("These are the folders they are saved in. You can keep them as they are.", At(Step.Capture));

            Choice(UpdatesKey, "Automatic Check", "No", ["Yes", "No"], visible: At(Step.Updates));
            Note(() => Is(UpdatesKey, "Yes") ? "Each time PX86 starts, it asks GitHub for the newest version. When there is one, you see what changed and decide whether to install it."
                : "PX86 does not check by itself.", At(Step.Updates));
            Note("You can check at any time in Settings, under Updates.", At(Step.Updates));

            Choice(ConsolesKey, "Set Up Each One", "No", ["Yes", "No"], visible: At(Step.Consoles));
            Note(() => Is(ConsolesKey, "Yes") ? "The next pages ask, one console at a time, whether to use PX86's own software or files of yours: " +
                    string.Join(", ", Pages.Where(item => item.Page.HasSetup).Select(item => item.Page.ConsoleName)) + "."
                : "Every console uses the software that comes with PX86. You can change that at any time in Console Settings.", At(Step.Consoles));

            Choice(PipelinesKey, "Build Them", "Now", ["Now", "Later"], () => !PipelinesStarted, At(Step.Pipelines));
            Note(() => !BuildsPipelines ? "Each console then builds its own when you first start it, and you wait for it then."
                : PipelineBuild.Running ? PipelineBuild.Stopping ? "Stopping as soon as this console is finished." : "You can stop at any time. What is finished stays finished."
                : !PipelinesStarted ? "This can take a few minutes. Afterwards every console starts without waiting for it."
                : PipelineBuild.Entries.Any(entry => entry.State != PipelineBuild.State.Done) ? "The others are built the first time you start their console."
                : "Every console is ready to play.", At(Step.Pipelines));
        }

        internal bool BuildsPipelines => Is(PipelinesKey, "Now");
        // Then the answers are saved, and the list stays as the build leaves it.
        internal bool PipelinesStarted { get; private set; }
        internal bool StartPipelines()
        {
            PipelinesStarted = PipelineBuild.Start();
            if (!PipelinesStarted) Status = "PX86 is busy. Try again in a moment.";
            return PipelinesStarted;
        }

        private bool WithKeyboard => Is(PlayKey, "Keyboard");
        private bool WithController => Is(PlayKey, "Controller") && Value(ControllerSettings.DeviceKey(0)).Length != 0;

        private void SetDefaultLayout()
        {
            HostDeviceKind kind = HostGamepads.KindOf(Value(ControllerSettings.DeviceKey(0)));
            foreach (var button in Inputs)
            {
                Set(KeyboardKey(button.Input), button.Key);
                Set(PadKey(button.Input), HostGamepads.DefaultFor(kind, button.Input));
            }
        }

        protected override void AfterChange(string key)
        {
            if (key == LayoutKey)
            {
                if (Is(LayoutKey, "Default")) SetDefaultLayout();
                return;
            }
            if (key == GraphicsKey)
            {
                int level = Array.FindIndex(GraphicsLevels, item => Is(GraphicsKey, item.Name));
                foreach (var (_, page) in Pages) page.PresetRenderSize(level < 0 ? null : GraphicsLevels[level].Lines);
                return;
            }
            if (key == PlayKey || key == ConsolesKey || key == ControllerSettings.DeviceKey(0)) SelectSteps(Current);
            // An input does one thing: its earlier button lets go of it.
            string value = Value(key);
            if (value.Length == 0) return;
            Func<string, string>? keyOf = key.StartsWith("key_play_", StringComparison.Ordinal) ? KeyboardKey :
                key.StartsWith("pad1_play_", StringComparison.Ordinal) ? PadKey : null;
            if (keyOf == null) return;
            foreach (var button in Inputs)
                if (keyOf(button.Input) is var other && other != key && Value(other) == value) Set(other, string.Empty);
        }

        internal static bool IsDue()
        {
            string? stored = global::PX86.Settings.GetString(DueKey);
            if (stored != null) return stored == "1";
            if (File.Exists(Path.Combine(AppContext.BaseDirectory, "Devices", "System", "Settings.cfg"))) return false;
            global::PX86.Settings.SetValue(DueKey, "1");
            return true;
        }

        internal static void Done() => global::PX86.Settings.SetValue(DueKey, "0");

        // again: opened from Settings, where the consoles may have controls of their own already.
        // Then neither answer is selected, and without one the controls stay as they are.
        private bool again;
        internal void Open(bool again, bool pipelinesOnly)
        {
            this.again = again;
            PipelinesStarted = PipelineBuild.Running;
            PipelineBuild.Prepare();
            foreach (var (_, page) in Pages) page.BeginSetup();
            Status = "";
            LoadSettings(ApplicationSettingsPage.DefaultSettings);
            hotkeys = global::PX86.Settings.GetAllValuesFromString(ApplicationSettingsPage.DefaultSettings);
            foreach (var (key, value) in global::PX86.Settings.GetAllValues()) hotkeys[key] = value;
            games.Clear();
            LibraryConsoles = GameConsole.RegisteredConsoles();
            LibraryConsole = 0;
            if (!Is("ui_display_mode", ApplicationSettingsPage.BorderlessMode)) Set("ui_display_mode", "Window", false);
            Set(PlayKey, again ? "" : "Keyboard", false);
            Set(LayoutKey, "Default");
            SelectSteps(Step.Welcome);
            Set(GraphicsKey, again ? KeepGraphics : GraphicsLevels[0].Name, false);
            Set(UpdatesKey, global::PX86.Settings.GetString(UpdateCheck.AutomaticKey) == "1" ? "Yes" : "No", false);
            Set(ConsolesKey, "No", false);
            Set(PipelinesKey, again && !pipelinesOnly ? "Later" : "Now", false);
            if (pipelinesOnly) { steps = [(Step.Pipelines, default)]; index = 0; }
        }

        internal void Close()
        {
            ClosePopups();
            foreach (var (_, page) in Pages) page.EndSetup();
        }
        internal void ClosePopupsOfStep()
        {
            ClosePopups();
            ConsolePage?.CloseSetupPopups();
        }

        internal void Move(int by)
        {
            ClosePopupsOfStep();
            Status = "";
            index = Math.Clamp(index + by, 0, steps.Length - 1);
        }

        internal int Index => index;
        internal void ToPipelines() => Move(Array.FindIndex(steps, item => item.Step == Step.Pipelines) - index);
        // The button that goes on builds first.
        internal bool BuildsNext => Current == Step.Pipelines && BuildsPipelines && !PipelinesStarted;

        internal bool Finish()
        {
            ClosePopups();
            Dictionary<string, string> values = new(StringComparer.Ordinal);
            foreach (string key in SavedKeys) values[key] = Value(key);
            values[UpdateCheck.AutomaticKey] = Is(UpdatesKey, "Yes") ? "1" : "0";
            if (WithController)
            {
                // The controller works in PX86's own menus too.
                foreach (string key in new[] { ControllerSettings.DeviceKey(0), ControllerSettings.DeviceNameKey(0) }) values[key] = Value(key);
                foreach (PadControl control in MenuInput.Pad.Controls) values[ControllerSettings.BindingKey(0, control)] = Value(PadKey(control.Default));
            }
            if (!global::PX86.Settings.SetValues(values)) { Status = "Unable to save the settings."; return false; }

            // Before the controls, which read the pages again.
            foreach (var (_, page) in Pages)
                if (!page.SaveSetup()) { Status = "Unable to save the settings of " + page.ConsoleName + "."; return false; }

            if (WithKeyboard || WithController)
            {
                HostGamepad? device = WithController
                    ? new HostGamepad(Value(ControllerSettings.DeviceKey(0)), Value(ControllerSettings.DeviceNameKey(0))) : null;
                Func<string, string>? layout = Is(LayoutKey, "Default") ? null :
                    WithController ? input => Value(PadKey(input)) : input => Value(KeyboardKey(input));
                foreach (var (_, settings) in Pages)
                    if (!settings.UseControls(device, layout))
                    {
                        Status = "Unable to save the controls for " + settings.ConsoleName + ".";
                        return false;
                    }
            }
            return true;
        }
    }

    // First Boot: after the splash of the very first launch its logo fades, a welcome fades in,
    // and a walk through the most useful settings leads to the library. It fills the window on the
    // library's fog, and every step fades softly into the next. Settings opens it again.
    internal sealed class FirstBootMenu : UIPage
    {
        internal const string PageName = "FirstBoot";
        internal const int SkipButton = 1, BackButton = 2, NextButton = 3, AddGamesButton = 4, RemoveGamesButton = 5, AddFolderButton = 6, ConsoleButtons = 100;
        private static readonly object ButtonTarget = new();

        // The steps on the left, the open one on the right. The rows start 20 from X and 46 from Y.
        private const float Left = 180, Width = 436, X = Left - 20, ButtonTop = 402;
        private float Y => page.TallRows ? 60 : 78;
        private const uint MainText = 0x00F7F2EC, SecondaryText = 0x00CEBEAE, MutedText = 0x00807469, Accent = 0x00EFB06A, Divider = 0x00483B32;
        private static readonly UIRect BackBounds = new(424, ButtonTop, 90, 28);
        // The welcome has its two buttons in the middle.
        private UIRect SkipBounds => page.First ? new(194, 286, 122, 30) : new(20, ButtonTop, 122, 28);
        private UIRect NextBounds => page.First ? new(324, 286, 122, 30) : new(522, ButtonTop, 94, 28);

        // Seconds from the first frame: the splash's logo goes, the welcome comes, then its buttons.
        private const double LogoRest = 0.3, LogoFade = 0.9, WelcomeStart = 1.1, WelcomeFade = 1.0, ButtonsStart = 2.2, ButtonsFade = 0.6, PageFade = 0.5, LeaveFade = 0.25;
        private double welcomeTime, pageTime;
        // The open page fades out before this runs. The frame around it only fades with the
        // welcome and the library.
        private Action? afterFade;
        private double leaveTime;
        private bool frameArrives, frameLeaves;
        private bool Ready => !page.First || welcomeTime > ButtonsStart;
        private static float Fade(double time, double start, double length)
        {
            float x = (float)Math.Clamp((time - start) / length, 0, 1);
            return x * x * (3 - 2 * x);
        }

        private readonly StartupSplash splash;
        private readonly FirstBootPage page = new();
        // The rows of the open step: First Boot's own, or those of a console.
        private SettingsPage Rows => page.ConsolePage ?? (SettingsPage)page;
        private readonly MenuFog fog = new();
        private readonly Action openLibrary;
        private readonly Action<int, int, bool> applyDisplay;
        private readonly Action<IEnumerable<(Consoles Console, string Path)>, IEnumerable<string>> addGames;
        private int hovered = -1, pressed = -1;

        // Set by Settings for its next opening: then there is a setup to keep.
        internal bool FromSettings;
        // Set with it to open only the last step.
        internal bool PipelinesOnly;
        private bool again;
        // The page Use Defaults was pressed on, or -1. The pipelines and what follows them still come, but nothing is saved.
        private int defaultsFrom;
        private bool saved;
        internal FirstBootPage Page => page;

        internal FirstBootMenu(StartupSplash splash, Action openLibrary, Action<int, int, bool> applyDisplay,
            Action<IEnumerable<(Consoles Console, string Path)>, IEnumerable<string>> addGames) : base(PageName, "First Boot")
        {
            this.splash = splash;
            this.openLibrary = openLibrary;
            this.applyDisplay = applyDisplay;
            this.addGames = addGames;
            DrawFrame = false;
            OpaqueBackground = true;
        }

        public override void OnShow()
        {
            again = FromSettings;
            FromSettings = false;
            hovered = pressed = -1;
            page.Open(again, PipelinesOnly);
            PipelinesOnly = false;
            defaultsFrom = -1;
            saved = page.PipelinesStarted;
            pageTime = 0;
            frameArrives = true;
            frameLeaves = false;
            welcomeTime = again ? WelcomeStart : 0;
            afterFade = null;
        }
        public override void OnHide()
        {
            afterFade = null;
            page.Close();
        }

        public override bool WantsAnimation() => true;
        public override void OnAnimationFrame(double elapsedSeconds, double deltaSeconds)
        {
            // A slow frame must not skip a fade.
            double step = Math.Clamp(deltaSeconds, 0, 0.05);
            welcomeTime += step;
            pageTime += step;
            leaveTime += step;
            page.PollSearch();
            if (afterFade is { } next && leaveTime >= LeaveFade)
            {
                afterFade = null;
                next();
            }
            Rows.OnSettingsAnimationFrame(deltaSeconds);
        }

        private string SkipLabel => Building ? "Stop" : again ? "Cancel" : "Use Defaults";
        private string NextLabel => page.BuildsNext ? "Build" : page.Last ? "Finish" : "Next";
        private bool Building => page.PipelinesStarted && PipelineBuild.Running;
        private bool CanSkip => !page.Searching && (Building ? !PipelineBuild.Stopping : !page.PipelinesStarted && (page.Only || page.Current < FirstBootPage.Step.Pipelines));
        private bool CanGoBack => !page.Searching && !page.First && !page.Only && !(page.PipelinesStarted && page.Current == FirstBootPage.Step.Pipelines);
        private bool CanGoOn => !Building && !page.Searching;

        private int HitButton(UIRenderContext canvas, int x, int y) =>
            !Ready ? -1 :
            HitLibrary(canvas, x, y) is var library and >= 0 ? library :
            CanGoOn && canvas.HitTest(NextBounds, x, y) ? NextButton :
            CanGoBack && canvas.HitTest(BackBounds, x, y) ? BackButton :
            CanSkip && canvas.HitTest(SkipBounds, x, y) ? SkipButton : -1;

        internal void Press(int button)
        {
            if (afterFade != null) return;
            switch (button)
            {
                case >= ConsoleButtons: page.LibraryConsole = button - ConsoleButtons; return;
                case AddGamesButton: page.PickGames(); return;
                case AddFolderButton: page.PickFolder(); return;
                case RemoveGamesButton: page.RemoveGames(); return;
                case SkipButton when Building: PipelineBuild.Stop(); return;
                case SkipButton when !again: defaultsFrom = page.Index; Move(0); return;
                case BackButton: Move(-1); return;
                case NextButton when page.BuildsNext: if (Save()) page.StartPipelines(); return;
                case NextButton when !page.Last: Move(1); return;
                case NextButton when Building || !Save(): return;
                case NextButton when !page.Only && defaultsFrom < 0:
                    (int width, int height) = ApplicationSettingsPage.SavedWindowSize();
                    applyDisplay(width, height, ApplicationSettingsPage.SavedBorderless);
                    break;
            }
            FirstBootPage.Done();
            Leave(openLibrary, true);
        }

        // Before the pipelines are built, which takes a while: closing PX86 meanwhile loses nothing.
        private bool Save()
        {
            if (saved) return true;
            if (!page.Only && defaultsFrom < 0 && !page.Finish()) return false;
            FirstBootPage.Done();
            // Use Defaults still adds the chosen games.
            addGames(page.Games, page.Programs);
            return saved = true;
        }

        private void Leave(Action next, bool withFrame)
        {
            page.ClosePopupsOfStep();
            frameLeaves = withFrame;
            leaveTime = 0;
            afterFade = next;
        }

        // By 0: past all questions, to the pipelines. From there, back to where that was.
        private void Move(int by)
        {
            bool toDefaults = by < 0 && defaultsFrom >= 0 && page.Current == FirstBootPage.Step.Pipelines;
            Leave(() =>
            {
                frameArrives = page.First;
                if (by == 0) page.ToPipelines();
                else if (toDefaults)
                {
                    page.Move(defaultsFrom - page.Index);
                    defaultsFrom = -1;
                }
                else page.Move(by);
                pageTime = 0;
                if (page.First) welcomeTime = WelcomeStart;
            }, page.First || by < 0 && page.Second || toDefaults && defaultsFrom == 0);
        }

        public override bool OnPointerDown(UIRenderContext canvas, int x, int y)
        {
            if (afterFade != null) return true;
            // A click does not wait for the welcome.
            if (!Ready) { welcomeTime = ButtonsStart + ButtonsFade; return true; }
            // What is open over the rows takes the click first.
            pressed = Rows.SettingsNavigationLayer > 0 ? -1 : HitButton(canvas, x, y);
            if (pressed < 0) Rows.OnSettingsPointerDown(canvas.Offset(X, Y), x, y);
            return true;
        }
        public override bool OnPointerMove(UIRenderContext canvas, int x, int y) =>
            pressed < 0 && Rows.OnSettingsPointerMove(canvas.Offset(X, Y), x, y);
        public override bool OnPointerUp(UIRenderContext canvas, int x, int y)
        {
            int button = pressed;
            pressed = -1;
            if (button < 0) Rows.OnSettingsPointerUp(canvas.Offset(X, Y), x, y);
            else if (button >= 0 && button == HitButton(canvas, x, y)) Press(button);
            return true;
        }
        public override void OnPointerCancel()
        {
            pressed = -1;
            Rows.OnSettingsPointerCancel();
        }
        public override bool OnPointerHover(UIRenderContext canvas, int x, int y)
        {
            int before = hovered;
            hovered = HitButton(canvas, x, y);
            return hovered != before;
        }
        public override bool IsInteractiveAt(UIRenderContext canvas, int x, int y) =>
            HitButton(canvas, x, y) >= 0 || Rows.IsSettingsInteractiveAt(canvas.Offset(X, Y), x, y);
        public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps) => Rows.OnSettingsWheel(steps);

        public override bool CapturesHostKeyboard() => Rows.CapturesSettingsKeyboard();
        public override bool OnHostKeyDown(int key, bool controlDown) => Rows.OnSettingsKeyDown(key, controlDown);
        public override bool OnHostKeyUp(int key) => Rows.OnSettingsKeyUp(key);
        public override bool OnHostCharacter(char character) => Rows.OnSettingsCharacter(character);

        private UIRect Placed(UIRect r) => new(r.X + X, r.Y + Y, r.Width, r.Height);
        internal override void CollectTargets(List<UITarget> targets)
        {
            if (!Ready || afterFade != null) return;
            Rows.CollectSettingsTargets(targets);
            for (int i = 0; i < targets.Count; i++)
            {
                UITarget t = targets[i];
                targets[i] = new UITarget(t.Owner, t.Part, Placed(t.Bounds), t.Use, t.Clip is { } clip ? Placed(clip) : null,
                    Placed(t.Area), t.Column is { } column ? Placed(column) : null);
            }
            if (NavigationLayer > 0) return;
            foreach (int button in LibraryButtons) targets.Add(new UITarget(ButtonTarget, button, LibraryBounds(button)));
            if (CanSkip) targets.Add(new UITarget(ButtonTarget, SkipButton, SkipBounds));
            if (CanGoBack) targets.Add(new UITarget(ButtonTarget, BackButton, BackBounds));
            if (CanGoOn) targets.Add(new UITarget(ButtonTarget, NextButton, NextBounds));
        }
        internal override int NavigationLayer => Rows.SettingsNavigationLayer;
        internal override bool NavigationModal => NavigationLayer > 0;
        internal override (object Owner, int Part)? DefaultFocus => (ButtonTarget, Building ? SkipButton : NextButton);
        internal override (object Owner, int Part)? TakeFocusRequest() => Rows.TakeSettingsFocusRequest();
        internal override void OnNavigationFocus(object owner, int part)
        {
            if (!ReferenceEquals(owner, ButtonTarget)) Rows.OnSettingsNavigationFocus(owner, part);
        }
        internal override bool OnNavigate(UITarget focus, NavigationCommand command) =>
            !ReferenceEquals(focus.Owner, ButtonTarget) && Rows.OnSettingsNavigate(focus, command);
        // Back never skips the setup by accident: on the first page it does nothing.
        internal override void OnNavigateBack(object? owner)
        {
            if (CanGoBack) Press(BackButton);
            else if (again && CanSkip && !Building) Press(SkipButton);
        }
        internal override bool HasTextFocus => Rows.HasSettingsTextFocus;
        internal override bool HasInputCapture => Rows.HasSettingsInputCapture;

        public override void Draw(UIRenderContext canvas)
        {
            fog.Draw(canvas, ConsoleLibrary.GetDefaultBackColor(1));
            if (page.First) DrawWelcome(canvas);
            else DrawPage(canvas);
            canvas.Opacity = 1;
        }

        // What is left of the page on its way out.
        private float Leaving => afterFade == null ? 1 : 1 - Fade(leaveTime, 0, LeaveFade);

        private void DrawWelcome(UIRenderContext canvas)
        {
            float logo = again ? 0 : 1 - Fade(welcomeTime, LogoRest, LogoFade);
            if (logo > 0)
            {
                canvas.Opacity = logo;
                splash.DrawLogo(canvas);
            }
            float left = Leaving;
            canvas.Opacity = left * Fade(welcomeTime, WelcomeStart, WelcomeFade);
            canvas.DrawText("Welcome", new UIRect(120, 150, 400, 62), 44, false, MainText);
            canvas.Opacity = left * Fade(welcomeTime, ButtonsStart, ButtonsFade);
            canvas.DrawText("Let's get PX86 ready for you. It only takes a minute.", new UIRect(100, 222, 440, 26), 13, false, SecondaryText);
            DrawButton(canvas, SkipLabel, SkipBounds, SkipButton);
            DrawButton(canvas, "Start", NextBounds, NextButton);
        }

        private void DrawButton(UIRenderContext canvas, string caption, UIRect bounds, int button) =>
            canvas.DrawMenuButton(caption, bounds, hovered == button, true, compact: true, bar: false);

        private void DrawPage(UIRenderContext canvas)
        {
            float arriving = Fade(pageTime, 0, PageFade);
            canvas.Opacity = (frameArrives ? arriving : 1) * (frameLeaves ? Leaving : 1);
            canvas.DrawText("SETUP", new UIRect(24, 25, 120, 22), 17, true, MainText, true);
            float top = 64;
            foreach (var (name, state) in page.Steps)
            {
                if (state == 0)
                {
                    canvas.Tint(new UIRect(20, top, 130, 24), 0x00C97D40, 42);
                    canvas.Fill(new UIRect(22, top + 6, 2, 12), Accent, 1);
                }
                canvas.DrawText(name, new UIRect(32, top, 122, 24), 11, false, state == 0 ? MainText : state < 0 ? SecondaryText : MutedText, true);
                top += 25;
            }
            canvas.DrawLine(160, 24, 160, 384, Divider);
            canvas.DrawLine(20, 394, 620, 394, Divider);
            if (CanSkip) DrawButton(canvas, SkipLabel, SkipBounds, SkipButton);
            if (CanGoBack) DrawButton(canvas, "Back", BackBounds, BackButton);
            if (CanGoOn) DrawButton(canvas, NextLabel, NextBounds, NextButton);

            canvas.Opacity = arriving * Leaving;
            canvas.DrawText(page.Caption, new UIRect(Left, 18, 340, 36), 26, false, MainText, true);
            canvas.DrawTextRight(page.Progress, new UIRect(Left + 340, 28, Width - 340, 20), 10, false, SecondaryText);
            canvas.DrawParagraph(page.Introduction, new UIRect(Left, 64, Width, 50), 14, SecondaryText);
            top = 128;
            foreach (string line in page.Text)
            {
                canvas.DrawParagraph(line, new UIRect(Left + 12, top, Width - 12, 40), 14, MainText);
                top += 36;
            }
            Rows.DrawSettings(canvas.Offset(X, Y));
            if (InLibrary) DrawLibrary(canvas);
            if (page.Current == FirstBootPage.Step.Pipelines && page.BuildsPipelines) DrawPipelines(canvas);
            canvas.DrawText(page.Status, new UIRect(Left, 366, Width, 20), 11, false, Accent, true);
        }

        // The Game Library step: all consoles in two rows, below them the open one with its games.
        private bool InLibrary => page.Current == FirstBootPage.Step.Library && page.LibraryConsoles.Length != 0;
        private IEnumerable<int> LibraryButtons
        {
            get
            {
                if (!InLibrary) yield break;
                for (int i = 0; i < page.LibraryConsoles.Length; i++) yield return ConsoleButtons + i;
                if (!page.Searching) yield return AddGamesButton;
                yield return AddFolderButton;
                if (!page.Searching && page.GamesOf(page.LibraryConsole).Length != 0) yield return RemoveGamesButton;
            }
        }
        private UIRect LibraryBounds(int button)
        {
            if (button == AddGamesButton) return new(356, 222, 82, 28);
            if (button == AddFolderButton) return new(443, 222, 82, 28);
            if (button == RemoveGamesButton) return new(530, 222, 82, 28);
            int columns = Math.Max(7, (page.LibraryConsoles.Length + 1) / 2), console = button - ConsoleButtons;
            float width = (float)Width / columns;
            return new(Left + console % columns * width, 116 + console / columns * 48, width, 46);
        }
        private int HitLibrary(UIRenderContext canvas, int x, int y)
        {
            foreach (int button in LibraryButtons)
                if (canvas.HitTest(LibraryBounds(button), x, y)) return button;
            return -1;
        }

        private void DrawLibrary(UIRenderContext canvas)
        {
            for (int i = 0; i < page.LibraryConsoles.Length; i++)
            {
                UIRect cell = LibraryBounds(ConsoleButtons + i);
                bool open = i == page.LibraryConsole;
                if (open || hovered == ConsoleButtons + i) canvas.Tint(cell, 0x00C97D40, open ? (byte)42 : (byte)18);
                if (open) canvas.Fill(new UIRect(cell.X + 4, cell.Y + cell.Height - 2, cell.Width - 8, 2), Accent, 1);
                Type(page.LibraryConsoles[i].Type, new UIRect(cell.X + 2, cell.Y + 5, cell.Width - 4, 35), open ? 1 : 0.75f);
                if (page.GamesOf(i).Length != 0) canvas.Fill(new UIRect(cell.X + cell.Width - 8, cell.Y + 3, 5, 5), Accent, 3);
            }
            void Type(Consoles type, UIRect bounds, float alpha) =>
                canvas.DrawArtwork($"setup-console:{type}", ConsoleLibrary.GetRegisteredArtwork(type), bounds, alpha);

            string name = page.LibraryConsoles[page.LibraryConsole].Name;
            string[] games = page.GamesOf(page.LibraryConsole);
            canvas.DrawText(name, new UIRect(Left + 8, 216, 164, 26), 18, true, MainText, true);
            canvas.DrawText(page.Searching ? $"Looking for games: {page.SearchFound}" : games.Length switch { 0 => "No games chosen", 1 => "1 game chosen", _ => games.Length + " games chosen" },
                new UIRect(Left + 8, 242, 164, 18), 12, false, SecondaryText, true);
            foreach (int button in LibraryButtons.Where(button => button < ConsoleButtons)) canvas.Tint(LibraryBounds(button), 0x00C97D40, 28);
            if (!page.Searching) DrawButton(canvas, "Add Games", LibraryBounds(AddGamesButton), AddGamesButton);
            DrawButton(canvas, page.Searching ? "Stop" : "Add Folder", LibraryBounds(AddFolderButton), AddFolderButton);
            if (!page.Searching && games.Length != 0) DrawButton(canvas, "Remove All", LibraryBounds(RemoveGamesButton), RemoveGamesButton);

            const int Shown = 5;
            int lines = games.Length > Shown ? Shown - 1 : games.Length;
            for (int i = 0; i < lines; i++) canvas.DrawText(games[i], new UIRect(Left + 8, 270 + i * 17, Width - 16, 16), 11, false, MainText, true);
            if (games.Length > lines) canvas.DrawText($"and {games.Length - lines} more", new UIRect(Left + 8, 270 + lines * 17, Width - 16, 16), 11, false, SecondaryText, true);
            if (page.Status.Length == 0) canvas.DrawText(page.Games.Count == 0 ? "Add Folder finds every game inside, for all consoles. You can also add games later, in the library." : "PX86 adds your games with their names and covers when the setup is done.",
                new UIRect(Left, 362, Width, 20), 12, false, SecondaryText, true);
        }

        // Every console with its bar, in two columns.
        private static void DrawPipelines(UIRenderContext canvas)
        {
            PipelineBuild.Entry[] entries = PipelineBuild.Entries;
            int rows = Math.Max(7, (entries.Length + 1) / 2);
            for (int i = 0; i < entries.Length; i++)
            {
                PipelineBuild.Entry entry = entries[i];
                PipelineBuild.State state = entry.State;
                float progress = entry.Progress, x = Left + i / rows * 222, y = 194 + i % rows * 25;
                canvas.DrawText(entry.Name, new UIRect(x, y, 214, 14), 11, false, state == PipelineBuild.State.Waiting ? SecondaryText : MainText, true);
                string text = state switch
                {
                    PipelineBuild.State.Building => $"{(int)(progress * 100)}%",
                    PipelineBuild.State.Done => "Ready",
                    PipelineBuild.State.Failed => "Not built",
                    _ => ""
                };
                canvas.DrawTextRight(text, new UIRect(x + 134, y, 80, 14), 10, false, state == PipelineBuild.State.Building ? Accent : SecondaryText);
                UIRect bar = new(x, y + 16, 214, 3);
                canvas.Fill(bar, Divider, 1);
                if (progress > 0) canvas.Fill(new UIRect(bar.X, bar.Y, Math.Max(3, bar.Width * progress), bar.Height), Accent, 1);
            }
        }

        public override void DrawOverlay(UIRenderContext canvas)
        {
            Rows.DrawSettingsOverlay(canvas.Offset(X, Y));
        }
    }
}
