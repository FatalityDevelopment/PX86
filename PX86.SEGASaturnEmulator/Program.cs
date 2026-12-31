using PX86.SEGASaturnEmulator.GPU;
using PX86.SEGASaturnEmulator.BootLoader;
using System.Diagnostics;
using PX86.SEGASaturnEmulator.Memory;
using SH2Processor = PX86.SEGASaturnEmulator.SH2.SH2;
using M68000Processor = PX86.SEGASaturnEmulator.M68000.M68000;

namespace PX86.SEGASaturnEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend
    {
        private const string ConsoleName = PX86.Menus.ConsoleSettings.SEGASaturn.Console;
        private readonly GraphicsSystem gs;
        private readonly OSMode osMode;
        internal string ErrorMessageString = string.Empty;
        public SidePanel SidePanel { get; private set; } = null!;

        private bool initialized;
        internal volatile bool paused;
        internal volatile bool running;
        private volatile bool limitFPS = true;
        internal SaturnVulkan? renderer;
        public bool VideoLost => renderer?.Result < 0;
        internal string gameFile = string.Empty;
        private string pendingState = string.Empty;
        private const int CpuSliceCycles = 256;
        private bool retainedLoaded;
        private bool fastBoot;
        // The boot ROM is PX86's own (HLE.NoBios.BIOS), which starts the disc's program itself.
        internal bool ReplacementBios { get; private set; }
        private string gameTitle = string.Empty;

        public bool LiveControlsPaused => paused;
        public string? MountedDiscPath => initialized ? hw.disc.Path : null;
        public void SetFpsLimit(bool enabled) => limitFPS = enabled;
        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.Saturn, ConsoleName, gameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limitFPS = fpsLimit;
            if (initialized) hw.smpc.keyboard.LoadBindings();
            renderer?.SetGraphicsMode(Settings.GetString("graphics_mode", ConsoleName));
            renderer?.SetOutputSize(Settings.GetString("output_size", ConsoleName));
            renderer?.SetRenderSize(Settings.GetString("render_size", ConsoleName));
        }
        public SH2Processor sh2Master = null!;
        public SH2Processor sh2Slave = null!;
        public M68000Processor m68000 = null!;
        public HWController.HWController hw = null!;

        internal static Program? instance;
        // The once-a-second caption rates (the debugger's speed call).
        internal double RateFps, RateVbs;
        public PX86.Grpc.GrpcAdapter Grpc { get; }

        public Program(GraphicsSystem graphics, OSMode osMode)
        {
            gs = graphics;
            this.osMode = osMode;
            instance = this;
            Grpc = new Debugger.Grpc(this);
        }

        // A slice a breakpoint stopped part way (0 = none): 1 = in its processor bus part,
        // 2 = in its sound advance. Resuming finishes it before the next slice starts.
        internal int breakpointSlice;
        // The bus quantum it stopped in: 1 = master stopped (busRan = its clocks so far),
        // 2 = slave stopped (busRan = the slave's), with the slice's clocks left and the step.
        internal int busPhase, busClocks, busStep, busElapsed;
        internal long busRan;

        private void ClearBreakpointSlice()
        {
            breakpointSlice = busPhase = 0;
            hw.soundResumeStep = 0;
        }

        // A save or load, while running (the commands below) or paused (the host's command).
        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveStates.SaveState.Save(path, this, gameFile);
            if (!LoadState(path)) return false;
            hw.smpc.FastBootPending = false;
            GameConsole.Audio.Clear();
            return true;
        }

        public void Init()
        {
            if (initialized)
            {
                InitRenderer();
                return;
            }
            sh2Master = new SH2Processor(false);
            sh2Slave = new SH2Processor(true);
            m68000 = new M68000Processor();
            sh2Master.Init();
            sh2Slave.Init();
            m68000.Init();
            hw = new HWController.HWController(sh2Master, sh2Slave, m68000);
            SidePanel = new SidePanel("SEGA Saturn Panel", "SATURN");
            SetupSidePanel();
            ErrorMessageString = string.Empty;
            initialized = true;
            InitRenderer();
        }

        // Once per process; a launch only comes back here after the renderer failed.
        private int InitRenderer()
        {
            if (renderer != null) return 0;
            ErrorMessageString = string.Empty;
            renderer = new SaturnVulkan(gs);
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", ConsoleName));
            renderer.SetOutputSize(Settings.GetString("output_size", ConsoleName));
            renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
            int result = ShaderBuild.Of("SATURN", 5, renderer.Init);
            if (result < 0)
            {
                ErrorMessageString = renderer.ErrorContext;
                renderer.Dispose();
                renderer = null;
                return result;
            }
            hw.vdp2.Renderer = renderer;
            hw.vdp1.Renderer = renderer;
            return 0;
        }

        // The game closed. The renderer stays: a new one's first swapchain would make the next
        // launch wait for the driver.
        public void ReleaseMemory()
        {
            if (!initialized) return;
            // The console's large memory is native: compacting has few fixed arrays to write, and
            // only this returns the heap a game's drawing batches grew.
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        private void SetupSidePanel()
        {
            SidePanel.AddStateButton("Playback", [
                new SidePanel.ButtonState("Resources/SidePanel/Play.png", "Play / Resume", () => CrossThreadCMD.SendUI("resume")),
                new SidePanel.ButtonState("Resources/SidePanel/Pause.png", "Pause", () => CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause))
            ], 0, 0, PX86.SidePanel.Alignment.Top);
            SidePanel.AddButton("Stop", "Resources/SidePanel/Stop.png", "Stop", 1, PX86.SidePanel.Alignment.Top, () =>
            {
                if (paused)
                {
                    Stop();
                    CrossThreadCMD.SendUI("stop");
                }
                else
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, PX86.SidePanel.Alignment.Top, () =>
            {
                if (paused)
                    CrossThreadCMD.SendUI("restart");
                else
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, PX86.SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.AddButton("SwapDisc", "Resources/SidePanel/SwapDisc.png", "Swap Disc", 4, PX86.SidePanel.Alignment.Top, SidePanel.ShowDiscSwap);
            SidePanel.SetSaveStateConsole(ConsoleName);
            SidePanel.AddConsoleButtons(ConsoleName);
            SidePanel.AddStateButton("Metrics", [
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);
        }

        private volatile bool metricsVisible;

        public void ApplyMetricsSettings()
        {
            if (running || paused)
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
        }

        private void SetMetricsVisible(bool visible)
        {
            metricsVisible = visible;
            if (visible)
                gs.ShowMetrics();
            else
                gs.HideMetrics();
            SidePanel.SetButtonState("Metrics", visible ? 1 : 0);
        }

        public string ReadError() => ErrorMessageString;

        public bool LoadGame(string romFile)
        {
            if (!initialized || running) return false;
            if (!hw.disc.Mount(romFile, false))
            {
                ErrorMessageString = hw.disc.Error;
                return false;
            }
            paused = false;

            gameTitle = hw.disc.Path.Length == 0 ? string.Empty :
                string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE)
                    ? Path.GetFileNameWithoutExtension(hw.disc.Path) : CrossThreadCMD.UI_GAME_TITLE;
            gameFile = hw.disc.Path;
            pendingState = string.Empty;
            SidePanel.SetActiveGameFileName(gameFile);
            if (romFile.Length != 0) ErrorMessageString = string.Empty;
            return true;
        }

        public bool SwapDisc(string file, bool eject)
        {
            if (!initialized || (!eject && string.IsNullOrWhiteSpace(file))) return false;
            if (!hw.disc.Mount(file, false))
            {
                ErrorMessageString = hw.disc.Error;
                return false;
            }
            hw.cdBlock.MediaChanged(eject);
            ErrorMessageString = string.Empty;
            return true;
        }

        public bool EjectGame() => LoadGame(string.Empty);
        public bool LoadFile(string exeFile)
        {
            ErrorMessageString = "Saturn accepts disc images, not standalone executable files.";
            return false;
        }

        public (int Slot, string Name)[] GetSaveStateSlots(string gameFile) => PX86.SidePanel.GetQuickPlaySlots(ConsoleName, gameFile);
        public int GetSelectedSaveStateSlot(string gameFile)
        {
            int slot = PX86.SidePanel.GetQuickPlayIndex(ConsoleName, gameFile);
            return PX86.SidePanel.GetQuickPlayPath(ConsoleName, gameFile, slot).Length != 0 ? slot : -1;
        }
        public bool SelectSaveStateSlot(string gameFile, int slot) => PX86.SidePanel.SetQuickPlayIndex(ConsoleName, gameFile, slot);
        public bool PrepareState(int slot)
        {
            pendingState = PX86.SidePanel.GetQuickPlayPath(ConsoleName, gameFile, slot);
            if (pendingState.Length != 0) return true;
            ErrorMessageString = "Saturn save-state slot not found: " + slot;
            return false;
        }

        // The settings' BIOS file, whether or not it is in use; null and the reason when there is none.
        internal static byte[]? SettingsBios(out string error)
        {
            error = string.Empty;
            string? selected = Settings.GetString("bios_file", ConsoleName);
            if (string.IsNullOrWhiteSpace(selected))
            {
                error = "Select a 512 KiB Saturn BIOS in console settings.";
                return null;
            }
            try
            {
                byte[] bios = File.ReadAllBytes(Path.GetFullPath(selected, AppContext.BaseDirectory));
                if (bios.Length == RAM.SIZE_BIOS) return bios;
                error = "Invalid BIOS size: " + bios.Length;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = e.Message;
            }
            return null;
        }

        // The boot ROM of a launch, or the one a save state was made with (until the next launch).
        // The processors drop their decoded instructions at the reset or state load that follows.
        internal void SetBios(byte[] image, bool replacement)
        {
            image.CopyTo(new Span<byte>(RAM.BIOS, RAM.SIZE_BIOS));
            ReplacementBios = replacement;
            // The v1.003 development-kit firmware expects a physical active-low
            // configuration switch port. Model the target with all options off.
            // Retail firmware retains the unpopulated CS0 bus response.
            hw.DevelopmentSwitchPort = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(image)) ==
                "CC1E1B7F88F1C6E6FC35994BAE2C2292E06FDAE258C79EB26A1F1391E72914A8";
        }

        private int Reset()
        {
            UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
            Debugger.Debugger.CachesCleared(this);
            if (PX86.Menus.ConsoleSettings.SEGASaturn.UseBIOS)
            {
                byte[]? bios = SettingsBios(out string error);
                if (bios == null)
                {
                    ErrorMessageString = error;
                    return -2;
                }
                SetBios(bios, false);
            }
            else SetBios(HLE.NoBios.BIOS.Image, true);
            string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName);
            if (!retainedLoaded)
            {
                int retained = hw.smpc.LoadRetained(directory);
                if (retained < 0)
                {
                    ErrorMessageString = hw.smpc.PersistenceError;
                    return retained;
                }
                retainedLoaded = true;
            }
            // BIOS-only sessions use the shared device. A disc swap does not
            // replace the mounted backup RAM device in a running session.
            bool perGame = gameFile.Length != 0 && Settings.GetString("backup_ram", ConsoleName) == "Per Game";
            string backupDirectory = directory;
            if (perGame)
            {
                string hash = Convert.ToHexString(System.Security.Cryptography.MD5.HashData(
                    System.Text.Encoding.UTF8.GetBytes(Path.GetFileName(gameFile))));
                backupDirectory = Path.Combine(directory, "RomData", hash);
            }
            // A file a debugger chose for this session comes before the settings' own.
            string? chosen = Settings.GetString("backup_ram_file", ConsoleName);
            bool own = string.IsNullOrEmpty(chosen);
            int load = hw.backupRAM.Load(own ? Path.Combine(backupDirectory, "BackupRAM.bin") : chosen!, perGame,
                !own && Settings.GetString("backup_ram_read_only", ConsoleName) == "1");
            if (load < 0)
            {
                ErrorMessageString = hw.backupRAM.Error;
                return load;
            }
            hw.smpc.AreaCode = Settings.GetString("hardware_region", ConsoleName) switch
            {
                "Japan" => 1,
                "Asia NTSC" => 2,
                "North America" => 4,
                "Europe PAL" => 12,
                _ => IP.DetectArea(hw.disc)
            };
            hw.expansionRAM.SizeMB = Settings.GetString("expansion_ram", ConsoleName) switch
            {
                "None" => 0,
                "1 MB" => 1,
                "4 MB" => 4,
                _ => IP.DetectExpansionRAM(hw.disc)
            };
            hw.vdp2.Pal = hw.smpc.AreaCode == 12;
            return hw.Reset();
        }

        public int Start()
        {
            if (!initialized) return -2;
            if (!paused)
            {
                fastBoot = false;
                if (hw.disc.Path.Length != 0 && CrossThreadCMD.UI_MSG == "full_boot" &&
                    !string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE))
                    gameTitle = CrossThreadCMD.UI_GAME_TITLE;
            }
            return RunSessions();
        }

        public int FastStart(string file, int mode)
        {
            if (!initialized || running || paused || mode != 0 || hw.disc.Path.Length == 0)
            {
                ErrorMessageString = "Saturn Fast Boot requires the selected disc to be mounted.";
                return -2;
            }
            if (!string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE))
                gameTitle = CrossThreadCMD.UI_GAME_TITLE;
            fastBoot = true;
            return RunSessions();
        }

        private int RunSessions()
        {
            int result;
            do
            {
                result = StartSession();
                if (result == (int)CrossThreadCMD.CMD.Restart) paused = false;
            } while (result == (int)CrossThreadCMD.CMD.Restart);
            return result;
        }

        private int StartSession()
        {
            ErrorMessageString = string.Empty;
            int graphics = InitRenderer();
            if (graphics < 0) return graphics;
            if (!paused)
            {
                int reset = Reset();
                if (reset < 0) return reset;
                ClearBreakpointSlice();
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind(this);
                // Restarts repeat the session's boot mode. A state load replaces the boot.
                hw.smpc.FastBootPending = fastBoot && pendingState.Length == 0 && !ReplacementBios;
                if (ReplacementBios && pendingState.Length == 0)
                {
                    if (hw.disc.Path.Length == 0)
                    {
                        ErrorMessageString = "The Saturn menu is part of the console's BIOS. Turn on Use BIOS in the SEGA Saturn settings and select the file.";
                        return -2;
                    }
                    int started = ExecuteDisc();
                    if (started < 0) return started;
                }
            }
            limitFPS = Settings.GetString("fps_limiter_enabled", ConsoleName) != "0";
            ApplyLiveSettings(limitFPS);
            int activate = renderer.Activate();
            if (activate < 0)
            {
                ErrorMessageString = renderer.ErrorContext;
                return activate;
            }
            if (pendingState.Length != 0)
            {
                string path = pendingState;
                pendingState = string.Empty;
                if (!LoadState(path))
                {
                    Stop();
                    return -2;
                }
            }
            gs.LinkResize(renderer.Resize);
            gs.SetCaptionPlaying("[SATURN] " + (hw.disc.Path.Length == 0 ? "BIOS" : gameTitle));
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            int audioResult = GameConsole.Audio.Init(HWController.SCSP.SampleRate);
            if (audioResult < 0)
            {
                Stop();
                ErrorMessageString = "Saturn audio initialization failed.";
                return audioResult;
            }
            GameConsole.Audio.Clear();
            hw.scsp.AudioOutput = GameConsole.Audio.Push;
            hw.smpc.keyboard.BindHostWindow(gs.WindowHandle);
            gs.LinkInput(hw.smpc.keyboard.KeyDown, hw.smpc.keyboard.KeyUp, hw.smpc.keyboard.InputLost, null);
            paused = false;
            running = true;
            gs.SetCaptionRates(string.Empty);
            ApplyMetricsSettings();
            int result = RunEmulator();
            running = false;
            gs.LinkInput(null, null, null, null);
            hw.smpc.keyboard.InputLost();
            hw.scsp.AudioOutput = null;
            GameConsole.Audio.Clear();
            GameConsole.Audio.Stop();
            if (!paused)
            {
                int saved = Stop();
                if (saved < 0 && result >= 0)
                {
                    ErrorMessageString = hw.backupRAM.Error.Length != 0 ? hw.backupRAM.Error : hw.smpc.PersistenceError;
                    result = saved;
                }
            }
            else
            {
                gs.LinkResize(null);
                int saved = hw.smpc.SaveRetained();
                if (saved < 0)
                {
                    ErrorMessageString = hw.smpc.PersistenceError;
                    return saved;
                }
            }
            return result;
        }

        // How far one SH-2 runs before the other catches up. Programs hand work over with a few
        // instructions between two writes: in one long turn the other never sees the first of them.
        private const int DualSH2Quantum = 16;

        private int RunProcessorBusSlice(int clocks)
        {
            // A quantum a breakpoint stopped continues from the instruction it stopped on.
            int resume = busPhase;
            busPhase = 0;
            if (resume != 0) clocks = busClocks;
            while (clocks > 0 && !hw.smpc.SystemResetPending)
            {
                bool slaveEnabled = hw.smpc.SlaveEnabled;
                int step = slaveEnabled ? Math.Min(clocks, DualSH2Quantum) : clocks;
                int elapsed;
                int result;
                bool held = hw.scu.CPUBusDMAActive;
                if (resume != 0)
                {
                    step = busStep;
                    held = false;
                }
                if (held)
                {
                    // One shared bus hold, charged once to both processors.
                    int remaining = step;
                    result = hw.scu.AdvanceDMA(ref remaining, sh2Master.tlb, true);
                    if (result < 0) return DMAFault(result);
                    elapsed = step - remaining;
                }
                else
                {
                    long ran = 0;
                    int irq = 0;
                    if (resume != 2)
                    {
                        long done = resume == 1 ? busRan : 0;
                        irq = resume == 1 ? 0 : sh2Master.CheckInterrupts();
                        if (Debugger.MemoryWatches.StoppedOn(0)) done += Debugger.MemoryWatches.StepPastStop(sh2Master, 0);
                        ran = irq < 0 ? irq : sh2Master.RunX(step - done);
                        if (ran == SH2Processor.BreakPointOperation)
                        {
                            busPhase = 1;
                            busClocks = clocks;
                            busStep = step;
                            busRan = done + sh2Master.BreakpointClocks;
                            return (int)ran;
                        }
                        if (ran == SH2Processor.FastBootReturn) return (int)ran;
                        if (ran < 0)
                        {
                            ErrorMessageString = $"SH2 PC={sh2Master.Position:X8} OPCODE={sh2Master.runState->Opcode:X4} returned {ran}; last bus access={sh2Master.tlb.LastAccessAddress:X8} / {sh2Master.tlb.LastAccessWidth} bits / {(sh2Master.tlb.LastAccessWrite ? "write" : "read")}.";
                            if (!string.IsNullOrEmpty(hw.smpc.Error))
                                ErrorMessageString += " " + hw.smpc.Error;
                            else if (hw.cdBlock.Error.Length != 0) ErrorMessageString += " " + hw.cdBlock.Error;
                            else if (hw.scsp.Error.Length != 0) ErrorMessageString += " " + hw.scsp.Error;
                            else if (hw.vdp1.Error.Length != 0) ErrorMessageString += " " + hw.vdp1.Error;
                            uint failedAddress = sh2Master.tlb.LastAccessAddress;
                            if (ran == -2 && (failedAddress & 0x1FF00000u) == 0x05800000u)
                            {
                                ref TLB.MapEntry entry = ref sh2Master.tlb.table[failedAddress >> 16];
                                ErrorMessageString += $" CS2 map type={entry.ramType}, physical={failedAddress - entry.vBase:X8}.";
                            }
                            ErrorMessageString += $"\n{sh2Master.FaultContext}\n{sh2Master.FaultRegisters()}\n{hw.cdBlock.FaultHistory()}{hw.cdBlock.BusMetrics}\n{hw.scsp.TimerMetrics}\n{hw.scsp.AudioMetrics}\n{SystemMetrics.AudioQueueMetrics()}";
                            return (int)ran;
                        }
                        // Master can retire the DMA-start instruction before the end
                        // of the quantum. The slave catches up only to that boundary.
                        elapsed = hw.scu.CPUBusDMAActive ? Math.Max(1, (int)(done + ran)) : step;
                    }
                    else elapsed = busElapsed;
                    if (slaveEnabled && !hw.smpc.SystemResetPending && hw.smpc.SlaveEnabled)
                    {
                        long done = resume == 2 ? busRan : 0;
                        irq = resume == 2 ? 0 : sh2Slave.CheckInterrupts();
                        if (Debugger.MemoryWatches.StoppedOn(1)) done += Debugger.MemoryWatches.StepPastStop(sh2Slave, 1);
                        ran = irq < 0 ? irq : sh2Slave.RunX(elapsed - done);
                        if (ran == SH2Processor.BreakPointOperation)
                        {
                            busPhase = 2;
                            busClocks = clocks;
                            busStep = step;
                            busElapsed = elapsed;
                            busRan = done + sh2Slave.BreakpointClocks;
                            return (int)ran;
                        }
                        if (ran < 0)
                        {
                            ErrorMessageString = $"Slave SH2 PC={sh2Slave.Position:X8} OPCODE={sh2Slave.runState->Opcode:X4} returned {ran}; last bus access={sh2Slave.tlb.LastAccessAddress:X8} / {sh2Slave.tlb.LastAccessWidth} bits / {(sh2Slave.tlb.LastAccessWrite ? "write" : "read")}.";
                            ErrorMessageString += $"\n{sh2Slave.FaultContext}\n{sh2Slave.FaultRegisters()}\n{hw.cdBlock.FaultHistory()}{hw.cdBlock.BusMetrics}\n{hw.scsp.TimerMetrics}\n{hw.scsp.AudioMetrics}\n{SystemMetrics.AudioQueueMetrics()}";
                            return (int)ran;
                        }
                    }
                    // Independent A/B traffic can use these same clocks. A CPU
                    // request is handled before the next execution interval.
                    int remaining = elapsed;
                    result = hw.scu.AdvanceDMA(ref remaining, sh2Master.tlb, false);
                    if (result < 0) return DMAFault(result);
                }
                if (elapsed == 0) continue;
                result = hw.masterOnChip.Advance(elapsed, sh2Master.tlb, sh2Master.runState->Sleeping, held);
                if (result < 0)
                {
                    ErrorMessageString = hw.masterOnChip.DMAError.Length != 0 ? hw.masterOnChip.DMAError : "Master SH2 watchdog reset signaling is not implemented.";
                    return result;
                }
                if (slaveEnabled && hw.smpc.SlaveEnabled)
                {
                    result = hw.slaveOnChip.Advance(elapsed, sh2Slave.tlb, sh2Slave.runState->Sleeping, held);
                    if (result < 0)
                    {
                        ErrorMessageString = hw.slaveOnChip.DMAError.Length != 0 ? hw.slaveOnChip.DMAError : "Slave SH2 watchdog reset signaling is not implemented.";
                        return result;
                    }
                }
                clocks -= elapsed;
                resume = 0;
            }
            return 0;
        }

        private int PauseEmulator()
        {
            paused = true;
            // Keep pending device writes on resume; release window presentation.
            renderer.Pause();
            return 0;
        }

        private int DMAFault(int result)
        {
            ErrorMessageString = hw.scu.DMAError.Length != 0 ? hw.scu.DMAError : $"SCU DMA bus access {sh2Master.tlb.LastAccessAddress:X8} / {sh2Master.tlb.LastAccessWidth} bits.";
            return result;
        }

        private int RunEmulator()
        {
            ApplyPatches();
            long throttleTarget = Stopwatch.GetTimestamp();
            long rateTime = throttleTarget;
            long elapsedCycles = 0;
            long throttleRemainder = 0;
            ulong throttleField = hw.vdp2.Frames;
            ulong frames = hw.vdp2.Frames;
            ulong vblankSeen = hw.vdp2.Frames;
            ulong presented = renderer.PresentedFrames;
            ulong swaps = hw.vdp1.FramebufferSwaps;
            long masterRateCount = sh2Master.runState->Count;
            long slaveRateCount = sh2Slave.runState->Count;
            long soundRateCount = m68000.runState->Count;
            bool wasLimited = limitFPS;
            long second = Turbo.SecondTicks;
            long lastClock = hw.vdp2.Clock;
            while (true)
            {
                if (EmulationThread.Waiting) EmulationThread.Serve();
                CrossThreadCMD.CMD command = (CrossThreadCMD.CMD)CrossThreadCMD.GameCMD;
                if (command != CrossThreadCMD.CMD.None)
                {
                    string message = CrossThreadCMD.GameMSG;
                    CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                    switch (command)
                    {
                        case CrossThreadCMD.CMD.Pause:
                            return PauseEmulator();
                        case CrossThreadCMD.CMD.Stop:
                        case CrossThreadCMD.CMD.Exit:
                            CrossThreadCMD.SendUI("stop");
                            return 0;
                        case CrossThreadCMD.CMD.Restart:
                            GameConsole.Audio.Restarting();
                            return (int)CrossThreadCMD.CMD.Restart;
                        case CrossThreadCMD.CMD.EjectSwapDisc:
                        case CrossThreadCMD.CMD.HotSwapDisc:
                        {
                            bool success = SwapDisc(message, command == CrossThreadCMD.CMD.EjectSwapDisc);
                            SidePanel.CompleteLiveOperation(success, success ? "" : ReadError());
                            break;
                        }
                        case CrossThreadCMD.CMD.SaveState:
                            if (CrossThreadCMD.TransferState(this, message, true))
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Green, "Saturn state saved: " + message);
                            }
                            else
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "Saturn state save failed: " + message + " " + ErrorMessageString);
                            }
                            throttleTarget = rateTime = Stopwatch.GetTimestamp();
                            elapsedCycles = throttleRemainder = 0;
                            throttleField = hw.vdp2.Frames;
                            frames = hw.vdp2.Frames;
                            presented = renderer.PresentedFrames;
                            swaps = hw.vdp1.FramebufferSwaps;
                            masterRateCount = sh2Master.runState->Count;
                            slaveRateCount = sh2Slave.runState->Count;
                            soundRateCount = m68000.runState->Count;
                            break;
                        case CrossThreadCMD.CMD.LoadState:
                            if (!CrossThreadCMD.TransferState(this, message, false)) return -2;
                            throttleTarget = rateTime = Stopwatch.GetTimestamp();
                            elapsedCycles = throttleRemainder = 0;
                            throttleField = hw.vdp2.Frames;
                            frames = hw.vdp2.Frames;
                            presented = renderer.PresentedFrames;
                            swaps = hw.vdp1.FramebufferSwaps;
                            masterRateCount = sh2Master.runState->Count;
                            slaveRateCount = sh2Slave.runState->Count;
                            soundRateCount = m68000.runState->Count;
                            lastClock = hw.vdp2.Clock;
                            wasLimited = limitFPS;
                            break;
                    }
                }
                if (Debugger.MemoryWatches.Pending) Debugger.MemoryWatches.BeginSlice(this);
                int resumeSlice = breakpointSlice;
                breakpointSlice = 0;
                int result = 0;
                bool resetting = false;
                if (resumeSlice != 2)
                {
                    result = RunProcessorBusSlice(CpuSliceCycles);
                    if (result == SH2Processor.BreakPointOperation)
                    {
                        // Unless a memory watch's CDP options (condition, log, hits) let it run on.
                        breakpointSlice = 1;
                        if (Grpc.WatchPasses()) continue;
                        return PauseEmulator();
                    }
                    if (result == SH2Processor.FastBootReturn) result = ExecuteDisc();
                    if (result < 0) return result;
                    resetting = hw.smpc.SystemResetPending;
                    result = hw.smpc.Advance(CpuSliceCycles);
                    if (result < 0)
                    {
                        ErrorMessageString = hw.smpc.Error;
                        return result;
                    }
                    // The program restarted the console: the replacement starts the disc again.
                    if (resetting && !hw.smpc.SystemResetPending && ReplacementBios)
                    {
                        result = ExecuteDisc();
                        if (result < 0) return result;
                    }
                }
                if (!resetting)
                {
                    result = hw.AdvanceSound(CpuSliceCycles);
                    if (result == M68000Processor.BreakPointOperation)
                    {
                        breakpointSlice = 2;
                        if (Grpc.WatchPasses()) continue;
                        return PauseEmulator();
                    }
                    if (result < 0)
                    {
                        ErrorMessageString = hw.scsp.Error.Length != 0 ? hw.scsp.Error : m68000.LastError;
                        return result;
                    }
                    result = hw.cdBlock.Advance(CpuSliceCycles, hw.vdp2.Clock);
                    if (result < 0)
                    {
                        ErrorMessageString = hw.cdBlock.Error;
                        return result;
                    }
                    result = hw.scu.dsp.Advance(CpuSliceCycles, sh2Master.tlb);
                    if (result < 0)
                    {
                        ErrorMessageString = hw.scu.dsp.Error;
                        return result;
                    }
                    result = hw.vdp2.Advance(CpuSliceCycles);
                    if (result < 0)
                    {
                        ErrorMessageString = hw.vdp2.Error;
                        return result;
                    }
                }
                //---------------------------------------------------------------------------------------------------------------- VBlank Runner
                if (hw.vdp2.Frames != vblankSeen)
                {
                    vblankSeen = hw.vdp2.Frames;
                    CheatEngine.ExecEngine();
                }
                if (Debugger.MemoryWatches.TakeStop() && !Grpc.WatchPasses()) return PauseEmulator();
                if (renderer.Result < 0)
                {
                    ErrorMessageString = renderer.ErrorContext;
                    return renderer.Result;
                }
                // Pace only at completed guest fields, as on PS1. Keep the
                // accumulated deadline through short host stalls so missed host
                // time is recovered at native guest clocks, never discarded.
                long now = Stopwatch.GetTimestamp();
                // Firmware initialization before a fast-boot handoff runs unthrottled.
                if (Turbo.SecondTicks != second)
                {
                    second = Turbo.SecondTicks;
                    wasLimited = false;
                }
                bool limited = limitFPS && second != 0 && !hw.smpc.FastBootPending;
                long clock = hw.vdp2.Clock;
                ulong field = hw.vdp2.Frames;
                if (!limited || !wasLimited)
                {
                    throttleTarget = now;
                    elapsedCycles = throttleRemainder = 0;
                    throttleField = field;
                    lastClock = clock;
                }
                else
                {
                    // Account for the elapsed interval at its original clock
                    // before changing the denominator of the fractional phase.
                    elapsedCycles += CpuSliceCycles;
                    if (field != throttleField || clock != lastClock)
                    {
                        long scaled = elapsedCycles * second + throttleRemainder;
                        throttleTarget += scaled / lastClock;
                        throttleRemainder = scaled % lastClock;
                        if (clock != lastClock)
                            throttleRemainder = throttleRemainder * clock / lastClock;
                        lastClock = clock;
                        elapsedCycles = 0;
                        if (field != throttleField)
                        {
                            throttleField = field;
                            while (limitFPS && !hw.smpc.FastBootPending && Turbo.Holds(throttleTarget, second))
                                Thread.SpinWait(16);
                        }
                    }
                }
                wasLimited = limited;
                now = Stopwatch.GetTimestamp();
                if (now - rateTime >= Stopwatch.Frequency)
                {
                    double seconds = (now - rateTime) / (double)Stopwatch.Frequency;
                    ulong nextPresented = renderer.PresentedFrames;
                    ulong nextSwaps = hw.vdp1.FramebufferSwaps;
                    ulong nextFrames = hw.vdp2.Frames;
                    double presentRate = nextPresented >= presented ? (nextPresented - presented) / seconds : 0;
                    double swapRate = (nextSwaps - swaps) / seconds;
                    double vbs = (nextFrames - frames) / seconds;
                    // The game's frame rate is the VDP1 framebuffer change rate;
                    // host presents follow the VDP2 field rate regardless.
                    long masterCount = sh2Master.runState->Count;
                    long slaveCount = sh2Slave.runState->Count;
                    long soundCount = m68000.runState->Count;
                    double masterMips = Math.Max(0, masterCount - masterRateCount) / seconds / 1_000_000.0;
                    double slaveMips = Math.Max(0, slaveCount - slaveRateCount) / seconds / 1_000_000.0;
                    double soundMips = Math.Max(0, soundCount - soundRateCount) / seconds / 1_000_000.0;
                    if (MetricsOverlay.WantsProcessorSpeeds)
                        MetricsOverlay.SetProcessorSpeeds(("SH2-M", masterMips, "MIPS"), ("SH2-S", slaveMips, "MIPS"), ("M68K", soundMips, "MIPS"));
                    gs.SetCaptionRates($"{swapRate:0.0} FPS | {vbs:0.0} VBS");
                    RateFps = swapRate; RateVbs = vbs;
                    if (metricsVisible)
                    {
                        string metrics = SystemMetrics.Build(limitFPS, vbs, presentRate, swapRate, nextFrames, masterMips, slaveMips, soundMips, hw);
                        gs.SetMetrics(metrics);
                    }
                    masterRateCount = masterCount;
                    slaveRateCount = slaveCount;
                    soundRateCount = soundCount;
                    frames = nextFrames;
                    presented = nextPresented;
                    swaps = nextSwaps;
                    rateTime = now;
                }
            }
        }

        // The kernel's disc boot, entering the disc's area code / initial program: with the BIOS at
        // the fast boot handoff (its first SNDON), with the replacement from the start.
        private int ExecuteDisc()
        {
            if (ReplacementBios) HLE.NoBios.BIOS.Start(hw);
            int result = IP.Load(hw.disc, sh2Master.tlb, out uint firstRead, out uint stack, out string error);
            if (result < 0)
            {
                ErrorMessageString = "Saturn Fast Boot: " + error;
                return result;
            }
            sh2Master.ExecuteIP(IP.AreaCodeEntry, stack);
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, $"{(ReplacementBios ? "Disc boot" : "SMPC SNDON Caught For FastBoot")}: IP={IP.LoadAddress:X8} 1st read={firstRead:X8}");
            return 0;
        }

        private bool LoadState(string path)
        {
            if (!SaveStates.SaveState.Load(path, this, gameFile))
            {
                ErrorMessageString = "Saturn state load failed: " + path + " " + ErrorMessageString;
                ConsoleOutput.PrintLine(ConsoleColor.Red, ErrorMessageString);
                return false;
            }
            ClearBreakpointSlice();
            Debugger.Debugger.ReapplyBreakpoints();
            Debugger.MemoryWatches.Rebind(this);
            ConsoleOutput.PrintLine(ConsoleColor.Green, "Saturn state loaded: " + path);
            return true;
        }

        private int Stop()
        {
            running = paused = false;
            renderer?.Stop();
            GameConsole.Audio.Stop();
            hw.smpc.keyboard.InputLost();
            hw.scsp.AudioOutput = null;
            int result = 0;
            result = hw.backupRAM.Save();
            if (retainedLoaded)
            {
                int saved = hw.smpc.SaveRetained();
                if (result == 0) result = saved;
            }
            SetMetricsVisible(false);
            gs.SetMetrics(string.Empty);
            gs.HideDebugger();
            gs.ClearConsoleCallbacks();
            gs.SetCaptionPlaying(string.Empty);
            gs.SetCaptionRates(string.Empty);
            return result;
        }

        public int Restart()
        {
            if (!initialized) return -2;
            paused = false;
            return RunSessions();
        }

        public void TearDown()
        {
            if (!initialized)
                return;
            if (running || paused) Stop();
            renderer?.Dispose();
            renderer = null;
            hw.backupRAM.Save();
            hw.backupRAM.Unload();
            if (retainedLoaded) hw.smpc.SaveRetained();
            retainedLoaded = false;
            hw.disc.Dispose();
            m68000.Dispose();
            sh2Slave.Dispose();
            sh2Master.Dispose();
            initialized = false;
        }
    }
}
