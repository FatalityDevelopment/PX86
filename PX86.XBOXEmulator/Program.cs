using PX86.XBOXEmulator.CPU;
using System.Diagnostics;
using PX86.GameDatabase;
using PX86.XBOXEmulator.GPU;
using Processor = PX86.XBOXEmulator.CPU.CPU;
using DSPProcessor = PX86.XBOXEmulator.DSP.DSP;

namespace PX86.XBOXEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        private const string ConsoleName = PX86.Menus.ConsoleSettings.Xbox.Console;
        private const int HardwareUnavailable = -2;
        private readonly GraphicsSystem gs;
        public SidePanel SidePanel { get; private set; } = null!;
        internal Processor cpu = null!;
        internal HWController.HWController hw = null!;
        private XboxVulkan renderer = null!;
        public bool VideoLost => renderer?.Result < 0;
        private const int CpuSliceCycles = Processor.SliceCycles;
        private const long CpuClockNumerator = 2200000000;
        private const long CpuClockDenominator = 3;
        internal bool initialized, paused;
        internal volatile bool running;
        public bool LiveControlsPaused => paused;
        private volatile bool limitFPS = true;
        internal string mountedDiscPath = string.Empty;
        internal double RateFps, RateVbs;
        private SpeedMeter cpuMeter, gpMeter, epMeter;
        internal string gameTitle = string.Empty;
        private string executablePath = string.Empty;
        private string error = string.Empty;
        private string eepromPath = string.Empty;
        private string rtcPath = string.Empty;
        private bool rtcLoaded;
        private readonly HWController.BatteryFile eepromFile = new(), rtcFile = new();
        private bool eepromWritten;

        public PX86.Grpc.GrpcAdapter Grpc { get; }

        public Program(GraphicsSystem graphics)
        {
            gs = graphics;
            Grpc = new Debugger.Grpc(this);
        }

        // A save or load, while running (the commands below) or paused (the host's command). A
        // load that failed past its checks leaves the machine unusable: the run loop stops then.
        private int lastStateLoad;
        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveCurrentState(path);
            lastStateLoad = LoadCurrentState(path, true);
            if (lastStateLoad == 0) dspResumeStage = 0;
            return lastStateLoad == 0;
        }

        public string ReadError() => error;
        public string? MountedDiscPath => initialized ? mountedDiscPath : null;

        public void Init()
        {
            if (initialized) return;
            error = string.Empty;
            string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName);
            try
            {
                Directory.CreateDirectory(Path.Combine(directory, "BIOS"));
                Directory.CreateDirectory(Path.Combine(directory, "HDD"));
                Directory.CreateDirectory(Path.Combine(directory, "RomData"));
                eepromPath = Path.Combine(directory, "RomData", "eeprom.bin");
                rtcPath = Path.Combine(directory, "RomData", "rtc.bin");
                Directory.CreateDirectory(Path.Combine(directory, "SaveStates"));
                SidePanel = new SidePanel(ConsoleName, "XBOX");
                SidePanel.SetSaveStateConsole(ConsoleName);
                SetupSidePanel();
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                error = "Xbox initialization failed: " + failure.Message;
                return;
            }
            cpu = new Processor();
            hw = new HWController.HWController(cpu.memory.ram, cpu);
            renderer = new XboxVulkan(gs, hw.gpu);
            renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
            if (ShaderBuild.Of("XBOX", 100, renderer.Init) < 0)
            {
                error = renderer.ErrorContext;
                renderer.Dispose(); hw.Dispose(); cpu.Dispose(); return;
            }
            if (cpu.Init() < 0)
            {
                error = cpu.LastError;
                renderer.Dispose(); hw.Dispose(); cpu.Dispose(); return;
            }
            hw.Reset();
            Debugger.MemoryWatches.Rebind(cpu);
            limitFPS = Settings.GetString("fps_limiter_enabled", ConsoleName) != "0";
            initialized = true;
        }

        // The game closed: the compiled code and the decoded batches go. The renderer stays: a new
        // one costs the next launch a quarter of a second for its first swapchain alone.
        public void ReleaseMemory()
        {
            if (!initialized) return;
            JITx86_x86ia32.ReleaseCode(cpu);
            hw.gpu.ReleaseBatches();
            // The large memory is native: only this returns the heap a game grew.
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
                if (paused) { Stop(); CrossThreadCMD.SendUI("stop"); }
                else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, PX86.SidePanel.Alignment.Top, () =>
            {
                if (paused) CrossThreadCMD.SendUI("restart");
                else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, PX86.SidePanel.Alignment.Top,
                () => SidePanel.ShowStatePanel());
            SidePanel.AddButton("SwapDisc", "Resources/SidePanel/SwapDisc.png", "Swap Disc", 4, PX86.SidePanel.Alignment.Top,
                SidePanel.ShowDiscSwap);
            SidePanel.AddStateButton("Metrics", [
                new("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);
            SidePanel.AddConsoleButtons(ConsoleName);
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

        public bool LoadGame(string romFile)
        {
            if (!initialized)
            {
                error = "Xbox backend is not initialized.";
                return false;
            }
            if (string.IsNullOrEmpty(romFile)) return EjectGame();
            string extension = Path.GetExtension(romFile);
            if ((!extension.Equals(".iso", StringComparison.OrdinalIgnoreCase) &&
                 !extension.Equals(".xiso", StringComparison.OrdinalIgnoreCase)) ||
                GameDB.ResolveXboxISO(romFile) == null)
            {
                error = "Invalid or inaccessible Xbox XDVDFS disc image: " + romFile;
                return false;
            }
            pendingState = string.Empty;
            mountedDiscPath = romFile;
            gameTitle = string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE)
                ? Path.GetFileNameWithoutExtension(romFile) : CrossThreadCMD.UI_GAME_TITLE;
            executablePath = string.Empty;
            SidePanel.SetActiveGameFileName(romFile);
            error = string.Empty;
            return true;
        }

        public bool EjectGame()
        {
            if (!initialized)
            {
                error = "Xbox backend is not initialized.";
                return false;
            }
            pendingState = string.Empty;
            mountedDiscPath = string.Empty;
            gameTitle = string.Empty;
            executablePath = string.Empty;
            SidePanel.SetActiveGameFileName(string.Empty);
            return true;
        }

        public bool SwapDisc(string file, bool eject)
        {
            string path = file;
            if (!initialized || (path.Length == 0 ? !eject : GameDB.ResolveXboxISO(path) == null))
            { error = "Invalid or inaccessible Xbox disc image."; return false; }
            if (hw.ide.MountDVD(path, eject) < 0) { error = hw.ide.LastError; return false; }
            mountedDiscPath = path;
            gameTitle = Path.GetFileNameWithoutExtension(path);
            gs.SetCaptionPlaying(path.Length == 0 ? "[XBOX]" : "[XBOX] " + gameTitle);
            SidePanel.SetActiveGameFileName(path);
            error = string.Empty;
            return true;
        }

        public bool LoadFile(string exeFile)
        {
            if (!initialized)
            {
                error = "Xbox backend is not initialized.";
                return false;
            }
            if (!Path.GetExtension(exeFile).Equals(".xbe", StringComparison.OrdinalIgnoreCase) || !File.Exists(exeFile))
            {
                error = "Invalid or inaccessible Xbox executable: " + exeFile;
                return false;
            }
            try
            {
                using FileStream file = new(exeFile, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[] magic = new byte[4];
                if (file.Length < 4 || file.ReadAtLeast(magic, 4, false) != 4 || !magic.AsSpan().SequenceEqual("XBEH"u8))
                {
                    error = "Invalid Xbox executable header: " + exeFile;
                    return false;
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                error = "Xbox executable selection failed: " + failure.Message;
                return false;
            }
            executablePath = exeFile;
            SidePanel.SetActiveGameFileName(exeFile);
            error = string.Empty;
            return true;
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
            pendingState = PX86.SidePanel.GetQuickPlayPath(ConsoleName, mountedDiscPath, slot);
            if (pendingState.Length != 0) return true;
            error = "Xbox save state slot not found.";
            return false;
        }

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.Xbox, ConsoleName, (mountedDiscPath.Length != 0 ? mountedDiscPath : executablePath)));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            SetFpsLimit(fpsLimit);
            if (initialized)
            {
                renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
                GameConsole.Audio.SetConsoleVolume(ConsoleName);
            }
        }

        public void SetFpsLimit(bool enabled)
        {
            limitFPS = enabled;
            if (initialized) SidePanel.SetButtonState("FpsLimit", limitFPS ? 1 : 0);
        }

        // Fast boot (mode 0, disc image): the real BIOS and kernel run unchanged;
        // the SMC reports the quick-reboot short animation, so the kernel starts
        // the disc at once. Direct XBE launching (mode 1) is not implemented.
        public int FastStart(string file, int mode)
        {
            if (!initialized) { error = "Xbox backend is not initialized."; return HardwareUnavailable; }
            if (paused || running) { error = "Xbox fast boot requires a stopped console."; return HardwareUnavailable; }
            if (mode != 0 || Path.GetExtension(file).Equals(".xbe", StringComparison.OrdinalIgnoreCase))
            { error = "Xbox direct XBE loading is not implemented."; return HardwareUnavailable; }
            if (file.Length != 0 && !string.Equals(file, mountedDiscPath, StringComparison.OrdinalIgnoreCase) && !LoadGame(file)) return HardwareUnavailable;
            if (mountedDiscPath.Length == 0) { error = "Xbox fast boot requires a disc image."; return HardwareUnavailable; }
            return StartCore(fast: true);
        }

        public int Start() => StartCore(fast: false);

        private int StartCore(bool fast)
        {
            if (!initialized)
            {
                error = "Xbox backend is not initialized.";
                return HardwareUnavailable;
            }
            if (!paused)
            {
                if (executablePath.Length != 0)
                {
                    error = "Xbox direct XBE loading is not implemented.";
                    return HardwareUnavailable;
                }
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                cpu.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind(cpu);
                hw.smbus.smc.ShortAnimation = fast;
                ResetDirectLaunch(fast);
                SetFpsLimit(Settings.GetString("fps_limiter_enabled", ConsoleName) != "0");
                Dictionary<string, string> settings = ReadConsoleSettings();
                string? biosPath = settings.GetValueOrDefault("bios_file");
                string? mcpxPath = settings.GetValueOrDefault("mcpx_rom_file");
                if (string.IsNullOrWhiteSpace(biosPath) || string.IsNullOrWhiteSpace(mcpxPath))
                {
                    error = "Select the BIOS and MCPX Boot ROM under Xbox System settings.";
                    return HardwareUnavailable;
                }
                byte[] bios, mcpx;
                try
                {
                    bios = File.ReadAllBytes(Path.GetFullPath(biosPath, AppContext.BaseDirectory));
                    mcpx = File.ReadAllBytes(Path.GetFullPath(mcpxPath, AppContext.BaseDirectory));
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
                {
                    error = "Xbox firmware load failed: " + failure.Message;
                    return HardwareUnavailable;
                }
                eepromFile.Close(); rtcFile.Close();
                hw.pci.Revision = HWController.EEPROM.FindRevision(eepromPath, bios, mcpx);
                bool nativeDSP = Settings.GetString("dsp_execution", ConsoleName) != "Interpreter";
                if (hw.apu.gp.SetNativeMode(nativeDSP) < 0) { error=hw.apu.gp.LastError; return HardwareUnavailable; }
                if (hw.apu.ep.SetNativeMode(nativeDSP) < 0) { error=hw.apu.ep.LastError; return HardwareUnavailable; }
                int reset = cpu.ResetFirmware(bios, mcpx);
                if (reset < 0) { error = cpu.LastError; return reset; }
                hw.Reset();
                dspResumeStage = 0;
                Debugger.Debugger.ReapplyDSPBreakpoints(hw.apu.gp, hw.apu.ep);
                if (HWController.EEPROM.Load(eepromPath, hw.pci.Revision, out byte[] eeprom, out error) < 0)
                    return HardwareUnavailable;
                Array.Copy(HWController.EEPROM.ForFirmware(eeprom, hw.pci.Revision, bios), hw.smbus.EEPROM, 256);
                hw.smbus.EEPROMReady = true;
                hw.smbus.EEPROMDirty = false;
                rtcLoaded = false;
                if (hw.rtc.Load(rtcPath, out error) < 0) return HardwareUnavailable;
                rtcLoaded = true;
                if (!File.Exists(rtcPath)) SavePersistentState(true);
                eepromFile.Open(eepromPath); rtcFile.Open(rtcPath);
                bool folderMode = Settings.GetString("hdd_mode", ConsoleName) != "Image Mode";
                string? hddPath = Settings.GetString("hdd_path", ConsoleName);
                if (string.IsNullOrWhiteSpace(hddPath))
                {
                    if (!folderMode) { error = "Xbox Image Mode requires a raw HDD image."; return HardwareUnavailable; }
                    hddPath = Path.Combine("Devices", "Consoles", ConsoleName, "HDD");
                }
                if (!Path.IsPathRooted(hddPath)) hddPath = Path.Combine(AppContext.BaseDirectory, hddPath);
                SaveStates.CacheStore.RemoveUnused(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, "SaveStates"));
                hw.ide.LogicalDVDCompatibility = Settings.GetString("logical_dvd_compatibility", ConsoleName) != "0";
                if (hw.ide.Attach(hddPath, mountedDiscPath, eeprom, hw.pci.Revision, folderMode) < 0)
                { error = hw.ide.LastError; return HardwareUnavailable; }
                if (folderMode)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Green, "Xbox FATX Folder Mode: " + hddPath);
                }
                renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
                reset = renderer.Reset();
                if (reset < 0) { error = renderer.ErrorContext; return reset; }
                ConsoleOutput.PrintLine(ConsoleColor.Green, "Xbox reset PC=" + cpu.PC.ToString("X8"));
                ConsoleOutput.PrintLine(ConsoleColor.Green, $"Xbox DSP execution: {(hw.apu.gp.NativeMode ? "Recompiler" : "Interpreter")}");
            }
            bool restoring = !paused && pendingState.Length != 0;
            if (restoring)
            {
                string path = pendingState; pendingState = string.Empty;
                if (LoadCurrentState(path, false) != 0) { Stop(); return HardwareUnavailable; }
            }
            if (GameConsole.Audio.Init(48000) < 0)
            {
                error = "Unable to initialize Xbox audio output.";
                return HardwareUnavailable;
            }
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            GameConsole.Audio.Clear();
            // Swapchain acquisition belongs to launch, not the first guest frame.
            int result = renderer.StartPresentation();
            if (result < 0) { error = renderer.ErrorContext; Stop(); return result; }
            if (paused) renderer.ResumePresentation();
            paused = false;
            running = true;
            hw.usb0.keyboard.LoadBindings(Settings.GetAllValues(ConsoleName));
            gs.LinkInput(hw.usb0.keyboard.KeyDown, hw.usb0.keyboard.KeyUp, hw.usb0.keyboard.InputLost, null);
            gs.LinkResize(renderer.Resize);
            gs.SetCaptionPlaying("[XBOX] " + (mountedDiscPath.Length == 0 ? "BIOS" : gameTitle));
            SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            result = renderer.Advance(0); // enqueue the host clear before the first CPU slice
            if (result == 0) result = RunEmulator();
            else error = renderer.ErrorContext;
            running = false;
            if (result < 0) Stop();
            return result;
        }

        public int Restart()
        {
            Stop();
            return Start();
        }

        // A slice whose DSP part a breakpoint stopped (stage 0 = none, 1 = GP, 2 = EP): the DSP
        // budget left, the slice's CPU cycles, and whether a CPU breakpoint also stopped it.
        internal int dspResumeStage, dspResumeBudget, dspResumeCycles;
        private bool dspResumeCpuPause;

        private int PauseDSP(int stage, int left, int cycles, bool cpuPause)
        {
            dspResumeStage = stage;
            dspResumeBudget = left;
            dspResumeCycles = cycles;
            dspResumeCpuPause = cpuPause;
            return PauseEmulator();
        }

        // A DSP's slice budget (left: what is still to run). A marked word the native traces stop
        // at runs in the interpreter, whose check pauses there or, on resume, executes it.
        private static int RunDSP(DSPProcessor dsp, ref int left)
        {
            int total = 0;
            while (left > 0)
            {
                ulong start = dsp.runState.TotalCycles;
                int ran = dsp.RunSlice(left);
                if (ran == DSPProcessor.BreakPointOperation)
                {
                    int spent = (int)(dsp.runState.TotalCycles - start);
                    left -= spent;
                    total += spent;
                    if (dsp.Interpreting) return ran;
                    start = dsp.runState.TotalCycles;
                    ran = dsp.RunX(1);
                    spent = (int)(dsp.runState.TotalCycles - start);
                    left -= spent;
                    total += spent;
                    if (ran < 0) return ran;
                    if (ran > 0) continue;
                    break; // stopped (waiting): the traces cannot move either
                }
                if (ran < 0) return ran;
                left -= ran;
                total += ran;
                break;
            }
            return total;
        }

        // IA-32 -> GP -> EP -> SystemAdvance -> GPU. Fixed guest slices.
        private int PauseEmulator()
        {
            renderer.Stop();
            GameConsole.Audio.Stop();
            paused = true;
            SavePersistentState(true);
            return 0;
        }

        // Compiled whole before the first slice, or .NET stops the game to do it a few fields later.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
        private int RunEmulator()
        {
            ApplyPatches();
            long target = limitFPS ? Stopwatch.GetTimestamp() : 0, remainder = 0, throttleCycles = 0;
            uint smcErrorWrites = hw.smbus.smc.ErrorWrites;
            long rateTime = Stopwatch.GetTimestamp();
            ulong lastVblanks = hw.gpu.VBlankStartCount, lastFrames = renderer.PresentedFrames;
            ulong lastFlips = hw.gpu.CompletedFlipCount, lastQueuedScanouts = renderer.QueuedScanouts;
            ulong throttleFrame = lastVblanks;
            ulong vblankSeen = lastVblanks;
            bool limited = limitFPS;
            long second = Turbo.SecondTicks;
            bool measuring = false;
            while (true)
            {
                // Not over a device access the CPU is in the middle of: after a later slice then.
                if (EmulationThread.Waiting && cpu.runState->BusPending == 0 && cpu.runState->PortPending == 0) EmulationThread.Serve();
                CrossThreadCMD.CMD command = (CrossThreadCMD.CMD)CrossThreadCMD.GameCMD;
                switch (command)
                {
                    case CrossThreadCMD.CMD.None: break;
                    case CrossThreadCMD.CMD.Pause:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        return PauseEmulator();
                    case CrossThreadCMD.CMD.Stop:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Stop(); CrossThreadCMD.SendUI("stop"); return 0;
                    case CrossThreadCMD.CMD.Exit:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Stop(); return 0;
                    case CrossThreadCMD.CMD.Restart:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        GameConsole.Audio.Restarting();
                        return Restart();
                    case CrossThreadCMD.CMD.SaveState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, path, true))
                        { ConsoleOutput.PrintLine(ConsoleColor.Green, "Xbox state saved: " + path); }
                        else
                        { ConsoleOutput.PrintLine(ConsoleColor.Red, "Xbox state save failed: " + error); }
                        target = rateTime = Stopwatch.GetTimestamp(); remainder = throttleCycles = 0;
                        lastVblanks = throttleFrame = hw.gpu.VBlankStartCount; lastFrames = renderer.PresentedFrames;
                        lastFlips = hw.gpu.CompletedFlipCount; lastQueuedScanouts = renderer.QueuedScanouts;
                        measuring = false;
                        break;
                    }
                    case CrossThreadCMD.CMD.MemoryDump:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        int dump = renderer.SuspendForState();
                        if (dump < 0) { error = renderer.ErrorContext; return dump; }
                        try
                        {
                            using var stream = File.Create(path);
                            stream.Write(cpu.memory.ram.MainRAM);
                        }
                        catch (IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "Xbox memory dump failed: " + ex.Message); }
                        catch (UnauthorizedAccessException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "Xbox memory dump access denied: " + ex.Message); }
                        int resume = renderer.StartPresentation();
                        if (resume < 0) { error = renderer.ErrorContext; return resume; }
                        // Synchronization is a debugger operation, never part of the ordinary slice.
                        target = rateTime = Stopwatch.GetTimestamp(); remainder = throttleCycles = 0;
                        lastVblanks = throttleFrame = hw.gpu.VBlankStartCount; lastFrames = renderer.PresentedFrames;
                        lastFlips = hw.gpu.CompletedFlipCount; lastQueuedScanouts = renderer.QueuedScanouts;
                        measuring = false;
                        break;
                    }
                    case CrossThreadCMD.CMD.LoadState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        CrossThreadCMD.TransferState(this, path, false);
                        int load = lastStateLoad;
                        if (load < 0) return load;
                        if (load != 0) ConsoleOutput.PrintLine(ConsoleColor.Red, "Xbox state load failed: " + error);
                        else ConsoleOutput.PrintLine(ConsoleColor.Green, "Xbox state loaded: " + path);
                        target = rateTime = Stopwatch.GetTimestamp(); remainder = throttleCycles = 0;
                        lastVblanks = throttleFrame = hw.gpu.VBlankStartCount; lastFrames = renderer.PresentedFrames;
                        lastFlips = hw.gpu.CompletedFlipCount; lastQueuedScanouts = renderer.QueuedScanouts;
                        smcErrorWrites = hw.smbus.smc.ErrorWrites;
                        measuring = false;
                        break;
                    }
                    case CrossThreadCMD.CMD.EjectSwapDisc: case CrossThreadCMD.CMD.HotSwapDisc:
                        string file = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        bool success = SwapDisc(file, command == CrossThreadCMD.CMD.EjectSwapDisc);
                        SidePanel.CompleteLiveOperation(success, success ? "" : ReadError());
                        break;
                    default:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, "Xbox command unavailable: " + command);
                        break;
                }

                //---------------------------------------------------------------------------------------------------------------- CPU Runner
                bool metrics = SystemMetrics.Enabled;
                if (metrics && !measuring)
                {
                    SystemMetrics.Reset(cpu, hw, renderer.DroppedFrames);
                    renderer.ResetMetrics();
                    rateTime = Stopwatch.GetTimestamp();
                    lastVblanks = hw.gpu.VBlankStartCount;
                    lastFrames = renderer.PresentedFrames;
                    lastFlips = hw.gpu.CompletedFlipCount; lastQueuedScanouts = renderer.QueuedScanouts;
                }
                measuring = metrics;
                bool timed = SystemMetrics.BeginSlice();
                long phase = timed ? Stopwatch.GetTimestamp() : 0;
                ulong doubleFaults = cpu.ExceptionCounts[8];
                if (launchStage != LaunchStage.Off) PollDirectLaunch();
                if (cpu.BreakpointRequestsPending) cpu.ApplyBreakpointRequests();
                if (hw.ide.FlushPending) hw.ide.ServiceFlush();
                // A slice whose DSP part a breakpoint stopped finishes before the next starts.
                int resumeStage = dspResumeStage;
                dspResumeStage = 0;
                int cycles;
                bool breakpointPause;
                if (resumeStage != 0)
                {
                    cycles = dspResumeCycles;
                    breakpointPause = dspResumeCpuPause;
                }
                else
                {
                    ulong sliceStart = cpu.TotalCycles;
                    if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply(cpu);
                    Debugger.MemoryWatches.ClearHit();
                    // The instruction a memory watch stopped runs once past its watches first.
                    int stepped = Debugger.MemoryWatches.Stopped ? Debugger.MemoryWatches.StepPastStop(cpu, hw) : 0;
                    cycles = stepped < 0 ? stepped : cpu.RunSlice(CpuSliceCycles, hw);
                    if (cycles >= 0) cycles += stepped;
                    if (timed) SystemMetrics.Mark(ref SystemMetrics.Cpu, cycles, phase);
                    // A breakpoint ends the slice at the instruction it stopped on: the DSPs and the
                    // hardware catch up to it, then the console pauses.
                    breakpointPause = cycles == Processor.BreakPointOperation;
                    if (breakpointPause) cycles = (int)(cpu.TotalCycles - sliceStart);
                    // A memory watch's CDP options (condition, log, hits) may let it run on.
                    if (breakpointPause && (Grpc.WatchPasses() || Debugger.MemoryWatches.Removed))
                    {
                        Debugger.MemoryWatches.ClearHit();
                        breakpointPause = false;
                    }
                    if (cycles < 0)
                    {
                        if (cpu.runState->NativeFailure != 0)
                            cpu.LastError = $"Xbox native CPU event {cpu.runState->NativeFailure}, vector={cpu.runState->InterruptVector:X2}, fault={cpu.runState->PageFaultCode}, address={cpu.runState->FaultAddress:X8}, CR2={cpu.runState->CR2:X8}.";
                        error = $"Xbox PC={cpu.PC:X8} EIP={cpu.EIP:X8} clocks={cpu.TotalCycles} retired={cpu.RetiredInstructions}: {cpu.LastError}\n" +
                            cpu.ReadDebugRegisters() + "\n" + cpu.ReadFaultInstruction() + "\n" + cpu.ReadPageFaults() + JITx86_x86ia32.ReadCodeWrites() +
                            $"Video: vblanks={hw.gpu.VBlankStartCount} frames={renderer.PresentedFrames}\n" + hw.gpu.ReadDebugState();
                        return cycles;
                    }
                    if (cpu.ExceptionCounts[8] != doubleFaults)
                        ConsoleOutput.PrintLine(ConsoleColor.Red, "Xbox double fault:\n" + cpu.ReadPageFaults() +
                            $"Video: vblanks={hw.gpu.VBlankStartCount} frames={renderer.PresentedFrames}\n" + hw.gpu.ReadDebugState());
                }

                //---------------------------------------------------------------------------------------------------------------- GP / EP Runners
                phase = timed ? Stopwatch.GetTimestamp() : 0;
                // Each processor owns its independent guest clock remainder.
                var gp = hw.apu.gp;
                var ep = hw.apu.ep;
                if (gp.BreakpointRequestsPending) gp.ApplyBreakpointRequests();
                if (ep.BreakpointRequestsPending) ep.ApplyBreakpointRequests();
                int gpCycles = 0;
                if (resumeStage != 2)
                {
                    int gpLeft = resumeStage == 1 ? dspResumeBudget : gp.ClockBudget(cycles);
                    gpCycles = RunDSP(gp, ref gpLeft);
                    if (gpCycles == DSPProcessor.BreakPointOperation)
                        return PauseDSP(1, gpLeft, cycles, breakpointPause);
                    if (gpCycles < 0)
                    {
                        error = $"Xbox GP DSP PC={gp.GlobalIndex:X6}: {gp.ReadExecutionError(gpCycles)} {gp.LastError}";
                        return gpCycles;
                    }
                }
                if (timed) phase = SystemMetrics.Mark(ref SystemMetrics.Gp, gpCycles, phase);
                if (metrics) SystemMetrics.SampleEpEntry(ep);
                int epLeft = resumeStage == 2 ? dspResumeBudget : ep.ClockBudget(cycles);
                int epCycles = RunDSP(ep, ref epLeft);
                if (epCycles == DSPProcessor.BreakPointOperation)
                    return PauseDSP(2, epLeft, cycles, breakpointPause);
                if (epCycles < 0)
                {
                    error = $"Xbox EP DSP PC={ep.GlobalIndex:X6}: {ep.ReadExecutionError(epCycles)} {ep.LastError}";
                    return epCycles;
                }
                if (timed) SystemMetrics.Mark(ref SystemMetrics.Ep, epCycles, phase);

                //---------------------------------------------------------------------------------------------------------------- Hardware Runner
                int result = hw.SystemAdvance(cycles);
                var serviceSMC = hw.smbus.smc;
                if (serviceSMC.ErrorWrites != smcErrorWrites)
                {
                    smcErrorWrites = serviceSMC.ErrorWrites;
                    if (serviceSMC.ErrorCode != 0)
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                            $"Xbox SMC error register 0E={serviceSMC.ErrorCode:X2} ({serviceSMC.ErrorCode})\n" +
                            hw.ide.ReadDebugState());
                }
                switch (result)
                {
                    case HWController.HWController.ResetRequested:
                    case HWController.HWController.PowerCycleRequested:
                    case HWController.HWController.BootFailed:
                        var smc = hw.smbus.smc;
                        var smbus = hw.smbus;
                        string resetContext = $"Xbox SMC {(smc.WatchdogExpired ? "watchdog" : "power request")} attempt={smc.BootFailures} " +
                            $"PC={cpu.PC:X8} EIP={cpu.EIP:X8} clocks={cpu.TotalCycles} retired={cpu.RetiredInstructions} " +
                            $"ROMDisabled={hw.pci.ROMDisabled} EFLAGS={cpu.EFLAGS:X8}\n" +
                            $"EAX={cpu.GPr[0]:X8} ECX={cpu.GPr[1]:X8} EDX={cpu.GPr[2]:X8} EBX={cpu.GPr[3]:X8} " +
                            $"ESP={cpu.GPr[4]:X8} EBP={cpu.GPr[5]:X8} ESI={cpu.GPr[6]:X8} EDI={cpu.GPr[7]:X8}\n" +
                            $"SMBus BAR={hw.pci.SMBBase:X4} command={hw.pci.SMBCommand:X4} complete={smbus.CompletedTransfers} failed={smbus.FailedTransfers} " +
                            $"last={smbus.LastAddress:X2}/{smbus.LastCommand:X2}/{smbus.LastData:X4}/{smbus.LastStatus:X2} " +
                            $"challengeReads={smc.ChallengeReads:X2} responseWrites={smc.ResponseWrites:X2} response={smc.LastResponse0:X2}/{smc.LastResponse1:X2} passed={smc.WatchdogPassed}";
                        ConsoleOutput.PrintLine(ConsoleColor.Yellow, resetContext);
                        if (result == HWController.HWController.BootFailed)
                        { error = hw.LastError + "\n" + resetContext; return result; }
                        // Drain the existing renderer before resetting guest RAM/state.
                        // Preserve its preinitialized Vulkan resources and swapchain.
                        int rendererReset = renderer.Reset(keepPresentation: true);
                        if (rendererReset < 0) { error = renderer.ErrorContext; return rendererReset; }
                        SavePersistentState(true);
                        cpu.Reset(true);
                        hw.Reset(result == HWController.HWController.PowerCycleRequested);
                        int presentation = renderer.StartPresentation();
                        if (presentation < 0) { error = renderer.ErrorContext; return presentation; }
                        smcErrorWrites = hw.smbus.smc.ErrorWrites;
                        target = remainder = throttleCycles = 0;
                        throttleFrame = hw.gpu.VBlankStartCount;
                        lastVblanks = hw.gpu.VBlankStartCount; lastFrames = renderer.PresentedFrames;
                        lastFlips = hw.gpu.CompletedFlipCount; lastQueuedScanouts = renderer.QueuedScanouts;
                        rateTime = Stopwatch.GetTimestamp();
                        measuring = false;
                        continue;
                    case HWController.HWController.PowerOffRequested:
                        Stop(); CrossThreadCMD.SendUI("stop"); return 0;
                    case < 0: error = string.IsNullOrEmpty(hw.LastError) ? renderer.ErrorContext : hw.LastError; return result;
                }
                phase = timed ? Stopwatch.GetTimestamp() : 0;
                result = renderer.Advance(cycles);
                if (timed)
                    SystemMetrics.Mark(ref SystemMetrics.Render, -1, phase);
                if (result < 0) { error = renderer.ErrorContext; return result; }
                //---------------------------------------------------------------------------------------------------------------- VBlank Runner
                if (hw.gpu.VBlankStartCount != vblankSeen)
                {
                    vblankSeen = hw.gpu.VBlankStartCount;
                    CheatEngine.ExecEngine();
                }
                // A device's transfer hit a memory watch during this slice: stop at its end.
                if (breakpointPause || Debugger.MemoryWatches.TakeDeviceStop()) return PauseEmulator();

                // Follow PS1/PS2 field pacing. Account actual retired clock units;
                // no limiter wait occurs inside RunX or on the Vulkan worker.
                ulong field = hw.gpu.VBlankStartCount;
                if (limited != (limitFPS && second != 0) || Turbo.SecondTicks != second || field < throttleFrame)
                {
                    second = Turbo.SecondTicks;
                    limited = limitFPS && second != 0;
                    target = limited ? Stopwatch.GetTimestamp() : 0;
                    throttleFrame = field;
                    remainder = throttleCycles = 0;
                }
                else if (limited)
                {
                    if (target == 0) target = Stopwatch.GetTimestamp();
                    throttleCycles += cycles;
                    // If the encoder is not generating fields, pace at a
                    // bounded clock interval instead of waiting indefinitely.
                    if (field != throttleFrame ||
                        throttleCycles >= CpuClockNumerator / (CpuClockDenominator * 30))
                    {
                        throttleFrame = field;
                        long scaled = throttleCycles * second * CpuClockDenominator + remainder;
                        target += scaled / CpuClockNumerator;
                        remainder = scaled % CpuClockNumerator;
                        throttleCycles = 0;
                        long now = Stopwatch.GetTimestamp();
                        // Two PAL fields is the maximum retained host pacing debt.
                        if (now - target > Stopwatch.Frequency / 25)
                        {
                            target = now;
                            remainder = 0;
                        }
                        else
                        {
                            long waitTarget = target - Stopwatch.Frequency / 4000;
                            while (limitFPS && Turbo.Holds(waitTarget, second))
                            {
                                // Pacing waits are host time only. GPU barriers are
                                // resolved inside the slice, so nothing is serviced here.
                                // Sleep (high-resolution timer, short chunks) until about
                                // 1 ms before the target; spin only the remainder.
                                if (!PacingSleep(waitTarget - Stopwatch.GetTimestamp())) Thread.SpinWait(16);
                            }
                        }
                    }
                }
                //---------------------------------------------------------------------------------------------------------------- Performance Counter
                long rateNow = Stopwatch.GetTimestamp();
                if (rateNow - rateTime >= Stopwatch.Frequency)
                {
                    long now = rateNow;
                    double seconds = (now - rateTime) / (double)Stopwatch.Frequency;
                    ulong vblanks = hw.gpu.VBlankStartCount, frames = renderer.PresentedFrames;
                    ulong flips = hw.gpu.CompletedFlipCount, queuedScanouts = renderer.QueuedScanouts;
                    double displayFPS = (frames >= lastFrames ? frames - lastFrames : 0) / seconds;
                    double flipFPS = (flips >= lastFlips ? flips - lastFlips : 0) / seconds;
                    double queuedFPS = (queuedScanouts >= lastQueuedScanouts ? queuedScanouts - lastQueuedScanouts : 0) / seconds;
                    // Like PS2, report guest-produced frames where the hardware
                    // explicitly identifies them. Otherwise use changed scanouts.
                    // Neither counter derives frames from VBlank frequency.
                    bool flipRing = hw.gpu.UsesFlipRing;
                    double fps = flipRing ? flipFPS : displayFPS;
                    double vbs = (vblanks >= lastVblanks ? vblanks - lastVblanks : 0) / seconds;
                    double cpuSpeed = cpuMeter.Take((long)cpu.RetiredInstructions, seconds);
                    double gpSpeed = gpMeter.Take((long)hw.apu.gp.RetiredInstructions, seconds), epSpeed = epMeter.Take((long)hw.apu.ep.RetiredInstructions, seconds);
                    if (MetricsOverlay.WantsProcessorSpeeds)
                        MetricsOverlay.SetProcessorSpeeds(("X86IA32", cpuSpeed, "MIPS"), ("GP", gpSpeed, "MIPS"), ("EP", epSpeed, "MIPS"));
                    gs.SetCaptionRates($"{fps:0.0} FPS | {vbs:0.0} VBS");
                    RateFps = fps; RateVbs = vbs;
                    if (metrics)
                        gs.SetMetrics(SystemMetrics.Build(seconds, vbs, fps, vblanks, limitFPS, cpu, hw, renderer.DroppedFrames,
                            renderer.ReadDrawMetrics(seconds), renderer.ReadWorkMetrics(), renderer.ReadScaleMetrics() +
                            $"\n  FPS source {(flipRing ? "guest flip completion" : "changed scanout")} | guest flips {flipFPS:0.0}/s | queued scanouts {queuedFPS:0.0}/s | retired changed scanouts {displayFPS:0.0}/s"));
                    lastVblanks = vblanks;
                    lastFrames = frames;
                    lastFlips = flips; lastQueuedScanouts = queuedScanouts;
                    rateTime = now;
                    SavePersistentState();
                }
            }
        }

        private void SavePersistentState(bool clock = false)
        {
            if (clock) { eepromFile.Close(); rtcFile.Close(); }
            if (hw.smbus.EEPROMReady && (hw.smbus.EEPROMDirty || clock && eepromWritten))
            {
                byte[] contents = HWController.EEPROM.ForFile(hw.smbus.EEPROM, hw.pci.Revision);
                string failure = string.Empty;
                eepromWritten = !clock && eepromFile.Write(contents);
                if (eepromWritten || HWController.EEPROM.Save(eepromPath, contents, out failure) == 0)
                    hw.smbus.EEPROMDirty = false;
                else ConsoleOutput.PrintLine(ConsoleColor.Red, failure);
            }
            if (rtcLoaded && (clock || hw.rtc.Dirty) && hw.rtc.Save(rtcPath, clock ? null : rtcFile, out string rtcFailure) < 0)
                ConsoleOutput.PrintLine(ConsoleColor.Red, rtcFailure);
            if (clock && rtcLoaded) { eepromFile.Open(eepromPath); rtcFile.Open(rtcPath); }
        }

        public void Stop()
        {
            if (!initialized || GameConsole.ActiveConsole != this) return;
            paused = false;
            running = false;
            GameConsole.Audio.Stop();
            renderer.Stop(discardPending: true);
            if (!stateLoadStarted) SavePersistentState(true);
            rtcLoaded = false; eepromWritten = false;
            eepromFile.Close(); rtcFile.Close();
            if (hw.ide.Close(!stateLoadStarted, durable: false) < 0) ConsoleOutput.PrintLine(ConsoleColor.Red, hw.ide.LastError);
            stateLoadStarted = false; pendingState = string.Empty;
            gs.HideDebugger();
            SetMetricsVisible(false);
            gs.SetMetrics(string.Empty);
            hw.usb0.keyboard.InputLost();
            gs.ClearConsoleCallbacks();
            gs.SetCaptionPlaying(string.Empty);
            gs.SetCaptionRates(string.Empty);
            SidePanel.SetButtonState("Playback", 0);
        }

        public void TearDown()
        {
            if (!initialized) return;
            Stop();
            mountedDiscPath = executablePath = gameTitle = string.Empty;
            renderer.Dispose();
            hw.Dispose();
            cpu.Dispose();
            initialized = false;
        }
    }

    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui)
        {
            GameConsole.RegisterBackend(Consoles.Xbox, () => new Program(graphics), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.Xbox, PX86.Menus.ConsoleSettings.Xbox.Console, "Console-02.png",
                new PX86.Menus.ConsoleSettings.Xbox(),
                [
                    new ConsoleMenuAction("Insert Disc", "insert_game", 1),
                    new ConsoleMenuAction("Swap Disc", "swap_game", 1),
                    new ConsoleMenuAction("Play (Fast Boot)", "fast_boot", 1),
                    new ConsoleMenuAction("Boot XBE", "boot_file", 2),
                    new ConsoleMenuAction("Play (Full Boot)", "full_boot", 1),
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Quick Play", "quick_play", 1),
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Boot BIOS", "boot_bios"),
                    new ConsoleMenuAction("Launch File", "launch_file", filePatterns: "*.xbe")
                ], "Console-DVD.png");
        }
    }
}
