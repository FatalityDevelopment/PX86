using PX86.Grpc;
using System.IO;
using System.Diagnostics;
using PX86.GBEmulator.Memory;
using PX86.GBEmulator.HWController;
using MainCPU = PX86.GBEmulator.CPU.CPU;

namespace PX86.GBEmulator
{
    public unsafe sealed partial class Program : IConsoleBackend, IConsoleDebugger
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
        // Frames (vertical blanks) per second, measured once a second.
        internal double RateFps, RateVbs;
        // The processors' clocks as they really ran: these count time, not instructions.
        private SpeedMeter speedMeter;
        private double cpuSpeed;
        internal unsafe void MeasureSpeeds(double seconds)
        {
            cpuSpeed = speedMeter.Take(bus.Cycles, seconds);
            if (MetricsOverlay.WantsProcessorSpeeds)
                MetricsOverlay.SetProcessorSpeeds(("SM83", cpuSpeed, "MHz"));
        }

        // Once a second, with the rates the title bar shows.
        internal unsafe void UpdateMetrics(double fps, double vbs, ulong frames)
        {
            if (!SystemMetrics.Enabled) return;
            gs.SetMetrics(SystemMetrics.Build(vbs, fps, frames, limit, cpu.Halted || cpu.Stopped || cpu.Locked, cpuSpeed));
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
        private volatile bool limit;

        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;
        public string ErrorMessageString = string.Empty;
        internal string loadedGameFile = string.Empty;

        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveStates.SaveState.Save(path, cpu, bus);
            if (!SaveStates.SaveState.Load(path, cpu, bus)) return false;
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

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.GameBoy, "GameBoy", loadedGameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limit = fpsLimit;
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "GameBoy"));
            renderer.SetOutputSize(Settings.GetString("output_size", "GameBoy"));
            bus.controllers.keyboard.LoadBindings();
            GameConsole.Audio.SetConsoleVolume("GameBoy");
        }

        public string ReadError() => ErrorMessageString;

        public void Init()
        {
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameBoy", "SaveStates"));
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "GameBoy", "RomData"));

            if (bus != null)
                return;

            ErrorMessageString = string.Empty;
            bus = new Bus(false);
            cpu = new MainCPU(bus);
            cpu.Init();
            Debugger.Debugger.cpu = cpu;
            Debugger.MemoryWatches.Init();

            SidePanel = new SidePanel("Game Boy Panel", "GB");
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
            SidePanel.SetSaveStateConsole("GameBoy");
            SidePanel.AddConsoleButtons("GameBoy");
            SidePanel.AddStateButton("Metrics",
            [
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);

            bus.apu.Output = GameConsole.Audio.Push;
            renderer = new PPUVulkan(gs, bus.ppu);
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "GameBoy"));
            renderer.SetOutputSize(Settings.GetString("output_size", "GameBoy"));
            if (ShaderBuild.Of("GB", 2, renderer.Init) < 0)
            {
                string context = renderer.ErrorContext;
                ErrorMessageString = "GB Vulkan initialization failed: " +
                    (string.IsNullOrWhiteSpace(context) ? "Renderer initialization returned an error without details." : context);
                renderer.Dispose();
                renderer = null!;
            }
        }

        public bool LoadGame(string romFile)
        {
            if (bus == null)
            {
                ErrorMessageString = "GB backend is not initialized.";
                return false;
            }

            if (bus.cartridge.Load(romFile) < 0)
            {
                ErrorMessageString = bus.cartridge.Error;
                return false;
            }

            if (bus.cartridge.ColorOnly)
            {
                ErrorMessageString = "This cartridge requires Game Boy Color hardware.";
                return false;
            }

            // Do not erase a renderer initialization error when the ROM loads successfully.
            if (renderer != null)
                ErrorMessageString = string.Empty;

            paused = false;
            bus.ColorHardware = false;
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
                ErrorMessageString = "GameBoy save-state slot is missing: " + slot;
                return false;
            }
            if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.LoadState, statePath))
            {
                ErrorMessageString = "GameBoy save-state load command is pending.";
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

        public int Start()
        {
            if (bus == null || cpu == null)
            {
                ErrorMessageString = "GB hardware is not initialized. The console Init() step did not complete.";
                return -2;
            }

            if (renderer == null)
            {
                if (string.IsNullOrWhiteSpace(ErrorMessageString))
                    ErrorMessageString = "GB Vulkan renderer is unavailable because initialization failed.";
                return -2;
            }

            if (renderer.Result < 0)
            {
                ErrorMessageString = "GB Vulkan renderer failed: " +
                    (string.IsNullOrWhiteSpace(renderer.ErrorContext) ? "No renderer error details were provided." : renderer.ErrorContext);
                return -2;
            }

            ErrorMessageString = string.Empty;
            if (bus.cartridge.ROMSize == 0)
            {
                ErrorMessageString = "No Game Boy cartridge is loaded.";
                return -2;
            }
            if (!paused)
            {
                bus.cartridge.ChangeSave();
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                bus.Reset(false);
                cpu.Reset(false);
                renderer.Reset();
                Debugger.Debugger.ReapplyBreakpoints();
            }

            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "GameBoy"));
            renderer.SetOutputSize(Settings.GetString("output_size", "GameBoy"));
            if (renderer.Activate() < 0)
            {
                ErrorMessageString = "GB Vulkan presentation failed: " + renderer.ErrorContext;
                return -2;
            }

            paused = false;
            bus.controllers.keyboard.LoadBindings();
            gs.LinkResize(renderer.Resize);
            gs.LinkInput(bus.controllers.keyboard.KeyDown, bus.controllers.keyboard.KeyUp, bus.controllers.keyboard.InputLost, null);

            if (GameConsole.Audio.Init(32768) < 0)
            {
                ErrorMessageString = "PX86 audio initialization failed.";
                gs.ClearConsoleCallbacks();
                renderer.Stop();
                return -2;
            }

            GameConsole.Audio.Clear();
            bus.apu.Volume = 100;
            GameConsole.Audio.SetConsoleVolume("GameBoy");
            SidePanel.SetButtonState("Volume", 0);

            limit = Settings.GetString("fps_limiter_enabled", "GameBoy") != "0";
            gs.SetCaptionPlaying("[GB] " + bus.cartridge.Title);

            running = true;
            SystemMetrics.Reset();
            SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            try
            {
                return RunEmulator();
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
            long startCycles = bus.BaseCycles;
            ulong frames = bus.ppu.Frames;
            long rateTime = origin;
            ulong rateFrames = frames;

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
                        break;
                    case (int)CrossThreadCMD.CMD.MemoryDump:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        try
                        {
                            System.IO.File.WriteAllBytes(commandFile, new ReadOnlySpan<byte>(bus.ram.WRAM, Memory.RAM.SIZE_WRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".VRAM.bin"), new ReadOnlySpan<byte>(bus.ram.VRAM, Memory.RAM.SIZE_VRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".OAM.bin"), new ReadOnlySpan<byte>(bus.ram.OAM, Memory.RAM.SIZE_OAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".HRAM.bin"), new ReadOnlySpan<byte>(bus.ram.HRAM, Memory.RAM.SIZE_HRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".Palette.bin"), new ReadOnlySpan<byte>(bus.ram.Palette, Memory.RAM.SIZE_Palette));
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "GB memory dump saved: " + commandFile + " (and component files).");
                        }
                        catch (System.IO.IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "GB memory dump failed: " + ex.Message + " (" + commandFile + ")"); }
                        catch (UnauthorizedAccessException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "GB memory dump access denied: " + ex.Message + " (" + commandFile + ")"); }
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.SaveState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, true))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "GB state saved: " + commandFile);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "GB state save failed: " + commandFile);
                        origin = Stopwatch.GetTimestamp();
                        startCycles = bus.BaseCycles;
                        frames = bus.ppu.Frames;
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.LoadState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, false))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "GB state loaded: " + commandFile);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "GB state load failed: " + commandFile);
                        origin = Stopwatch.GetTimestamp();
                        startCycles = bus.BaseCycles;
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
                Debugger.MemoryWatches.Slice();
                result = cpu.RunX(cpuCycleLimit);
                if (Debugger.MemoryWatches.Touched)
                {
                    if (Debugger.MemoryWatches.Stops()) return PauseEmulator();
                    if (result == CPU.CPU.BreakPointOperation) result = 0;
                }
                if (result == CPU.CPU.BreakPointOperation) return PauseEmulator();
                if (result < 0) return -2;

                if (renderer.Result < 0)
                {
                    ErrorMessageString = "GB Vulkan renderer failed during execution: " +
                        (string.IsNullOrWhiteSpace(renderer.ErrorContext) ? "No renderer error details were provided." : renderer.ErrorContext);
                    return -2;
                }

                if (frames == bus.ppu.Frames)
                    continue;

                frames = bus.ppu.Frames;
                CheatEngine.ExecEngine();
                long now = Stopwatch.GetTimestamp();
                if (frames < rateFrames) rateFrames = frames;
                if (now - rateTime >= Stopwatch.Frequency)
                {
                    RateFps = RateVbs = (frames - rateFrames) * (double)Stopwatch.Frequency / (now - rateTime);
                    rateTime = now;
                    rateFrames = frames;
                }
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
                    startCycles = bus.BaseCycles;
                    wasLimited = true;
                }

                target = origin + (bus.BaseCycles - startCycles) * second / 4194304;
                while (limit && Turbo.Holds(target, second))
                    Thread.SpinWait(16);

                if (Stopwatch.GetTimestamp() - target > Stopwatch.Frequency / 10)
                {
                    origin = Stopwatch.GetTimestamp();
                    startCycles = bus.BaseCycles;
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
                ErrorMessageString = "GB save failed: " + ex.Message;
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
            GameConsole.RegisterBackend(Consoles.GameBoy, () => new Program(graphics, osMode), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.GameBoy, "GameBoy", "Console-04.png", new PX86.Menus.ConsoleSettings.GameBoy(),
            [
                new ConsoleMenuAction("Play", "play_rom", 4),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 4)
            ], "Console-Default-GameBoy.png");
        }
    }
}


