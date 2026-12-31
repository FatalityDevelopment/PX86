using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using PX86;
using CdpLaunch = PX86.Grpc.CdpLaunch;
using GrpcServer = PX86.Grpc.GrpcServer;

internal static partial class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        ProgramFolder.Init();
        if (args.Length != 0 && args[0] == UpdateInstall.Option) return UpdateInstall.Install(args);
        if (args.Length != 0 && args[0].ToLowerInvariant() is ("-identify" or "--identify")) return Identify(args);
        if (args.Length != 0 && args[0].ToLowerInvariant() is ("-serial" or "--serial")) return Serial(args);
        const string usage = """
            PX86 [-noui | -ui] [-console <gb|gbc|gba|nes|nds|snes|ps1|ps2|n64|gc|xbox|genesis|saturn|dreamcast>]
                 [-game <path>] [-state <path>] [debugger options]
            PX86 -identify <path>
            PX86 -serial [system] <path>

            -noui       Keep all PX86 windows hidden; skip the launcher UI.
            -console    Load and initialize only this console.
            -game       Load a game and start through the console's normal Start().
            -state      Queue this state file for loading when the game starts.
            -render-size <name>        With -noui: the console's Render Size for this run, by its name in the
                        console's settings or the name's first word (UHD, 2x). Default: native.
            -window-size <W>x<H>       With -noui: the hidden window's size. Default: the console's own picture.
            -identify <path>           Print the system a game is for (ps2, psp, xbox360, ...) and close. The path is
                        a game file, a folder with a game's files or a disc drive. Exit code 1: unknown.
            -serial [system] <path>    Print the serial in a game (SLUS-20002, MS-004, T-8109H, ...) and close. The system
                        is one that -identify prints; without it, -identify finds it. Exit code 1: no serial.
            -help       Show usage without initializing the application.

            Environment: PX86_NO_UI, PX86_CONSOLE, PX86_GAME, PX86_STATE.
            Command-line values override environment values. PX86_NO_UI accepts 0/1 or false/true.
            Game requires a console; state requires a game. Paths may be relative to the working directory.
            With -noui alone, no console or graphics window is initialized; gRPC waits for a client.
            -noui does not use the picture settings saved in PX86.
            """;

        string noUIValue = Environment.GetEnvironmentVariable("PX86_NO_UI") ?? "0";
        string consoleName = Environment.GetEnvironmentVariable("PX86_CONSOLE") ?? string.Empty;
        string gameFile = Environment.GetEnvironmentVariable("PX86_GAME") ?? string.Empty;
        string stateFile = Environment.GetEnvironmentVariable("PX86_STATE") ?? string.Empty;
        bool noUI;
        Consoles? selectedConsole = null;
        string renderSize = string.Empty;
        (int Width, int Height)? fixedWindow = null;

        try
        {
            for (int i = 0; i < args.Length; i++)
            {
                string option = args[i].ToLowerInvariant();
                switch (option)
                {
                    case "-help": case "--help": case "-h":
                        Console.WriteLine(usage);
                        Console.WriteLine(CdpLaunch.Usage);
                        return 0;
                    case "-noui": case "--no-ui":
                        noUIValue = "1";
                        break;
                    case "-ui": case "--ui":
                        noUIValue = "0";
                        break;
                    case "-console": case "--console":
                    case "-game": case "--game":
                    case "-state": case "--state":
                    case "-render-size": case "--render-size":
                    case "-window-size": case "--window-size":
                        if (i + 1 >= args.Length || args[i + 1].StartsWith("-", StringComparison.Ordinal))
                            throw new ArgumentException("Missing value for " + args[i] + ".");
                        string value = args[++i];
                        switch (option)
                        {
                            case "-console": case "--console": consoleName = value; break;
                            case "-game": case "--game": gameFile = value; break;
                            case "-render-size": case "--render-size": renderSize = value; break;
                            case "-window-size": case "--window-size": fixedWindow = WindowSize(value); break;
                            default: stateFile = value; break;
                        }
                        break;
                    case UpdateInstall.FailedOption:
                        UpdateInstall.ReportFailure();
                        UpdateCheck.StartAfterFailure();
                        break;
                    default:
                        // Debugger launch options belong to the debugger (CdpLaunch).
                        if (CdpLaunch.Option(args, ref i)) break;
                        throw new ArgumentException("Unknown option: " + args[i]);
                }
            }

            noUI = noUIValue.Trim().ToLowerInvariant() switch
            {
                "1" or "true" => true,
                "" or "0" or "false" => false,
                _ => throw new ArgumentException("PX86_NO_UI must be 0, 1, false or true.")
            };
            if (!noUI && (renderSize.Length != 0 || fixedWindow != null))
                throw new ArgumentException("-render-size and -window-size need -noui.");
            if (!string.IsNullOrWhiteSpace(consoleName))
            {
                selectedConsole = consoleName.Trim().ToLowerInvariant() switch
                {
                    "gb" or "gameboy" => Consoles.GameBoy,
                    "gbc" or "gameboycolor" => Consoles.GameBoyColor,
                    "gba" or "gameboyadvance" => Consoles.GBA,
                    "nes" or "nintendo" => Consoles.NES,
                    "ps1" or "psx" or "playstation" => Consoles.PS1,
                    "nds" or "nintendods" or "nintendo ds" => Consoles.NDS,
                    "snes" or "supernintendo" => Consoles.SNES,
                    "ps2" or "playstation2" => Consoles.PS2,
                    "n64" or "nintendo64" => Consoles.N64,
                    "gc" or "gamecube" => Consoles.GameCube,
                    "xbox" => Consoles.Xbox,
                    "genesis" or "sega genesis" => Consoles.Sega,
                    "saturn" or "sega saturn" => Consoles.Saturn,
                    "dreamcast" or "sega dreamcast" => Consoles.Dreamcast,
                    _ => throw new ArgumentException("Unsupported console: " + consoleName)
                };
            }
            CdpLaunch.SelectGame(ref gameFile, ref selectedConsole);
            if (renderSize.Length != 0 && !selectedConsole.HasValue)
                throw new ArgumentException("-render-size requires -console (or PX86_CONSOLE).");
            if (gameFile.Length != 0)
            {
                if (!selectedConsole.HasValue)
                    throw new ArgumentException("-game requires -console (or PX86_CONSOLE).");
                gameFile = Path.GetFullPath(gameFile);
                if (!File.Exists(gameFile))
                    throw new ArgumentException("Game file does not exist: " + gameFile);
            }
            if (stateFile.Length != 0)
            {
                if (gameFile.Length == 0)
                    throw new ArgumentException("-state requires -game (or PX86_GAME).");
                stateFile = Path.GetFullPath(stateFile);
                if (!File.Exists(stateFile))
                    throw new ArgumentException("State file does not exist: " + stateFile);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException)
        {
            Console.Error.WriteLine(ex.Message);
            Console.Error.WriteLine("Use -help for launch options.");
            return 2;
        }

        UpdateInstall.CleanUp();
        UserInterface? ui = null;
        Window? window = null;
        GraphicsSystem? gs = null;
        DiscordRichPresence? discord = null;
        int exitRequested = 0;
        ConsoleCancelEventHandler cancel = (_, e) =>
        {
            e.Cancel = true;
            Interlocked.Exchange(ref exitRequested, 1);
            CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.Exit;
        };
        if (osMode == OSMode.Windows) Console.CancelKeyPress += cancel;

        try
        {
            string devices = Path.Combine(AppContext.BaseDirectory, "Devices");
            Directory.CreateDirectory(Path.Combine(devices, "Consoles"));
            Directory.CreateDirectory(Path.Combine(devices, "System"));
            Directory.CreateDirectory(Path.Combine(devices, "Network"));

            // Before anything of this run is saved.
            bool firstBoot = !noUI && PX86.Menus.FirstBootPage.IsDue();

            if (noUI)
                Settings.SetForRun(new(StringComparer.Ordinal)
                {
                    ["render_size"] = "Native (No Scaling)", ["graphics_mode"] = "None", ["output_size"] = "Fit to Window",
                    ["screen_orientation"] = "Vertical: [1] above [2]", ["debug_metrics_enabled"] = "0"
                });

            if (!noUI || selectedConsole.HasValue)
            {
                if (noUI)
                {
                    (int width, int height) = fixedWindow ?? (640, 480);
                    window = new Window(true, width, height, hidden: true) { FollowPicture = fixedWindow == null };
                }
                else
                {
                    (int windowWidth, int windowHeight) = PX86.Menus.ApplicationSettingsPage.SavedWindowSize();
                    ui = new UserInterface(windowWidth, windowHeight);
                    window = ui.window;
                    ui.Show("StartupSplash");
                }

                gs = new GraphicsSystem(window);
                window.OnCloseRequested = () => CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.Exit;
                RegisterSupportedConsoles(gs, ui, selectedConsole);
                if (renderSize.Length != 0) SetRenderSize(selectedConsole!.Value, renderSize);
                GameConsole.Initialize(selectedConsole);
                if (selectedConsole.HasValue)
                {
                    GameConsole.SwitchConsoles(selectedConsole.Value);
                    if (GameConsole.ActiveConsole == null || GameConsole.ActiveType != selectedConsole.Value)
                        throw new InvalidOperationException("Console backend is unavailable: " + consoleName);
                    string error = GameConsole.ActiveConsole.ReadError();
                    if (!string.IsNullOrWhiteSpace(error))
                        throw new InvalidOperationException(error);
                }
            }

            Dictionary<Consoles, string> mountedDiscs = new();
            if (ui != null)
            {
                try { discord = new DiscordRichPresence(); }
                catch (Exception ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Discord presence unavailable: " + ex.Message); }
                ui.FinishAnimation();
                if (gameFile.Length == 0)
                    ui.Show(firstBoot ? PX86.Menus.FirstBootMenu.PageName : "MainMenu");
            }
            if (gameFile.Length != 0)
                CrossThreadCMD.SendUI("play_rom", gameFile, Path.GetFileNameWithoutExtension(gameFile));

            // Consoles initialized at startup wait for their first launch.
            UnifiedMemory.Release();
            GrpcServer.Init(noUI);
            // A windowless run ends with its game, unless a debugger launched it (it loads the next).
            bool exitWithGame = noUI && !CdpLaunch.Port.HasValue;
            if ((noUI || CdpLaunch.Port.HasValue) && !GrpcServer.IsRunning)
                throw new InvalidOperationException("The requested gRPC listener could not start.");

            // UI and gRPC requests share this owner-thread mailbox.
            while (Volatile.Read(ref exitRequested) == 0 && (window == null || window.Enabled))
            {
                if (!CrossThreadCMD.UI_MSG_READY)
                {
                    CrossThreadCMD.UISignal.WaitOne(8); // Idle launcher only, never the emulator loop.
                    continue;
                }

                string command = CrossThreadCMD.UI_MSG;
                string file = CrossThreadCMD.UI_FILE_NAME;
                int slot = CrossThreadCMD.UI_STATE_SLOT;
                CrossThreadCMD.UIHandling = true;
                CrossThreadCMD.UI_MSG_READY = false;

                // For every console, so none has to be selected.
                if (command == PipelineBuild.Command && gs != null)
                {
                    PipelineBuild.Run(gs, () => Volatile.Read(ref exitRequested) == 0 && window!.Enabled);
                    CrossThreadCMD.UIHandling = false;
                    Interlocked.Increment(ref CrossThreadCMD.UICompletions);
                    continue;
                }

                IConsoleBackend console = GameConsole.ActiveConsole;
                if (console == null || gs == null)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "No console is loaded; launch with -console to select one.");
                    if (command == "insert_game" || command == "eject_game")
                        CrossThreadCMD.Ack(false);
                    CrossThreadCMD.UIHandling = false;
                    Interlocked.Increment(ref CrossThreadCMD.UICompletions);
                    continue;
                }
                bool succeeded = true;
                // Carousel selection and Settings do not allocate console hardware.
                // Media/launch commands initialize a skipped backend just once.
                if (command is "insert_game" or "eject_game" or "fast_boot" or "full_boot" or
                    "play_rom" or "quick_play" or "launch_file" or "boot_file" or "boot_bios" or
                    "resume" or "restart")
                {
                    if (command is not ("insert_game" or "eject_game") &&
                        GameConsole.ShutDownPrevious(GameConsole.ActiveType))
                    {
                        // What the window still held of it.
                        gs.SetSidePanel(null);
                        gs.ClearConsoleCallbacks();
                        gs.LinkResize(null);
                        GameConsole.ReleaseMemory(shutDown: true);
                        console = GameConsole.ActiveConsole;
                    }
                    UnifiedMemory.Commit();
                    bool initialized = GameConsole.IsInitialized(GameConsole.ActiveType);
                    int ready = GameConsole.EnsureInitialized(GameConsole.ActiveType);
                    if (ready != 0)
                    {
                        succeeded = false;
                        if (ready == -3) ui?.ShowNotice(ConsoleLibrary.GetRegisteredName(GameConsole.ActiveType), GameConsole.NotCompatible + ".");
                        if (command is "insert_game" or "eject_game") CrossThreadCMD.Ack(false);
                        CrossThreadCMD.UIHandling = false;
                        Interlocked.Increment(ref CrossThreadCMD.UICompletions);
                        if (exitWithGame) return 1;
                        continue;
                    }

                    // A disc left in the tray of a console that was shut down meanwhile.
                    if (!initialized && command is not ("insert_game" or "eject_game") &&
                        mountedDiscs.TryGetValue(GameConsole.ActiveType, out string? tray) && tray.Length != 0 &&
                        !MountDisc(console, ui, mountedDiscs, tray))
                    {
                        mountedDiscs.Remove(GameConsole.ActiveType);
                        ui?.SetInsertedDisc(GameConsole.ActiveType, string.Empty);
                    }
                }

                // Live swaps can occur while Start() owns this thread. Reconcile the
                // mounted-media record before handling the next host command.
                if (console.MountedDiscPath is string mounted &&
                    (!mountedDiscs.TryGetValue(GameConsole.ActiveType, out string? previous) || previous != mounted))
                {
                    if (mounted.Length == 0) mountedDiscs.Remove(GameConsole.ActiveType);
                    else mountedDiscs[GameConsole.ActiveType] = mounted;
                    ui?.SetInsertedDisc(GameConsole.ActiveType, mounted);
                }
                switch (command)
                {
                    case "eject_swap_disc":
                    case "hot_swap_disc":
                        succeeded = console.SwapDisc(file, command == "eject_swap_disc");
                        if (succeeded)
                        {
                            mountedDiscs[GameConsole.ActiveType] = file;
                            ui?.SetInsertedDisc(GameConsole.ActiveType, file);
                        }
                        console.SidePanel.CompleteLiveOperation(succeeded, succeeded ? "" : console.ReadError());
                        break;
                    case "controller_analog_mode":
                        succeeded = (file is "0" or "1") && console.SetControllerAnalogMode(file == "1");
                        console.SidePanel.CompleteLiveOperation(succeeded, succeeded ? "" : console.ReadError());
                        break;
                    case "controller_pad_state":
                        succeeded = file.Length == 2 && console.SetControllerPadState(file[0] == '1', file[1] - '0');
                        console.SidePanel.CompleteLiveOperation(succeeded, succeeded ? "" : console.ReadError());
                        break;
                    case "insert_game":
                        succeeded = MountDisc(console, ui, mountedDiscs, file);
                        if (succeeded) ui?.SetActiveGameFileName(file);
                        break;

                    case "eject_game":
                        succeeded = EjectDisc(console, ui, mountedDiscs);
                        if (succeeded) ui?.SetActiveGameFileName(string.Empty);
                        break;

                    case "fast_boot":
                        mountedDiscs.TryGetValue(GameConsole.ActiveType, out string? fastDisc);
                        if (!string.IsNullOrEmpty(fastDisc) &&
                            !string.Equals(fastDisc, file, StringComparison.OrdinalIgnoreCase))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "The selected disc is not inserted.");
                            succeeded = false;
                            break;
                        }
                        if (string.IsNullOrEmpty(fastDisc))
                        {
                            if (!MountDisc(console, ui, mountedDiscs, file))
                            {
                                succeeded = false;
                                break;
                            }
                        }
                        if (LaunchConsole(ui, gs, console, file, discord, 0) != 0)
                        {
                            succeeded = false;
                            EjectTemporaryDisc(console, ui, mountedDiscs);
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "full_boot":
                        mountedDiscs.TryGetValue(GameConsole.ActiveType, out string? fullDisc);
                        if (!string.IsNullOrEmpty(fullDisc) &&
                            !string.Equals(fullDisc, file, StringComparison.OrdinalIgnoreCase))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "The selected disc is not inserted.");
                            succeeded = false;
                            break;
                        }
                        if (string.IsNullOrEmpty(fullDisc))
                        {
                            if (!MountDisc(console, ui, mountedDiscs, file))
                            {
                                succeeded = false;
                                break;
                            }
                        }
                        if (LaunchConsole(ui, gs, console, file, discord, null) != 0)
                        {
                            succeeded = false;
                            EjectTemporaryDisc(console, ui, mountedDiscs);
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "play_rom":
                        if (!console.LoadGame(file))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to load ROM: " + file);
                            string error = console.ReadError();
                            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
                            succeeded = false;
                            break;
                        }
                        if (stateFile.Length != 0)
                        {
                            if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.LoadState, stateFile))
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to queue the startup state: a game command is pending.");
                                succeeded = false;
                                break;
                            }
                            stateFile = string.Empty;
                        }
                        if (LaunchConsole(ui, gs, console, file, discord, null) != 0)
                        {
                            succeeded = false;
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "quick_play":
                        mountedDiscs.TryGetValue(GameConsole.ActiveType, out string? quickDisc);
                        if (!string.Equals(quickDisc, file, StringComparison.OrdinalIgnoreCase) && !console.LoadGame(file))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to load game: " + file);
                            string error = console.ReadError();
                            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
                            succeeded = false;
                            EjectTemporaryDisc(console, ui, mountedDiscs);
                            break;
                        }
                        if (!console.PrepareState(slot))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to prepare save-state slot " + slot);
                            string error = console.ReadError();
                            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
                            succeeded = false;
                            EjectTemporaryDisc(console, ui, mountedDiscs);
                            break;
                        }
                        if (LaunchConsole(ui, gs, console, file, discord, null) != 0)
                        {
                            succeeded = false;
                            EjectTemporaryDisc(console, ui, mountedDiscs);
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "launch_file":
                        if (LaunchConsole(ui, gs, console, file, discord, 1) != 0)
                        {
                            succeeded = false;
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "boot_file":
                        if (LaunchConsole(ui, gs, console, file, discord, 1) != 0)
                        {
                            succeeded = false;
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "boot_bios":
                        if (LaunchConsole(ui, gs, console, string.Empty, discord, null) != 0)
                        {
                            succeeded = false;
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "save_paused":
                    case "load_paused":
                        CrossThreadCMD.TransferPaused(console, file, command == "save_paused");
                        break;
                    case "resume":
                        // Resume uses the running session; it never changes menu visibility or binding.
                        console.SidePanel.SetButtonState("Playback", 1);
                        ui?.StartTracking();
                        Interlocked.Increment(ref CrossThreadCMD.ResumeStarts);
                        int result = console.Start();
                        Interlocked.Increment(ref CrossThreadCMD.ResumeCompletions);
                        ui?.StopTracking();
                        if (console.DebuggerWindow?.Paused != true) gs.HideDebugger();
                        GameConsole.Audio.End();
                        console.SidePanel.SetButtonState("Playback", 0);
                        if (result != 0)
                        {
                            string error = console.ReadError(); // ejecting clears it
                            EjectTemporaryDisc(console, ui, mountedDiscs);
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "Console returned " + result);
                            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
                            discord?.StopGamePresence();
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "restart":
                        // Paused consoles no longer consume GameCMD; restart on the host thread.
                        console.SidePanel.SetButtonState("Playback", 1);
                        ui?.StartTracking();
                        Interlocked.Increment(ref CrossThreadCMD.ResumeStarts);
                        int restartResult = console.Restart();
                        Interlocked.Increment(ref CrossThreadCMD.ResumeCompletions);
                        ui?.StopTracking();
                        if (console.DebuggerWindow?.Paused != true) gs.HideDebugger();
                        GameConsole.Audio.End();
                        console.SidePanel.SetButtonState("Playback", 0);
                        if (restartResult != 0)
                        {
                            string restartError = console.ReadError(); // ejecting clears it
                            EjectTemporaryDisc(console, ui, mountedDiscs);
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "Console returned " + restartResult);
                            if (!string.IsNullOrWhiteSpace(restartError)) ConsoleOutput.PrintLine(ConsoleColor.Red, restartError);
                            discord?.StopGamePresence();
                            ShowLibrary(ui, console);
                        }
                        break;

                    case "console_settings":
                        if (ui == null)
                        {
                            succeeded = false;
                            break;
                        }
                        console.SidePanel.Hide();
                        ui.ShowConsoleSettings(file);
                        break;

                    case "stop":
                        if (exitWithGame) Interlocked.Exchange(ref exitRequested, 1);
                        EjectTemporaryDisc(console, ui, mountedDiscs);
                        gs.HideDebugger();
                        discord?.StopGamePresence();
                        ShowLibrary(ui, console);
                        GameConsole.ReleaseMemory();
                        break;

                    default:
                        succeeded = false;
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Unknown UI command: " + command);
                        break;
                }
                if (command == "insert_game" || command == "eject_game")
                    CrossThreadCMD.Ack(succeeded);
                if (console.DebuggerWindow?.Paused == true) CrossThreadCMD.FinishState(console);
                else Settings.SetForGame(null, null); // its game has ended
                CrossThreadCMD.UIHandling = false;
                Interlocked.Increment(ref CrossThreadCMD.UICompletions);
                if (exitWithGame && !succeeded)
                    return 1;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("PX86 startup or execution failed: " + ex.Message);
            return 1;
        }
        finally
        {
            if (osMode == OSMode.Windows) Console.CancelKeyPress -= cancel;
            GrpcServer.Stop();
            discord?.StopDiscordPresence();
            try
            {
                GameConsole.TearDown();
            }
            finally
            {
                window?.CompleteShutdown();
                window?.WaitForClose();
            }
        }
    }

    private static void ShowLibrary(UserInterface? ui, IConsoleBackend console)
    {
        GameConsole.Recorder.GameEnded();
        console.SidePanel.Hide();
        ui?.Show("MainMenu");
    }

    private static bool MountDisc(IConsoleBackend console, UserInterface? ui, Dictionary<Consoles, string> mounts, string path)
    {
        if (!console.LoadGame(path))
        {
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to insert disc: " + path);
            string error = console.ReadError();
            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
            return false;
        }

        mounts[GameConsole.ActiveType] = path;
        ui?.SetInsertedDisc(GameConsole.ActiveType, path);
        return true;
    }

    private static bool EjectDisc(IConsoleBackend console, UserInterface? ui, Dictionary<Consoles, string> mounts)
    {
        if (!console.EjectGame())
        {
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to eject disc.");
            string error = console.ReadError();
            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
            return false;
        }

        mounts[GameConsole.ActiveType] = string.Empty;
        ui?.SetInsertedDisc(GameConsole.ActiveType, string.Empty);
        return true;
    }

    private static void EjectTemporaryDisc(IConsoleBackend console, UserInterface? ui,
        Dictionary<Consoles, string> mounts)
    {
        if (console.MountedDiscPath is string mounted)
        {
            if (mounted.Length == 0) mounts.Remove(GameConsole.ActiveType);
            else mounts[GameConsole.ActiveType] = mounted;
            ui?.SetInsertedDisc(GameConsole.ActiveType, mounted);
        }
        if (ui?.IsDiscManuallyInserted(GameConsole.ActiveType) == true) return;
        if (mounts.TryGetValue(GameConsole.ActiveType, out string? disc) && !string.IsNullOrEmpty(disc) &&
            EjectDisc(console, ui, mounts))
            ui?.SetActiveGameFileName(string.Empty);
    }

    private static int LaunchConsole(UserInterface? ui, GraphicsSystem gs, IConsoleBackend console, string file, DiscordRichPresence? discord, int? fastMode)
    {
        ui?.SetActiveGameFileName(file);
        ui?.BindSaveStatePanel(console.SidePanel);
        gs.SetSidePanel(console.SidePanel);
        ui?.Exit();
        console.SidePanel.SetButtonState("Playback", 1);
        if (ui != null) console.SidePanel.Show();

        string platform = GameConsole.ActiveType switch
        {
            Consoles.PS1 => "PS1", Consoles.PS2 => "PS2", Consoles.Xbox => "XBOX",
            Consoles.GameCube => "GC", Consoles.GameBoy => "GB", Consoles.GameBoyColor => "GBC",
            Consoles.GBA => "GBA", Consoles.SNES => "SNES", Consoles.NES => "NES", Consoles.N64 => "N64",
            Consoles.NDS => "NDS",
            Consoles.Sega => "GENESIS",
            Consoles.Dreamcast => "DREAMCAST",
            Consoles.Saturn => "SATURN",
            _ => string.Empty
        };
        if (platform.Length > 0 && ui != null && (discord != null || GameConsole.Recorder.Streaming))
        {
            var game = ui.GetGamePresence(file, (byte)GameConsole.ActiveType);
            StreamPlatform.GameStarted(game.Title, GameConsole.ActiveType);
            string key = game.ArtworkKey.Length > 0 ? game.ArtworkKey : game.DatabaseId > 0
                ? "id:" + game.DatabaseId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : game.Title;
            discord?.UpdateGamePresence(platform, key, game.Title, "Playing " + platform, hasArtwork: game.HasArtwork);
        }

        ui?.StartTracking(file);
        int result = fastMode.HasValue ? console.FastStart(file, fastMode.Value) : console.Start();
        ui?.StopTracking();
        if (console.DebuggerWindow?.Paused != true) gs.HideDebugger();
        GameConsole.Audio.End();
        console.SidePanel.SetButtonState("Playback", 0);

        if (result != 0)
        {
            discord?.StopGamePresence();
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Console returned " + result);
            string error = console.ReadError();
            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
        }
        return result;
    }


    private static int Identify(string[] args)
    {
        if (args.Length != 2 || !Path.Exists(args[1]) && !args[1].StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(args.Length != 2 ? "-identify needs one path." : "Not found: " + args[1]);
            return 2;
        }
        MediaSystem? system = MediaIdentifier.Identify(args[1]);
        Console.WriteLine(system is { } known ? MediaIdentifier.NameOf(known) : "unknown");
        return system == null ? 1 : 0;
    }

    private static int Serial(string[] args)
    {
        if (args.Length is not (2 or 3) || !Path.Exists(args[^1]) && !args[^1].StartsWith(@"\\.\", StringComparison.Ordinal))
        {
            Console.Error.WriteLine(args.Length is not (2 or 3) ? "-serial needs a path, or a system and a path." : "Not found: " + args[^1]);
            return 2;
        }
        MediaSystem? system = null;
        if (args.Length == 2) system = MediaIdentifier.Identify(args[1]);
        else
        {
            foreach (MediaSystem known in Enum.GetValues<MediaSystem>())
                if (MediaIdentifier.NameOf(known).Equals(args[1], StringComparison.OrdinalIgnoreCase)) system = known;
            if (system == null)
            {
                Console.Error.WriteLine("Not a system: " + args[1]);
                return 2;
            }
        }
        string? serial = system is { } one ? GameIdentifier.Identify(one, args[^1]) : null;
        Console.WriteLine(serial ?? "none");
        return serial == null ? 1 : 0;
    }

    private static (int Width, int Height) WindowSize(string value)
    {
        string[] parts = value.ToLowerInvariant().Split('x', StringSplitOptions.TrimEntries);
        if (parts.Length == 2 && int.TryParse(parts[0], out int width) && int.TryParse(parts[1], out int height) &&
            width is >= 160 and <= 16384 && height is >= 144 and <= 16384) return (width, height);
        throw new ArgumentException("-window-size is a width and a height, such as 1280x960.");
    }

    // One of the console's own choices, for this run.
    private static void SetRenderSize(Consoles console, string value)
    {
        List<string> choices = [];
        if (console == Consoles.GBA)
            for (int i = 1; i <= 8; i++) choices.Add($"{240 * i}x{160 * i} ({i}x)");
        else if (console is not (Consoles.GameBoy or Consoles.GameBoyColor or Consoles.NES or Consoles.SNES or Consoles.Sega))
        {
            choices.AddRange(["Native (No Scaling)", "HD (720p, aspect kept)", "FHD (1080p, aspect kept)", "QHD (1440p, aspect kept)", "UHD (2160p, aspect kept)"]);
            for (int i = 2; i <= 8; i++) choices.AddRange([$"{i}x (width and height x{i})", $"{i}x Pixels ({i}x the pixel count)"]);
        }
        string? choice = choices.FirstOrDefault(option => option.Equals(value, StringComparison.OrdinalIgnoreCase)) ??
            choices.FirstOrDefault(option => option.StartsWith(value + " (", StringComparison.OrdinalIgnoreCase) ||
                option.EndsWith("(" + value + ")", StringComparison.OrdinalIgnoreCase));
        if (choice == null) throw new ArgumentException("This console has no render size " + value + ".");
        Settings.SetValue("render_size", choice);
    }

    private static void RegisterSupportedConsoles(GraphicsSystem graphics, UserInterface? ui, Consoles? selected)
    {
        foreach (var (type, _, file) in ConsoleProjects.All)
            if (!selected.HasValue || selected == type) RegisterConsoleProject(file, graphics, ui);
    }

    private static void RegisterConsoleProject(string fileName, GraphicsSystem graphics, UserInterface? ui)
    {
        string path = ConsoleProjects.PathOf(fileName);
        // An unavailable project only matters when its emulator is launched.
        // Do not report a missing DLL during library initialization.
        if (!File.Exists(path)) return;

        try
        {
            Assembly assembly = Assembly.LoadFrom(path);
            foreach (Type type in assembly.GetTypes())
            {
                if (!typeof(IConsoleRegistration).IsAssignableFrom(type) || type.IsAbstract || type.IsInterface) continue;
                if (Activator.CreateInstance(type) is IConsoleRegistration registration)
                    registration.Register(graphics, ui, osMode);
            }
        }
        catch (Exception ex)
        {
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Failed to register console project " + fileName + ": " + ex);
        }
    }
}
