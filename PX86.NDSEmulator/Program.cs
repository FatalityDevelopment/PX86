using PX86.Grpc;
using System.IO;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Runtime.InteropServices;
using PX86.NDSEmulator.HWController;
using PX86.NDSEmulator.Memory;
using Hardware = PX86.NDSEmulator.HWController.HWController;
using ARM9Processor = PX86.NDSEmulator.ARM9.ARM9;
using ARM7Processor = PX86.NDSEmulator.ARM7.ARM7;
using PX86.Menus.ConsoleSettings;

namespace PX86.NDSEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend
    {
        public GrpcAdapter Grpc { get; }

        public static Program? instance;

        private const string ConsoleName = NintendoDS.Console;
        private readonly GraphicsSystem gs;
        public ARM9Processor arm9 = null!;
        public ARM7Processor arm7 = null!;
        private const int CpuSliceCycles = 128;
        private const long ARM9Clock = 67027964;
        private volatile bool limit = true;
        internal volatile bool paused;
        internal volatile bool running;
        public bool LiveControlsPaused => paused;
        internal Hardware hw = null!;
        private PPUVulkan renderer = null!;
        public bool VideoLost => renderer?.Result < 0;
        internal string loadedGameFile = string.Empty;
        internal double RateFps, RateVbs;
        private string pendingState = string.Empty;
        private string gameTitle = string.Empty;
        private enum BootMode { Full, Fast, BIOS }
        private BootMode bootMode;

        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;
        public string ErrorMessageString = string.Empty;

        public Program(GraphicsSystem graphics)
        {
            instance = this;
            gs = graphics;
            Grpc = new Debugger.Grpc(this);
        }

        public string ReadError() => ErrorMessageString;

        public void SetFpsLimit(bool enabled) => limit = enabled;

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.NDS, ConsoleName, loadedGameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limit = fpsLimit;
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            if (renderer != null) ApplyRendererSettings();
        }

        private void ApplyRendererSettings()
        {
            renderer.SetOrientation(Settings.GetString("screen_orientation", ConsoleName));
            renderer.SetRenderSize(Settings.GetString("render_size", ConsoleName));
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", ConsoleName));
            renderer.SetOutputSize(Settings.GetString("output_size", ConsoleName));
        }

        public void Init()
        {
            if (arm9 != null)
            {
                InitRenderer();
                return;
            }
            ErrorMessageString = string.Empty;

            string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName);
            try
            {
                Directory.CreateDirectory(Path.Combine(directory, "BIOS"));
                Directory.CreateDirectory(Path.Combine(directory, "SaveStates"));
                Directory.CreateDirectory(Path.Combine(directory, "RomData"));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                ErrorMessageString = "Nintendo DS directory initialization failed: " + ex.Message;
                return;
            }

            new Span<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM).Clear();
            new Span<byte>(RAM.SharedWRAM, RAM.SIZE_SHARED_WRAM).Clear();
            new Span<byte>(RAM.ARM7_WRAM, RAM.SIZE_ARM7_WRAM).Clear();
            new Span<byte>(RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS).Clear();
            new Span<byte>(RAM.ARM7_HW_REGS, RAM.SIZE_ARM7_HW_REGS).Clear();
            arm9 = new ARM9Processor();
            arm7 = new ARM7Processor();
            arm9.Init();
            arm7.Init();
            hw = new Hardware(arm9, arm7);

            SidePanel = new SidePanel("Nintendo DS Panel", "NDS");
            SetupSidePanel();
            limit = Settings.GetString("fps_limiter_enabled", ConsoleName) != "0";
            InitRenderer();
        }

        // Once per process; a launch only comes back here after the renderer failed.
        private int InitRenderer()
        {
            if (renderer != null) return 0;
            ErrorMessageString = string.Empty;
            renderer = new PPUVulkan(gs, hw.ppu);
            ApplyRendererSettings();
            int result = ShaderBuild.Of("NDS", 3, renderer.Init);
            if (result < 0)
            {
                ErrorMessageString = "Nintendo DS Vulkan initialization: " + renderer.ErrorContext;
                renderer.Dispose();
                renderer = null!;
            }
            return result;
        }

        private void SetupSidePanel()
        {
            SidePanel.AddStateButton("Playback", [
                new SidePanel.ButtonState("Resources/SidePanel/Play.png", "Play / Resume", () => CrossThreadCMD.SendUI("resume")),
                new SidePanel.ButtonState("Resources/SidePanel/Pause.png", "Pause", () => CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause))
            ], 0, 0, SidePanel.Alignment.Top);
            SidePanel.AddButton("Stop", "Resources/SidePanel/Stop.png", "Stop", 1, SidePanel.Alignment.Top,
                () =>
                {
                    if (paused)
                    {
                        Stop();
                        CrossThreadCMD.SendUI("stop");
                    }
                    else
                        CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
                });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, SidePanel.Alignment.Top,
                () =>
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
            ], 0, 1, SidePanel.Alignment.Bottom);
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.SetSaveStateConsole(ConsoleName);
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
            if (arm9 == null || arm7 == null || hw == null)
            {
                ErrorMessageString = "Nintendo DS hardware is not initialized.";
                return false;
            }
            if (hw.cartridge.backup.Flush() < 0)
            {
                ErrorMessageString = hw.cartridge.backup.Error;
                return false;
            }
            if (!string.Equals(Path.GetExtension(romFile), ".nds", StringComparison.OrdinalIgnoreCase))
            {
                ErrorMessageString = "Nintendo DS requires an .nds ROM.";
                return false;
            }
            try
            {
                string path = Path.GetFullPath(romFile);
                using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                if (hw.cartridge.LoadROM(stream) < 0)
                {
                    ErrorMessageString = "Invalid Nintendo DS cartridge size.";
                    return false;
                }
                loadedGameFile = path;
                pendingState = string.Empty;
                paused = false;
                bootMode = BootMode.Full;
                gameTitle = string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE)
                    ? Path.GetFileNameWithoutExtension(romFile) : CrossThreadCMD.UI_GAME_TITLE;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                ErrorMessageString = "Nintendo DS ROM could not be opened: " + ex.Message;
                return false;
            }
            ErrorMessageString = string.Empty;
            return true;
        }

        public bool LoadFile(string exeFile) => LoadGame(exeFile);

        public int FastStart(string file, int mode)
        {
            if (mode != 0)
            {
                ErrorMessageString = "Nintendo DS unsupported boot mode: " + mode;
                return -2;
            }
            if (!LoadGame(file)) return -2;
            bootMode = BootMode.Fast;
            return Start();
        }

        public bool EjectGame()
        {
            if (hw == null)
            {
                ErrorMessageString = "Nintendo DS hardware is not initialized.";
                return false;
            }
            if (hw.cartridge.backup.Detach() < 0)
            {
                ErrorMessageString = hw.cartridge.backup.Error;
                return false;
            }
            hw.cartridge.ROMSize = 0;
            loadedGameFile = pendingState = string.Empty;
            gameTitle = "BIOS";
            bootMode = BootMode.BIOS;
            paused = false;
            ErrorMessageString = string.Empty;
            return true;
        }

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
            ErrorMessageString = "Nintendo DS save-state slot not found: " + slot;
            return false;
        }

        public int Restart()
        {
            Stop();
            return Start();
        }

        public int Start()
        {
            // Restart leaves the current session before entering another one.
            // Never retain nested Start/RunEmulator frames across restarts.
            int result;
            do { result = StartSession(); }
            while (result == (int)CrossThreadCMD.CMD.Restart);
            return result;
        }

        // The settings' file for bios9, bios7 or firmware.
        internal static string BIOSFile(string name)
        {
            string? file = Settings.GetString(name + "_file", ConsoleName);
            if (string.IsNullOrWhiteSpace(file)) file = Path.Combine("Devices", "Consoles", ConsoleName, "BIOS", name + ".bin");
            return Path.GetFullPath(file, AppContext.BaseDirectory);
        }

        // The user's BIOS and firmware files, or the replacements for them.
        private bool LoadBIOS()
        {
            if (!PX86.Menus.ConsoleSettings.NintendoDS.UseBIOS)
            {
                if (bootMode == BootMode.BIOS)
                {
                    ErrorMessageString = "The Nintendo DS menu is part of the console's firmware. Turn on Use BIOS in the Nintendo DS settings and select the BIOS and firmware files.";
                    return false;
                }
                // The replacement has no boot program: the game starts directly.
                if (bootMode == BootMode.Full && pendingState.Length == 0) bootMode = BootMode.Fast;
                HLE.NoBios.BIOS.ARM9Image.CopyTo(new Span<byte>(RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS));
                HLE.NoBios.BIOS.ARM7Image.CopyTo(new Span<byte>(RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS));
                hw.firmware.Load(new MemoryStream(HLE.NoBios.FirmwareImage.Create()));
                return true;
            }
            try
            {
                using FileStream bios9Stream = new(BIOSFile("bios9"), FileMode.Open, FileAccess.Read, FileShare.Read);
                using FileStream bios7Stream = new(BIOSFile("bios7"), FileMode.Open, FileAccess.Read, FileShare.Read);
                using FileStream firmwareStream = new(BIOSFile("firmware"), FileMode.Open, FileAccess.Read, FileShare.Read);
                if (bios9Stream.Length != RAM.SIZE_ARM9_BIOS || bios7Stream.Length != RAM.SIZE_ARM7_BIOS)
                {
                    ErrorMessageString = "Nintendo DS requires a 4 KiB ARM9 BIOS and a 16 KiB ARM7 BIOS.";
                    return false;
                }
                if (firmwareStream.Length != 0x40000 && firmwareStream.Length != 0x80000)
                {
                    ErrorMessageString = "Nintendo DS requires 256 or 512 KiB DS/DS Lite firmware.";
                    return false;
                }
                bios9Stream.ReadExactly(new Span<byte>(RAM.ARM9_BIOS, RAM.SIZE_ARM9_BIOS));
                bios7Stream.ReadExactly(new Span<byte>(RAM.ARM7_BIOS, RAM.SIZE_ARM7_BIOS));
                hw.firmware.Load(firmwareStream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            {
                ErrorMessageString = "Nintendo DS BIOS/firmware load failed: " + ex.Message;
                return false;
            }
            return true;
        }

        private int StartSession()
        {
            if (arm9 == null || arm7 == null || hw == null)
            {
                ErrorMessageString = "Nintendo DS hardware is not initialized.";
                return -2;
            }
            if (bootMode != BootMode.BIOS && (loadedGameFile.Length == 0 || hw.cartridge.ROMSize < 0x200))
            {
                ErrorMessageString = "Load a Nintendo DS ROM before starting.";
                return -2;
            }
            ErrorMessageString = string.Empty;
            bool coldStart = !paused && pendingState.Length == 0;

            if (!paused)
            {
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                if (!LoadBIOS()) return -2;

                if (bootMode != BootMode.BIOS)
                {
                    string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(Path.GetFileName(loadedGameFile))));
                    string backupPath = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, "RomData", hash + ".bin");
                    // A save the debugger put in for this run, by its own path and hardware.
                    string backupType = Settings.GetString("backup_type", ConsoleName) ?? Backup.Automatic;
                    hw.cartridge.backup.UseFile(Settings.GetString("backup_path", ConsoleName), backupType,
                        Settings.GetString("backup_read_only", ConsoleName) == "1");
                    // Quick Play restores the recorded hardware, even if the ROM's
                    // backup declaration is ambiguous or the manual setting changed.
                    int backupResult = pendingState.Length != 0
                        ? hw.cartridge.backup.PrepareStateLoad(backupPath)
                        : hw.cartridge.LoadBackup(backupPath, backupType);
                    if (backupResult < 0)
                    {
                        ErrorMessageString = hw.cartridge.backup.Error;
                        return -2;
                    }
                }

                new Span<byte>(RAM.VRAM, RAM.SIZE_VRAM).Clear();
                new Span<byte>(RAM.Palette, RAM.SIZE_PALETTE).Clear();
                new Span<byte>(RAM.OAM, RAM.SIZE_OAM).Clear();
                new Span<byte>(RAM.MainRAM, RAM.SIZE_MAIN_RAM).Clear();
                new Span<byte>(RAM.SharedWRAM, RAM.SIZE_SHARED_WRAM).Clear();
                new Span<byte>(RAM.ARM7_WRAM, RAM.SIZE_ARM7_WRAM).Clear();
                new Span<byte>(RAM.ITCM, RAM.SIZE_ITCM).Clear();
                new Span<byte>(RAM.DTCM, RAM.SIZE_DTCM).Clear();
                new Span<byte>(RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS).Clear();
                new Span<byte>(RAM.ARM7_HW_REGS, RAM.SIZE_ARM7_HW_REGS).Clear();
                // Active-low idle input state.
                byte* r9 = RAM.ARM9_HW_REGS, r7 = RAM.ARM7_HW_REGS;
                *(ushort*)(r9 + 0x130) = *(ushort*)(r7 + 0x130) = 0x03FF;
                *(ushort*)(r7 + 0x136) = 0x007F;
                arm9.Reset();
                arm7.Reset();
                hw.Reset();
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind(this);
                limit = Settings.GetString("fps_limiter_enabled", ConsoleName) != "0";
                if (renderer != null) renderer.Reset(coldStart);
                if (pendingState.Length != 0)
                {
                    string path = pendingState;
                    pendingState = string.Empty;
                    if (!SaveStates.SaveState.Load(path, hw))
                    {
                        ErrorMessageString = "Nintendo DS save-state load failed: " + path;
                        ConsoleOutput.PrintLine(ConsoleColor.Red, ErrorMessageString);
                        return -2;
                    }
                    ConsoleOutput.PrintLine(ConsoleColor.Green, "NDS state loaded: " + path);
                }
                else if (bootMode == BootMode.Fast)
                {
                    int bootResult = hw.BootCartridge();
                    if (bootResult < 0)
                    {
                        ErrorMessageString = hw.LastError;
                        return bootResult;
                    }
                }
            }

            // Only recreate a failed renderer. Normal launches retain it.
            if (renderer != null && renderer.Result < 0)
            {
                renderer.Dispose();
                renderer = null!;
            }
            if (renderer == null)
            {
                int graphicsResult = InitRenderer();
                if (graphicsResult < 0) return graphicsResult;
                renderer.Reset(coldStart);
            }
            ApplyLiveSettings(limit);
            if (renderer.Activate() < 0)
            {
                ErrorMessageString = "Nintendo DS Vulkan presentation: " + renderer.ErrorContext;
                Stop();
                return -2;
            }
            if (GameConsole.Audio.Init(32728) < 0)
            {
                ErrorMessageString = "Nintendo DS audio initialization failed.";
                Stop();
                return -2;
            }
            GameConsole.Audio.Clear();
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            gs.LinkResize(renderer.Resize);
            gs.LinkInput(hw.controller.keyboard.KeyDown, hw.controller.keyboard.KeyUp, InputLost, MouseInput);
            PPUVulkan cursorRenderer = renderer;
            gs.LinkGameCursor((x, y) => running && cursorRenderer.MapPointer(x, y, out _, out _), stylus: true,
                gameArea: (x, y) => running && cursorRenderer.IsOverScreens(x, y));
            paused = false;
            running = true;
            gs.SetCaptionRates(string.Empty);
            gs.SetCaptionPlaying("[NDS] " + gameTitle);
            SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            int result = RunEmulator();
            running = false;
            gs.LinkGameCursor(null);
            if (result < 0 || result == (int)CrossThreadCMD.CMD.Restart)
            {
                Stop();
                if (renderer.Result < 0 || hw.cartridge.backup.Dirty) return -2;
            }
            return result;
        }

        private int PauseEmulator()
        {
            if (hw.cartridge.backup.Flush() < 0)
            {
                ErrorMessageString = hw.cartridge.backup.Error;
                return -2;
            }
            hw.spi.touchscreen.Release();
            renderer.Stop();
            if (renderer.Result < 0)
            {
                ErrorMessageString = "Nintendo DS Vulkan: " + renderer.ErrorContext;
                return -2;
            }
            paused = true;
            GameConsole.Audio.Clear();
            return 0;
        }

        // A save or load, while running (the commands below) or paused (the host's command).
        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveStates.SaveState.Save(path, hw);
            renderer.Reset();
            if (!SaveStates.SaveState.Load(path, hw)) return false;
            Debugger.Debugger.ReapplyBreakpoints();
            Debugger.MemoryWatches.Rebind(this);
            GameConsole.Audio.Clear();
            return true;
        }

        private int RunEmulator()
        {
            ApplyPatches();
            long origin = Stopwatch.GetTimestamp();
            long scheduledCycles = 0;
            long nextLimiterCheck = ARM9Clock / 200;
            bool previousLimit = limit;
            long second = Turbo.SecondTicks;
            long rateTimestamp = origin;
            ulong rateVBlanks = hw.ppu.Frames, rateFrames = renderer.PresentedFrames;
            long rateARM9 = arm9.runState->Count, rateARM7 = arm7.runState->Count;
            long ticks9 = 0, ticks7 = 0, ticksHW = 0;
            long rateCaptureLines = renderer.CaptureLines, rateCaptureDispatches = renderer.CaptureDispatches;
            long rateCaptureWait = renderer.CaptureWaitTicks, rateCaptureUpload = renderer.CaptureUploadBytes;
            long ratePresentTicks = Interlocked.Read(ref renderer.PresentationTicks);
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
                        return hw.cartridge.backup.Dirty || renderer.Result < 0 ? -2 : 0;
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
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "NDS state saved: " + path);
                        }
                        else
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "NDS state save failed: " + path);
                        }
                        origin = rateTimestamp = Stopwatch.GetTimestamp();
                        scheduledCycles = 0;
                        nextLimiterCheck = ARM9Clock / 200;
                        rateVBlanks = hw.ppu.Frames; rateFrames = renderer.PresentedFrames;
                        rateARM9 = arm9.runState->Count; rateARM7 = arm7.runState->Count;
                        ticks9 = ticks7 = ticksHW = 0;
                        rateCaptureLines = renderer.CaptureLines; rateCaptureDispatches = renderer.CaptureDispatches;
                        rateCaptureWait = renderer.CaptureWaitTicks; rateCaptureUpload = renderer.CaptureUploadBytes;
                        ratePresentTicks = Interlocked.Read(ref renderer.PresentationTicks);
                        continue;
                    }
                    case CrossThreadCMD.CMD.LoadState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, path, false))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "NDS state loaded: " + path);
                        }
                        else ConsoleOutput.PrintLine(ConsoleColor.Red, "NDS state load failed: " + path);
                        origin = rateTimestamp = Stopwatch.GetTimestamp();
                        scheduledCycles = 0;
                        nextLimiterCheck = ARM9Clock / 200;
                        rateVBlanks = hw.ppu.Frames; rateFrames = renderer.PresentedFrames;
                        rateARM9 = arm9.runState->Count; rateARM7 = arm7.runState->Count;
                        ticks9 = ticks7 = ticksHW = 0;
                        rateCaptureLines = renderer.CaptureLines; rateCaptureDispatches = renderer.CaptureDispatches;
                        rateCaptureWait = renderer.CaptureWaitTicks; rateCaptureUpload = renderer.CaptureUploadBytes;
                        ratePresentTicks = Interlocked.Read(ref renderer.PresentationTicks);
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
                    ErrorMessageString = "Nintendo DS Vulkan: " + renderer.ErrorContext;
                    return -2;
                }
                bool measure = SystemMetrics.Enabled;
                long stamp = measure ? Stopwatch.GetTimestamp() : 0;
                arm9.tlb.LastAccessWidth = 0;
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply(this);
                Debugger.MemoryWatches.ClearHit();
                // The instruction a memory watch stopped runs once past its watches first.
                long result = Debugger.MemoryWatches.StoppedCpu >= 0 ? Debugger.MemoryWatches.StepPastStop(this) : 0;
                long started = arm9.runState->Count;
                if (result >= 0) result = arm9.RunX(CpuSliceCycles);
                // A memory watch's CDP options (condition, log, hits) may let the CPU run on: past
                // that instruction, for the rest of the slice.
                while (result == ARM9Processor.BreakPointOperation && Grpc.WatchPasses())
                {
                    result = Debugger.MemoryWatches.StepPastStop(this, one: true);
                    long left = CpuSliceCycles - (arm9.runState->Count - started);
                    if (result >= 0 && left > 0) result = arm9.RunX(left);
                }
                if (result == ARM9Processor.BreakPointOperation) return PauseEmulator();
                if (result < 0)
                {
                    ErrorMessageString = arm9.LastError;
                    if (arm9.tlb.LastAccessWidth != 0)
                        ErrorMessageString += $"; memory {(arm9.tlb.LastAccessWrite ? "write" : "read")} {arm9.tlb.LastAccessWidth} at {arm9.tlb.LastAccessAddress:X8} (type={arm9.tlb.LastAccessType})";
                    if (arm9.tlb.LastAccessWidth != 0 && (arm9.tlb.LastAccessAddress is >= 0x040001A0 and <= 0x040001BB or 0x04100010))
                        ErrorMessageString += "; " + hw.cartridge.ErrorContext;
                    if (arm9.tlb.LastAccessWidth != 0 && arm9.tlb.LastAccessAddress is >= 0x04000400 and <= 0x040005C8)
                        ErrorMessageString += "; " + hw.ppu.geometry.ErrorContext;
                    ErrorMessageString += $"; CPSR={(*arm9.CPSR):X8} R12={arm9.GPr[12].u32:X8} SP={arm9.GPr[13].u32:X8} LR={arm9.GPr[14].u32:X8}";
                    ErrorMessageString += $"; ARM9={arm9.Position:X8} ARM7={arm7.Position:X8} POWCNT1={*(ushort*)(RAM.ARM9_HW_REGS + 0x304):X4} DISPCNT_A={*(uint*)RAM.ARM9_HW_REGS:X8} DISPCNT_B={*(uint*)(RAM.ARM9_HW_REGS + 0x1000):X8} VCOUNT={*(ushort*)(RAM.ARM9_HW_REGS + 6)} VBlanks={hw.ppu.Frames}";
                    return (int)result;
                }
                if (measure) { long t = Stopwatch.GetTimestamp(); ticks9 += t - stamp; stamp = t; }
                arm7.tlb.LastAccessWidth = 0;
                started = arm7.runState->Count;
                result = arm7.RunX(CpuSliceCycles / 2);
                while (result == ARM7Processor.BreakPointOperation && Grpc.WatchPasses())
                {
                    result = Debugger.MemoryWatches.StepPastStop(this, one: true);
                    long left = CpuSliceCycles / 2 - (arm7.runState->Count - started);
                    if (result >= 0 && left > 0) result = arm7.RunX(left);
                }
                if (result == ARM7Processor.BreakPointOperation) return PauseEmulator();
                if (result < 0)
                {
                    ErrorMessageString = arm7.LastError;
                    if (arm7.tlb.LastAccessWidth != 0)
                        ErrorMessageString += $"; memory {(arm7.tlb.LastAccessWrite ? "write" : "read")} {arm7.tlb.LastAccessWidth} at {arm7.tlb.LastAccessAddress:X8} (type={arm7.tlb.LastAccessType})";
                    if (arm7.tlb.LastAccessWidth != 0 && (arm7.tlb.LastAccessAddress is >= 0x040001A0 and <= 0x040001BB or 0x04100010))
                        ErrorMessageString += "; " + hw.cartridge.ErrorContext;
                    ErrorMessageString += $"; CPSR={(*arm7.CPSR):X8} R12={arm7.GPr[12].u32:X8} SP={arm7.GPr[13].u32:X8} LR={arm7.GPr[14].u32:X8}";
                    ErrorMessageString += $"; ARM9={arm9.Position:X8} ARM7={arm7.Position:X8} POWCNT1={*(ushort*)(RAM.ARM9_HW_REGS + 0x304):X4} DISPCNT_A={*(uint*)RAM.ARM9_HW_REGS:X8} DISPCNT_B={*(uint*)(RAM.ARM9_HW_REGS + 0x1000):X8} VCOUNT={*(ushort*)(RAM.ARM9_HW_REGS + 6)} VBlanks={hw.ppu.Frames}";
                    return (int)result;
                }
                if (measure) { long t = Stopwatch.GetTimestamp(); ticks7 += t - stamp; stamp = t; }
                ulong frame = hw.ppu.Frames;
                result = hw.SystemAdvance(CpuSliceCycles / 2);
                if (result < 0)
                {
                    ErrorMessageString = hw.LastError;
                    return (int)result;
                }
                if (hw.ppu.Frames != frame)
                {
                    renderer.QueueFrame();
                    CheatEngine.ExecEngine();
                }
                // A device's access hit a memory watch during the slice.
                if (Debugger.MemoryWatches.TakeDeviceStop()) return PauseEmulator();
                if (measure) ticksHW += Stopwatch.GetTimestamp() - stamp;
                scheduledCycles += CpuSliceCycles;

                if (scheduledCycles < nextLimiterCheck) continue;
                nextLimiterCheck = scheduledCycles + ARM9Clock / 200;
                long now = Stopwatch.GetTimestamp();
                long rateElapsed = now - rateTimestamp;
                if (rateElapsed >= Stopwatch.Frequency)
                {
                    if (hw.cartridge.backup.Flush() < 0)
                    {
                        ErrorMessageString = hw.cartridge.backup.Error;
                        return -2;
                    }
                    double seconds = (double)rateElapsed / Stopwatch.Frequency;
                    ulong frames = renderer.PresentedFrames;
                    ulong vblanks = hw.ppu.Frames;
                    long count9 = arm9.runState->Count, count7 = arm7.runState->Count;
                    double vbs = (vblanks - rateVBlanks) / seconds;
                    double fps = (frames - rateFrames) / seconds;
                    if (MetricsOverlay.WantsProcessorSpeeds)
                        MetricsOverlay.SetProcessorSpeeds(("ARM9", Math.Max(0, count9 - rateARM9) / seconds / 1_000_000.0, "MIPS"),
                            ("ARM7", Math.Max(0, count7 - rateARM7) / seconds / 1_000_000.0, "MIPS"));
                    gs.SetCaptionRates($"{fps:0.0} FPS | {vbs:0.0} VBS");
                    RateFps = fps; RateVbs = vbs;
                    if (SystemMetrics.Enabled)
                        gs.SetMetrics(SystemMetrics.Build(seconds, vbs, fps, count9 - rateARM9, count7 - rateARM7,
                            limit, arm9, arm7, hw, ticks9, ticks7, ticksHW,
                            renderer.CaptureLines - rateCaptureLines, renderer.CaptureDispatches - rateCaptureDispatches,
                            renderer.CaptureWaitTicks - rateCaptureWait, renderer.CaptureUploadBytes - rateCaptureUpload,
                            Interlocked.Read(ref renderer.PresentationTicks) - ratePresentTicks));
                    rateTimestamp = now;
                    rateFrames = frames; rateVBlanks = vblanks;
                    rateARM9 = count9; rateARM7 = count7;
                    ticks9 = ticks7 = ticksHW = 0;
                    rateCaptureLines = renderer.CaptureLines; rateCaptureDispatches = renderer.CaptureDispatches;
                    rateCaptureWait = renderer.CaptureWaitTicks; rateCaptureUpload = renderer.CaptureUploadBytes;
                    ratePresentTicks = Interlocked.Read(ref renderer.PresentationTicks);
                }
                if (previousLimit != limit || Turbo.SecondTicks != second)
                {
                    second = Turbo.SecondTicks;
                    previousLimit = limit;
                    origin = now;
                    scheduledCycles = 0;
                    nextLimiterCheck = ARM9Clock / 200;
                }
                if (!limit || second == 0) continue;
                long target = origin + (long)(scheduledCycles * ((double)second / ARM9Clock));
                if (now - target > Stopwatch.Frequency / 250)
                {
                    origin += now - target;
                    continue;
                }
                while (limit && Turbo.Holds(target, second))
                    Thread.SpinWait(8);
            }
        }

        private void InputLost()
        {
            hw.controller.keyboard.InputLost();
            hw.spi.touchscreen.Release();
        }

        private void MouseInput(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (message is 0x0202 or 0x02A3 or 0x0215 || !running || paused)
            {
                hw.spi.touchscreen.Release();
                return;
            }
            if (message is not (0x0200 or 0x0201 or 0x0203)) return;
            // Request leave notifications so a drag outside the surface cannot leave the pen down.
            var tracking = new TRACKMOUSEEVENT
            {
                cbSize = (uint)sizeof(TRACKMOUSEEVENT),
                dwFlags = 2,
                hwndTrack = hwnd
            };
            TrackMouseEvent(ref tracking);
            if (message == 0x0200 && (wParam.ToInt64() & 1) == 0)
            {
                hw.spi.touchscreen.Release();
                return;
            }
            long packed = lParam.ToInt64();
            int clientX = (short)(packed & 0xFFFF);
            int clientY = (short)((packed >> 16) & 0xFFFF);
            if (renderer.MapPointer(clientX, clientY, out int x, out int y))
                hw.spi.touchscreen.SetContact(x, y);
            else
                hw.spi.touchscreen.Release();
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TRACKMOUSEEVENT
        {
            public uint cbSize, dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [DllImport("user32.dll")]
        private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tracking);

        public void Stop()
        {
            running = paused = false;
            if (hw != null)
            {
                hw.spi.touchscreen.Release();
                if (hw.cartridge.backup.Flush() < 0)
                    ErrorMessageString += (ErrorMessageString.Length == 0 ? "" : "; ") + hw.cartridge.backup.Error;
            }
            if (renderer != null)
            {
                renderer.Stop();
                if (renderer.Result < 0 && ErrorMessageString.Length == 0)
                    ErrorMessageString = "Nintendo DS Vulkan: " + renderer.ErrorContext;
            }
            GameConsole.Audio.Stop();
            gs.HideDebugger();
            if (SidePanel != null)
                SetMetricsVisible(false);
            else
                gs.HideMetrics();
            gs.ClearConsoleCallbacks();
        }

        public void TearDown()
        {
            // Only the active session owns the shared callbacks and caption.
            if (running || paused)
                Stop();
            if (renderer != null)
            {
                renderer.Dispose();
                renderer = null!;
            }
            arm9?.Dispose();
            arm7?.Dispose();
            arm9 = null!;
            arm7 = null!;
            if (hw != null)
            {
                hw.cartridge.ROMSize = 0;
                hw.cartridge.ROM = [];
                hw.firmware.Data = [];
                hw = null!;
            }
            paused = false;
            loadedGameFile = string.Empty;
            pendingState = string.Empty;
            gameTitle = string.Empty;
            bootMode = BootMode.Full;
            SidePanel = null!;
        }
    }
}
