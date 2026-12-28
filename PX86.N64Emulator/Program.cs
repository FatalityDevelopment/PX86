using PX86.Grpc;
using System.IO;
using System.Diagnostics;
using PX86;
using PX86.N64Emulator.HWController;
using PX86.N64Emulator.Memory;

namespace PX86.N64Emulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        public GrpcAdapter Grpc { get; }

        public static Program? instance;

        private const int CPUCycleLimit = 2040;
        // The CPU slice while the RSP runs. Register handoffs are exact at any slice
        // length (RcpSync); this bounds when an unpolled RSP interrupt reaches the CPU.
        private const int RspActiveCycleLimit = 512;
        internal const long CPUClockHz = 93750000;
        private readonly GraphicsSystem gs;
        private Bus bus = null!;
        private CPU cpu = null!;
        private RDPVulkan renderer = null!;
        public bool VideoLost => renderer?.ErrorContext.Length > 0;
        internal string loadedGameFile = string.Empty;
        internal volatile bool paused;
        // The last once-a-second rates (the caption's), for the remote debugger.
        internal double RateFps, RateVbs;
        // The RSP stopped at a breakpoint inside this CPU slice: the machine pauses after it.
        private bool rspBreakpointHeld;
        internal volatile bool running;
        private volatile bool limitFPS = true;
        private int audioSampleRate;
        private long rspCyclesPending;
        private string pendingState = string.Empty;
        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;
        public string ErrorMessageString = string.Empty;

        bool IConsoleBackend.TransferState(string path, bool save) => save
            ? SaveStates.SaveState.Save(path, cpu, bus, renderer, rspCyclesPending)
            : SaveStates.SaveState.Load(path, cpu, bus, renderer, out rspCyclesPending);

        public Program(GraphicsSystem graphics)
        {
            Grpc = new Debugger.Grpc(this);
            instance = this;
            gs = graphics;
        }

        public void SetFpsLimit(bool enabled) => limitFPS = enabled;

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.N64, "Nintendo 64", loadedGameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limitFPS = fpsLimit;
            renderer.SetRenderSize(Settings.GetString("render_size", "Nintendo 64"));
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Nintendo 64"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Nintendo 64"));
            ApplyExecutionModes();
            bus.pif.controller.keyboard.LoadBindings();
            GameConsole.Audio.SetConsoleVolume("Nintendo 64");
        }

        // Which of RunX86Chain and RunX the loop calls: vr4300_execution and rsp_execution.
        private volatile bool vr4300Recompiler = true, rspRecompiler = true;

        // A traced CPU is interpreted meanwhile. The next slice runs so.
        internal void ApplyExecutionModes()
        {
            if (bus == null || cpu == null) return;
            RSP rsp = bus.sp.Processor;
            vr4300Recompiler = Settings.GetString("vr4300_execution", "Nintendo 64") != "Interpreter" && !cpu.Tracing;
            bool compiled = Settings.GetString("rsp_execution", "Nintendo 64") != "Interpreter" && !rsp.Tracing;
            if (rspRecompiler && !compiled) rsp.StartInterpreter();
            rspRecompiler = compiled;
        }

        // Used by the UI's dynamic Output Size dropdown; the VI may change modes per game.
        public (int Width, int Height) GetOutputResolution() =>
            renderer == null ? (320, 240) : renderer.GetOutputResolution();

        public string ReadError() => ErrorMessageString;

        public void Init()
        {
            string consoleDirectory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Nintendo 64");
            Directory.CreateDirectory(consoleDirectory);
            Directory.CreateDirectory(Path.Combine(consoleDirectory, "RomData"));
            Directory.CreateDirectory(Path.Combine(consoleDirectory, "SaveStates"));

            var savedSettings = Settings.GetAllValues("Nintendo 64");
            var defaults = Settings.GetAllValuesFromString(PX86.Menus.ConsoleSettings.Nintendo64.DefaultSettings);
            foreach (var setting in defaults)
                if (!savedSettings.ContainsKey(setting.Key))
                    savedSettings[setting.Key] = setting.Value;
            if (!Settings.SetValues(savedSettings, "Nintendo 64"))
            {
                ErrorMessageString = "N64 settings initialization failed.";
                return;
            }

            if (bus != null)
                return;

            RAM.InstalledRDRAMSize = Settings.GetString("expansion_pak_enabled", "Nintendo 64") == "0"
                ? 0x400000u : RAM.RDRAMSize;
            bus = new Bus();
            if (!bus.pif.LoadControllerPak())
            {
                ErrorMessageString = "N64 Controller Pak loading failed: " + bus.pif.Error;
                bus.Dispose();
                bus = null!;
                return;
            }
            cpu = new CPU(bus);
            cpu.Init();
            Debugger.Debugger.cpu = cpu;
            Debugger.Debugger.rsp = bus.sp.Processor;
            bus.ai.Output = GameConsole.Audio.Push;
            SystemMetrics.Link(cpu, bus.sp, bus.dpc);
            SidePanel = new SidePanel("Nintendo 64", "N64");
            SetupSidePanel();
            renderer = new RDPVulkan(gs, bus.vi, bus.dpc, bus.mi);
            renderer.SetRenderSize(Settings.GetString("render_size", "Nintendo 64"));
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Nintendo 64"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Nintendo 64"));
            int result = ShaderBuild.Of("N64", 17, renderer.Init);
            if (result < 0)
                ErrorMessageString = "N64 Vulkan initialization failed: " + renderer.ErrorContext;
        }

        // The game closed: the compiled code, the cartridge and the scaled images go. The renderer stays: the first
        // swapchain of a new device alone takes a quarter of a second of the next launch.
        public void ReleaseMemory()
        {
            if (bus == null) return;
            JITx86_VR4300.ReleaseCode(cpu);
            renderer?.ReleaseMemory();
            if (bus.cartridge.ROMSize == 0)
                UnifiedMemory.Clear(bus.ROMPtr, (nuint)bus.cartridge.ROM.Length);
        }

        private void SetupSidePanel()
        {
            SidePanel.AddStateButton("Playback",
            [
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
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, SidePanel.Alignment.Top, () =>
            {
                if (paused)
                    CrossThreadCMD.SendUI("restart");
                else
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.AddStateButton("Metrics",
            [
                new("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, SidePanel.Alignment.Bottom);
            SidePanel.SetSaveStateConsole("Nintendo 64");
            SidePanel.AddConsoleButtons("Nintendo 64");
        }

        public bool LoadGame(string romFile)
        {
            if (bus == null)
            {
                ErrorMessageString = "N64 emulator has not been initialized.";
                return false;
            }

            // Cartridge save type cannot be inferred reliably from the N64 ROM header.
            // Do not guess a save type for a title without a game database entry.
            int result = bus.cartridge.Load(romFile, Cartridge.SaveKind.None);
            if (result < 0)
            {
                ErrorMessageString = "N64 cartridge loading failed: " + bus.cartridge.Error;
                return false;
            }

            loadedGameFile = romFile;
            paused = false;
            pendingState = string.Empty;
            // The cartridge's destination code selects the VI/AI source clock.
            // PAL uses 49.656530 MHz, MPAL 48.628316 MHz and NTSC 48.681812 MHz.
            bus.vi.VideoClock = bus.cartridge.Region switch
            {
                (byte)'D' or (byte)'F' or (byte)'I' or (byte)'P' or (byte)'S' or (byte)'U' or (byte)'X' or (byte)'Y' => 49656530,
                (byte)'B' => 48628316,
                _ => 48681812
            };
            ErrorMessageString = string.Empty;
            return true;
        }

        public bool LoadFile(string exeFile)
        {
            ErrorMessageString = "N64 standalone executable loading is not implemented: " + exeFile;
            return false;
        }

        public (int Slot, string Name)[] GetSaveStateSlots(string gameFile) => SaveStates.SaveState.GetSlots(gameFile);
        public int GetSelectedSaveStateSlot(string gameFile) => SaveStates.SaveState.GetSelectedSlot(gameFile);
        public bool SelectSaveStateSlot(string gameFile, int slot) => SaveStates.SaveState.SetSelectedSlot(gameFile, slot);

        public bool PrepareState(int slot)
        {
            string path = SaveStates.SaveState.GetSlotPath(loadedGameFile, slot);
            if (path.Length == 0)
            {
                ErrorMessageString = "N64 save-state slot not found: " + slot;
                return false;
            }
            pendingState = path;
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

        public int Start()
        {
            if (bus == null || cpu == null || renderer == null)
            {
                ErrorMessageString = "N64 hardware or Vulkan renderer is unavailable.";
                return CPU.HardwareUnavailable;
            }
            if (bus.cartridge.ROMSize == 0)
            {
                ErrorMessageString = "No N64 cartridge is loaded.";
                return CPU.HardwareUnavailable;
            }

            if (!paused)
            {
                UnifiedMemory.Clear(MemoryLayout.TOTAL);
                RAM.InstalledRDRAMSize = Settings.GetString("expansion_pak_enabled", "Nintendo 64") == "0"
                    ? 0x400000u : RAM.RDRAMSize;
                bus.pif.ControllerPakEnabled = Settings.GetString("controller_1_pak", "Nintendo 64") == "Controller Pak";
                bus.pif.ControllerPakChanged = false;
                if (!bus.cartridge.TakeNextSave())
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "N64 save not changed: " + bus.cartridge.Error);
                bus.Reset();
                cpu.tlb.ConfigureRDRAM();
                renderer.InvalidateTMEM();
                if (renderer.ResetGraphics(Settings.GetString("render_size", "Nintendo 64")) < 0)
                {
                    ErrorMessageString = "N64 graphics reset failed: " + renderer.ErrorContext;
                    return CPU.HardwareUnavailable;
                }
                rspCyclesPending = 0;
                if (cpu.BootCartridge() < 0)
                {
                    ErrorMessageString = "N64 IPL3 cartridge initialization failed.";
                    return CPU.HardwareUnavailable;
                }
                Debugger.Debugger.ReapplyBreakpoints();
                Debugger.MemoryWatches.Rebind();
                if (pendingState.Length != 0)
                {
                    string path = pendingState;
                    pendingState = string.Empty;
                    if (!SaveStates.SaveState.Load(path, cpu, bus, renderer, out rspCyclesPending))
                    {
                        ErrorMessageString = "N64 save-state load failed: " + path;
                        return CPU.HardwareUnavailable;
                    }
                    ConsoleOutput.PrintLine(ConsoleColor.Green, "N64 state loaded: " + path);
                }
            }

            renderer.SetRenderSize(Settings.GetString("render_size", "Nintendo 64"));
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Nintendo 64"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Nintendo 64"));
            ApplyExecutionModes();
            if (renderer.Activate() < 0)
            {
                ErrorMessageString = "N64 Vulkan activation failed: " + renderer.ErrorContext;
                return CPU.HardwareUnavailable;
            }

            if (!paused)
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            paused = false;
            bus.pif.controller.keyboard.LoadBindings();
            gs.LinkInput(bus.pif.controller.keyboard.KeyDown, bus.pif.controller.keyboard.KeyUp,
                bus.pif.controller.keyboard.InputLost, null);
            gs.LinkResize(renderer.Resize);
            GameConsole.Audio.SetConsoleVolume("Nintendo 64");
            GameConsole.Audio.Clear();
            audioSampleRate = 0;
            limitFPS = Settings.GetString("fps_limiter_enabled", "Nintendo 64") != "0";
            gs.SetCaptionPlaying("[N64] " + bus.cartridge.Title);
            if (SystemMetrics.Enabled)
                gs.ShowMetrics();
            running = true;
            try
            {
                return RunEmulator();
            }
            finally
            {
                running = false;
            }
        }

        // Apply the global setting immediately when System Settings is committed
        // from the in-game overlay, while leaving the side-panel toggle session-only.
        public void ApplyMetricsSettings()
        {
            if (running || paused)
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
        }

        // The system metrics window: the loop measures only while it is shown.
        private void SetMetricsVisible(bool visible)
        {
            SystemMetrics.Enabled = visible;
            if (visible)
                gs.ShowMetrics();
            else
                gs.HideMetrics();
            SidePanel.SetButtonState("Metrics", visible ? 1 : 0);
        }

        // Crash captures use the same format as ordinary save states, before Vulkan is stopped.
        private int PauseEmulator()
        {
            paused = true;
            GameConsole.Audio.Stop();
            gs.SetCaptionRates(string.Empty);
            renderer.Stop();
            return 0;
        }

        private int Crash(int errorCode)
        {
            if (bus.cartridge.ROMSize != 0)
            {
                string directory = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Nintendo 64", "MemoryDumps");
                string timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff", System.Globalization.CultureInfo.InvariantCulture);
                string path = Path.Combine(directory, $"crashdump_{timestamp}.sav");
                for (int suffix = 1; File.Exists(path); suffix++)
                    path = Path.Combine(directory, $"crashdump_{timestamp}_{suffix}.sav");

                if (SaveStates.SaveState.Save(path, cpu, bus, renderer, rspCyclesPending))
                    ConsoleOutput.PrintLine(ConsoleColor.Yellow, "N64 crash state saved: " + path);
                else
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "N64 crash state save failed: " + path);
            }
            renderer.Stop();
            return errorCode;
        }

        private int RunEmulator()
        {
            ApplyPatches();
            // The machine is mutated in place (save states included), never replaced,
            // while this loop runs: keep its parts in locals rather than reloading the
            // field chains on every iteration.
            Bus bus = this.bus;
            CPU cpu = this.cpu;
            RDPVulkan renderer = this.renderer;
            SP sp = bus.sp;
            RSP rsp = sp.Processor;
            RSP.RspState* rspState = sp.State;
            PI pi = bus.pi;
            DPC dpc = bus.dpc;
            VI vi = bus.vi;
            AI ai = bus.ai;
            MI mi = bus.mi;
            ulong lastVBlank = vi.Frames;
            ulong frameCount = 0;
            ulong rateFrames = 0;
            ulong rateVBlanks = lastVBlank;
            ulong ratePresents = renderer.PresentedFrames;
            ulong rateFullSyncs = renderer.FullSyncs;
            ulong scanoutWrites = renderer.ScanoutWrites;
            uint scanoutOrigin = vi.Registers[VI.Origin] & 0x00fffff8u;
            long frameTime = Stopwatch.GetTimestamp();
            long second = Turbo.SecondTicks;
            long rateTime = frameTime;
            rcpRemainder = 0;
            long videoRemainder = 0;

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
                    case (int)CrossThreadCMD.CMD.SaveState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, path, true))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "N64 state saved: " + path);
                        }
                        else
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "N64 state save failed: " + path);
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.LoadState:
                    {
                        string path = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        bool loaded = CrossThreadCMD.TransferState(this, path, false);
                        if (loaded)
                        {
                            Debugger.MemoryWatches.Rebind();
                            lastVBlank = vi.Frames;
                            frameCount = 0;
                            rateFrames = 0;
                            rateVBlanks = lastVBlank;
                            ratePresents = renderer.PresentedFrames;
                            rateFullSyncs = renderer.FullSyncs;
                            scanoutWrites = renderer.ScanoutWrites;
                            scanoutOrigin = vi.Registers[VI.Origin] & 0x00fffff8u;
                            frameTime = Stopwatch.GetTimestamp();
                            rateTime = frameTime;
                            rcpRemainder = 0;
                            videoRemainder = 0;
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "N64 state loaded: " + path);
                        }
                        else
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "N64 state load failed: " + path);
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.Stop:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Stop();
                        CrossThreadCMD.SendUI("stop");
                        return 0;
                    case (int)CrossThreadCMD.CMD.Exit:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        Stop();
                        return 0;
                    case (int)CrossThreadCMD.CMD.Pause:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        paused = true;
                        GameConsole.Audio.Stop();
                        gs.SetCaptionRates(string.Empty);
                        renderer.Stop();
                        return 0;
                    case (int)CrossThreadCMD.CMD.None:
                        break;
                    default:
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        break;
                }

                // Each execution engine returns the work it actually performed.
                // All hardware clock domains and failures are owned here.
                bool metrics = SystemMetrics.Enabled;
                long phaseStart = metrics ? FastClock.Now() : 0;
                // CPU/RSP handoffs (SP/DPC/MI register accesses, the semaphore included)
                // synchronize the RSP to the accessing instruction (RcpSync), so a running
                // RSP needs no tiny slices; its slice only bounds the latency of an RSP
                // interrupt the CPU does not poll for. PI DMA keeps its short slices.
                int cpuBudget = pi.Busy ? 32 : (rspState->Status & 1u) == 0 ? RspActiveCycleLimit : CPUCycleLimit;
                cpuBudget = vi.LimitCpuSlice(cpuBudget, videoRemainder);
                bool piBusyAtStart = pi.Busy;
                sliceSynced = 0;
                nestedRcpTicks = 0;
                nestedRdpTicks = 0;
                cpu.runState->SliceTicks = 0;
                if (cpu.BreakpointRequestsPending) cpu.ApplyBreakpointRequests();
                if (bus.sp.Processor.BreakpointRequestsPending) bus.sp.Processor.ApplyBreakpointRequests();
                RcpSync.Owner = this;
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply(cpu);
                Debugger.MemoryWatches.ClearHit();
                uint countStart = (uint)cpu.CPr[CPU.Count];
                int phaseStarted = cpu.runState->CountPhase;
                // The instruction a memory watch stopped runs once past its watches first.
                long cpuCycles = Debugger.MemoryWatches.Stopped ? Debugger.MemoryWatches.StepPastStop(cpu) : 0;
                if (cpuCycles == 0) cpuCycles = vr4300Recompiler ? cpu.RunX86Chain(cpuBudget) : cpu.RunX(cpuBudget);
                // A memory watch's CDP options (condition, log, hits) may let it run on: the slice
                // ends at that instruction, which runs first in the next.
                if (cpuCycles == CPU.BreakPointOperation && !rspBreakpointHeld && Grpc.WatchPasses())
                    cpuCycles = Math.Clamp((long)((uint)cpu.CPr[CPU.Count] - countStart) * 2 + cpu.runState->CountPhase - phaseStarted, 1, cpuBudget);
                RcpSync.Owner = null;
                if (rcpFault < 0)
                {
                    int fault = rcpFault;
                    rcpFault = 0;
                    return Crash(fault);
                }
                if (cpuCycles == CPU.BreakPointOperation || rspBreakpointHeld)
                {
                    rspBreakpointHeld = false;
                    return PauseEmulator();
                }
                if (cpuCycles < 0)
                {
                    ErrorMessageString = cpu.LastError.Length != 0 ? cpu.LastError :
                        $"N64 VR4300 execution failed ({cpuCycles}) at 0x{cpu.runState->GlobalIndex << 2:X16}.";
                    return Crash((int)cpuCycles);
                }
                if (cpuCycles == 0)
                {
                    ErrorMessageString = "N64 VR4300 returned without executing an instruction.";
                    return Crash(CPU.HardwareUnavailable);
                }
                // An MMIO write can start PI DMA partway through this CPU slice.
                // Do not charge that new transfer for time before it was issued.
                if (piBusyAtStart)
                    pi.RunX(cpuCycles);

                SystemMetrics.CpuCycles += cpuCycles;
                if (metrics)
                {
                    // Synchronizations inside the slice ran the RSP/RDP, not the CPU.
                    long syncTicks = nestedRcpTicks;
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Cpu, cpuCycles, phaseStart + syncTicks);
                    nestedRcpTicks = 0;
                    phaseStart -= syncTicks;
                }

                // RSP time belongs to the RCP clock domain. Work unexecuted
                // at a DPC submission remains pending until the RDP consumes it.
                // The RCP already has the cycles synchronized inside the slice.
                int rspResult = RunRsp(cpuCycles - sliceSynced, metrics);
                sliceSynced = 0;
                if (rspResult < 0)
                    return Crash(rspResult);

                if (metrics)
                {
                    long rspEnd = FastClock.Now();
                    SystemMetrics.Update(ref SystemMetrics.Rsp, -1, rspEnd - phaseStart - nestedRdpTicks);
                    phaseStart = rspEnd;
                }

                // Service submitted commands before executing more RSP work.
                if (renderer.ExecuteRDP() < 0)
                {
                    ErrorMessageString = "N64 RDP execution failed: " + renderer.ErrorContext;
                    return Crash(CPU.HardwareUnavailable);
                }
                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Rdp, -1, phaseStart);

                // VI and AI share the cartridge region's video clock.
                long videoNumerator = cpuCycles * vi.VideoClock + videoRemainder;
                long videoCycles = videoNumerator / CPUClockHz;
                videoRemainder = videoNumerator % CPUClockHz;
                if (vi.Running && videoCycles > 0)
                {
                    long viCycles = vi.RunX(videoCycles);
                    if (viCycles < 0)
                    {
                        ErrorMessageString = "N64 VI execution failed: " + vi.ErrorMessage;
                        return Crash((int)viCycles);
                    }
                }
                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Vi, -1, phaseStart);
                if (ai.Running() && videoCycles > 0)
                {
                    int sampleRate = ai.SampleRate();
                    if (sampleRate != audioSampleRate && sampleRate >= 8000 && sampleRate <= 96000)
                    {
                        if (GameConsole.Audio.Init(sampleRate) < 0)
                        {
                            ErrorMessageString = "N64 audio initialization failed.";
                            return Crash(CPU.HardwareUnavailable);
                        }
                        audioSampleRate = sampleRate;
                    }
                    long aiCycles = ai.RunX(videoCycles);
                    if (aiCycles < 0)
                    {
                        ErrorMessageString = "N64 AI execution failed: " + ai.ErrorMessage;
                        return Crash((int)aiCycles);
                    }
                }

                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Ai, -1, phaseStart);
                // A device's access hit a memory watch during the slice.
                if (Debugger.MemoryWatches.TakeDeviceStop()) return PauseEmulator();

                if (lastVBlank == vi.Frames)
                    continue;

                lastVBlank = vi.Frames;
                CheatEngine.ExecEngine();
                // Count new guest output independently of repeated or skipped host presents.
                uint currentOrigin = vi.Registers[VI.Origin] & 0x00fffff8u;
                ulong currentWrites = renderer.ScanoutWrites;
                if (currentOrigin != scanoutOrigin || currentWrites != scanoutWrites)
                    frameCount++;
                scanoutOrigin = currentOrigin;
                scanoutWrites = currentWrites;

                if (renderer.Present() < 0)
                {
                    ErrorMessageString = "N64 Vulkan presentation failed: " + renderer.ErrorContext;
                    return Crash(CPU.HardwareUnavailable);
                }
                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Gpu, -1, phaseStart);

                long rateNow = Stopwatch.GetTimestamp();
                if (rateNow - rateTime >= Stopwatch.Frequency)
                {
                    double seconds = (double)(rateNow - rateTime) / Stopwatch.Frequency;
                    double fps = (frameCount - rateFrames) / seconds;
                    double vbs = (lastVBlank - rateVBlanks) / seconds;
                    SystemMetrics.MeasureSpeeds(seconds);
                    if (MetricsOverlay.WantsProcessorSpeeds)
                        MetricsOverlay.SetProcessorSpeeds(("VR4300", SystemMetrics.CpuSpeed, "MIPS"), ("RSP", SystemMetrics.RspSpeed, "MIPS"));
                    gs.SetCaptionRates($"{fps:0.0} FPS | {vbs:0.0} VBS");
                    RateFps = fps; RateVbs = vbs;
                    if (SystemMetrics.Enabled)
                    {
                        double presents = (renderer.PresentedFrames - ratePresents) / seconds;
                        double fullSyncs = (renderer.FullSyncs - rateFullSyncs) / seconds;
                        string metricsText = SystemMetrics.Build(seconds, vbs, fps, frameCount, limitFPS, presents, fullSyncs);
                        gs.SetMetrics(metricsText);
                    }
                    rateFrames = frameCount;
                    rateVBlanks = vi.Frames;
                    ratePresents = renderer.PresentedFrames;
                    rateFullSyncs = renderer.FullSyncs;
                    rateTime = rateNow;
                }

                if (!limitFPS || Turbo.SecondTicks != second || second == 0)
                {
                    second = Turbo.SecondTicks;
                    frameTime = rateNow;
                    continue;
                }

                // The VI timing registers define the regional retrace rate.
                // NTSC is approximately 60 Hz; PAL is approximately 50 Hz.
                long hSync = (vi.Registers[VI.HSync] & 0xfff) + 1L;
                long vSync = (vi.Registers[VI.VSync] & 0x3ff) + 1L;
                long framePeriod = (long)Math.Round(second *
                    (double)(hSync * vSync) / (2.0 * vi.VideoClock));
                framePeriod = Math.Max(framePeriod, 1L);
                long target = frameTime + framePeriod;
                long now = Stopwatch.GetTimestamp();
                if (now < target)
                {
                    // Yield most of the remaining budget and spin only near the deadline.
                    // This avoids monopolizing a core while the renderer or audio needs it.
                    while ((now = Stopwatch.GetTimestamp()) < target && limitFPS && Turbo.Holds(target, second))
                    {
                        if (target - now > Stopwatch.Frequency / 1000)
                            Thread.Sleep(0);
                        else
                            Thread.SpinWait(8);
                    }
                }
                // A slow frame must not reset the deadline: the following fast frames
                // need their unused time to catch up. Only discard a sustained backlog,
                // so prolonged slow motion cannot build up unlimited pacing debt.
                frameTime = now - target > framePeriod * 3 ? now : target;
            }
        }

        public void Stop(bool restarting = false)
        {
            if (renderer != null)
                renderer.Stop();
            gs.ClearConsoleCallbacks();
            gs.SetCaptionRates(string.Empty);
            gs.HideMetrics();
            GameConsole.Audio.Stop();
            audioSampleRate = 0;
            if (bus != null)
            {
                if (!bus.cartridge.Flush())
                    ErrorMessageString = "N64 save flush failed: " + bus.cartridge.Error;
                if (!bus.pif.FlushControllerPak())
                    ErrorMessageString = "N64 Controller Pak flush failed: " + bus.pif.Error;
                bus.Reset();
                if (!restarting)
                    bus.cartridge.ROMSize = 0;
            }
            if (!restarting)
                loadedGameFile = string.Empty;
            rspCyclesPending = 0;
            paused = false;
            pendingState = string.Empty;
        }

        public void TearDown()
        {
            Debugger.Debugger.cpu = null;
            Debugger.Debugger.rsp = null;
            Stop();
            if (renderer != null)
                renderer.Dispose();
            if (cpu != null)
            {
                JITx86_VR4300.ReleaseCode(cpu);
                cpu.Dispose();
            }
            if (bus != null)
                bus.Dispose();
            // Statics that would keep the whole machine in memory until the next one replaces them.
            SystemMetrics.cpu = null!;
            JITx86_VR4300._cpu = null!;
            renderer = null!;
            cpu = null!;
            bus = null!;
        }
    }
}
