using System.Diagnostics;
using PX86.Grpc;
using PX86.PS1Emulator.GPU;
using PX86.PS1Emulator.Memory;
using Processor = PX86.PS1Emulator.CPU.CPU;
using GeometryProcessor = PX86.PS1Emulator.GTE.GTE;

namespace PX86.PS1Emulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        private const string ConsoleName = PX86.Menus.ConsoleSettings.Playstation1.Console;
        private const int CpuSliceCycles = 256;
        public GrpcAdapter Grpc { get; }
        public static Program? instance;
        private readonly GraphicsSystem gs;
        private readonly OSMode osMode;
        internal PS1Vulkan renderer = null!;
        public bool VideoLost => renderer?.Result < 0;
        public Processor cpu = null!;
        public GeometryProcessor gte = null!;
        public HWController.HWController hw = null!;
        public SidePanel SidePanel { get; private set; } = null!;
        public string ErrorMessageString = string.Empty;
        private bool initialized;
        internal bool running;
        private bool paused;
        private bool fastBootEnabled;
        private int fastBootMode;
        private volatile bool limitFPS = true;
        // The last second's rates (caption and the debugger).
        internal double RateFps, RateVbs;
        private bool analogIndicator;
        internal string gameFile = string.Empty;
        // A state saved or loaded on the console thread (the UI's command or the debugger's).
        bool IConsoleBackend.TransferState(string path, bool save) =>
            save ? SaveStates.SaveState.Save(path, this, gameFile) : SaveStates.SaveState.Load(path, this, gameFile);
        private string pendingState = string.Empty;
        // The replacement BIOS (HLE) is what the settings ask for.
        private static bool ReplacementBios => !PX86.Menus.ConsoleSettings.Playstation1.UseBIOS || BiosFile.Length == 0;
        private static string BiosFile => Settings.GetString("bios_file", ConsoleName)?.Trim() ?? string.Empty;

        public Program(GraphicsSystem graphics, OSMode osMode)
        {
            Grpc = new Debugger.Grpc(this);
            instance = this;
            gs = graphics;
            this.osMode = osMode;
        }

        public string ReadError() => ErrorMessageString;

        public void Init()
        {
            if (initialized)
                return;
            string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName);
            Directory.CreateDirectory(Path.Combine(directory, "BIOS"));
            Directory.CreateDirectory(Path.Combine(directory, "MemoryCards"));
            Directory.CreateDirectory(Path.Combine(directory, "RomData"));
            renderer = new PS1Vulkan(gs);
            renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
            if (ShaderBuild.Of("PS1", 4, renderer.Init) < 0)
            {
                ErrorMessageString = renderer.ErrorContext;
                renderer.Dispose();
                return;
            }

            gte = new GeometryProcessor();
            gte.Init();
            cpu = new Processor(gte);
            hw = new HWController.HWController(cpu, renderer);
            cpu.tlb.hw = hw;
            cpu.Init();
            hw.Reset();
            SidePanel = new SidePanel(ConsoleName, "PS1");
            SetupSidePanel();
            initialized = true;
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
            SidePanel.AddStateButton("Metrics",
            [
                new("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, PX86.SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.SetSaveStateConsole(ConsoleName);
            SidePanel.AddConsoleButtons(ConsoleName);
            SidePanel.AddButton("SwapDisc", "Resources/SidePanel/SwapDisc.png", "Swap Disc", 4, PX86.SidePanel.Alignment.Top, SidePanel.ShowDiscSwap);
            SidePanel.AddStateButton("ControllerPadState",
            [
                new("Resources/SidePanel/PS1AnalogOff.png", "Analog: Off", SidePanel.ShowControllerPadState),
                new("Resources/SidePanel/PS1AnalogOn.png", "Analog: On", SidePanel.ShowControllerPadState)
            ], 0, 3, PX86.SidePanel.Alignment.Center);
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
            SidePanel.SetButtonState("Metrics", visible ? 1 : 0);
        }

        private string mountedDiscPath = string.Empty;
        public string? MountedDiscPath => initialized ? mountedDiscPath : null;
        public bool LiveControlsPaused => paused;

        public bool SwapDisc(string file, bool eject)
        {
            if (!initialized || (!eject && string.IsNullOrWhiteSpace(file))) return false;
            if (!hw.cdrom.SwapDisc(file, eject))
            {
                ErrorMessageString = hw.cdrom.LastError;
                return false;
            }
            mountedDiscPath = file;
            return true;
        }

        public (bool Inserted, int Port) ControllerPadState => hw.sio.ControllerPadState;
        public bool SetControllerPadState(bool inserted, int port)
        {
            if (!initialized || !hw.sio.SetControllerPadState(inserted, port)) return false;
            analogIndicator = hw.sio.AnalogMode;
            SidePanel.SetButtonState("ControllerPadState", analogIndicator ? 1 : 0);
            return true;
        }

        public bool ControllerAnalogMode => initialized && hw.sio.AnalogMode;

        public bool SetControllerAnalogMode(bool enabled)
        {
            if (!initialized || !hw.sio.SetAnalogMode(enabled))
            {
                ErrorMessageString = "Controller is disconnected or analog mode is locked by the game.";
                return false;
            }
            analogIndicator = hw.sio.AnalogMode;
            SidePanel.SetButtonState("ControllerPadState", analogIndicator ? 1 : 0);
            return true;
        }

        public bool LoadGame(string romFile)
        {
            if (!initialized || running)
            {
                ErrorMessageString = "Initialize and stop PS1 before inserting a disc.";
                return false;
            }
            if (!hw.cdrom.SetDisc(romFile))
            {
                ErrorMessageString = hw.cdrom.LastError;
                return false;
            }
            gameFile = romFile;
            mountedDiscPath = romFile;
            pendingState = string.Empty;
            SidePanel.SetActiveGameFileName(gameFile);
            // Ejecting a temporary disc after a failed run must not discard its error.
            if (romFile.Length != 0)
                ErrorMessageString = string.Empty;
            return true;
        }

        public bool EjectGame() => LoadGame(string.Empty);

        public bool LoadFile(string exeFile)
        {
            ErrorMessageString = "PS-X EXE launch requires FastStart(file, 1).";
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
            if (pendingState.Length != 0)
                return true;
            ErrorMessageString = "PS1 save-state slot not found: " + slot;
            return false;
        }

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.PS1, ConsoleName, gameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limitFPS = fpsLimit;
            if (initialized)
            {
                hw.sio.LoadBindings();
                renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
                GameConsole.Audio.SetConsoleVolume(ConsoleName);
            }
        }
        public void SetFpsLimit(bool enabled) => limitFPS = enabled;

        // The settings' BIOS file, whether or not it is in use; null with the reason when it cannot be.
        internal static byte[]? ReadBiosFile(out string error)
        {
            error = string.Empty;
            try
            {
                string path = Path.GetFullPath(BiosFile, AppContext.BaseDirectory);
                if (new FileInfo(path).Length == RAM.SIZE_ROM0) return File.ReadAllBytes(path);
                error = "PlayStation BIOS must be exactly 512 KiB.";
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
            {
                error = e.Message;
            }
            return null;
        }

        // Every launch takes the BIOS the settings ask for; a save state then brings its own.
        private bool LoadBios(EXE? exe)
        {
            if (ReplacementBios)
            {
                HLE.NoBios.BIOS.Install(exe?.Events ?? 0x10, exe?.Threads ?? 4, exe?.Stack ?? 0x801FFF00);
                return true;
            }
            byte[]? bios = ReadBiosFile(out ErrorMessageString);
            if (bios == null) return false;
            bios.CopyTo(new Span<byte>(RAM.ROM0, bios.Length));
            return true;
        }

        private int PrepareLaunch(bool freshBoot, EXE? exe = null)
        {
            if (!initialized)
            {
                ErrorMessageString = "PS1 backend is not initialized.";
                return Processor.NotImplementedYet;
            }
            ErrorMessageString = string.Empty;
            if (freshBoot || !paused)
            {
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                if (!LoadBios(exe) && (freshBoot || pendingState.Length == 0))
                    return Processor.NotImplementedYet;
                renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
                int gpuResult = renderer.Reset();
                if (gpuResult < 0)
                {
                    ErrorMessageString = renderer.ErrorContext;
                    return gpuResult;
                }

                new Span<uint>(RAM.MainRAM, (int)(RAM.SIZE_RAM / 4)).Clear();
                gte.Reset();
                cpu.Reset();
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind();
                hw.Reset();
                hw.sio.InitCards();
                cpu.tlb.FastBootPending = false;
                if (!freshBoot && pendingState.Length != 0)
                {
                    string path = pendingState;
                    pendingState = string.Empty;
                    if (!SaveStates.SaveState.Load(path, this, gameFile))
                    {
                        ErrorMessageString = "PS1 state load failed: " + path + " " + ErrorMessageString;
                        return Processor.CriticalError;
                    }
                }
            }
            limitFPS = Settings.GetString("fps_limiter_enabled", ConsoleName) != "0";
            ErrorMessageString = string.Empty;
            if (GameConsole.Audio.Init(44100) < 0)
            {
                ErrorMessageString = "Unable to initialize PS1 audio output.";
                return Processor.NotImplementedYet;
            }
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            GameConsole.Audio.Clear();
            hw.sio.LoadBindings();
            analogIndicator = hw.sio.AnalogMode;
            SidePanel.SetButtonState("ControllerPadState", analogIndicator ? 1 : 0);
            gs.LinkInput((key, lParam, ctrl) => hw.sio.Key(key, lParam, true),
                (key, lParam) => hw.sio.Key(key, lParam, false), hw.sio.ClearInput, null);
            gs.LinkResize(renderer.Resize);
            paused = false;
            running = true;
            gs.SetCaptionPlaying("[PS1] " + (gameFile.Length == 0 ? "BIOS" : Path.GetFileNameWithoutExtension(gameFile)));
            SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            return 0;
        }

        public int Start()
        {
            // The replacement BIOS has no menu: the disc starts directly.
            if (!paused && pendingState.Length == 0 && initialized && ReplacementBios)
            {
                if (hw.cdrom.HasDisc) return FastStart(mountedDiscPath, 0);
                ErrorMessageString = "The PlayStation menu is part of the console's BIOS. Turn on Use BIOS in the Playstation 1 settings and select the file.";
                return -1;
            }
            if (!paused) fastBootEnabled = false;

            int prepared = PrepareLaunch(false);
            if (prepared != 0)
                return prepared;

            int result = RunEmulator();
            running = false;
            if (result < 0)
            {
                // The backend owns the failure until the next launch or insertion.
                string failure = ErrorMessageString;
                if (result == Processor.CriticalError)
                {
                    failure = $"PS1 critical halt: PC={unchecked((uint)cpu.Position):X8}, GPUSTAT={hw.gpu.Status:X8}, " +
                        $"DMA2 MADR={RAM.HW_REGS[0xA0 >> 2]:X8} BCR={RAM.HW_REGS[0xA4 >> 2]:X8} CHCR={RAM.HW_REGS[0xA8 >> 2]:X8}.\r\n" + failure;
                    if (hw.dmac.LastError.Length != 0 && !failure.Contains(hw.dmac.LastError))
                        failure += "\r\n" + hw.dmac.LastError;
                    if (renderer.ErrorContext.Length != 0 && !failure.Contains(renderer.ErrorContext))
                        failure += "\r\n" + renderer.ErrorContext;
                }
                Stop();
                ErrorMessageString = failure;
            }
            return result;
        }

        public int FastStart(string file, int mode)
        {
            if ((mode != 0 && mode != 1) || !initialized || running || paused || (mode == 0 && !hw.cdrom.HasDisc))
            {
                ErrorMessageString = "PS1 fast boot requires a stopped console and a disc or PS-X EXE.";
                return -1;
            }

            EXE? exe = null;
            string error = string.Empty;
            if (mode == 1 ? !EXE.BootEXE(file, out exe, out error) : !EXE.BootDisk(file, out exe, out error))
            {
                ErrorMessageString = error;
                return -1;
            }
            fastBootEnabled = true;
            fastBootMode = mode;
            gameFile = file;
            SidePanel.SetActiveGameFileName(gameFile);
            pendingState = string.Empty;

            bool replacement = ReplacementBios;
            int prepared = PrepareLaunch(true, exe);
            if (prepared != 0)
                return prepared;

            int fastResult = RunFastBoot();
            if (fastResult != 0)
            {
                running = false;
                Stop();
                return fastResult;
            }

            // The BIOS file stops where it would play its intro; the replacement has set up the drive.
            if (!replacement) hw.cdrom.Init();
            cpu.ExecPS1(exe!);
            ConsoleOutput.PrintLine(ConsoleColor.Green, $"[BOOT EXE] {exe.PathName} Entry=0x{exe.EntryPoint:X8}");
            int result = RunEmulator();
            running = false;
            if (result < 0)
            {
                // The backend owns the failure until the next launch or insertion.
                string failure = ErrorMessageString;
                if (result == Processor.CriticalError)
                {
                    failure = $"PS1 critical halt: PC={unchecked((uint)cpu.Position):X8}, GPUSTAT={hw.gpu.Status:X8}, " +
                        $"DMA2 MADR={RAM.HW_REGS[0xA0 >> 2]:X8} BCR={RAM.HW_REGS[0xA4 >> 2]:X8} CHCR={RAM.HW_REGS[0xA8 >> 2]:X8}.\r\n" + failure;
                    if (hw.dmac.LastError.Length != 0 && !failure.Contains(hw.dmac.LastError))
                        failure += "\r\n" + hw.dmac.LastError;
                    if (renderer.ErrorContext.Length != 0 && !failure.Contains(renderer.ErrorContext))
                        failure += "\r\n" + renderer.ErrorContext;
                }
                Stop();
                ErrorMessageString = failure;
            }
            return result;
        }

        private int RunFastBoot()
        {
            bool wasFpsLimit = limitFPS;

            limitFPS = false;
            cpu.tlb.FastBootPending = true;
            int result = RunEmulator();
            if (result != Processor.FastBootReturn)
            {
                limitFPS = wasFpsLimit;
                cpu.tlb.FastBootPending = false;
                if (result == 0)
                    ErrorMessageString = "PS1 Fast Boot Error.";
                return result == 0 ? -1 : result;
            }

            cpu.tlb.FastBootPending = false;
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, "POST 07 Caught For FastBoot");

            limitFPS = wasFpsLimit;
            return 0;
        }

        public int Restart()
        {
            Stop();
            if (fastBootEnabled) return FastStart(fastBootMode == 0 && mountedDiscPath.Length != 0 ? mountedDiscPath : gameFile, fastBootMode);
            if (mountedDiscPath.Length != 0)
            {
                gameFile = mountedDiscPath;
                SidePanel.SetActiveGameFileName(gameFile);
            }
            return Start();
        }

        //============================================================================================================================================================== Run Emulator
        private int PauseEmulator()
        {
            paused = true;
            renderer.Stop();
            GameConsole.Audio.Stop();
            hw.sio.ClearInput();
            hw.sio.FlushCards();
            return 0;
        }

        private int RunEmulator()
        {
            ApplyPatches();
            long throttleTarget = Stopwatch.GetTimestamp();
            long throttleRemainder = 0;
            long elapsedCycles = 0;
            ulong throttleFrame = hw.gpu.TimingFields;

            long rateTime = throttleTarget;
            long rateCycles = 0;
            ulong rateFrames = hw.gpu.Frames;
            ulong vblankSeen = hw.gpu.Frames;
            ulong ratePresented = renderer.PresentedFrames;
            ulong rateDraws = renderer.DrawCount;

            bool wasLimited = limitFPS;
            long second = Turbo.SecondTicks;
            bool measuring = false;

            while (true)
            {
                if (EmulationThread.Waiting) EmulationThread.Serve();
                //---------------------------------------------------------------------------------------------------------------- Cross Thread Commands
                CrossThreadCMD.CMD command = (CrossThreadCMD.CMD)CrossThreadCMD.GameCMD;
                if (command != CrossThreadCMD.CMD.None)
                {
                    string message = CrossThreadCMD.GameMSG;
                    CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;

                    switch (command)
                    {
                        case CrossThreadCMD.CMD.Pause:
                            paused = true;
                            renderer.Stop();
                            GameConsole.Audio.Stop();
                            hw.sio.ClearInput();
                            hw.sio.FlushCards();
                            return 0;

                        case CrossThreadCMD.CMD.Stop:
                        case CrossThreadCMD.CMD.Exit:
                            Stop();
                            CrossThreadCMD.SendUI("stop");
                            return 0;

                        case CrossThreadCMD.CMD.Restart:
                            GameConsole.Audio.Restarting();
                            return Restart();

                        case CrossThreadCMD.CMD.EjectSwapDisc:
                        case CrossThreadCMD.CMD.HotSwapDisc:
                        {
                            bool success = SwapDisc(message, command == CrossThreadCMD.CMD.EjectSwapDisc);
                            SidePanel.CompleteLiveOperation(success, success ? "" : ReadError());
                            break;
                        }
                        case CrossThreadCMD.CMD.ControllerAnalogMode:
                        {
                            bool success = (message is "0" or "1") && SetControllerAnalogMode(message == "1");
                            SidePanel.CompleteLiveOperation(success, success ? "" : ReadError());
                            break;
                        }
                        case CrossThreadCMD.CMD.ControllerPadState:
                        {
                            bool success = message.Length == 2 && SetControllerPadState(message[0] == '1', message[1] - '0');
                            SidePanel.CompleteLiveOperation(success);
                            break;
                        }
                        case CrossThreadCMD.CMD.SaveState:
                            if (CrossThreadCMD.TransferState(this, message, true))
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Green, "PS1 state saved: " + message);
                            }
                            else
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS1 state save failed: " + message + " " + ErrorMessageString);
                            }
                            break;

                        case CrossThreadCMD.CMD.LoadState:
                            if (!CrossThreadCMD.TransferState(this, message, false))
                            {
                                ErrorMessageString = "PS1 state load failed: " + message + " " + ErrorMessageString;
                                if (SaveStates.SaveState.MachineLost) return Processor.CriticalError;
                                ConsoleOutput.PrintLine(ConsoleColor.Red, ErrorMessageString);
                                break;
                            }
                            Debugger.MemoryWatches.Rebind();

                            throttleTarget = rateTime = Stopwatch.GetTimestamp();
                            throttleRemainder = 0;
                            elapsedCycles = rateCycles = 0;
                            throttleFrame = hw.gpu.TimingFields;
                            rateFrames = hw.gpu.Frames;
                            ratePresented = renderer.PresentedFrames;
                            rateDraws = renderer.DrawCount;

                            measuring = false;
                            break;

                        default:
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "PS1 command is not implemented.");
                            break;
                    }
                }

                //---------------------------------------------------------------------------------------------------------------- CPU Runner
                bool metrics = SystemMetrics.Enabled;
                if (metrics && !measuring)
                {
                    SystemMetrics.Reset(cpu, hw, renderer);
                    rateTime = Stopwatch.GetTimestamp();
                    rateCycles = 0;
                    rateFrames = hw.gpu.Frames;
                    ratePresented = renderer.PresentedFrames;
                    rateDraws = renderer.DrawCount;

                }
                measuring = metrics;
                long phase = metrics ? Stopwatch.GetTimestamp() : 0;
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply();
                Debugger.MemoryWatches.ClearHit();
                // The instruction a memory watch stopped runs once past its watches first.
                long stepped = Debugger.MemoryWatches.Stopped ? Debugger.MemoryWatches.StepPastStop(cpu) : 0;
                long cycles = stepped;
                if (cycles >= 0) cycles = cpu.RunX(CpuSliceCycles);
                // A memory watch's CDP options (condition, log, hits) may let it run on: the slice
                // ends at that instruction, which runs first in the next.
                if (cycles == Processor.BreakPointOperation && Grpc.WatchPasses()) cycles = stepped + cpu.WatchStopCycles;
                if (cycles < 0)
                {
                    if (cycles == Processor.FastBootReturn)
                        return Processor.FastBootReturn;
                    if (cycles == Processor.BreakPointOperation)
                        return PauseEmulator();

                    ErrorMessageString = cpu.GetExceptionDetails((int)cycles) + "\r\n" + hw.LastError;
                    if (hw.dmac.LastError.Length != 0)
                        ErrorMessageString += "\r\n" + hw.dmac.LastError;
                    return (int)cycles;
                }

                if (metrics)
                    SystemMetrics.Mark(ref SystemMetrics.Cpu, cycles, phase);
                if (cycles < CpuSliceCycles && cpu.runState->PollingMode)
                    cycles = CpuSliceCycles;

                //---------------------------------------------------------------------------------------------------------------- Hardware Runner
                int result = hw.SystemAdvance(cycles);
                if (result < 0)
                {
                    ErrorMessageString = $"PS1 PC={unchecked((uint)cpu.Position):X8}: {hw.LastError}";
                    return result;
                }

                if (analogIndicator != hw.sio.AnalogMode)
                {
                    analogIndicator = hw.sio.AnalogMode;
                    SidePanel.SetButtonState("ControllerPadState", analogIndicator ? 1 : 0);
                }

                phase = metrics ? Stopwatch.GetTimestamp() : 0;
                result = renderer.Advance(cycles);
                if (result < 0)
                {
                    ErrorMessageString = renderer.ErrorContext;
                    return result;
                }

                if (metrics)
                    SystemMetrics.Mark(ref SystemMetrics.Render, -1, phase);
                //---------------------------------------------------------------------------------------------------------------- VBlank Runner
                if (hw.gpu.Frames != vblankSeen)
                {
                    vblankSeen = hw.gpu.Frames;
                    CheatEngine.ExecEngine();
                }
                // A DMA transfer hit a memory watch during this slice: stop at its end.
                if (Debugger.MemoryWatches.TakeDeviceStop()) return PauseEmulator();

                //---------------------------------------------------------------------------------------------------------------- Performance Counter
                elapsedCycles += cycles;
                rateCycles += cycles;

                long now = Stopwatch.GetTimestamp();
                if (now - rateTime >= Stopwatch.Frequency)
                {
                    double seconds = (double)(now - rateTime) / Stopwatch.Frequency;
                    double vbs = (hw.gpu.Frames - rateFrames) / seconds;
                    ulong presented = renderer.PresentedFrames;
                    double fps = (presented - ratePresented) / seconds;
                    ulong draws = renderer.DrawCount;

                    if (MetricsOverlay.WantsProcessorSpeeds)
                        MetricsOverlay.SetProcessorSpeeds(("R3000A", rateCycles / seconds / 1_000_000.0, "MIPS"));
                    gs.SetCaptionRates($"{fps:0.0} FPS | {vbs:0.0} VBS");
                    RateFps = fps; RateVbs = vbs;
                    if (metrics)
                        gs.SetMetrics(SystemMetrics.Build(seconds, vbs, fps, hw.gpu.Frames, draws - rateDraws,
                            rateCycles, limitFPS, cpu, hw, renderer));

                    rateTime = now;
                    rateFrames = hw.gpu.Frames;
                    ratePresented = presented;
                    rateDraws = draws;
                    rateCycles = 0;
                }

                //---------------------------------------------------------------------------------------------------------------- FPS Limiter
                if (!limitFPS || Turbo.SecondTicks != second || second == 0)
                {
                    second = Turbo.SecondTicks;
                    wasLimited = false;
                    elapsedCycles = 0;
                    continue;
                }

                ulong frame = hw.gpu.TimingFields;
                if (!wasLimited || frame < throttleFrame)
                {
                    throttleTarget = now;
                    throttleFrame = frame;
                    throttleRemainder = 0;
                    elapsedCycles = 0;
                    wasLimited = true;
                    continue;
                }

                // Like the PS2 limiter, throttle at a completed video field,
                // never inside a CPU slice. Use actual elapsed PS1 master clocks
                // rather than assuming exactly 60 (or 50) fields per second.
                if (frame == throttleFrame)
                    continue;
                throttleFrame = frame;
                long scaled = elapsedCycles * second + throttleRemainder;
                throttleTarget += scaled / HWController.HWController.Clock;
                throttleRemainder = scaled % HWController.HWController.Clock;
                elapsedCycles = 0;

                now = Stopwatch.GetTimestamp();
                long recoveryLimit = Stopwatch.Frequency / ((hw.gpu.Status & 0x100000u) != 0 ? 25 : 30);
                if (now - throttleTarget > recoveryLimit)
                {
                    throttleTarget = now;
                    throttleRemainder = 0;
                }
                else
                {
                    long waitTarget = throttleTarget - Stopwatch.Frequency / 4000;
                    if (now < waitTarget)
                    {
                        // Release already-accepted host GPU work before the CPU throttle.
                        // The Vulkan worker can finish it independently during this wait.
                        result = renderer.Flush();
                        if (result < 0)
                        {
                            ErrorMessageString = renderer.ErrorContext;
                            return result;
                        }
                        while (limitFPS && Turbo.Holds(waitTarget, second))
                            Thread.SpinWait(16);
                    }
                }
            }
        }

        public void Stop()
        {
            running = paused = false;
            if (initialized)
            {
                cpu.tlb.FastBootPending = false;
                renderer.Stop();
            }
            GameConsole.Audio.Stop();
            if (initialized)
            {
                hw.sio.ClearInput();
                hw.sio.FlushCards();
            }
            gs.HideDebugger();
            if (initialized)
                SetMetricsVisible(false);
            gs.SetMetrics(string.Empty);
            gs.ClearConsoleCallbacks();
            gs.SetCaptionPlaying(string.Empty);
            gs.SetCaptionRates(string.Empty);
        }

        public void TearDown()
        {
            if (!initialized)
                return;
            Stop();
            renderer.Dispose();
            hw.cdrom.Dispose();
            hw.spu.Dispose();
            hw.sio.Dispose();
            cpu.Dispose();
            gte.Dispose();
            // Statics that would keep the whole machine in memory until the next one replaces them.
            CPU.CPU.instance = null!;
            instance = null!;
            initialized = false;
        }
    }

    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.PS1, () => new Program(graphics, osMode), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.PS1, PX86.Menus.ConsoleSettings.Playstation1.Console, "Console-00.png",
                new PX86.Menus.ConsoleSettings.Playstation1(),
                [
                    new ConsoleMenuAction("Insert Disc", "insert_game", 1),
                    new ConsoleMenuAction("Swap Disc", "swap_game", 1),
                    new ConsoleMenuAction("Play (Fast Boot)", "fast_boot", 1),
                    new ConsoleMenuAction("Play (Full Boot)", "full_boot", 1) { Available = () => PX86.Menus.ConsoleSettings.Playstation1.FullBoot },
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Quick Play", "quick_play", 1),
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Boot BIOS", "boot_bios") { Available = () => PX86.Menus.ConsoleSettings.Playstation1.FullBoot }
                ], "Console-DVD.png");
        }
    }
}
