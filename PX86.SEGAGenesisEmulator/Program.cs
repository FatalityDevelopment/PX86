using System.IO;
using System.Diagnostics;
using PX86.SEGAGenesisEmulator.HWController;
using PX86.Menus.ConsoleSettings;
using Hardware = PX86.SEGAGenesisEmulator.HWController.HWController;
using M68000Processor = PX86.SEGAGenesisEmulator.M68000.M68000;
using Z80Processor = PX86.SEGAGenesisEmulator.Z80.Z80;

namespace PX86.SEGAGenesisEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend
    {
        private const int CpuSliceCycles = 120;
        private const string ConsoleName = SEGAGenesis.Console;
        private readonly GraphicsSystem gs;
        private readonly OSMode osMode;
        public M68000Processor m68000 = null!;
        public Z80Processor z80 = null!;
        internal Hardware hw = null!;
        private VDPVulkan renderer = null!;
        public bool VideoLost => renderer?.Result < 0;
        private volatile bool limit = true;
        internal volatile bool paused;
        internal volatile bool running;
        public bool LiveControlsPaused => paused;
        internal string loadedGameFile = string.Empty;
        private string pendingState = string.Empty;
        public string ErrorMessageString = string.Empty;
        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;

        internal static Program? instance;
        // The 68000 cycles of a slice whose Z80 part stopped at a breakpoint (0 = none).
        private long z80SliceCycles;
        public PX86.Grpc.GrpcAdapter Grpc { get; }
        // The once-a-second caption rates (the debugger's speed call).
        internal double RateFps, RateVbs;

        public Program(GraphicsSystem graphics, OSMode osMode)
        {
            gs = graphics;
            this.osMode = osMode;
            instance = this;
            Grpc = new Debugger.Grpc(this);
        }

        private int PauseEmulator()
        {
            if (hw.cartridge.Flush() < 0)
            {
                ErrorMessageString = hw.cartridge.Error;
                return -2;
            }
            renderer.Stop();
            paused = true;
            GameConsole.Audio.Clear();
            return 0;
        }

        // A save or load, while running (the commands below) or paused (the host's command).
        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveStates.SaveState.Save(path, this);
            renderer.Reset();
            if (!SaveStates.SaveState.Load(path, this)) return false;
            z80SliceCycles = 0;
            Debugger.Debugger.ReapplyBreakpoints();
            Debugger.MemoryWatches.Rebind(this);
            GameConsole.Audio.Clear();
            return true;
        }

        public string ReadError() => ErrorMessageString;
        public void SetFpsLimit(bool enabled) => limit = enabled;

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.Sega, ConsoleName, loadedGameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limit = fpsLimit;
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            if (renderer != null)
            {
                renderer.SetGraphicsMode(Settings.GetString("graphics_mode", ConsoleName));
                renderer.SetOutputSize(Settings.GetString("output_size", ConsoleName));
            }
            if (hw != null)
            {
                hw.controller.keyboard.LoadBindings();
                bool six = Settings.GetString("pad_type", ConsoleName) != "Three Button";
                hw.controller.SetPadType(0, six);
                hw.controller.SetPadType(1, six);
            }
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

        public void Init()
        {
            if (hw != null)
            {
                InitRenderer();
                return;
            }
            ErrorMessageString = string.Empty;
            string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName);
            try
            {
                Directory.CreateDirectory(Path.Combine(directory, "RomData"));
                Directory.CreateDirectory(Path.Combine(directory, "SaveStates"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorMessageString = ex.Message;
                return;
            }
            m68000 = new M68000Processor();
            z80 = new Z80Processor();
            hw = new Hardware(m68000, z80);
            hw.AudioOutput = GameConsole.Audio.Push;
            SidePanel = new SidePanel("SEGA Genesis Panel", "SEGA");
            SidePanel.AddStateButton("Playback",
            [
                new("Resources/SidePanel/Play.png", "Play / Resume", () => CrossThreadCMD.SendUI("resume")),
                new("Resources/SidePanel/Pause.png", "Pause", () => CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause))
            ], 0, 0, SidePanel.Alignment.Top);
            SidePanel.AddButton("Stop", "Resources/SidePanel/Stop.png", "Stop", 1, SidePanel.Alignment.Top, () =>
            {
                if (paused)
                {
                    Stop();
                    CrossThreadCMD.SendUI("stop");
                }
                else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, SidePanel.Alignment.Top, () =>
            {
                if (paused) CrossThreadCMD.SendUI("restart");
                else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });
            SidePanel.AddStateButton("Metrics",
            [
                new("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.SetSaveStateConsole(ConsoleName);
            SidePanel.AddConsoleButtons(ConsoleName);
            limit = Settings.GetString("fps_limiter_enabled", ConsoleName) != "0";
            InitRenderer();
        }

        // Once per process; a launch only comes back here after the renderer failed.
        private int InitRenderer()
        {
            if (renderer != null) return 0;
            ErrorMessageString = string.Empty;
            renderer = new VDPVulkan(gs, hw.vdp);
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", ConsoleName));
            int result = ShaderBuild.Of("GENESIS", 2, renderer.Init);
            if (result < 0)
            {
                ErrorMessageString = renderer.ErrorContext;
                renderer.Dispose();
                renderer = null!;
            }
            return result;
        }

        public bool LoadGame(string romFile)
        {
            if (hw == null) return false;
            try
            {
                string path = Path.GetFullPath(romFile);
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, "RomData");
                if (hw.LoadROM(stream, directory) < 0)
                {
                    ErrorMessageString = hw.LastError;
                    return false;
                }
                loadedGameFile = path;
                pendingState = string.Empty;
                paused = false;
                ErrorMessageString = string.Empty;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorMessageString = ex.Message;
                return false;
            }
        }

        public bool LoadFile(string exeFile) => LoadGame(exeFile);
        public (int Slot, string Name)[] GetSaveStateSlots(string gameFile) => SidePanel.GetQuickPlaySlots(ConsoleName, gameFile);
        public int GetSelectedSaveStateSlot(string gameFile)
        {
            int slot = SidePanel.GetQuickPlayIndex(ConsoleName, gameFile);
            return SidePanel.GetQuickPlayPath(ConsoleName, gameFile, slot).Length != 0 ? slot : -1;
        }
        public bool SelectSaveStateSlot(string gameFile, int slot) => SidePanel.SetQuickPlayIndex(ConsoleName, gameFile, slot);
        public bool PrepareState(int slot)
        {
            pendingState = SidePanel.GetQuickPlayPath(ConsoleName, loadedGameFile, slot);
            if (pendingState.Length != 0) return true;
            ErrorMessageString = "Genesis save-state slot is missing: " + slot;
            return false;
        }

        public int Restart()
        {
            Stop();
            return Start();
        }

        public int Start()
        {
            int result;
            do { result = StartSession(); }
            while (result == (int)CrossThreadCMD.CMD.Restart);
            return result;
        }

        private int StartSession()
        {
            if (hw == null || hw.cartridge.ROMSize == 0)
            {
                ErrorMessageString = "Genesis cartridge is not loaded.";
                return -2;
            }
            ErrorMessageString = string.Empty;
            if (!paused)
            {
                hw.cartridge.ChangeSave();
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                z80SliceCycles = 0;
                int result = hw.Reset();
                if (result < 0)
                {
                    ErrorMessageString = hw.LastError;
                    return result;
                }
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind(this);
                if (renderer != null) renderer.Reset();
                if (pendingState.Length != 0)
                {
                    string path = pendingState;
                    pendingState = string.Empty;
                    if (!SaveStates.SaveState.Load(path, this))
                    {
                        ErrorMessageString = "Genesis save-state load failed: " + path;
                        return -2;
                    }
                }
            }
            if (paused) hw.vdp.RestoreGPU();
            if (renderer != null && renderer.Result < 0)
            {
                renderer.Dispose();
                renderer = null!;
            }
            int graphics = InitRenderer();
            if (graphics < 0) return graphics;
            ApplyLiveSettings(Settings.GetString("fps_limiter_enabled", ConsoleName) != "0");
            if (renderer.Activate() < 0)
            {
                ErrorMessageString = renderer.ErrorContext;
                Stop();
                return -2;
            }
            if (GameConsole.Audio.Init(Hardware.AudioRate) < 0)
            {
                ErrorMessageString = "Genesis audio initialization failed.";
                Stop();
                return -2;
            }
            GameConsole.Audio.Clear();
            gs.LinkResize(renderer.Resize);
            gs.LinkInput(hw.controller.keyboard.KeyDown, hw.controller.keyboard.KeyUp, hw.controller.keyboard.InputLost, null);
            gs.SetCaptionPlaying("[SEGA] " + Path.GetFileNameWithoutExtension(loadedGameFile));
            gs.SetCaptionRates(string.Empty);
            paused = false;
            running = true;
            SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            int resultCode = RunEmulator();
            running = false;
            if (resultCode < 0 || resultCode == (int)CrossThreadCMD.CMD.Restart) Stop();
            return resultCode;
        }

        private int RunEmulator()
        {
            ApplyPatches();
            long origin = Stopwatch.GetTimestamp();
            long scheduledCycles = 0;
            long nextLimiterCheck = hw.cpuio.MasterClock / 7 / 200;
            long rateTimestamp = origin;
            ulong rateFrames = renderer.PresentedFrames;
            ulong rateVBlanks = hw.vdp.Frames;
            ulong vblankSeen = hw.vdp.Frames;
            bool previousLimit = limit;
            long second = Turbo.SecondTicks;
            long rateM68000 = m68000.runState->Count;
            long rateZ80 = z80.runState->Count;
            SystemMetrics.Reset();
            while (true)
            {
                if (EmulationThread.Waiting) EmulationThread.Serve();
                switch ((CrossThreadCMD.CMD)CrossThreadCMD.GameCMD)
                {
                    case CrossThreadCMD.CMD.Pause:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        return PauseEmulator();
                    case CrossThreadCMD.CMD.Stop:
                    case CrossThreadCMD.CMD.Exit:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Stop();
                        CrossThreadCMD.SendUI("stop");
                        return 0;
                    case CrossThreadCMD.CMD.Restart:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        GameConsole.Audio.Restarting();
                        return (int)CrossThreadCMD.CMD.Restart;
                    case CrossThreadCMD.CMD.SaveState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, path, true))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "Genesis state saved: " + path);
                        }
                        else
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "Genesis state save failed: " + path);
                        }
                        origin = rateTimestamp = Stopwatch.GetTimestamp();
                        scheduledCycles = 0;
                        nextLimiterCheck = hw.cpuio.MasterClock / 7 / 200;
                        rateVBlanks = hw.vdp.Frames;
                        rateFrames = renderer.PresentedFrames;
                        rateM68000 = m68000.runState->Count;
                        rateZ80 = z80.runState->Count;
                        SystemMetrics.Reset();
                        continue;
                    }
                    case CrossThreadCMD.CMD.LoadState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, path, false))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "Genesis state loaded: " + path);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "Genesis state load failed: " + path);
                        origin = rateTimestamp = Stopwatch.GetTimestamp();
                        scheduledCycles = 0;
                        nextLimiterCheck = hw.cpuio.MasterClock / 7 / 200;
                        rateVBlanks = hw.vdp.Frames;
                        rateFrames = renderer.PresentedFrames;
                        rateM68000 = m68000.runState->Count;
                        rateZ80 = z80.runState->Count;
                        SystemMetrics.Reset();
                        continue;
                    }
                    case CrossThreadCMD.CMD.None:
                        break;
                    default:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        break;
                }
                if (renderer.Result < 0)
                {
                    ErrorMessageString = renderer.ErrorContext;
                    return -2;
                }

                bool measure = SystemMetrics.Enabled;
                long stamp = measure ? Stopwatch.GetTimestamp() : 0;
                long countM68000 = measure ? m68000.runState->Count : 0;
                long countZ80 = measure ? z80.runState->Count : 0;
                // A slice whose Z80 part a breakpoint stopped finishes before the next starts.
                long sliceCycles = z80SliceCycles != 0 ? z80SliceCycles : CpuSliceCycles;
                bool breakpointPause = false;
                long result = 0;
                if (Debugger.Debugger.Pending) Debugger.Debugger.ApplyRequests();
                if (Debugger.MemoryWatches.Pending) Debugger.MemoryWatches.BeginSlice(this);
                if (z80SliceCycles == 0)
                {
                    z80.synchronizedCount = 0;
                    result = m68000.RunX(CpuSliceCycles);
                    if (result == M68000Processor.BreakPointOperation)
                    {
                        // The slice ends at the instruction the 68000 stopped on: the Z80 and the
                        // hardware catch up to it, so resuming starts a fresh slice there.
                        sliceCycles = m68000.SliceCycles;
                        m68000.SliceCycles = 0;
                        breakpointPause = true;
                        result = 0;
                    }
                    if (result < 0)
                    {
                        ErrorMessageString = m68000.LastError + $"; PC={m68000.Position:X6}";
                        if (result == -2)
                        {
                            ErrorMessageString += $"; {(m68000.tlb.LastAccessWrite ? "WRITE" : "READ")}" +
                                $"={m68000.tlb.LastAccessAddress:X6}/{m68000.tlb.LastAccessWidth}bit" +
                                $" TYPE={m68000.tlb.LastAccessType}" +
                                $" A0={m68000.GPr[M68000Processor.A0].u32:X8}" +
                                $" A1={m68000.GPr[M68000Processor.A1].u32:X8}" +
                                $" BUSREQ={hw.cpuio.BusRequest} BUSACK={hw.cpuio.BusGranted}" +
                                $" RESET={hw.cpuio.ResetAsserted}";
                        }
                        return (int)result;
                    }

                    if (measure)
                        stamp = SystemMetrics.Mark(ref SystemMetrics.M68000, m68000.runState->Count - countM68000, stamp);
                }
                z80SliceCycles = 0;
                result = z80.Synchronize(sliceCycles * 7 / 15);
                if (result == Z80Processor.BreakPointOperation)
                {
                    z80SliceCycles = sliceCycles;
                    return PauseEmulator();
                }
                if (result < 0)
                {
                    ErrorMessageString = z80.LastError + $"; PC={z80.Position:X4}";
                    return (int)result;
                }

                if (measure)
                    stamp = SystemMetrics.Mark(ref SystemMetrics.Z80, z80.runState->Count - countZ80, stamp);
                result = hw.SystemAdvance((int)(sliceCycles * 7));
                if (result < 0)
                {
                    ErrorMessageString = hw.LastError;
                    return (int)result;
                }
                if (measure)
                    SystemMetrics.Mark(ref SystemMetrics.Hardware, -1, stamp);
                scheduledCycles += sliceCycles;
                //---------------------------------------------------------------------------------------------------------------- VBlank Runner
                if (hw.vdp.Frames != vblankSeen)
                {
                    vblankSeen = hw.vdp.Frames;
                    CheatEngine.ExecEngine();
                }
                // Accesses of the slice's last instructions, or a device's.
                if (Debugger.MemoryWatches.Touched) breakpointPause |= Debugger.MemoryWatches.Stops(-1);
                if (breakpointPause) return PauseEmulator();

                if (scheduledCycles < nextLimiterCheck) continue;
                nextLimiterCheck = scheduledCycles + hw.cpuio.MasterClock / 7 / 200;
                long now = Stopwatch.GetTimestamp();
                if (now - rateTimestamp >= Stopwatch.Frequency)
                {
                    if (hw.cartridge.Flush() < 0)
                    {
                        ErrorMessageString = hw.cartridge.Error;
                        return -2;
                    }
                    double seconds = (now - rateTimestamp) / (double)Stopwatch.Frequency;
                    double fps = (renderer.PresentedFrames - rateFrames) / seconds;
                    double vbs = (hw.vdp.Frames - rateVBlanks) / seconds;
                    if (MetricsOverlay.WantsProcessorSpeeds)
                        MetricsOverlay.SetProcessorSpeeds(("M68000", Math.Max(0, m68000.runState->Count - rateM68000) / seconds / 1_000_000.0, "MIPS"),
                            ("Z80", Math.Max(0, z80.runState->Count - rateZ80) / seconds / 1_000_000.0, "MIPS"));
                    gs.SetCaptionRates($"{fps:0.0} FPS | {vbs:0.0} VBS");
                    RateFps = fps; RateVbs = vbs;
                    if (measure)
                        gs.SetMetrics(SystemMetrics.Build(seconds, vbs, fps, hw.vdp.Frames,
                            m68000.runState->Count - rateM68000, z80.runState->Count - rateZ80,
                            limit, m68000, z80, hw.cpuio.BusGranted || hw.cpuio.ResetAsserted));
                    rateM68000 = m68000.runState->Count;
                    rateZ80 = z80.runState->Count;
                    rateTimestamp = now;
                    rateFrames = renderer.PresentedFrames;
                    rateVBlanks = hw.vdp.Frames;
                }
                if (previousLimit != limit || Turbo.SecondTicks != second)
                {
                    second = Turbo.SecondTicks;
                    previousLimit = limit;
                    origin = now;
                    scheduledCycles = 0;
                    nextLimiterCheck = hw.cpuio.MasterClock / 7 / 200;
                }
                if (!limit || second == 0) continue;
                long target = origin + (long)(scheduledCycles * ((double)second * 7 / hw.cpuio.MasterClock));
                if (now - target > Stopwatch.Frequency / 250)
                {
                    origin += now - target;
                    continue;
                }
                while (limit && Turbo.Holds(target, second))
                    Thread.SpinWait(8);
            }
        }

        public void Stop()
        {
            running = paused = false;
            hw.controller.keyboard.InputLost();
            if (hw.cartridge.Flush() < 0) ErrorMessageString = hw.cartridge.Error;
            renderer?.Stop();
            GameConsole.Audio.Stop();
            gs.ClearConsoleCallbacks();
            SetMetricsVisible(false);
            gs.SetMetrics(string.Empty);
            gs.SetCaptionPlaying(string.Empty);
            gs.SetCaptionRates(string.Empty);
        }

        public void TearDown()
        {
            if (hw == null) return;
            if (running || paused) Stop();
            renderer?.Dispose();
            renderer = null!;
            hw.Dispose();
            m68000.Dispose();
            z80.Dispose();
            hw = null!;
            m68000 = null!;
            z80 = null!;
            SidePanel = null!;
        }
    }
}
