using System.Diagnostics;
using PX86.SEGADreamcastEmulator.Memory;
using SH4Processor = PX86.SEGADreamcastEmulator.SH4.SH4;
using ARM7Processor = PX86.SEGADreamcastEmulator.ARM7.ARM7;

namespace PX86.SEGADreamcastEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        public static Program? instance;
        internal bool Running => running;
        private const string ConsoleName = PX86.Menus.ConsoleSettings.SEGADreamcast.Console;
        private readonly GraphicsSystem gs;
        private readonly OSMode osMode;
        internal string ErrorMessageString = string.Empty;
        public SidePanel SidePanel { get; private set; } = null!;

        private bool initialized;
        private volatile bool paused;
        private volatile bool running;
        private bool limitFPS = true;
        // The last second's rates (caption and the debugger): presented frames and vblanks.
        internal double RateFps, RateVbs;
        private SpeedMeter sh4Meter, armMeter;
        internal PVR.DreamcastVulkan? renderer;
        public bool VideoLost => renderer?.Result < 0;
        internal string gameFile = string.Empty;
        private string pendingState = string.Empty;
        private volatile bool metricsVisible;
        // Fast boot: 0 disc (IP.BIN), 1 executable file.
        private bool fastBootEnabled;
        private int fastBootMode;
        private volatile bool settingsPending;
        private readonly Dictionary<string, string> appliedSettings = new(StringComparer.OrdinalIgnoreCase);
        // The BIOS file in use: null none, empty the replacement (HLE), StateBios a save state's.
        private string? biosPath;
        private const string StateBios = "save state";
        private bool flashReady;
        internal bool ReplacementBios { get; private set; }
        // SH4 clocks per CPU slice; devices advance after each slice.
        private const int CpuSliceCycles = 256;
        private const long SH4ClockRate = 200_000_000L;
        private bool sh4Recompiler = true, arm7Recompiler = true;
        // What runs now: the settings above, but a CPU an execution trace reads interprets.
        private bool sh4Compiled = true, arm7Compiled = true;
        internal void SelectExecution()
        {
            sh4Compiled = sh4Recompiler && !sh4.Traced;
            arm7Compiled = arm7Recompiler && !arm7.Traced;
        }
        public bool LiveControlsPaused => paused;
        public string? MountedDiscPath => initialized ? hw.disc.Path : null;
        public SH4Processor sh4 = null!;
        public ARM7Processor arm7 = null!;
        public HWController.HWController hw = null!;

        public PX86.Grpc.GrpcAdapter Grpc { get; }

        public Program(GraphicsSystem graphics, OSMode osMode)
        {
            gs = graphics;
            this.osMode = osMode;
            instance = this;
            Grpc = new Debugger.Grpc(this);
            Settings.ConsoleSettingsUpdated += OnConsoleSettingsUpdated;
        }

        private void OnConsoleSettingsUpdated(string console)
        {
            if (string.Equals(console, ConsoleName, StringComparison.OrdinalIgnoreCase))
                settingsPending = true;
        }

        public int CheckProcessor() => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture == System.Runtime.InteropServices.Architecture.X64 && OperatingSystem.IsWindows() ? 0 : -3;

        public void Init()
        {
            if (initialized)
                return;
            sh4 = new SH4Processor();
            arm7 = new ARM7Processor();
            sh4.Init();
            arm7.Init();
            hw = new HWController.HWController(sh4, arm7);

            renderer = new PVR.DreamcastVulkan(gs);
            int rendererResult = ShaderBuild.Of("DREAMCAST", 14, renderer.Init);
            hw.pvr.Renderer = renderer;

            SidePanel = new SidePanel("SEGA Dreamcast Panel", "DREAMCAST");
            SetupSidePanel();
            if (rendererResult < 0)
            {
                ErrorMessageString = "Dreamcast Vulkan initialization failed during Init(). " + renderer.ErrorContext;
                return;
            }

            ErrorMessageString = string.Empty;
            initialized = true;
            ApplyLiveSettings(Settings.GetString("fps_limiter_enabled", ConsoleName) != "0");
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

        public void ApplyMetricsSettings()
        {
            if (running || paused)
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
        }

        private void SetMetricsVisible(bool visible)
        {
            metricsVisible = visible;
            SystemMetrics.Enabled = visible;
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
            if (!hw.disc.Mount(romFile, true))
            {
                ErrorMessageString = hw.disc.Error;
                return false;
            }
            paused = false;
            // Cards a debugger put in were for the last game: the settings' own come back.
            appliedSettings.Remove("vmu");
            gameFile = hw.disc.Path;
            pendingState = string.Empty;
            SidePanel.SetActiveGameFileName(gameFile);
            if (romFile.Length != 0) ErrorMessageString = string.Empty;
            return true;
        }

        public bool SwapDisc(string file, bool eject)
        {
            if (!initialized || (!eject && string.IsNullOrWhiteSpace(file))) return false;
            if (!hw.disc.Mount(file, true))
            {
                ErrorMessageString = hw.disc.Error;
                return false;
            }
            hw.gdrom.MediaChanged();
            ErrorMessageString = string.Empty;
            return true;
        }

        public bool EjectGame() => LoadGame(string.Empty);
        public bool LoadFile(string exeFile)
        {
            ErrorMessageString = "Dreamcast executables launch through FastStart(file, 1).";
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
            ErrorMessageString = "Dreamcast save-state slot not found: " + slot;
            return false;
        }

        //============================================================================================================================================================== Settings
        // Start with the same defaults shown in the settings UI, then apply saved values on top.
        private static Dictionary<string, string> ReadConsoleSettings()
        {
            Dictionary<string, string> values = Settings.GetAllValuesFromString(PX86.Menus.ConsoleSettings.SEGADreamcast.DefaultSettings);
            foreach ((string key, string value) in Settings.GetAllValues(ConsoleName))
                values[key] = value;
            return values;
        }

        private static string Setting(Dictionary<string, string> values, string name, string fallback = "") =>
            values.TryGetValue(name, out string? value) ? value : fallback;

        private bool Changed(Dictionary<string, string> values, params string[] keys)
        {
            foreach (string key in keys)
                if (!appliedSettings.TryGetValue(key, out string? oldValue) || oldValue != Setting(values, key))
                    return true;
            return false;
        }

        private static string AbsolutePath(string path) =>
            string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path, AppContext.BaseDirectory);

        internal static string DeviceDirectory(string device) =>
            Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, device);

        // A BIOS setting's file; empty: replaced.
        private static string BiosFile(Dictionary<string, string> values, string name) =>
            PX86.Menus.ConsoleSettings.SEGADreamcast.UseBIOS ? AbsolutePath(Setting(values, name)) : string.Empty;

        private bool LoadBios(string file)
        {
            biosPath = null;
            ReplacementBios = file.Length == 0;
            if (ReplacementBios)
            {
                HLE.NoBios.BIOS.Image.CopyTo(RAM.Bytes(RAM.BIOS));
                sh4.InvalidateCacheRange(TLB.REGION_BIOS, 0, RAM.SIZE_BIOS);
                biosPath = file;
                return true;
            }
            if (!File.Exists(file) || new FileInfo(file).Length != RAM.SIZE_BIOS)
            {
                ErrorMessageString = "Dreamcast BIOS not found or not 2 MiB: " + file;
                return false;
            }
            try
            {
                File.ReadAllBytes(file).CopyTo(RAM.Bytes(RAM.BIOS));
                sh4.InvalidateCacheRange(TLB.REGION_BIOS, 0, RAM.SIZE_BIOS);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                ErrorMessageString = e.Message;
                return false;
            }
            biosPath = file;
            return true;
        }

        // A save state continues on the BIOS it was made with. The next launch takes the settings' again.
        internal void RestoreBios(byte[] image, bool replacement)
        {
            if (replacement == ReplacementBios && RAM.Bytes(RAM.BIOS).SequenceEqual(image)) return;
            image.CopyTo(RAM.Bytes(RAM.BIOS));
            ReplacementBios = replacement;
            biosPath = StateBios;
        }

        // The settings' BIOS file, whether or not it is in use; null when there is none.
        internal static byte[]? SettingsBios()
        {
            string file = AbsolutePath(Setting(ReadConsoleSettings(), "bios_file"));
            return File.Exists(file) && new FileInfo(file).Length == RAM.SIZE_BIOS ? File.ReadAllBytes(file) : null;
        }

        private bool LoadFlash(Dictionary<string, string> values)
        {
            int region = Array.IndexOf(["Japan", "USA", "Europe"], Setting(values, "console_region"));
            int broadcast = Array.IndexOf(["NTSC", "PAL", "PAL-M", "PAL-N"], Setting(values, "broadcast"));
            // Automatic follows the disc.
            if (region < 0) region = BootLoader.IP.Region(hw.disc);
            if (broadcast < 0) broadcast = region == 2 ? 1 : 0;
            if (!hw.flash.Load(Path.Combine(DeviceDirectory("Flash"), "Generated.bin"), region, broadcast, out string error))
            {
                ErrorMessageString = error;
                return false;
            }
            HLE.NoBios.SystemFlash.SetLanguage(RAM.Bytes(RAM.FLASH), Math.Max(0, Array.IndexOf(PX86.Menus.ConsoleSettings.SEGADreamcast.Languages, Setting(values, "language", "English"))));
            return true;
        }

        // Device configuration is applied during Init, at a launch, or at the scheduler boundary
        // following a committed PX86 settings change.
        private void LoadSettings()
        {
            Dictionary<string, string> values = ReadConsoleSettings();

            renderer!.SetGraphicsMode(Setting(values, "graphics_mode"));
            renderer.SetOutputSize(Setting(values, "output_size"));
            renderer.SetRenderSize(Setting(values, "render_size"));

            // The ROMs of a running or paused machine stay.
            if (!running && !paused)
            {
                string selectedBios = BiosFile(values, "bios_file");
                if (selectedBios != biosPath)
                    LoadBios(selectedBios);
                if (!hw.flash.Save(out string error)) ErrorMessageString = error;
                flashReady = LoadFlash(values);
            }

            hw.bsc.CableType = Setting(values, "video_cable") switch
            {
                "VGA" => 0,
                "RGB" => 2,
                _ => 3
            };

            if (Changed(values, "vmu"))
            {
                string vmu = Setting(values, "vmu");
                if (!hw.maple.ConfigureVmus(DeviceDirectory("VMU"), port => vmu == "All Controllers" || vmu == "Controller 1" && port == 0, out string error))
                    ErrorMessageString = error;
            }

            sh4Recompiler = Setting(values, "sh4_execution", "Recompiler") == "Recompiler";
            arm7Recompiler = Setting(values, "arm7_execution", "Recompiler") == "Recompiler";
            SelectExecution();

            foreach ((string key, string value) in values)
                if (running || paused ? key is not ("console_region" or "broadcast") : true)
                    appliedSettings[key] = value;
            settingsPending = false;
        }

        public void SetFpsLimit(bool enabled) => limitFPS = enabled;

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.Dreamcast, ConsoleName, gameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            if (!initialized)
                return;

            limitFPS = fpsLimit;
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            hw.maple.keyboard.LoadBindings();
            settingsPending = true;
            if (!running)
                LoadSettings();
        }

        // The devices' persistent contents that changed since they were last written.
        private int SaveDevices()
        {
            if (hw.maple.SaveVmus(out string error) & hw.flash.Save(out string flashError)) return 0;
            ErrorMessageString = error.Length != 0 ? error : flashError;
            return -2;
        }

        private int PrepareLaunch(bool freshBoot)
        {
            ErrorMessageString = string.Empty;
            if (!initialized)
            {
                ErrorMessageString = "Dreamcast hardware was not initialized by Init().";
                return -2;
            }
            // Settings may have been saved while this backend was initialized but stopped.
            LoadSettings();
            if (biosPath == null || !flashReady)
            {
                if (ErrorMessageString.Length == 0)
                    ErrorMessageString = "The Dreamcast BIOS or flash ROM could not be loaded.";
                return -2;
            }
            if (freshBoot || !paused)
            {
                UnifiedMemory.Clear(MemoryLayout.TOTAL);
                hw.Reset();
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind(this);
                renderer!.Reset();
                sh4.runState->FastBoot = false;
            }
            int activate = renderer!.Activate();
            if (activate < 0)
            {
                ErrorMessageString = renderer.ErrorContext;
                return activate;
            }
            if (!freshBoot && pendingState.Length != 0)
            {
                string path = pendingState;
                pendingState = string.Empty;
                if (!LoadState(path))
                    return -2;
            }
            gs.LinkResize(renderer.Resize);
            gs.LinkInput(hw.maple.keyboard.KeyDown, hw.maple.keyboard.KeyUp, hw.maple.keyboard.InputLost, null);
            int audioResult = GameConsole.Audio.Init(HWController.AICA.SampleRate);
            if (audioResult < 0)
            {
                ErrorMessageString = "Dreamcast audio initialization failed.";
                return audioResult;
            }
            GameConsole.Audio.Clear();
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            hw.aica.AudioOutput = GameConsole.Audio.Push;
            paused = false;
            gs.SetCaptionPlaying("[DREAMCAST] " + (gameFile.Length == 0 ? "BIOS" : Path.GetFileNameWithoutExtension(gameFile)));
            gs.SetCaptionRates(string.Empty);
            running = true;
            ApplyMetricsSettings();
            return 0;
        }

        //============================================================================================================================================================== Start Emulator
        public int Start()
        {
            // The replacement BIOS has no boot program and no menu: the disc starts directly.
            if (!paused && pendingState.Length == 0 && initialized && BiosFile(ReadConsoleSettings(), "bios_file").Length == 0)
            {
                if (hw.disc.Path.Length != 0) return FastStart(hw.disc.Path, 0);
                ErrorMessageString = "The Dreamcast menu is part of the console's BIOS. Turn on Use BIOS in the SEGA Dreamcast settings and select the file.";
                return -2;
            }
            if (!paused) fastBootEnabled = false;

            int prepared = PrepareLaunch(false);
            if (prepared != 0)
            {
                Stop();
                return prepared;
            }

            int result = RunEmulator();
            // Paused before the boot ROM reached its first system call.
            if (result == SH4Processor.FastBootReturn)
            {
                result = ExecBootFile(gameFile, fastBootMode);
                if (result == 0) result = RunEmulator();
            }
            running = false;
            if (result < 0) Stop();

            return result;
        }

        public int FastStart(string file, int mode)
        {
            if (mode != 0 && mode != 1)
            {
                ErrorMessageString = "Unsupported Dreamcast fast-start mode.";
                return -1;
            }
            if (!initialized || running || paused)
            {
                ErrorMessageString = "Dreamcast Fast Boot requires a stopped console.";
                return -2;
            }
            if (mode == 0 && hw.disc.Path.Length == 0)
            {
                ErrorMessageString = "No Dreamcast disc is inserted.";
                return -1;
            }
            if (mode == 1 && !File.Exists(file))
            {
                ErrorMessageString = "Unable to open Dreamcast executable: " + file;
                return -1;
            }

            fastBootEnabled = true;
            fastBootMode = mode;
            pendingState = string.Empty;
            gameFile = mode == 1 ? file : hw.disc.Path;
            SidePanel.SetActiveGameFileName(gameFile);

            int prepared = PrepareLaunch(true);
            if (prepared != 0)
            {
                Stop();
                return prepared;
            }

            int result = ReplacementBios ? SH4Processor.FastBootReturn : RunFastBoot();
            if (result == SH4Processor.FastBootReturn)
            {
                result = ExecBootFile(gameFile, mode);
                if (result == 0) result = RunEmulator();
            }
            running = false;
            if (result < 0) Stop();

            return result;
        }

        // The boot ROM, unpaced, up to its first system call. Anything but FastBootReturn is the
        // session's own end (stopped, paused, restarted, or an error).
        private int RunFastBoot()
        {
            sh4.runState->FastBoot = true;
            return RunEmulator();
        }

        // The disc's IP.BIN and boot file, or the executable, in place of the boot ROM's own loading.
        private int ExecBootFile(string file, int mode)
        {
            if (ReplacementBios) HLE.NoBios.BIOS.Start(hw);
            else ConsoleOutput.PrintLine(ConsoleColor.Magenta, "Boot ROM system call caught for fast boot");
            uint entry = BootLoader.IP.Entry;
            int loaded = mode == 0 ? BootLoader.IP.Load(hw.disc, out string error) : BootLoader.IP.LoadExecutable(file, out entry, out error);
            if (loaded < 0)
            {
                ErrorMessageString = "Dreamcast fast boot: " + error;
                return loaded;
            }
            sh4.ExecBoot(entry);
            ConsoleOutput.PrintLine(ConsoleColor.Green, $"[BOOT] {Path.GetFileName(file)} Entry=0x{entry:X8}");
            return 0;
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
                if (fastBootEnabled) return FastStart(gameFile, fastBootMode);
                if (hw.disc.Path.Length != 0)
                {
                    gameFile = hw.disc.Path;
                    SidePanel.SetActiveGameFileName(gameFile);
                }
                return Start();
            }
            finally
            {
                // A failed launch can return before its command loop consumes this.
                if (CrossThreadCMD.GameCMD == (int)CrossThreadCMD.CMD.Restarted)
                    CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
            }
        }

        //============================================================================================================================================================== Run Emulator
        private int RunEmulator()
        {
            ApplyPatches();
            long rateTime = Stopwatch.GetTimestamp();
            ulong frames = hw.pvr.Frames, flips = hw.pvr.Flips;
            bool measuring = false;
            sh4.Setx86Limit(CpuSliceCycles * 8);
            // The sound CPU gets about 29 clocks a slice: a block stays near one.
            arm7.Setx86Limit(CpuSliceCycles / 8);
            long throttleTarget = 0;
            long second = Turbo.SecondTicks;
            long throttleRemainder = 0;
            ulong throttleVblanks = 0;
            ulong throttleField = 0;
            ulong ratedVblanks = hw.pvr.Frames;

            while (true)
            {
                if (EmulationThread.Waiting) EmulationThread.Serve();
                if (Debugger.Debugger.RequestsPending) Debugger.Debugger.ApplyBreakpointRequests();
                if (settingsPending)
                    LoadSettings();

                CrossThreadCMD.CMD command = (CrossThreadCMD.CMD)CrossThreadCMD.GameCMD;
                if (command != CrossThreadCMD.CMD.None)
                {
                    string message = CrossThreadCMD.GameMSG;
                    CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                    switch (command)
                    {
                        case CrossThreadCMD.CMD.Pause:
                            return Pause();
                        case CrossThreadCMD.CMD.Stop:
                        {
                            int saved = Stop();
                            CrossThreadCMD.SendUI("stop");
                            return saved;
                        }
                        case CrossThreadCMD.CMD.Restart:
                            GameConsole.Audio.Restarting();
                            return Restart();
                        case CrossThreadCMD.CMD.Restarted:
                            Debugger.Debugger.ReapplyBreakpoints();
                            Debugger.MemoryWatches.Rebind(this);
                            break;
                        case CrossThreadCMD.CMD.Exit:
                            return Stop();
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
                                ConsoleOutput.PrintLine(ConsoleColor.Green, "Dreamcast state saved: " + message);
                            }
                            else
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "Dreamcast state save failed: " + message + " " + ErrorMessageString);
                            }
                            // Pacing restarts from here: the VBlank count may be another one.
                            throttleTarget = 0;
                            rateTime = Stopwatch.GetTimestamp();
                            frames = hw.pvr.Frames;
                            flips = hw.pvr.Flips;
                            measuring = false;
                            break;
                        case CrossThreadCMD.CMD.MemoryDump:
                            if (string.IsNullOrWhiteSpace(message))
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "Dreamcast memory dump path is empty.");
                                break;
                            }
                            try
                            {
                                string basePath = Path.ChangeExtension(message, null);
                                SH4Processor.DumpMemory(basePath + "_sh4");
                                ARM7Processor.DumpMemory(basePath + "_arm7");
                            }
                            catch (IOException ex)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "Dreamcast memory dump failed: " + ex.Message);
                            }
                            catch (UnauthorizedAccessException ex)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "Dreamcast memory dump access denied: " + ex.Message);
                            }
                            break;
                        case CrossThreadCMD.CMD.LoadState:
                            if (!CrossThreadCMD.TransferState(this, message, false)) return -2;
                            sh4.runState->FastBoot = false;
                            GameConsole.Audio.Clear();
                            // Pacing restarts from here: the VBlank count may be another one.
                            throttleTarget = 0;
                            rateTime = Stopwatch.GetTimestamp();
                            frames = hw.pvr.Frames;
                            flips = hw.pvr.Flips;
                            measuring = false;
                            break;
                    }
                }
                //---------------------------------------------------------------------------------------------------------------- SH4 Runner
                bool metrics = SystemMetrics.Enabled;
                if (metrics && !measuring)
                {
                    SystemMetrics.Reset(hw, renderer!);
                    rateTime = Stopwatch.GetTimestamp();
                    frames = hw.pvr.Frames;
                    flips = hw.pvr.Flips;
                }
                measuring = metrics;
                long phase = metrics ? Stopwatch.GetTimestamp() : 0;
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply(this);
                Debugger.MemoryWatches.ClearHit();
                ulong sliceStart = sh4.runState->Cycle;
                // The instruction a memory watch stopped runs once past its watches first.
                long cycles = Debugger.MemoryWatches.Stopped ? Debugger.MemoryWatches.StepPastStop(sh4) : 0;
                if (cycles >= 0) cycles = sh4Compiled ? sh4.RunX86Chain(CpuSliceCycles) : sh4.RunX(CpuSliceCycles);
                // A memory watch's CDP options (condition, log, hits) may let it run on: the slice
                // ends at that instruction, which runs first in the next.
                if (cycles == SH4Processor.BreakPointOperation && Grpc.WatchPasses())
                {
                    cycles = (long)(sh4.runState->Cycle - sliceStart);
                    Debugger.MemoryWatches.ClearHit();
                }
                if (cycles < 0)
                {
                    switch (cycles)
                    {
                        case SH4Processor.FastBootReturn:
                            return SH4Processor.FastBootReturn;
                        case SH4Processor.BreakPointOperation:
                            // The machine holds before that opcode.
                            return Pause();
                        default:
                            ErrorMessageString = sh4.GetExceptionDetails((int)cycles, hw.Error);
                            return (int)cycles;
                    }
                }
                if (metrics)
                    phase = SystemMetrics.Mark(ref SystemMetrics.Sh4, cycles, phase);

                //---------------------------------------------------------------------------------------------------------------- ARM7 Runner
                long armCycles = hw.aica.ArmCycles(cycles);
                if (armCycles > 0)
                {
                    long armRan = arm7Compiled && !Debugger.MemoryWatches.WaveActive ? arm7.RunX86Chain(armCycles) : arm7.RunX(armCycles);
                    if (armRan == ARM7Processor.BreakPointOperation)
                    {
                        hw.aica.ArmRan(armCycles, 0);
                        if (!Grpc.WatchPasses()) return Pause();
                        Debugger.MemoryWatches.ClearHit();
                        armRan = 0;
                    }
                    if (armRan < 0)
                    {
                        ErrorMessageString = arm7.GetExceptionDetails((int)armRan);
                        return (int)armRan;
                    }
                    hw.aica.ArmRan(armCycles, armRan);
                }
                else
                    hw.aica.ArmRan(armCycles, 0);
                if (metrics)
                    phase = SystemMetrics.Mark(ref SystemMetrics.Arm7, armCycles, phase);

                hw.aica.Advance(cycles);
                if (metrics)
                    phase = SystemMetrics.Mark(ref SystemMetrics.Aica, -1, phase);

                //---------------------------------------------------------------------------------------------------------------- Hardware Runner
                int result = hw.SystemAdvance(cycles);
                if (metrics)
                    SystemMetrics.Mark(ref SystemMetrics.Hw, -1, phase);
                if (result < 0)
                {
                    ErrorMessageString = sh4.GetExceptionDetails(result, hw.Error);
                    return result;
                }
                // A program reset the console: the replacement BIOS starts it again.
                if (hw.Restarted)
                {
                    hw.Restarted = false;
                    if (ReplacementBios && (result = ExecBootFile(gameFile, fastBootMode)) < 0) return result;
                }
                if (renderer!.Result < 0)
                {
                    ErrorMessageString = renderer.ErrorContext;
                    return renderer.Result;
                }
                // A bus master's or the sound CPU's access hit a memory watch during the slice.
                if (Debugger.MemoryWatches.TakeDeviceStop()) return Pause();
                //---------------------------------------------------------------------------------------------------------------- FPS Limiter
                ulong vblanks = hw.pvr.Frames;
                if (!limitFPS || second == 0 || Turbo.SecondTicks != second || sh4.runState->FastBoot)
                {
                    second = Turbo.SecondTicks;
                    throttleTarget = 0;
                    throttleRemainder = 0;
                    throttleVblanks = 0;
                    throttleField = 0;
                }
                else if (throttleTarget == 0 || vblanks != throttleVblanks)
                {
                    ulong field = hw.pvr.FieldClocks;

                    if (throttleTarget == 0 || field != throttleField || vblanks < throttleVblanks || vblanks - throttleVblanks > 60)
                    {
                        throttleTarget = Stopwatch.GetTimestamp();
                        throttleVblanks = vblanks;
                        throttleField = field;
                        throttleRemainder = 0;
                    }
                    else
                    {
                        ulong fields = vblanks - throttleVblanks;
                        throttleVblanks = vblanks;

                        long scaled = (long)(fields * field) * second + throttleRemainder;
                        throttleTarget += scaled / SH4ClockRate;
                        throttleRemainder = scaled % SH4ClockRate;

                        long late = Stopwatch.GetTimestamp() - throttleTarget;
                        if (late > (long)(2 * field) * Stopwatch.Frequency / SH4ClockRate)
                        {
                            throttleTarget += late;
                            throttleRemainder = 0;
                        }
                        else if (late < 0)
                        {
                            long waitTarget = throttleTarget - Stopwatch.Frequency / 4000;
                            while (limitFPS && Turbo.Holds(waitTarget, second))
                                Thread.SpinWait(16);
                        }
                    }
                }

                // The host clock is read for the rates once per completed guest field.
                if (vblanks == ratedVblanks) continue;
                ratedVblanks = vblanks;
                CheatEngine.ExecEngine();
                long now = Stopwatch.GetTimestamp();
                if (now - rateTime >= Stopwatch.Frequency)
                {
                    double seconds = (now - rateTime) / (double)Stopwatch.Frequency;
                    double fps = (hw.pvr.Flips - flips) / seconds;
                    double vbs = (hw.pvr.Frames - frames) / seconds;
                    double sh4Speed = sh4Meter.Take(hw.sh4.runState->Count, seconds), armSpeed = armMeter.Take(hw.arm7.runState->Count, seconds);
                    if (MetricsOverlay.WantsProcessorSpeeds)
                        MetricsOverlay.SetProcessorSpeeds(("SH4", sh4Speed, "MIPS"), ("ARM7", armSpeed, "MIPS"));
                    gs.SetCaptionRates($"{fps:0.0} FPS | {vbs:0.0} VBS");
                    RateFps = fps; RateVbs = vbs;
                    if (metrics)
                        gs.SetMetrics(SystemMetrics.Build(seconds, limitFPS, hw, renderer));
                    rateTime = now;
                    frames = hw.pvr.Frames;
                    flips = hw.pvr.Flips;
                }
            }
        }

        // A save or load, while running (the command above) or paused (the host's command).
        bool IConsoleBackend.TransferState(string path, bool save) =>
            save ? SaveStates.SaveState.Save(path, this, gameFile) : LoadState(path);

        private bool LoadState(string path)
        {
            if (!SaveStates.SaveState.Load(path, this, gameFile))
            {
                ErrorMessageString = "Dreamcast state load failed: " + path + " " + ErrorMessageString;
                ConsoleOutput.PrintLine(ConsoleColor.Red, ErrorMessageString);
                return false;
            }
            Debugger.Debugger.ReapplyBreakpoints();
            Debugger.MemoryWatches.Rebind(this);
            ConsoleOutput.PrintLine(ConsoleColor.Green, "Dreamcast state loaded: " + path);
            return true;
        }

        // Guest and device state stay as they are for resuming; the window and host input are released.
        private int Pause()
        {
            paused = true;
            renderer!.Pause();
            gs.LinkInput(null, null, null, null);
            gs.LinkResize(null);
            hw.maple.keyboard.InputLost();
            hw.aica.AudioOutput = null;
            GameConsole.Audio.Clear();
            GameConsole.Audio.Stop();
            return SaveDevices();
        }

        //============================================================================================================================================================== Stop / Tear down
        private int Stop()
        {
            if (!initialized) return 0;
            running = paused = false;
            renderer?.Stop();
            hw.maple.keyboard.InputLost();
            hw.aica.AudioOutput = null;
            GameConsole.Audio.Clear();
            GameConsole.Audio.Stop();
            int result = SaveDevices();
            SetMetricsVisible(false);
            gs.HideDebugger();
            gs.SetMetrics(string.Empty);
            gs.HideDebugger();
            gs.ClearConsoleCallbacks();
            gs.SetCaptionPlaying(string.Empty);
            gs.SetCaptionRates(string.Empty);
            return result;
        }

        public void TearDown()
        {
            if (!initialized)
                return;
            if (running || paused) Stop();
            renderer?.Dispose();
            renderer = null;
            hw.disc.Dispose();
            arm7.Dispose();
            sh4.Dispose();
            Settings.ConsoleSettingsUpdated -= OnConsoleSettingsUpdated;
            // Statics that would keep the whole machine in memory until the next one replaces them.
            SH4.SH4.instance = null!;
            ARM7.ARM7.instance = null!;
            ARM7.Recompiler.JITx86_ARM7._arm7 = null!;
            HWController.Bsc.instance = null!;
            HWController.Ccn.instance = null!;
            HWController.Cpg.instance = null!;
            HWController.Dmac.instance = null!;
            HWController.Intc.instance = null!;
            HWController.Rtc.instance = null!;
            HWController.Serial.instance = null!;
            HWController.SH4Timers.instance = null!;
            HWController.Ubc.instance = null!;
            HWController.HWController.instance = null!;
            instance = null!;
            initialized = false;
        }
    }

    //============================================================================================================================================================== Console Registration
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.Dreamcast, () => new Program(graphics, osMode), MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.Dreamcast, PX86.Menus.ConsoleSettings.SEGADreamcast.Console, "Console-09.png",
                new PX86.Menus.ConsoleSettings.SEGADreamcast(), [
                    new ConsoleMenuAction("Insert Disc", "insert_game", 1),
                    new ConsoleMenuAction("Swap Disc", "swap_game", 1),
                    new ConsoleMenuAction("Play (Fast Boot)", "fast_boot", 1),
                    new ConsoleMenuAction("Boot ELF", "boot_file", 2),
                    new ConsoleMenuAction("Play (Full Boot)", "full_boot", 1) { Available = () => PX86.Menus.ConsoleSettings.SEGADreamcast.FullBoot },
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Quick Play", "quick_play", 1),
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Boot BIOS", "boot_bios") { Available = () => PX86.Menus.ConsoleSettings.SEGADreamcast.FullBoot },
                    new ConsoleMenuAction("Launch File", "launch_file", filePatterns: "*.elf;*.bin")
                ], "Console-DVD.png");
        }
    }
}
