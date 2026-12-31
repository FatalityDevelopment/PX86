using PX86.Grpc;
using System.IO;
using System.Diagnostics;
using PX86.GBAEmulator.Memory;
using PX86.GBAEmulator.HWController;
using MainCPU = PX86.GBAEmulator.CPU.CPU;

namespace PX86.GBAEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        public GrpcAdapter Grpc { get; }

        public static Program? instance;

        public const int cpuCycleLimit = 128;

        private readonly GraphicsSystem gs;
        private readonly OSMode osMode;
        private Bus bus = null!;
        private MainCPU cpu = null!;
        private PPUVulkan renderer = null!;
        public bool VideoLost => renderer?.Result < 0;
        internal volatile bool paused;
        internal volatile bool running;
        private volatile bool limit;
        // The caption's once-a-second rates (Grpc Fps/Vbs).
        internal double RateFps, RateVbs;
        // The processors' clocks as they really ran: these count time, not instructions.
        private SpeedMeter speedMeter;
        private double cpuSpeed;
        internal unsafe void MeasureSpeeds(double seconds)
        {
            cpuSpeed = speedMeter.Take(cpu.runState->Count, seconds);
            if (MetricsOverlay.WantsProcessorSpeeds)
                MetricsOverlay.SetProcessorSpeeds(("ARM7TDMI", cpuSpeed, "MHz"));
        }

        // Once a second, with the rates the title bar shows.
        internal unsafe void UpdateMetrics(double fps, double vbs, ulong frames)
        {
            if (!SystemMetrics.Enabled) return;
            gs.SetMetrics(SystemMetrics.Build(vbs, fps, frames, limit, cpu.runState->Halted || cpu.runState->Stopped, cpuSpeed));
        }

        public void ApplyMetricsSettings()
        {
            if (running || paused)
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
        }

        private void SetMetricsVisible(bool visible)
        {
            SystemMetrics.Enabled = visible;
            if (visible)
                gs.ShowMetrics();
            else
                gs.HideMetrics();
            SidePanel?.SetButtonState("Metrics", visible ? 1 : 0);
        }

        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;
        public string ErrorMessageString = string.Empty;
        internal string loadedGameFile = string.Empty;

        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveStates.SaveState.Save(path, cpu, bus);
            if (!SaveStates.SaveState.Load(path, cpu, bus)) return false;
            Debugger.MemoryWatches.Rebind();
            renderer.Reset();
            GameConsole.Audio.Clear();
            return true;
        }

        public Program(GraphicsSystem graphics, OSMode osMode)
        {
            Grpc = new Debugger.Grpc(this);
            instance = this;
            gs = graphics;
            this.osMode = osMode;
        }

        public void SetFpsLimit(bool enabled) => limit = enabled;

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.GBA, "GameBoy Advance", loadedGameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limit = fpsLimit;
            renderer.SetRenderSize(Settings.GetString("render_size", "GameBoy Advance"));
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "GameBoy Advance"));
            renderer.SetOutputSize(Settings.GetString("output_size", "GameBoy Advance"));
            bus.controllers.keyboard.LoadBindings();
            GameConsole.Audio.SetConsoleVolume("GameBoy Advance");
        }

        public string ReadError() => ErrorMessageString;

        public void Init()
        {
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameBoy Advance", "SaveStates"));
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameBoy Advance", "RomData"));

            if (bus != null)
                return;

            ErrorMessageString = string.Empty;
            bus = new Bus();
            cpu = new MainCPU(bus);
            cpu.Init();
            Debugger.Debugger.cpu = cpu;

            SidePanel = new SidePanel("GameBoy Advance Panel", "GBA");
            SidePanel.AddStateButton("Playback", [
                new SidePanel.ButtonState("Resources/SidePanel/Play.png", "Play / Resume", () => CrossThreadCMD.SendUI("resume")),
                new SidePanel.ButtonState("Resources/SidePanel/Pause.png", "Pause", () => CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause))
            ], 0, 0, SidePanel.Alignment.Top);

            SidePanel.AddButton("Stop", "Resources/SidePanel/Stop.png", "Stop", 1, SidePanel.Alignment.Top, () =>
            {
                if (paused)
                {
                    Stop();
                    CrossThreadCMD.SendUI("stop");
                }
                else
                {
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
                }
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, SidePanel.Alignment.Top, () =>
            {
                if (paused)
                    CrossThreadCMD.SendUI("restart");
                else
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });

            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.SetSaveStateConsole("GameBoy Advance");
            SidePanel.AddConsoleButtons("GameBoy Advance");
            SidePanel.AddStateButton("Metrics",
            [
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);

            bus.apu.Output = GameConsole.Audio.Push;
            renderer = new PPUVulkan(gs, bus.ppu);
            renderer.SetRenderSize(Settings.GetString("render_size", "GameBoy Advance"));
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "GameBoy Advance"));
            renderer.SetOutputSize(Settings.GetString("output_size", "GameBoy Advance"));
            if (ShaderBuild.Of("GBA", 3, renderer.Init) < 0)
            {
                string context = renderer.ErrorContext;
                ErrorMessageString = "GBA Vulkan initialization failed: " +
                    (string.IsNullOrWhiteSpace(context) ? "Renderer initialization returned an error without details." : context);
                renderer.Dispose();
                renderer = null!;
            }
        }

        public bool LoadGame(string romFile)
        {
            if (bus == null)
            {
                ErrorMessageString = "GBA backend is not initialized.";
                return false;
            }

            if (bus.cartridge.Load(romFile) < 0)
            {
                ErrorMessageString = bus.cartridge.Error;
                return false;
            }

            // Do not erase a renderer initialization error when the ROM loads successfully.
            if (renderer != null)
                ErrorMessageString = string.Empty;

            paused = false;
            loadedGameFile = romFile;
            return true;
        }

        public bool LoadFile(string exeFile) => LoadGame(exeFile);

        public (int Slot, string Name)[] GetSaveStateSlots(string gameFile) => SaveStates.SaveState.GetSlots(gameFile);
        public int GetSelectedSaveStateSlot(string gameFile) => SaveStates.SaveState.GetSelectedSlot(gameFile);
        public bool SelectSaveStateSlot(string gameFile, int slot) => SaveStates.SaveState.SetSelectedSlot(gameFile, slot);

        public bool PrepareState(int slot)
        {
            string statePath = SaveStates.SaveState.GetSlotPath(loadedGameFile, slot);
            if (statePath.Length == 0)
            {
                ErrorMessageString = "GameBoy Advance save-state slot is missing: " + slot;
                return false;
            }
            if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.LoadState, statePath))
            {
                ErrorMessageString = "GameBoy Advance save-state load command is pending.";
                return false;
            }
            ErrorMessageString = string.Empty;
            return true;
        }

        public int Restart()
        {
            Stop();
            if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restarted))
            {
                ErrorMessageString = "Restart could not queue breakpoint restoration: another command is pending.";
                return -2;
            }

            try
            {
                return Start();
            }
            finally
            {
                // A failed launch can return before its command loop consumes this.
                if (CrossThreadCMD.GameCMD == (int)CrossThreadCMD.CMD.Restarted)
                    CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
            }
        }

        private int PauseEmulator()
        {
            paused = true;
            GameConsole.Audio.Clear();
            Save();
            return 0;
        }

        internal static string BIOSFile() =>
            Settings.GetString("bios_file", "GameBoy Advance") is { } file && !string.IsNullOrWhiteSpace(file) ? file :
            Path.Combine("Devices", "Consoles", "GameBoy Advance", "BIOS", "gba_bios.bin");

        public int Start()
        {
            if (bus == null || cpu == null)
            {
                ErrorMessageString = "GBA hardware is not initialized. The console Init() step did not complete.";
                return -2;
            }

            if (renderer == null)
            {
                if (string.IsNullOrWhiteSpace(ErrorMessageString))
                    ErrorMessageString = "GBA Vulkan renderer is unavailable because initialization failed.";
                return -2;
            }

            if (renderer.Result < 0)
            {
                ErrorMessageString = "GBA Vulkan renderer failed: " +
                    (string.IsNullOrWhiteSpace(renderer.ErrorContext) ? "No renderer error details were provided." : renderer.ErrorContext);
                return -2;
            }

            ErrorMessageString = string.Empty;
            if (!paused)
            {
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                bool useBIOS = Settings.GetString("use_bios", "GameBoy Advance") == "1";
                if (useBIOS)
                {
                    if (bus.LoadBIOS(BIOSFile()) < 0)
                    {
                        ErrorMessageString = "GBA BIOS is enabled, but the selected 16 KB BIOS could not be loaded.";
                        return -2;
                    }
                }

                bus.cartridge.ChangeSave();
                bus.Reset();
                if (cpu.Reset(useBIOS) < 0)
                {
                    ErrorMessageString = "GBA CPU initialization failed.";
                    return -2;
                }
                renderer.Reset();
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind();
            }

            if (renderer.Activate() < 0)
            {
                ErrorMessageString = "GBA Vulkan presentation failed: " + renderer.ErrorContext;
                renderer.Stop();
                return -2;
            }

            paused = false;
            bus.controllers.keyboard.LoadBindings();
            gs.LinkResize(renderer.Resize);
            gs.LinkInput(bus.controllers.keyboard.KeyDown, bus.controllers.keyboard.KeyUp, bus.controllers.keyboard.InputLost, null);

            if (GameConsole.Audio.Init(32768) < 0)
            {
                ErrorMessageString = "PX86 audio initialization failed.";
                Stop();
                return -2;
            }

            GameConsole.Audio.Clear();
            bus.apu.Volume = 100;
            GameConsole.Audio.SetConsoleVolume("GameBoy Advance");
            SidePanel.SetButtonState("Volume", 0);

            limit = Settings.GetString("fps_limiter_enabled", "GameBoy Advance") != "0";
            renderer.SetRenderSize(Settings.GetString("render_size", "GameBoy Advance"));
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "GameBoy Advance"));
            renderer.SetOutputSize(Settings.GetString("output_size", "GameBoy Advance"));
            gs.SetCaptionPlaying("[GBA] " + bus.cartridge.Title);

            running = true;
            SystemMetrics.Reset();
            SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            try
            {
                int result = RunEmulator();
                if (result < 0)
                    Stop();
                return result;
            }
            finally
            {
                running = false;
            }
        }

        private int RunEmulator()
        {
            ApplyPatches();
            bool wasLimited = limit;
            long second = Turbo.SecondTicks;
            long origin = Stopwatch.GetTimestamp();
            long startCycles = cpu.runState->Count;
            ulong frames = bus.ppu.Frames;

            string commandFile;
            long result;
            long target;
            while (true)
            {
                if (EmulationThread.Waiting) EmulationThread.Serve();
                switch (CrossThreadCMD.GameCMD)
                {
                    case (int)CrossThreadCMD.CMD.Restart:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        GameConsole.Audio.Restarting();
                        return Restart();
                    case (int)CrossThreadCMD.CMD.Restarted:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Debugger.Debugger.ReapplyBreakpoints();
                        Debugger.MemoryWatches.Rebind();
                        break;
                    case (int)CrossThreadCMD.CMD.MemoryDump:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        try
                        {
                            System.IO.File.WriteAllBytes(commandFile, new ReadOnlySpan<byte>(RAM.EWRAM, RAM.SIZE_EWRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".IWRAM.bin"), new ReadOnlySpan<byte>(RAM.IWRAM, RAM.SIZE_IWRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".VRAM.bin"), new ReadOnlySpan<byte>(RAM.VRAM, RAM.SIZE_VRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".OAM.bin"), new ReadOnlySpan<byte>(RAM.OAM, RAM.SIZE_OAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".Palette.bin"), new ReadOnlySpan<byte>(RAM.Palette, RAM.SIZE_Palette));
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "GBA memory dump saved: " + commandFile + " (and component files).");
                        }
                        catch (System.IO.IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "GBA memory dump failed: " + ex.Message + " (" + commandFile + ")"); }
                        catch (UnauthorizedAccessException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "GBA memory dump access denied: " + ex.Message + " (" + commandFile + ")"); }
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.SaveState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, true))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "GBA state saved: " + commandFile);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "GBA state save failed: " + commandFile);
                        origin = Stopwatch.GetTimestamp();
                        startCycles = cpu.runState->Count;
                        frames = bus.ppu.Frames;
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.LoadState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, false))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "GBA state loaded: " + commandFile);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "GBA state load failed: " + commandFile);
                        origin = Stopwatch.GetTimestamp();
                        startCycles = cpu.runState->Count;
                        frames = bus.ppu.Frames;
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.Pause:
                    {
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        paused = true;
                        GameConsole.Audio.Clear();
                        Save();
                        return 0;
                    }
                    case (int)CrossThreadCMD.CMD.Stop:
                    {
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Stop();
                        CrossThreadCMD.SendUI("stop");
                        return 0;
                    }
                    case (int)CrossThreadCMD.CMD.Exit:
                    {
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Save();
                        return 0;
                    }
                    case (int)CrossThreadCMD.CMD.None:
                        break;
                    default:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        break;
                }

                if (Debugger.Debugger.Pending) Debugger.Debugger.ApplyRequests();
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply();
                Debugger.MemoryWatches.ClearHit(cpu);
                result = cpu.RunX(cpuCycleLimit);
                if (Debugger.MemoryWatches.Touched)
                {
                    if (Debugger.MemoryWatches.Stops(cpu)) return PauseEmulator();
                    if (result == CPU.CPU.BreakPointOperation) result = 0;
                }
                if (result == CPU.CPU.BreakPointOperation) return PauseEmulator();
                if (result < 0)
                {
                    ErrorMessageString = string.IsNullOrWhiteSpace(cpu.LastError)
                        ? $"GBA CPU returned {result} at PC 0x{cpu.Position:X8}, opcode 0x{cpu.runState->Opcode:X8}, CPSR 0x{*cpu.CPSR:X8}."
                        : cpu.LastError;
                    return -2;
                }

                if (renderer.Result < 0)
                {
                    ErrorMessageString = "GBA Vulkan renderer failed during execution: " +
                        (string.IsNullOrWhiteSpace(renderer.ErrorContext) ? "No renderer error details were provided." : renderer.ErrorContext);
                    return -2;
                }

                if (frames == bus.ppu.Frames)
                    continue;

                frames = bus.ppu.Frames;
                CheatEngine.ExecEngine();
                if (Turbo.SecondTicks != second)
                {
                    second = Turbo.SecondTicks;
                    wasLimited = false;
                }
                if (!limit || second == 0)
                {
                    wasLimited = false;
                    continue;
                }
                if (!wasLimited)
                {
                    origin = Stopwatch.GetTimestamp();
                    startCycles = cpu.runState->Count;
                    wasLimited = true;
                }

                target = origin + (cpu.runState->Count - startCycles) * second / 16777216;
                while (limit && Turbo.Holds(target, second))
                    Thread.SpinWait(16);

                if (Stopwatch.GetTimestamp() - target > Stopwatch.Frequency / 10)
                {
                    origin = Stopwatch.GetTimestamp();
                    startCycles = cpu.runState->Count;
                }
            }
        }

        private void Save()
        {
            if (bus == null)
                return;

            try
            {
                bus.cartridge.Flush();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorMessageString = "GBA save failed: " + ex.Message;
            }
        }

        public void Stop()
        {
            Save();
            GameConsole.Audio.Stop();
            gs.ClearConsoleCallbacks();
            renderer?.Stop();
            bus?.Reset();
            paused = false;
            SetMetricsVisible(false);
            gs.SetCaptionPlaying(string.Empty);
            gs.SetCaptionRates(string.Empty);
        }

        public void TearDown()
        {
            Debugger.Debugger.cpu = null;
            if (bus == null)
                return;

            Save();
            gs.ClearConsoleCallbacks();
            renderer?.Dispose();
            cpu.Dispose();
            bus.Dispose();

            renderer = null!;
            cpu = null!;
            bus = null!;
        }
    }

    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.GBA, () => new Program(graphics, osMode), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.GBA, "GameBoy Advance", "Console-05.png", new PX86.Menus.ConsoleSettings.GameBoyAdvance(),
            [
                new ConsoleMenuAction("Play", "play_rom", 5),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 5)
            ], "Console-Default-GBA.png");
        }
    }
}
