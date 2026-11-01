using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using PX86;
using PineServer = PX86.PINE.PINE;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        string devices = Path.Combine(AppContext.BaseDirectory, "Devices");
        Directory.CreateDirectory(Path.Combine(devices, "Consoles"));
        Directory.CreateDirectory(Path.Combine(devices, "System"));
        Directory.CreateDirectory(Path.Combine(devices, "Network"));
        (int windowWidth, int windowHeight) = PX86.Menus.ApplicationSettingsPage.SavedWindowSize();
        UserInterface ui = new UserInterface(windowWidth, windowHeight);
        ui.Show("StartupSplash");

        GraphicsSystem gs = new(ui.window);
        // The host window owns shutdown. A running console must release its
        // blocking Start() loop before Main can reach final TearDown().
        ui.window.OnCloseRequested = () => CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.Exit;
        RegisterSupportedConsoles(gs, ui);
        GameConsole.Initialize();
        PineServer.Init();
        Dictionary<Consoles, string> mountedDiscs = new();
        DiscordRichPresence? discord = null;
        try { discord = new DiscordRichPresence(); }
        catch (Exception ex) { ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Discord presence unavailable: " + ex.Message); }

        // Startup work may finish before or after the logo reveal. Wait only
        // for the current page's finite animation, then switch pages directly.
        ui.FinishAnimation();
        ui.Show("MainMenu");

        // The native window has its own message thread. Only the host core
        // reads this UI mailbox; individual consoles consume GameCMD separately.
        while (ui.window.Enabled)
        {
            if (!CrossThreadCMD.UI_MSG_READY)
            {
                Thread.Sleep(8); // Idle launcher only, never the emulator loop.
                continue;
            }

            string command = CrossThreadCMD.UI_MSG;
            string file = CrossThreadCMD.UI_FILE_NAME;
            int slot = CrossThreadCMD.UI_STATE_SLOT;
            CrossThreadCMD.UI_MSG_READY = false;

            IConsoleBackend console = GameConsole.ActiveConsole;
            bool succeeded = true;

            switch (command)
            {
                case "insert_game":
                    succeeded = MountDisc(console, ui, mountedDiscs, file);
                    if (succeeded) ui.SetActiveGameFileName(file);
                    break;

                case "eject_game":
                    succeeded = EjectDisc(console, ui, mountedDiscs);
                    if (succeeded) ui.SetActiveGameFileName(string.Empty);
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
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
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
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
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
                    if (LaunchConsole(ui, gs, console, file, discord, null) != 0)
                    {
                        succeeded = false;
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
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
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
                    }
                    break;

                case "launch_file":
                    if (LaunchConsole(ui, gs, console, file, discord, 1) != 0)
                    {
                        succeeded = false;
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
                    }
                    break;

                case "boot_file":
                    if (LaunchConsole(ui, gs, console, file, discord, 1) != 0)
                    {
                        succeeded = false;
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
                    }
                    break;

                case "boot_bios":
                    if (LaunchConsole(ui, gs, console, string.Empty, discord, null) != 0)
                    {
                        succeeded = false;
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
                    }
                    break;

                case "resume":
                    // Resume uses the running session; it never changes menu visibility or binding.
                    console.SidePanel.SetButtonState("Playback", 1);
                    ui.StartTracking();
                    int result = console.Start();
                    ui.StopTracking();
                    GameConsole.Audio.Stop();
                    console.SidePanel.SetButtonState("Playback", 0);
                    if (result != 0)
                    {
                        EjectTemporaryDisc(console, ui, mountedDiscs);
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "Console returned " + result);
                        string error = console.ReadError();
                        if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
                        discord?.StopGamePresence();
                        console.SidePanel.Hide();
                        ui.Show("MainMenu");
                    }
                    break;

                case "console_settings":
                    console.SidePanel.Hide();
                    ui.ShowConsoleSettings(file);
                    break;

                case "stop":
                    EjectTemporaryDisc(console, ui, mountedDiscs);
                    discord?.StopGamePresence();
                    console.SidePanel.Hide();
                    ui.Show("MainMenu");
                    break;

                default:
                    succeeded = false;
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Unknown UI command: " + command);
                    break;
            }
            if (command == "insert_game" || command == "eject_game")
                CrossThreadCMD.Ack(succeeded);
        }
        discord?.StopDiscordPresence();
        // Keep the hidden main HWND valid while console renderers release their
        // Vulkan surfaces. The window is destroyed only after teardown completes.
        try
        {
            PineServer.Stop();
            GameConsole.TearDown();
        }
        finally
        {
            ui.window.CompleteShutdown();
        }

        ui.window.WaitForClose();
    }

    private static bool MountDisc(IConsoleBackend console, UserInterface ui, Dictionary<Consoles, string> mounts, string path)
    {
        if (!console.LoadGame(path))
        {
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to insert disc: " + path);
            string error = console.ReadError();
            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
            return false;
        }

        mounts[GameConsole.ActiveType] = path;
        ui.SetInsertedDisc(GameConsole.ActiveType, path);
        return true;
    }

    private static bool EjectDisc(IConsoleBackend console, UserInterface ui, Dictionary<Consoles, string> mounts)
    {
        if (!console.EjectGame())
        {
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to eject disc.");
            string error = console.ReadError();
            if (!string.IsNullOrWhiteSpace(error)) ConsoleOutput.PrintLine(ConsoleColor.Red, error);
            return false;
        }

        mounts[GameConsole.ActiveType] = string.Empty;
        ui.SetInsertedDisc(GameConsole.ActiveType, string.Empty);
        return true;
    }

    private static void EjectTemporaryDisc(IConsoleBackend console, UserInterface ui,
        Dictionary<Consoles, string> mounts)
    {
        if (ui.IsDiscManuallyInserted(GameConsole.ActiveType)) return;
        if (mounts.TryGetValue(GameConsole.ActiveType, out string? disc) && !string.IsNullOrEmpty(disc) &&
            EjectDisc(console, ui, mounts))
            ui.SetActiveGameFileName(string.Empty);
    }

    private static int LaunchConsole(UserInterface ui, GraphicsSystem gs, IConsoleBackend console, string file, DiscordRichPresence? discord, int? fastMode)
    {
        ui.SetActiveGameFileName(file);
        ui.BindSaveStatePanel(console.SidePanel);
        gs.SetSidePanel(console.SidePanel);
        ui.Exit();
        console.SidePanel.SetButtonState("Playback", 1);
        console.SidePanel.Show();

        var game = ui.GetGamePresence(file, (byte)GameConsole.ActiveType);
        string platform = GameConsole.ActiveType switch
        {
            Consoles.PS1 => "PS1", Consoles.PS2 => "PS2", Consoles.Xbox => "XBOX",
            Consoles.GameCube => "GC", Consoles.GameBoy => "GB", Consoles.GameBoyColor => "GBC",
            Consoles.GBA => "GBA", Consoles.SNES => "SNES", Consoles.NES => "NES", Consoles.N64 => "N64",
            Consoles.NDS => "NDS",
            _ => string.Empty
        };
        if (platform.Length > 0 && discord != null)
        {
            string key = game.DatabaseId > 0
                ? "id:" + game.DatabaseId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : game.Title;
            discord.UpdateGamePresence(platform, key, game.Title, "Playing " + platform, hasArtwork: game.HasArtwork);
        }

        ui.StartTracking(file);
        int result = fastMode.HasValue ? console.FastStart(file, fastMode.Value) : console.Start();
        ui.StopTracking();
        GameConsole.Audio.Stop();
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


    private static void RegisterSupportedConsoles(GraphicsSystem graphics, UserInterface ui)
    {
        // Registration order is the persisted Consoles.gdb and carousel order.
        RegisterConsoleProject("PX86.GBEmulator.dll", graphics, ui);
        RegisterConsoleProject("PX86.GBCEmulator.dll", graphics, ui);
        RegisterConsoleProject("PX86.GBAEmulator.dll", graphics, ui);
        RegisterConsoleProject("PX86.NESEmulator.dll", graphics, ui);
        RegisterConsoleProject("PX86.SNESEmulator.dll", graphics, ui);
        RegisterConsoleProject("PX86.PS2Emulator.dll", graphics, ui);
        RegisterConsoleProject("PX86.N64Emulator.dll", graphics, ui);
    }

    private static void RegisterConsoleProject(string fileName, GraphicsSystem graphics, UserInterface ui)
    {
        string path = Path.Combine(AppContext.BaseDirectory, fileName);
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
                    registration.Register(graphics, ui);
            }
        }
        catch (Exception ex)
        {
            ConsoleOutput.PrintLine(ConsoleColor.Red, "Failed to register console project " + fileName + ": " + ex);
        }
    }
}
