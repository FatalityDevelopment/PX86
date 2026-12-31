using PX86.Grpc;
using System.IO;
using System;
using System.Diagnostics;
using System.Threading;
using PX86;
using PX86.SNESEmulator.HWController;
using PX86.SNESEmulator.Memory;
using MainCPU = PX86.SNESEmulator.SCPU.SCPU;
using AudioCPU = PX86.SNESEmulator.SMP.SMP;

namespace PX86.SNESEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        public GrpcAdapter Grpc { get; }

        public static Program? instance;

        private long CPUClockFrequency => bus.cartridge.MasterClock;
        private const long AudioClockFrequency = 1_024_000;
        public const int cpuCycleLimit = 32;

        private readonly GraphicsSystem gs;
        private readonly OSMode osMode;
        internal volatile bool paused;
        internal volatile bool running;
        private volatile bool LimitFPS;
        // The caption's once-a-second rates (Grpc Fps/Vbs).
        internal double RateFps, RateVbs;
        // The processors' clocks as they really ran: these count time, not instructions.
        private SpeedMeter speedMeter0, speedMeter1;
        private double scpuSpeed, smpSpeed;
        internal unsafe void MeasureSpeeds(double seconds)
        {
            scpuSpeed = speedMeter0.Take(scpu.runState->Count / 6, seconds);
            smpSpeed = speedMeter1.Take(smp.runState->Count, seconds);
            if (MetricsOverlay.WantsProcessorSpeeds)
                MetricsOverlay.SetProcessorSpeeds(("S-CPU", scpuSpeed, "MHz"), ("S-SMP", smpSpeed, "MHz"));
        }

        // Once a second, with the rates the title bar shows.
        internal unsafe void UpdateMetrics(double fps, double vbs, ulong frames)
        {
            if (!SystemMetrics.Enabled) return;
            gs.SetMetrics(SystemMetrics.Build(vbs, fps, frames, LimitFPS, scpu.runState->Stopped || scpu.runState->Waiting, scpuSpeed,
                smp.runState->Stopped || smp.runState->Waiting, smpSpeed));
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
        private Bus bus = null!;
        private MainCPU scpu = null!;
        private AudioCPU smp = null!;
        private PPUVulkan renderer = null!;
        public bool VideoLost => renderer?.Result < 0;
        public SidePanel SidePanel = null!;
        public string ErrorMessageString = string.Empty;
        internal string loadedGameFile = string.Empty;
        public string GameTitle = string.Empty;

        SidePanel IConsoleBackend.SidePanel => SidePanel;
        public void SetFpsLimit(bool enabled) => LimitFPS = enabled;

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.SNES, "Super Nintendo", loadedGameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            LimitFPS = fpsLimit;
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Super Nintendo"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Super Nintendo"));
            bus.controllers.keyboard.LoadBindings();
            GameConsole.Audio.SetConsoleVolume("Super Nintendo");
        }

        public string ReadError()
        {
            return ErrorMessageString;
        }
        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveStates.SaveState.Save(path, scpu, smp, bus, renderer);
            if (!SaveStates.SaveState.Load(path, scpu, smp, bus, renderer)) return false;
            Debugger.MemoryWatches.Rebind();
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

        public void Init()
        {
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Super Nintendo", "SaveStates"));
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Super Nintendo", "RomData"));

            if (bus != null)
                return;

            bus = new Bus();

            SidePanel = new SidePanel("Super Nintendo", "SNES");
            SetupSidePanel();
            scpu = new MainCPU(bus);
            smp = new AudioCPU(bus);

            scpu.Init();
            smp.Init();
            Debugger.Debugger.scpu = scpu;
            Debugger.Debugger.smp = smp;
            Debugger.Debugger.gsu = bus.gsu;

            renderer = new PPUVulkan(gs, bus.ppu, bus, scpu);
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Super Nintendo"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Super Nintendo"));
            int result = ShaderBuild.Of("SNES", 2, renderer.Init);
            if (result != 0)
            {
                ErrorMessageString = $"SNES Vulkan initialization failed (code {result}): {renderer.ErrorContext}\r\n" + scpu.GetExceptionDetails(result);
                renderer.Dispose();
                renderer = null!;
                return;
            }

        }

        private void SetupSidePanel()
        {
            PX86.SidePanel.ButtonState[] playbackStates =
            [
                new("Resources/SidePanel/Play.png", "Play / Resume", () =>
                {
                    CrossThreadCMD.SendUI("resume");
                }),
                new("Resources/SidePanel/Pause.png", "Pause", () =>
                {
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause);
                })
            ];

            SidePanel.AddStateButton("Playback", playbackStates, 0, 0, PX86.SidePanel.Alignment.Top);
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, PX86.SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.SetSaveStateConsole("Super Nintendo");
            SidePanel.AddConsoleButtons("Super Nintendo");
            SidePanel.AddStateButton("Metrics",
            [
                new("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);
            SidePanel.AddButton("Stop", "Resources/SidePanel/Stop.png", "Stop", 1, PX86.SidePanel.Alignment.Top, () =>
            {
                if (paused)
                {
                    Stop();
                    paused = false;
                    gs.SetCaptionPlaying(string.Empty);
                    gs.SetCaptionRates(string.Empty);
                    CrossThreadCMD.SendUI("stop");
                }
                else
                {
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
                }
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, PX86.SidePanel.Alignment.Top, () =>
            {
                if (paused)
                    CrossThreadCMD.SendUI("restart");
                else
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });
        }

        public bool LoadGame(string romFile)
        {
            if (bus == null)
            {
                ErrorMessageString = "SNES cartridge load failed: emulator has not been initialized.";
                return false;
            }

            int result = bus.cartridge.Load(romFile);
            if (result < 0)
            {
                ErrorMessageString = $"SNES cartridge load failed (code {result}): {romFile}\r\n" + scpu.GetExceptionDetails(result);
                return false;
            }

            GameTitle = string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE) ? bus.cartridge.Title : CrossThreadCMD.UI_GAME_TITLE;
            paused = false;
            loadedGameFile = romFile;
            return result == 0;
        }

        public bool LoadFile(string exeFile)
        {
            ErrorMessageString = $"SNES executable loading is not implemented: {exeFile}";
            return false;
        }

        public (int Slot, string Name)[] GetSaveStateSlots(string gameFile) => SaveStates.SaveState.GetSlots(gameFile);
        public int GetSelectedSaveStateSlot(string gameFile) => SaveStates.SaveState.GetSelectedSlot(gameFile);
        public bool SelectSaveStateSlot(string gameFile, int slot) => SaveStates.SaveState.SetSelectedSlot(gameFile, slot);

        public bool PrepareState(int slot)
        {
            string statePath = SaveStates.SaveState.GetSlotPath(loadedGameFile, slot);
            if (statePath.Length == 0)
            {
                ErrorMessageString = "Super Nintendo save-state slot is missing: " + slot;
                return false;
            }
            if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.LoadState, statePath))
            {
                ErrorMessageString = "Super Nintendo save-state load command is pending.";
                return false;
            }
            ErrorMessageString = string.Empty;
            return true;
        }

        public int Restart()
        {
            Stop(restarting: true);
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
            return 0;
        }

        public int Start()
        {
            if (bus == null || scpu == null || smp == null)
            {
                ErrorMessageString = "SNES startup failed: the emulator has not been initialized (code -2).";
                return MainCPU.HardwareUnavailable;
            }

            if (renderer == null)
            {
                // Preserve the specific Vulkan/shader error recorded by Init().
                if (string.IsNullOrWhiteSpace(ErrorMessageString))
                    ErrorMessageString = "SNES startup failed: Vulkan renderer is unavailable (code -2).\r\n" + scpu.GetExceptionDetails(MainCPU.HardwareUnavailable);
                return MainCPU.HardwareUnavailable;
            }

            if (bus.cartridge.ROMSize == 0)
            {
                ErrorMessageString = "SNES startup failed: no cartridge is loaded (code -2).\r\n" + scpu.GetExceptionDetails(MainCPU.HardwareUnavailable);
                return MainCPU.HardwareUnavailable;
            }

            // Unless the debugger looks on, the GSU's instructions are not followed from here.
            if (bus.gsu.BreakpointCount == 0) bus.gsu.PipelineAddress = GSU.GSUProcessor.NotFollowed;
            if (!paused)
            {
                bus.cartridge.ChangeSave();
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                bus.dmac.Reset();
                bus.gsu.Reset();
                bus.cpuio.Reset();
                bus.InitializeMap();

                int result = scpu.Reset();
                if (result < 0)
                {
                    ErrorMessageString = "SNES S-CPU reset failed.\r\n" + scpu.GetExceptionDetails(result);
                    return result;
                }

                smp.Reset();
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind();

                result = renderer.Reset();
                if (result < 0)
                {
                    ErrorMessageString = "SNES PPU timing initialization failed: " + renderer.ErrorContext + "\r\n" + scpu.GetExceptionDetails(result);
                    return result;
                }
            }

            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Super Nintendo"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Super Nintendo"));
            if (renderer.Activate() < 0)
            {
                ErrorMessageString = "SNES Vulkan presentation failed: " + renderer.ErrorContext;
                return MainCPU.HardwareUnavailable;
            }

            bus.controllers.keyboard.LoadBindings();
            gs.LinkResize(renderer.Resize);
            gs.LinkInput(bus.controllers.keyboard.KeyDown, bus.controllers.keyboard.KeyUp, bus.controllers.keyboard.InputLost, null);
            LimitFPS = Settings.GetString("fps_limiter_enabled", "Super Nintendo") != "0";
            bus.dsp.Volume = 100;
            GameConsole.Audio.SetConsoleVolume("Super Nintendo");
            SidePanel.SetButtonState("Volume", 0);

            int audioResult = GameConsole.Audio.Init(32000);
            if (audioResult < 0)
            {
                ErrorMessageString = "SNES audio output initialization failed (code -2).";
                return MainCPU.HardwareUnavailable;
            }

            GameConsole.Audio.Clear();
            gs.SetCaptionPlaying($"[SNES] {GameTitle}");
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

        private unsafe int RunEmulator()
        {
            ApplyPatches();
            long scpuRan;
            long gsuResult;
            long audioTarget;
            long audioBudget;
            long smpRan;
            int result;
            long throttleTarget = 0;
            long second = Turbo.SecondTicks;
            long throttleRemainder = 0;
            ulong throttleVblanks = 0;
            ulong vblankSeen = renderer.VBlankStartCount;
            ulong vblanks;
            ulong fields;
            long scaled;
            long now;
            long waitTarget;
            string commandFile;

            paused = false;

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
                            System.IO.File.WriteAllBytes(commandFile, new ReadOnlySpan<byte>(RAM.WRAM, RAM.SIZE_WRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".ARAM.bin"), new ReadOnlySpan<byte>(RAM.ARAM, RAM.SIZE_ARAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".VRAM.bin"), new ReadOnlySpan<byte>(RAM.VRAM, RAM.SIZE_VRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".CGRAM.bin"), new ReadOnlySpan<byte>(RAM.CGRAM, RAM.SIZE_CGRAM));
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".OAM.bin"), new ReadOnlySpan<byte>(RAM.OAM, RAM.SIZE_OAM));
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "SNES memory dump saved: " + commandFile + " (and component files).");
                        }
                        catch (System.IO.IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "SNES memory dump failed: " + ex.Message + " (" + commandFile + ")"); }
                        catch (UnauthorizedAccessException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "SNES memory dump access denied: " + ex.Message + " (" + commandFile + ")"); }
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.SaveState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, true))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "SNES state saved: " + commandFile);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "SNES state save failed: " + commandFile);
                        throttleTarget = 0;
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.LoadState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, false))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "SNES state loaded: " + commandFile);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "SNES state load failed: " + commandFile);
                        throttleTarget = 0;
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.Pause:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        paused = true;
                        return 0;

                    case (int)CrossThreadCMD.CMD.Stop:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Stop();
                        paused = false;
                        gs.SetCaptionPlaying(string.Empty);
                        gs.SetCaptionRates(string.Empty);
                        CrossThreadCMD.SendUI("stop");
                        return 0;

                    case (int)CrossThreadCMD.CMD.Exit:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (bus.cartridge.Save() < 0)
                        {
                            ErrorMessageString = "SNES cartridge SRAM save failed: " + bus.cartridge.SaveFile;
                            return MainCPU.HardwareUnavailable;
                        }
                        return 0;

                    case (int)CrossThreadCMD.CMD.None:
                        break;

                    default:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        break;
                }

                if (Debugger.Debugger.Pending) Debugger.Debugger.ApplyRequests();
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply();
                Debugger.MemoryWatches.ClearHit();
                scpuRan = scpu.RunX(cpuCycleLimit);
                if (scpuRan == MainCPU.BreakPointOperation) return PauseEmulator();
                // Its own memory watch hits are settled here, before the slice's other units make theirs.
                if (Debugger.MemoryWatches.Touched) Debugger.MemoryWatches.Stops();
                if (scpuRan < 0)
                {
                    ErrorMessageString = "SNES S-CPU execution failed.\r\n" + bus.dmac.ErrorContext + "\r\n" + scpu.GetExceptionDetails((int)scpuRan);
                    return (int)scpuRan;
                }

                if (scpuRan == 0)
                {
                    if (!scpu.runState->Waiting && !scpu.runState->Stopped)
                    {
                        ErrorMessageString = "SNES S-CPU made no execution progress.\r\n" + scpu.GetExceptionDetails(MainCPU.HardwareUnavailable);
                        return MainCPU.HardwareUnavailable;
                    }

                    scpu.runState->Count += cpuCycleLimit;
                    scpuRan = cpuCycleLimit;
                }

                if (bus.cartridge.SuperFX)
                {
                    gsuResult = bus.gsu.Synchronize(scpu.runState->Count);
                    if (gsuResult == GSU.GSUProcessor.BreakPointOperation) return PauseEmulator();
                    if (gsuResult < 0)
                    {
                        ErrorMessageString = $"SNES GSU execution failed (code {gsuResult}): PC={bus.gsu.GPr[15].u16:X4} PBR={bus.gsu.programBank:X2} SFR={bus.gsu.status:X4} OPCODE={bus.gsu.pipeline:X2}.\r\n" + scpu.GetExceptionDetails((int)gsuResult);
                        return (int)gsuResult;
                    }

                    if (bus.gsu.IRQ)
                        scpu.runState->IRQ = true;
                }

                result = renderer.Advance(scpuRan);
                if (result < 0)
                {
                    ErrorMessageString = "SNES PPU/HDMA advancement failed: " + renderer.ErrorContext + "\r\n" + scpu.GetExceptionDetails(result);
                    return result;
                }

                audioTarget = scpu.runState->Count * AudioClockFrequency / CPUClockFrequency;
                audioBudget = audioTarget - smp.runState->Count;

                if (audioBudget > 0)
                {
                    smpRan = smp.RunX(audioBudget);
                    if (smpRan == SMP.SMP.BreakPointOperation) return PauseEmulator();
                    if (smpRan < 0)
                    {
                        ErrorMessageString = "SNES SMP execution failed.\r\n" + smp.GetExceptionDetails((int)smpRan);
                        return (int)smpRan;
                    }
                }

                //---------------------------------------------------------------------------------------------------------------- VBlank Runner
                if (renderer.VBlankStartCount != vblankSeen)
                {
                    vblankSeen = renderer.VBlankStartCount;
                    CheatEngine.ExecEngine();
                }
                // A CPU held after its instruction, or a device hit a memory watch, during the slice.
                if (Debugger.MemoryWatches.Touched && Debugger.MemoryWatches.Stops()) return PauseEmulator();

                // Match the PS2 VBlank-based limiter. SNES uses its actual
                // master-clock / frame-cycle ratio instead of a rounded 60 Hz.
                if (Turbo.SecondTicks != second)
                {
                    second = Turbo.SecondTicks;
                    throttleTarget = 0;
                }
                if (LimitFPS && second != 0)
                {
                    vblanks = renderer.VBlankStartCount;

                    if (throttleTarget == 0 || vblanks < throttleVblanks)
                    {
                        throttleTarget = Stopwatch.GetTimestamp();
                        throttleVblanks = vblanks;
                        throttleRemainder = 0;
                    }
                    else if (vblanks != throttleVblanks)
                    {
                        fields = vblanks - throttleVblanks;
                        throttleVblanks = vblanks;

                        scaled = (long)fields * renderer.NominalFrameCycles * second + throttleRemainder;
                        throttleTarget += scaled / CPUClockFrequency;
                        throttleRemainder = scaled % CPUClockFrequency;

                        now = Stopwatch.GetTimestamp();
                        if (now > throttleTarget)
                        {
                            if (now - throttleTarget > renderer.NominalFrameCycles * Stopwatch.Frequency * 2 / CPUClockFrequency)
                            {
                                throttleTarget = now;
                                throttleRemainder = 0;
                            }
                        }
                        else
                        {
                            waitTarget = throttleTarget - Stopwatch.Frequency / 4000;
                            while (LimitFPS && Turbo.Holds(waitTarget, second))
                                Thread.SpinWait(16);
                        }
                    }
                }
                else
                {
                    throttleTarget = 0;
                    throttleRemainder = 0;
                    throttleVblanks = 0;
                }
            }
        }

        // A full session stop. PX86 selects and loads each cartridge separately.
        // Keep initialized device objects, but never retain a game's contents.
        public void Stop(bool restarting = false)
        {
            GameConsole.Audio.Stop();
            gs.ClearConsoleCallbacks();

            if (renderer != null)
                renderer.Stop();

            string saveError = string.Empty;

            if (bus != null)
            {
                if (bus.cartridge.Save() < 0)
                    saveError = "SNES cartridge SRAM save failed: " + bus.cartridge.SaveFile;

                if (!restarting)
                    bus.cartridge.Unload();
                bus.Reset();
            }

            if (scpu != null && scpu.runState != null)
            {
                Array.Clear(RAM.CPU_REGISTERS_SCPU);
                *scpu.runState = default;
            }

            if (smp != null && smp.runState != null)
            {
                Array.Clear(RAM.CPU_REGISTERS_SMP);
                *smp.runState = default;
            }

            paused = false;
            SetMetricsVisible(false);
            if (!restarting)
                GameTitle = string.Empty;
            ErrorMessageString = saveError;
        }

        public void TearDown()
        {
            Debugger.Debugger.scpu = null;
            Debugger.Debugger.smp = null;
            Debugger.Debugger.gsu = null;
            if (bus == null)
                return;

            if (bus.cartridge.Save() < 0)
                ErrorMessageString = "SNES cartridge SRAM save failed: " + bus.cartridge.SaveFile;

            if (renderer != null)
                renderer.Dispose();

            if (scpu != null)
                scpu.Dispose();

            if (smp != null)
                smp.Dispose();
            bus.Dispose();

            renderer = null!;
            scpu = null!;
            smp = null!;
            bus = null!;
        }
    }

    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.SNES, () => new Program(graphics, osMode), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.SNES, "Super Nintendo", "Console-06.png", new PX86.Menus.ConsoleSettings.SuperNintendo(),
            [
                new ConsoleMenuAction("Play", "play_rom", 5),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 5)
            ], "Console-Default-SNES.png");
        }
    }
}
