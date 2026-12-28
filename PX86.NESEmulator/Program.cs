using PX86.Grpc;
using System.IO;
using System;
using System.Diagnostics;
using PX86;
using PX86.NESEmulator.Memory;
using PX86.NESEmulator.HWController;
using MainCPU = PX86.NESEmulator.CPU.CPU;

namespace PX86.NESEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        public GrpcAdapter Grpc { get; }

        public static Program? instance;

        public const int cpuCycleLimit = 128;

        private const long CPUFrequency = 1789773;
        private readonly GraphicsSystem gs;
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
                MetricsOverlay.SetProcessorSpeeds(("2A03", cpuSpeed, "MHz"));
        }

        // Once a second, with the rates the title bar shows.
        internal unsafe void UpdateMetrics(double fps, double vbs, ulong frames)
        {
            if (!SystemMetrics.Enabled) return;
            gs.SetMetrics(SystemMetrics.Build(vbs, fps, frames, limit, cpu.Jammed, cpuSpeed));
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

        public Program(GraphicsSystem graphics)
        {
            Grpc = new Debugger.Grpc(this);
            instance = this;
            gs = graphics;
        }
        public void SetFpsLimit(bool enabled) => limit = enabled;

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.NES, "Nintendo", loadedGameFile));

        public void ApplyLiveSettings(bool fpsLimit)
        {
            limit = fpsLimit;
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Nintendo"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Nintendo"));
            bus.controllers.keyboard.LoadBindings();
            GameConsole.Audio.SetConsoleVolume("Nintendo");
        }

        public string ReadError() => ErrorMessageString;

        public void Init()
        {
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Nintendo", "SaveStates"));
            Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", "Nintendo", "RomData"));

            if (bus != null) return;
            ErrorMessageString = string.Empty;
            bus = new Bus();
            cpu = new MainCPU(bus);
            cpu.Init();
            Debugger.Debugger.cpu = cpu;
            Debugger.MemoryWatches.Init();
            SidePanel = new SidePanel("Nintendo Panel", "NES");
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
                else CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Stop);
            });
            SidePanel.AddButton("Restart", "\uE72C", "Restart", 2, SidePanel.Alignment.Top, () =>
            {
                if (paused)
                    CrossThreadCMD.SendUI("restart");
                else
                    CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restart);
            });

            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.SetSaveStateConsole("Nintendo");
            SidePanel.AddConsoleButtons("Nintendo");
            SidePanel.AddStateButton("Metrics",
            [
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new SidePanel.ButtonState("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);
            SidePanel.AddStateButton("Zapper",
            [
                new SidePanel.ButtonState("Resources/SidePanel/NESZapperDisabled.png", "Enable NES Zapper", () => SetZapper(true)),
                new SidePanel.ButtonState("Resources/SidePanel/NESZapperEnabled.png", "Disable NES Zapper", () => SetZapper(false))
            ], Settings.GetString("zapper_enabled", "Nintendo") == "1" ? 1 : 0, 4, SidePanel.Alignment.Center);

            bus.apu.Output = GameConsole.Audio.Push;
            renderer = new PPUVulkan(gs, bus.ppu);
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Nintendo"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Nintendo"));
            if (ShaderBuild.Of("NES", 2, renderer.Init) < 0)
            {
                ErrorMessageString = "NES Vulkan initialization failed: " + renderer.ErrorContext;
                renderer.Dispose();
                renderer = null!;
            }
        }

        public bool LoadGame(string romFile)
        {
            if (bus == null)
            {
                ErrorMessageString = "NES hardware is not initialized.";
                return false;
            }
            if (bus.cartridge.Load(romFile) < 0)
            {
                ErrorMessageString = bus.cartridge.Error;
                return false;
            }
            if (renderer != null) ErrorMessageString = string.Empty;
            paused = false;
            loadedGameFile = romFile;
            return true;
        }

        public bool LoadFile(string exeFile)
        {
            ErrorMessageString = "NES executable loading is not supported; load an iNES ROM cartridge.";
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
                ErrorMessageString = "Nintendo save-state slot is missing: " + slot;
                return false;
            }
            if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.LoadState, statePath))
            {
                ErrorMessageString = "Nintendo save-state load command is pending.";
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
            bus.cartridge.Flush();
            return 0;
        }

        public int Start()
        {
            if (bus == null || cpu == null || renderer == null)
            {
                if (ErrorMessageString.Length == 0) ErrorMessageString = "NES CPU, bus, or Vulkan renderer is unavailable.";
                return -2;
            }
            if (bus.cartridge.PRGSize == 0)
            {
                ErrorMessageString = "No NES cartridge is loaded.";
                return -2;
            }
            if (!paused)
            {
                UnifiedMemory.Clear(Memory.MemoryLayout.TOTAL);
                bus.cartridge.ChangeSave();
                bus.Reset();
                cpu.Reset();
                renderer.Reset();
                Debugger.Debugger.ReapplyBreakpoints();
            }
            renderer.SetGraphicsMode(Settings.GetString("graphics_mode", "Nintendo"));
            renderer.SetOutputSize(Settings.GetString("output_size", "Nintendo"));
            if (renderer.Activate() < 0)
            {
                ErrorMessageString = "NES Vulkan presentation failed: " + renderer.ErrorContext;
                return -2;
            }
            paused = false;
            bus.controllers.keyboard.LoadBindings();
            gs.LinkResize(renderer.Resize);
            gs.LinkInput(bus.controllers.keyboard.KeyDown, bus.controllers.keyboard.KeyUp, InputLost, MouseInput);
            SetZapper(Settings.GetString("zapper_enabled", "Nintendo") == "1", persist: false);
            if (GameConsole.Audio.Init(32768) < 0)
            {
                ErrorMessageString = "NES audio output initialization failed.";
                gs.ClearConsoleCallbacks();
                renderer.Stop();
                return -2;
            }
            GameConsole.Audio.Clear();
            bus.apu.Volume = 100;
            GameConsole.Audio.SetConsoleVolume("Nintendo");
            SidePanel.SetButtonState("Volume", 0);
            limit = Settings.GetString("fps_limiter_enabled", "Nintendo") != "0";
            gs.SetCaptionPlaying("[NES] " + bus.cartridge.Title);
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
            long startCycles = bus.Cycles;
            ulong frames = bus.ppu.Frames;
            long rateTime = origin;
            ulong rateFrames = frames;
            string commandFile;
            int result;
            long target;
            long now;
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
                            System.IO.File.WriteAllBytes(System.IO.Path.ChangeExtension(commandFile, ".Palette.bin"), new ReadOnlySpan<byte>(bus.ram.Palette, Memory.RAM.SIZE_Palette));
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "NES memory dump saved: " + commandFile + " (and component files).");
                        }
                        catch (System.IO.IOException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "NES memory dump failed: " + ex.Message + " (" + commandFile + ")"); }
                        catch (UnauthorizedAccessException ex) { ConsoleOutput.PrintLine(ConsoleColor.Red, "NES memory dump access denied: " + ex.Message + " (" + commandFile + ")"); }
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.SaveState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, true))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "NES state saved: " + commandFile);
                        }
                        else
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "NES state save failed: " + commandFile);
                        origin = Stopwatch.GetTimestamp();
                        startCycles = bus.Cycles;
                        frames = bus.ppu.Frames;
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.LoadState:
                    {
                        commandFile = CrossThreadCMD.GameMSG;
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        if (CrossThreadCMD.TransferState(this, commandFile, false))
                        {
                            ConsoleOutput.PrintLine(ConsoleColor.Green, "NES state loaded: " + commandFile);
                        }
                        else
                            ConsoleOutput.PrintLine(ConsoleColor.Red, "NES state load failed: " + commandFile);
                        origin = Stopwatch.GetTimestamp();
                        startCycles = bus.Cycles;
                        frames = bus.ppu.Frames;
                        continue;
                    }
                    case (int)CrossThreadCMD.CMD.Pause:
                    {
                        CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                        paused = true;
                        GameConsole.Audio.Clear();
                        bus.cartridge.Flush();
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
                        bus.cartridge.Flush();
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
                if (result < 0)
                {
                    if (result == CPU.CPU.BreakPointOperation)
                        return PauseEmulator();
                    ErrorMessageString = $"NES CPU halted on unsupported opcode at PC 0x{cpu.PC:X4}.";
                    return result;
                }
                if (renderer.Result < 0)
                {
                    ErrorMessageString = "NES Vulkan renderer failed: " + renderer.ErrorContext;
                    return -2;
                }
                if (frames == bus.ppu.Frames) continue;
                frames = bus.ppu.Frames;
                CheatEngine.ExecEngine();
                now = Stopwatch.GetTimestamp();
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
                if (!limit || second == 0) { wasLimited = false; continue; }
                if (!wasLimited)
                {
                    origin = Stopwatch.GetTimestamp();
                    startCycles = bus.Cycles;
                    wasLimited = true;
                }
                target = origin + (bus.Cycles - startCycles) * second / CPUFrequency;
                now = Stopwatch.GetTimestamp();
                // A stale limiter target must never trap the emulation thread in an unbounded spin.
                if (target > now && target - now <= second / 30)
                {
                    while (limit && Turbo.Holds(target, second))
                        Thread.SpinWait(16);
                }
                else if (target - now > second / 30 || now - target > Stopwatch.Frequency / 10)
                {
                    origin = now;
                    startCycles = bus.Cycles;
                }
            }
        }

        internal void SetZapper(bool enabled, bool persist = true)
        {
            bus.controllers.ZapperEnabled = enabled;
            bus.controllers.ReleaseZapper();
            PPUVulkan cursorRenderer = renderer;
            gs.LinkGameCursor(enabled ? (x, y) => cursorRenderer.MapPointer(x, y, out _, out _) : null);
            if (persist) Settings.SetValue("zapper_enabled", enabled ? "1" : "0", "Nintendo");
            SidePanel.SetButtonState("Zapper", enabled ? 1 : 0);
        }

        private void InputLost()
        {
            bus.controllers.keyboard.InputLost();
            bus.controllers.ReleaseZapper();
        }

        private void MouseInput(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
        {
            if (!bus.controllers.ZapperEnabled) return;
            if (message == 0x02A3 || message == 0x0215) // pointer left / capture lost
            {
                bus.controllers.AimZapper(-1, -1);
                return;
            }
            if (message != 0x0200 && message != 0x0201 && message != 0x0202 && message != 0x0203)
                return;
            if (message == 0x0200) // track the pointer leaving the game window
            {
                var tracking = new TRACKMOUSEEVENT { cbSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf<TRACKMOUSEEVENT>(), dwFlags = 2, hwndTrack = hwnd };
                TrackMouseEvent(ref tracking);
            }
            long packed = lParam.ToInt64();
            int clientX = (short)(packed & 0xFFFF);
            int clientY = (short)((packed >> 16) & 0xFFFF);
            if (renderer.MapPointer(clientX, clientY, out int x, out int y))
                bus.controllers.AimZapper(x, y);
            else
                bus.controllers.AimZapper(-1, -1);

            if (message == 0x0201 || message == 0x0203) // left click / double-click
                bus.controllers.PullZapperTrigger();
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        private struct TRACKMOUSEEVENT
        {
            public uint cbSize, dwFlags;
            public IntPtr hwndTrack;
            public uint dwHoverTime;
        }

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tracking);

        public void Stop()
        {
            bus?.cartridge.Flush();
            GameConsole.Audio.Stop();
            gs.ClearConsoleCallbacks();
            renderer?.Stop();
            paused = false;
            SetMetricsVisible(false);
            gs.SetCaptionPlaying(string.Empty);
            gs.SetCaptionRates(string.Empty);
        }

        public void TearDown()
        {
            Debugger.Debugger.cpu = null;
            if (bus == null) return;
            bus.cartridge.Flush();
            gs.ClearConsoleCallbacks();
            renderer?.Dispose();
            renderer = null!;
            cpu.Dispose();
            cpu = null!;
            bus = null!;
        }
    }

    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui)
        {
            GameConsole.RegisterBackend(Consoles.NES, () => new Program(graphics), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.NES, "Nintendo", "Console-07.png", new PX86.Menus.ConsoleSettings.Nintendo(),
            [
                new ConsoleMenuAction("Play", "play_rom", 4),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 4)
            ], "Console-Default-NES.png");
        }
    }
}
