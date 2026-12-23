using System.Buffers.Binary;
using System.Diagnostics;
using PX86.GCEmulator.DSP;
using PX86.GCEmulator.Gekko;
using PX86.GCEmulator.Memory;
using Processor = PX86.GCEmulator.Gekko.Gekko;

namespace PX86.GCEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend
    {
        private const string ConsoleName = "GameCube";
        private const long CpuSliceCycles = 2048;
        private const ulong GekkoClockHz = 486000000UL;
        private readonly GraphicsSystem graphics;
        internal Processor gekko = null!;
        internal DSP.DSP dsp = null!;
        private GX.GCVulkan renderer = null!;
        internal DOL? executable;
        private bool fastBoot;
        private bool gekkoRecompiler;
        private bool dspRecompiler;
        internal bool initialized;
        internal volatile bool paused;
        internal volatile bool running;
        // The once-a-second rates of the caption (the debugger's speed report).
        internal double RateFps, RateVbs;
        private volatile bool limitFPS = true;
        private int limiterRevision;
        internal string gameFile = string.Empty;
        private string pendingState = string.Empty;
        private string error = string.Empty;
        private string sramPath = string.Empty;
        private int audioSampleRate;
        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;

        public PX86.Grpc.GrpcAdapter Grpc { get; }

        internal static Program? instance;
        // A slice whose DSP part a breakpoint stopped (budget left, -1 = none), with its Gekko
        // cycles and whether a Gekko breakpoint also stopped it.
        internal long dspResumeBudget = -1, dspResumeCpuCycles;
        private bool dspResumeGekkoPause;

        public Program(GraphicsSystem graphics)
        {
            instance = this;
            Grpc = new Debugger.Grpc(this);
            this.graphics = graphics;
        }

        public string ReadError() => error;

        public void Init()
        {
            if (initialized)
                return;
            string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName);
            sramPath = Path.Combine(directory, "SRAM.bin");
            byte[]? sram = null;
            try
            {
                Directory.CreateDirectory(directory);
                if (File.Exists(sramPath))
                {
                    sram = File.ReadAllBytes(sramPath);
                    if (sram.Length != RAM.SIZE_SRAM)
                    {
                        error = "GameCube SRAM.bin must contain 64 bytes.";
                        return;
                    }
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                error = "GameCube SRAM load failed: " + failure.Message;
                return;
            }
            error = string.Empty;
            gekko = new Processor();
            gekko.Init();
            dsp = new DSP.DSP(gekko.tlb);
            dsp.Init();
            HWController.HWController.Init(gekko, dsp);
            HWController.DSPInterface.Output = GameConsole.Audio.Push;
            HWController.DSPInterface.ConfigureAudio = ConfigureAudioOutput;
            HWController.HWController.Reset();
            Array.Clear(RAM.SRAM);
            RAM.SRAM[2] = 0xFF;
            RAM.SRAM[3] = 0xFC; // Inverse checksum of four zero configuration words.
            if (sram != null)
                sram.CopyTo(RAM.SRAM, 0);
            try
            {
                for (int slot = 0; slot < 2; slot++)
                {
                    string mode = Settings.GetString($"mc{slot}_mode", ConsoleName);
                    string path = Settings.GetString($"mc{slot}_path", ConsoleName);
                    bool folder = mode != "Image Mode";
                    if (string.IsNullOrWhiteSpace(path))
                        path = Path.Combine(directory, "MemoryCards", folder ? $"mc{slot}" : $"mc{slot}.raw");
                    else
                        path = Path.GetFullPath(path, AppContext.BaseDirectory);
                    HWController.EXI.OpenMemoryCard(slot, folder, path);
                }
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                error = "GameCube memory card initialization failed: " + failure.Message;
                HWController.DI.Dispose();
                dsp.Dispose();
                gekko.Dispose();
                return;
            }
            SidePanel = new SidePanel(ConsoleName, "GC");
            SetupSidePanel();
            initialized = true;
            renderer = new GX.GCVulkan(graphics);
            HWController.HWController.gx = renderer;
            if (ShaderBuild.Of("GAMECUBE", 10, renderer.Init) < 0)
            {
                error = "GameCube Vulkan initialization failed: " + renderer.ErrorContext;
                renderer.Dispose();
                HWController.HWController.gx = null;
                HWController.DSPInterface.Output = null;
                HWController.DSPInterface.ConfigureAudio = null;
                HWController.DI.Dispose();
                dsp.Dispose();
                gekko.Dispose();
                initialized = false;
                return;
            }
            ApplyLiveSettings(Settings.GetString("fps_limiter_enabled", ConsoleName) != "0");
        }

        // Audio endpoint configuration is driven by the hardware register write
        // which enables DMA or changes its sample clock. No polling or endpoint
        // construction belongs in the Gekko/DSP execution loop.
        private int ConfigureAudioOutput(int sampleRate)
        {
            // No local "already configured" shortcut: the host closes the shared
            // audio device when this console pauses (GameConsole.Audio.Stop), and
            // resume must reopen it. Audio.Init itself returns at once when the
            // device is already open at this rate.
            if (GameConsole.Audio.Init(sampleRate) < 0)
            {
                error = "GameCube audio initialization failed.";
                return Processor.HardwareUnavailable;
            }
            audioSampleRate = sampleRate;
            return 0;
        }

        private void SetupSidePanel()
        {
            SidePanel.AddStateButton("Playback",
            [
                new("Resources/SidePanel/Play.png", "Play / Resume", () => CrossThreadCMD.SendUI("resume")),
                new("Resources/SidePanel/Pause.png", "Pause", () => CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause))
            ], 0, 0, PX86.SidePanel.Alignment.Top);
            SidePanel.AddButton("Stop", "Resources/SidePanel/Stop.png", "Stop", 1, PX86.SidePanel.Alignment.Top, () =>
            {
                if (paused)
                {
                    Stop();
                    CrossThreadCMD.SendUI("stop");
                }
                else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, PX86.SidePanel.Alignment.Top, () =>
            {
                if (paused) CrossThreadCMD.SendUI("restart");
                else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3,
                PX86.SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.AddStateButton("Metrics",
            [
                new("\uE9D2", "Show Metrics", () => SetMetricsVisible(true)),
                new("\uE9D2", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 0, PX86.SidePanel.Alignment.Bottom);
            SidePanel.SetSaveStateConsole(ConsoleName);
            SidePanel.AddConsoleButtons(ConsoleName);
        }

        public void SetFpsLimit(bool enabled)
        {
            limitFPS = enabled;
            Interlocked.Increment(ref limiterRevision);
        }

        public void ApplyLiveSettings(bool fpsLimit)
        {
            SetFpsLimit(fpsLimit);
            if (initialized) HWController.SI.Controllers[0].keyboard.LoadBindings();
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
        }

        public void ApplyMetricsSettings()
        {
            if (running || paused)
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") != "0");
        }

        private void SetMetricsVisible(bool visible)
        {
            SystemMetrics.Enabled = visible;
            if (visible) graphics.ShowMetrics();
            else graphics.HideMetrics();
            SidePanel.SetButtonState("Metrics", visible ? 1 : 0);
        }

        public bool LoadFile(string file)
        {
            if (!initialized || running)
            {
                error = "GameCube must be initialized and stopped before loading a DOL.";
                return false;
            }
            try
            {
                DOL next = new(File.ReadAllBytes(file));
                executable = next;
                gameFile = file;
                paused = false;
                pendingState = string.Empty;
                HWController.DI.SetDisc(string.Empty);
                error = string.Empty;
                return true;
            }
            catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
            {
                error = failure.Message;
                return false;
            }
        }

        public bool LoadGame(string file)
        {
            if (Path.GetExtension(file).Equals(".dol", StringComparison.OrdinalIgnoreCase))
                return LoadFile(file);
            if (!initialized || running)
            {
                error = "GameCube must be initialized and stopped before inserting a disc.";
                return false;
            }
            if (!HWController.DI.SetDisc(file))
            {
                error = HWController.DI.LastError;
                return false;
            }
            try
            {
                GCM disc = HWController.DI.Disc!;
                byte[] header = new byte[0x100];
                disc.Read(disc.DOLOffset, header);
                ulong size = 0x100;
                for (int i = 0; i < 18; i++)
                {
                    uint length = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(0x90 + i * 4));
                    if (length == 0) continue;
                    uint offset = BinaryPrimitives.ReadUInt32BigEndian(header.AsSpan(i * 4));
                    size = Math.Max(size, (ulong)offset + length);
                }
                if (size > RAM.SIZE_MAIN_RAM + 0x10000 || size > (ulong)disc.Length - disc.DOLOffset)
                    throw new InvalidDataException("Disc DOL exceeds the image or executable size limit.");
                byte[] image = new byte[(int)size];
                disc.Read(disc.DOLOffset, image);
                executable = new DOL(image);
                gameFile = file;
                pendingState = string.Empty;
                paused = false;
                error = string.Empty;
                return true;
            }
            catch (Exception failure) when (failure is IOException or InvalidDataException)
            {
                executable = null;
                error = failure.Message;
                return false;
            }
        }

        public bool EjectGame()
        {
            if (!initialized || running) return false;
            executable = null;
            return HWController.DI.SetDisc(string.Empty);
        }

        public (int Slot, string Name)[] GetSaveStateSlots(string game) => SaveStates.SaveState.GetSlots(game);
        public int GetSelectedSaveStateSlot(string game) => SaveStates.SaveState.GetSelectedSlot(game);
        public bool SelectSaveStateSlot(string game, int slot) => SaveStates.SaveState.SetSelectedSlot(game, slot);
        public bool PrepareState(int slot)
        {
            pendingState = SaveStates.SaveState.GetSlotPath(gameFile, slot);
            if (pendingState.Length == 0)
                error = $"GameCube save-state slot {slot} is missing for {Path.GetFileName(gameFile)}.";
            else
                error = string.Empty;
            return pendingState.Length != 0;
        }

        public int Start() => StartConsole(false);

        private int StartConsole(bool directBoot)
        {
            if (paused)
                directBoot = fastBoot;
            else if (!directBoot && !PX86.Menus.ConsoleSettings.GameCube.UseBIOS)
            {
                if (executable == null)
                {
                    error = "The GameCube menu is part of the console's IPL ROM. Turn on Use BIOS in the GameCube settings and select the file.";
                    return Processor.HardwareUnavailable;
                }
                // The replacement has no boot program: the game starts directly.
                directBoot = true;
            }
            if (!initialized)
            {
                error = "GameCube is not initialized.";
                return Processor.HardwareUnavailable;
            }
            if (!paused && directBoot && executable == null)
            {
                error = "Load a GameCube disc or DOL before Fast Boot.";
                return Processor.HardwareUnavailable;
            }
            if (Volatile.Read(ref renderer.renderError) < 0)
            {
                error = "GameCube Vulkan renderer failed: " + renderer.ErrorContext;
                return Processor.HardwareUnavailable;
            }
            if (!paused)
            {
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                try
                {
                    // The user's ROM files, or the replacements for them (HLE).
                    // Fast Boot runs the selected DOL directly; Full Boot and
                    // Boot BIOS execute IPL.
                    bool useBIOS = PX86.Menus.ConsoleSettings.GameCube.UseBIOS;
                    string? iplPath = useBIOS ? Settings.GetString("ipl_file", ConsoleName) : null;
                    string? iromPath = useBIOS ? Settings.GetString("dsp_rom_file", ConsoleName) : null;
                    string? dromPath = useBIOS ? Settings.GetString("dsp_coef_file", ConsoleName) : null;
                    byte[] ipl = string.IsNullOrWhiteSpace(iplPath) ? [] : File.ReadAllBytes(Path.GetFullPath(iplPath, AppContext.BaseDirectory));
                    byte[] irom = string.IsNullOrWhiteSpace(iromPath) ? [] : File.ReadAllBytes(Path.GetFullPath(iromPath, AppContext.BaseDirectory));
                    byte[] drom = string.IsNullOrWhiteSpace(dromPath) ? [] : File.ReadAllBytes(Path.GetFullPath(dromPath, AppContext.BaseDirectory));
                    if ((ipl.Length != 0 && ipl.Length != RAM.SIZE_IPL) ||
                        (irom.Length != 0 && irom.Length != RAM.SIZE_DSP_IROM) ||
                        (drom.Length != 0 && drom.Length != RAM.SIZE_DSP_DROM))
                        throw new InvalidDataException("Expected a 2 MiB IPL, 8 KiB DSP instruction ROM and 4 KiB DSP coefficient ROM.");
                    if (!directBoot && ipl.Length == 0)
                        throw new InvalidDataException("Select a GameCube IPL ROM in console settings to use Full Boot or Boot BIOS.");
                    new Span<uint>(RAM.IPL, (int)RAM.SIZE_IPL / 4).Clear();
                    HLE.DspROM.Load(RAM.DSP_IROM, RAM.DSP_DROM);
                    for (int i = 0; i < ipl.Length / 4; i++)
                        RAM.IPL[i] = BinaryPrimitives.ReadUInt32BigEndian(ipl.AsSpan(i * 4));
                    // Save states identify the IPL by its dump as loaded.
                    RAM.IPLStateHash = System.Security.Cryptography.SHA256.HashData(
                        new Span<byte>(RAM.IPL, (int)RAM.SIZE_IPL));
                    if (ipl.Length != 0)
                    {
                        // IPL dumps are stored scrambled from 0x100; the console
                        // reads the ROM through its descrambler (BS1 executes it,
                        // EXI copies BS2 and the fonts' region from it).
                        DescrambleIPL(ipl.AsSpan(0x100, 0x1AFF00));
                        for (int i = 0x100 / 4; i < 0x1B0000 / 4; i++)
                            RAM.IPL[i] = BinaryPrimitives.ReadUInt32BigEndian(ipl.AsSpan(i * 4));
                    }
                    else
                        HLE.Font.Load(RAM.IPL);
                    for (int i = 0; i < irom.Length / 2; i++)
                        RAM.DSP_IROM[i] = BinaryPrimitives.ReadUInt16BigEndian(irom.AsSpan(i * 2));
                    for (int i = 0; i < drom.Length / 2; i++)
                        RAM.DSP_DROM[i] = BinaryPrimitives.ReadUInt16BigEndian(drom.AsSpan(i * 2));
                    HWController.EXI.IPLLoaded = ipl.Length != 0;
                    DSP.JITx86_DSP.InvalidateInstructionWrite(dsp, 1, 0, RAM.DSP_IROM.Length);
                    if (directBoot)
                        executable!.Boot(gekko, HWController.DI.Disc);
                    else
                    {
                        // Full Boot and Boot BIOS both start at the Gekko reset
                        // vector. The guest IPL decides whether to boot the disc.
                        RAM.ResolveAllGpuWrites();
                        gekko.Reset();
                        HWController.HWController.Reset();
                        new Span<uint>(RAM.MAIN_RAM, (int)RAM.SIZE_MAIN_RAM / 4).Clear();
                    }
                    renderer.Reset();
                    dspResumeBudget = -1;
                    Debugger.Debugger.ReapplyBreakpoints();
                    Debugger.MemoryWatches.Rebind();
                    if (pendingState.Length != 0)
                    {
                        string statePath = pendingState;
                        pendingState = string.Empty;
                        if (!SaveStates.SaveState.Load(statePath, gekko))
                            throw new InvalidDataException("GameCube save-state load failed: " + statePath);
                    }
                }
                catch (Exception failure) when (failure is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException)
                {
                    error = failure.Message;
                    return Processor.HardwareUnavailable;
                }
            }

            // Read processor execution modes once at console start, as EE/IOP do.
            // Settings changes during gameplay take effect on the next start.
            if (!paused)
            {
                bool nativeGekko = Settings.GetString("gekko_execution", ConsoleName) == "Recompiler";
                if (nativeGekko)
                {
                    gekko.Setx86Limit((int)(CpuSliceCycles / 8));
                    if (gekko.RunX86Chain == null && Gekko.JITx86_Gekko.InitializeX86Chain(gekko) < 0)
                    {
                        error = gekko.LastError;
                        return Processor.HardwareUnavailable;
                    }
                    if (!gekkoRecompiler)
                        Gekko.JITx86_Gekko.Invalidate(gekko);
                }
                gekko.runState->MappingValid = false;
                gekkoRecompiler = nativeGekko;
                dspRecompiler = Settings.GetString("dsp_execution", ConsoleName) == "Recompiler";
            }
            if (renderer.Activate() < 0)
            {
                error = "GameCube Vulkan presentation failed: " + renderer.ErrorContext;
                return Processor.HardwareUnavailable;
            }
            if (!paused)
            {
                // Init() can run before the user edits console settings. A fresh
                // boot must load the saved limiter setting, not its value at Init().
                bool savedLimiter = Settings.GetString("fps_limiter_enabled", ConsoleName) != "0";
                SetFpsLimit(savedLimiter);
                SidePanel.SetButtonState("FpsLimit", savedLimiter ? 1 : 0);
                fastBoot = directBoot;
            }
            paused = false;
            error = string.Empty;
            if (HWController.DSPInterface.SynchronizeAudioOutput() < 0)
                return Processor.HardwareUnavailable;
            HWController.SI.Controllers[0].keyboard.LoadBindings();
            graphics.LinkInput(HWController.SI.Controllers[0].keyboard.KeyDown, HWController.SI.Controllers[0].keyboard.KeyUp,
                HWController.SI.Controllers[0].keyboard.InputLost, null);
            graphics.LinkResize(renderer.Resize);
            graphics.SetCaptionPlaying("[GC] " + (HWController.DI.Disc?.Title ??
                (directBoot ? Path.GetFileName(gameFile) : "IPL")));
            if (!running && !paused)
            {
                SystemMetrics.Reset();
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") != "0");
            }
            running = true;
            try { return RunEmulator(); }
            finally
            {
                running = false;
                if (!paused) Stop();
            }
        }

        // The GameCube IPL ROM descrambler: an XOR keystream from three LFSRs.
        private static void DescrambleIPL(Span<byte> data)
        {
            byte accumulator = 0;
            int bits = 0;
            ushort t = 0x2953, u = 0xD9C2, v = 0x3FF1;
            int x = 1;
            for (int index = 0; index < data.Length;)
            {
                int t0 = t & 1, t1 = (t >> 1) & 1;
                int u0 = u & 1, u1 = (u >> 1) & 1;
                int v0 = v & 1;
                x ^= t1 ^ v0;
                x ^= u0 | u1;
                x ^= (t0 ^ u1 ^ v0) & (t0 ^ u0);
                if (t0 == u0)
                {
                    v >>= 1;
                    if (v0 != 0) v ^= 0xB3D0;
                }
                if (t0 == 0)
                {
                    u >>= 1;
                    if (u0 != 0) u ^= 0xFB10;
                }
                t >>= 1;
                if (t0 != 0) t ^= 0xA740;
                accumulator = (byte)(accumulator * 2 + x);
                if (++bits == 8)
                {
                    data[index++] ^= accumulator;
                    bits = 0;
                }
            }
        }

        public int FastStart(string file, int mode)
        {
            switch (mode)
            {
                case 0:
                    return LoadGame(file) ? StartConsole(true) : Processor.HardwareUnavailable;
                case 1:
                    return LoadFile(file) ? StartConsole(true) : Processor.HardwareUnavailable;
                default:
                    error = "Unsupported GameCube fast-start mode.";
                    return Processor.HardwareUnavailable;
            }
        }

        private int PauseEmulator()
        {
            // The UI overlay borrows this HWND. Release only the
            // swapchain; the GPU EFB, shaders and console state persist.
            renderer.Stop();
            paused = true;
            GameConsole.Audio.Clear();
            return 0;
        }

        // A save or load, while running (the commands below) or paused (the host's command).
        bool IConsoleBackend.TransferState(string path, bool save)
        {
            if (save) return SaveStates.SaveState.Save(path, gekko);
            if (!SaveStates.SaveState.Load(path, gekko)) return false;
            dspResumeBudget = -1;
            Debugger.Debugger.ReapplyBreakpoints();
            Debugger.MemoryWatches.Rebind();
            return true;
        }

        public int Restart()
        {
            Stop();
            return StartConsole(fastBoot);
        }

        private int RunEmulator()
        {
            const ulong LimiterCheckCycles = GekkoClockHz / 200;
            long origin = Stopwatch.GetTimestamp();
            ulong originCycles = gekko.runState->Cycles;
            long dspRemainder = (long)(originCycles % 6);
            ulong nextLimiterCheck = originCycles + LimiterCheckCycles;
            int seenLimiterRevision = Volatile.Read(ref limiterRevision);
            long rateTime = origin;
            ulong rateFields = HWController.VI.Fields;
            ulong rateFrames = renderer.PresentedFrames;
            ulong rateDraws = renderer.DrawCount;
            var debugger = (Debugger.Grpc)Grpc;

            //JITx86_Gekko.EnableTraceLog = true;
            //JITx86_DSP.EnableTraceLog = true;

            while (true)
            {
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
                        return Restart();
                    case CrossThreadCMD.CMD.SaveState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, path, true))
                        {
                            SidePanel.SaveStateComplete();
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "GameCube state saved: " + path);
                        }
                        else
                        {
                            SidePanel.SaveStateFailed();
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "GameCube state save failed: " + path);
                        }
                        origin = Stopwatch.GetTimestamp();
                        originCycles = gekko.runState->Cycles;
                        nextLimiterCheck = originCycles + LimiterCheckCycles;
                        rateTime = origin;
                        rateFields = HWController.VI.Fields;
                        rateFrames = renderer.PresentedFrames;
                        rateDraws = renderer.DrawCount;
                        SystemMetrics.Reset();
                        break;
                    }
                    case CrossThreadCMD.CMD.LoadState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (!CrossThreadCMD.TransferState(this, path, false))
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "GameCube state load failed: " + path);
                        origin = Stopwatch.GetTimestamp();
                        originCycles = gekko.runState->Cycles;
                        nextLimiterCheck = originCycles + LimiterCheckCycles;
                        rateTime = origin;
                        rateFields = HWController.VI.Fields;
                        rateFrames = renderer.PresentedFrames;
                        rateDraws = renderer.DrawCount;
                        dspRemainder = (long)(gekko.runState->Cycles % 6);
                        SystemMetrics.Reset();
                        GameConsole.Audio.Clear();
                        if (HWController.DSPInterface.SynchronizeAudioOutput() < 0)
                            return Processor.HardwareUnavailable;
                        break;
                    }
                    case CrossThreadCMD.CMD.None:
                        break;
                    default:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        break;
                }

                //ConsoleOutput.PrintLine(0xff80a0, $"GekkoPC={gekko.runState->PC:X8}");

                bool metrics = SystemMetrics.Enabled;
                long phase = metrics ? Stopwatch.GetTimestamp() : 0;
                // Native cache hits access the CPU-owned mapping directly. Refresh
                // the RAM write epoch at the start of each execution slice.
                if (gekkoRecompiler) gekko.runState->WriteEpoch = ++RAM.GX_RAM_WRITE_EPOCH;
                if (gekko.BreakpointRequestsPending) gekko.ApplyBreakpointRequests();
                if (dsp.BreakpointRequestsPending) dsp.ApplyBreakpointRequests();
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply(gekko);
                Debugger.MemoryWatches.ClearHit();
                if (debugger.Waiting != null) debugger.ServeWaiting();
                // A traced CPU runs in its interpreter.
                bool gekkoNative = gekkoRecompiler && !gekko.Traced, dspNative = dspRecompiler && !dsp.Traced;
                // A slice whose DSP part a breakpoint stopped finishes before the next starts.
                bool resumeDsp = dspResumeBudget >= 0;
                bool breakpointPause = false;
                long cpuCycles;
                long dspBudget;
                if (resumeDsp)
                {
                    cpuCycles = dspResumeCpuCycles;
                    dspBudget = dspResumeBudget;
                    dspResumeBudget = -1;
                }
                else
                {
                    ulong sliceStart = gekko.runState->Cycles;
                    // The instruction a memory watch stopped runs once past its watches first.
                    long stepped = Debugger.MemoryWatches.Stopped ? Debugger.MemoryWatches.StepPastStop(gekko) : 0;
                    cpuCycles = stepped < 0 ? stepped : gekkoNative ? gekko.RunX86Chain(CpuSliceCycles) : gekko.RunX(CpuSliceCycles);
                    if (cpuCycles >= 0) cpuCycles += stepped;
                    if (cpuCycles == Processor.BreakPointOperation)
                    {
                        // The slice ends at the instruction the Gekko stopped on: the DSP and the
                        // hardware catch up to it, then the console pauses.
                        gekko.runState->Error = 0;
                        cpuCycles = (long)(gekko.runState->Cycles - sliceStart);
                        breakpointPause = true;
                    }
                    if (cpuCycles < 0 || (cpuCycles == 0 && !breakpointPause && !HWController.PE.EfbReadPending))
                    {
                        error = cpuCycles < 0 && !string.IsNullOrWhiteSpace(gekko.LastError) ? gekko.LastError :
                            $"GameCube Gekko {(gekkoNative ? "native x86-64 chain" : "interpreter")} " +
                            $"stopped at 0x{gekko.runState->PC:X8}: result={cpuCycles}, " +
                            $"error={gekko.runState->Error}, cycles={gekko.runState->Cycles - gekko.runState->SliceStart}.";
                        ConsoleOutput.PrintLine(ConsoleColor.Red, error);
                        return cpuCycles < 0 ? (int)cpuCycles : Processor.HardwareUnavailable;
                    }
                    // A memory watch's CDP options (condition, log, hits) may let it run on.
                    if (breakpointPause && (Grpc.WatchPasses() || Debugger.MemoryWatches.Removed))
                    {
                        Debugger.MemoryWatches.ClearHit();
                        breakpointPause = false;
                    }
                    if (metrics)
                    {
                        SystemMetrics.GekkoCycles += (ulong)cpuCycles;
                        phase = SystemMetrics.Mark(ref SystemMetrics.Cpu, cpuCycles, phase);
                        if (SystemMetrics.Cpu.Latency > 1.0)
                        {
                            SystemMetrics.GekkoSlowSlices++;
                            SystemMetrics.GekkoSlowSliceMs += SystemMetrics.Cpu.Latency;
                        }
                    }

                    // Preserve the Gekko:DSP 6:1 clock remainder across CPU slices.
                    dspBudget = (cpuCycles + dspRemainder) / 6;
                    dspRemainder = (cpuCycles + dspRemainder) % 6;
                }
                long dspCycles = 0;
                if ((RAM.HW_REGS[HWController.DSPInterface.CONTROL] & 4) == 0 || resumeDsp)
                {
                    long left = dspBudget;
                    while (left > 0)
                    {
                        ulong dspStart = dsp.runState->Cycles;
                        long ran = dspNative ? dsp.RunX86Chain(left) : dsp.RunX(left);
                        if (ran == DSP.DSP.BreakPointOperation)
                        {
                            left -= (long)(dsp.runState->Cycles - dspStart);
                            // The chain stopped at a marked word: the interpreter runs it (its
                            // check pauses there, or on resume executes it), then the chain goes on.
                            if (dspNative)
                            {
                                dspStart = dsp.runState->Cycles;
                                ran = dsp.RunX(1);
                                left -= (long)(dsp.runState->Cycles - dspStart);
                            }
                            if (ran == DSP.DSP.BreakPointOperation)
                            {
                                dspResumeBudget = left;
                                dspResumeCpuCycles = cpuCycles;
                                // A Gekko breakpoint in the same slice pauses when it resumes.
                                dspResumeGekkoPause = breakpointPause;
                                return PauseEmulator();
                            }
                            if (ran > 0) continue;
                            if (ran == 0) break; // held (halted): the chain cannot move either
                        }
                        if (ran < 0)
                        {
                            error = dsp.LastError;
                            return (int)ran;
                        }
                        left -= (long)(dsp.runState->Cycles - dspStart);
                        break;
                    }
                    dspCycles = dspBudget - left;
                }
                if (resumeDsp)
                {
                    breakpointPause = dspResumeGekkoPause;
                    dspResumeGekkoPause = false;
                }
                if (metrics)
                {
                    SystemMetrics.DspCycles += (ulong)dspCycles;
                    SystemMetrics.Mark(ref SystemMetrics.Dsp, dspCycles, phase);
                }
                int advanced = HWController.HWController.SystemAdvance((ulong)cpuCycles);
                if (advanced < 0)
                {
                    error = HWController.HWController.LastError;
                    return advanced;
                }
                int presented = renderer.Advance((ulong)cpuCycles);
                if (presented < 0)
                {
                    error = "GameCube Vulkan rendering failed: " + renderer.ErrorContext;
                    return presented;
                }
                if (breakpointPause) return PauseEmulator();
                // A device's access hit a memory watch during the slice.
                if (Debugger.MemoryWatches.TakeDeviceStop()) return PauseEmulator();

                if (gekko.runState->Cycles < nextLimiterCheck) continue;
                nextLimiterCheck = gekko.runState->Cycles + LimiterCheckCycles;
                long now = Stopwatch.GetTimestamp();
                int requestedLimiterRevision = Volatile.Read(ref limiterRevision);
                if (requestedLimiterRevision != seenLimiterRevision)
                {
                    // A live toggle starts a new host/guest pacing origin. It
                    // must not resume a previous unlimited execution timeline.
                    seenLimiterRevision = requestedLimiterRevision;
                    origin = now;
                    originCycles = gekko.runState->Cycles;
                }
                if (now - rateTime >= Stopwatch.Frequency)
                {
                    double seconds = (double)(now - rateTime) / Stopwatch.Frequency;
                    ulong fields = HWController.VI.Fields;
                    ulong frames = renderer.PresentedFrames;
                    ulong draws = renderer.DrawCount;
                    double vbs = (fields - rateFields) / seconds;
                    double fps = (frames - rateFrames) / seconds;
                    RateFps = fps;
                    RateVbs = vbs;
                    graphics.SetCaptionRates($"{fps:0.0} FPS | {vbs:0.0} VBS");
                    if (SystemMetrics.Enabled)
                        graphics.SetMetrics(SystemMetrics.Build(seconds, vbs, fps, frames, (draws - rateDraws) / seconds, limitFPS));
                    rateTime = now;
                    rateFields = fields;
                    rateFrames = frames;
                    rateDraws = draws;
                }
                if (!limitFPS)
                {
                    origin = now;
                    originCycles = gekko.runState->Cycles;
                    continue;
                }
                ulong elapsed = gekko.runState->Cycles - originCycles;
                long target = origin + (long)(elapsed / GekkoClockHz) * Stopwatch.Frequency +
                    (long)(elapsed % GekkoClockHz * (ulong)Stopwatch.Frequency / GekkoClockHz);
                // Same policy as the PS2 limiter: a lag of up to two fields is
                // caught up by running unpaced; only a longer host stall starts
                // a new pacing origin (it is not repaid).
                if (now - target > Stopwatch.Frequency / 30)
                {
                    origin = now;
                    originCycles = gekko.runState->Cycles;
                }
                else
                {
                    // Spin to the deadline (less 0.25 ms) as the PS2 limiter
                    // does. Thread.Sleep(1) overshoots by up to a whole system
                    // timer period (~15.6 ms), and that lost time was never
                    // caught up: ~40-48 VBS limited vs 60+ unlimited.
                    long waitTarget = target - Stopwatch.Frequency / 4000;
                    while (Stopwatch.GetTimestamp() < waitTarget && limitFPS)
                        Thread.SpinWait(16);
                }
            }
        }

        public void Stop()
        {
            if (!initialized) return;
            if (HWController.EXI.SRAMDirty)
            {
                try
                {
                    File.WriteAllBytes(sramPath + ".tmp", RAM.SRAM);
                    File.Move(sramPath + ".tmp", sramPath, true);
                    HWController.EXI.SRAMDirty = false;
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
                {
                    error = "GameCube SRAM save failed: " + failure.Message;
                }
            }
            try { HWController.EXI.CloseMemoryCards(); }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException)
            { error = "GameCube memory card save failed: " + failure.Message; }
            paused = false;
            renderer?.Stop();
            HWController.SI.Controllers[0].keyboard.InputLost();
            GameConsole.Audio.Stop();
            audioSampleRate = 0;
            graphics.ClearConsoleCallbacks();
            graphics.HideMetrics();
            graphics.SetCaptionPlaying(string.Empty);
            graphics.SetCaptionRates(string.Empty);
        }

        public void TearDown()
        {
            if (!initialized) return;
            Stop();
            renderer?.Dispose();
            HWController.HWController.gx = null;
            HWController.DSPInterface.Output = null;
            HWController.DSPInterface.ConfigureAudio = null;
            HWController.DI.Dispose();
            dsp.Dispose();
            gekko.Dispose();
            // Statics that would keep the whole machine in memory until the next one replaces them.
            HWController.HWController.Gekko = null!;
            HWController.HWController.Dsp = null!;
            initialized = false;
        }
    }

    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui)
        {
            GameConsole.RegisterBackend(Consoles.GameCube, () => new Program(graphics), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.GameCube, "GameCube", "Console-03.png",
                new PX86.Menus.ConsoleSettings.GameCube(),
            [
                new ConsoleMenuAction("Insert Disc", "insert_game", 1),
                new ConsoleMenuAction("Swap Disc", "swap_game", 1),
                new ConsoleMenuAction("Play (Fast Boot)", "fast_boot", 1),
                new ConsoleMenuAction("Boot DOL", "boot_file", 2),
                new ConsoleMenuAction("Play (Full Boot)", "full_boot", 1) { Available = () => PX86.Menus.ConsoleSettings.GameCube.FullBoot },
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 1),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Boot BIOS", "boot_bios"),
                new ConsoleMenuAction("Launch File", "launch_file", filePatterns: "*.dol")
            ], "Console-DVD.png");
        }
    }
}
