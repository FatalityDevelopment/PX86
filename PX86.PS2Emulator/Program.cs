using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using PX86;
using PX86.Menus.ConsoleSettings;
using PX86.PS2Emulator.EE;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.HWController.SIO2;
using PX86.PS2Emulator.IOP;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.Memory.HLE;
using PX86.PS2Emulator.VU.VU0;
using PX86.PS2Emulator.VU.VU1;
using JITx86 = PX86.PS2Emulator.EE.JITx86;

namespace PX86.PS2Emulator
{
    public sealed unsafe partial class Program : IConsoleBackend, IConsoleDebugger
    {
        public static Program instance;
        public PX86.Grpc.GrpcAdapter Grpc => debugger;
        private readonly Debugger.Grpc debugger;

        private const string ConsoleName = "Playstation 2";
        private const int EECycleLimit = 2048;
        private const int IOPCycleLimit = EECycleLimit / 8;

        private readonly GraphicsSystem graphics;
        private readonly OSMode osMode;
        internal EE.EE ee = null!;
        private IOP.IOP iop = null!;
        private VU0 vu0 = null!;
        private VU1 vu1 = null!;
        private HWController.HWController hw = null!;
        private PS2Vulkan renderer = null!;
        public bool VideoLost => renderer?.vkRenderer?.WorkerFailed == true;
        private readonly Dictionary<string, string> appliedSettings = new(StringComparer.OrdinalIgnoreCase);

        private bool fastBootEnabled = false;
        private int fastBootMode = 0;
        private bool initialized;
        internal volatile bool paused;
        private bool workerPaused;
        internal volatile bool running;
        internal volatile bool settingsPending;
        private bool eeRecompiler = true;
        // EE cycles the IOP has yet to run for; negative when it ran past its share.
        private long iopOwed;
        internal bool iopRecompiler = true;
        private bool expansionEnabled;
        private byte[] expansionKernel = [];
        private bool expansionKernelValid = true;
        private bool expansionInitialized;
        // The BIOS file in use, or StateBios.
        private string biosPath = string.Empty;
        private const string StateBios = "save state";
        internal string gameFile = string.Empty;
        internal string gameTitle = string.Empty;
        private string pendingState = string.Empty;
        private string error = string.Empty;

        public SidePanel SidePanel { get; private set; } = null!;

        bool IConsoleBackend.TransferState(string path, bool save) =>
            save ? SaveStates.SaveState.Save(path) : LoadStateKeepingHostSettings(path);

        public Program(GraphicsSystem graphics, OSMode osMode)
        {
            debugger = new Debugger.Grpc(this);
            instance = this;
            this.graphics = graphics;
            this.osMode = osMode;
            Settings.ConsoleSettingsUpdated += OnConsoleSettingsUpdated;
        }

        private void OnConsoleSettingsUpdated(string console)
        {
            if (string.Equals(console, ConsoleName, StringComparison.OrdinalIgnoreCase))
                settingsPending = true;
        }

        public string ReadError() => error;

        public int CheckProcessor() => RuntimeInformation.ProcessArchitecture == Architecture.X64 && OperatingSystem.IsWindows() ? 0 : -3;

        public void Init()
        {
            ConsoleOutput.PrintLine(ConsoleColor.Green, "[PS2] Initializing...");
            if (initialized)
                return;

            error = string.Empty;
            if (hw == null)
                CreateMachine();
            int rendererResult = ShaderBuild.Of("PS2", 60, renderer.Init);

            SidePanel = new SidePanel(ConsoleName, "PS2");
            SetupSidePanel();
            if (rendererResult < 0 || renderer.vkRenderer == null)
            {
                error = "PS2 Vulkan initialization failed during Init(). See the preceding [VULKAN] error for details.";
                return;
            }

            initialized = true;
            ApplyLiveSettings(Settings.GetString("fps_limiter_enabled", ConsoleName) != "0");
            ConsoleOutput.PrintLine(ConsoleColor.Green, "[PS2] Hardware initialized.");
        }

        // The game closed: the compiled VU programs go, as the next launch starts without them
        // anyway. The renderer stays: making a new one would hold up a relaunch.
        public void ReleaseMemory()
        {
            if (!initialized) return;
            hw.vif.Reset();
            // The console's large memory is native: compacting has few fixed arrays to write, and
            // only this returns the heap a game grew.
            GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
        }

        private void CreateMachine()
        {
            HLE_Ram.Initialize();

            ee = new EE.EE();
            ee.Init();
            // A new machine has its own tables: the watches take their pages again.
            Debugger.MemoryWatches.Rebind();

            iop = new IOP.IOP();
            iop.Init();

            vu0 = new VU0();
            VU0.instance = vu0;
            vu0.Init(ref ee);
            ee.LinkVectorUnit0(ref vu0);

            vu1 = new VU1();
            VU1.instance = vu1;
            vu1.Init(ref ee);
            ee.LinkVectorUnit1(ref vu1);

            hw = new HWController.HWController(ref ee, ref iop);
            hw.ipu.SwitchMode(1);
            iop.LinkHWController(hw);
            Vif.LinkVU(vu0, vu1);
            SystemMetrics.Link(ee, iop, vu0, vu1);

            renderer = new PS2Vulkan(graphics);
            renderer.linkEE(ref ee);
            renderer.linkIOP(ref iop);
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
            SidePanel.AddButton("SaveState", "Resources/SidePanel/SaveState.png", "Save State", 3, PX86.SidePanel.Alignment.Top, () => SidePanel.ShowStatePanel());
            SidePanel.AddStateButton("Metrics",
            [
                new("Resources/SidePanel/MetricsOff.png", "Show Metrics", () => SetMetricsVisible(true)),
                new("Resources/SidePanel/MetricsOn.png", "Hide Metrics", () => SetMetricsVisible(false))
            ], 0, 1, PX86.SidePanel.Alignment.Bottom);
            SidePanel.SetSaveStateConsole(ConsoleName);
            SidePanel.AddConsoleButtons(ConsoleName);
            SidePanel.AddButton("SwapDisc", "Resources/SidePanel/SwapDisc.png", "Swap Disc", 4, PX86.SidePanel.Alignment.Top, SidePanel.ShowDiscSwap);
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
                graphics.ShowMetrics();
            else
                graphics.HideMetrics();
            SidePanel.SetButtonState("Metrics", visible ? 1 : 0);
        }

        // Start with the same PS2 defaults shown in the settings UI, then apply
        // saved values on top. Defaults are not written over the user's file.
        internal static Dictionary<string, string> ReadConsoleSettings()
        {
            Dictionary<string, string> values = Settings.GetAllValuesFromString(Playstation2.DefaultSettings);
            foreach ((string key, string value) in Settings.GetAllValues(ConsoleName))
                values[key] = value;
            return values;
        }

        private static string Setting(Dictionary<string, string> values, string name, string fallback = "") =>
            values.TryGetValue(name, out string? value) ? value : fallback;

        private static bool Enabled(Dictionary<string, string> values, string name, bool fallback = false) =>
            Setting(values, name, fallback ? "1" : "0") == "1";

        private bool Changed(Dictionary<string, string> values, params string[] keys)
        {
            foreach (string key in keys)
            {
                if (!appliedSettings.TryGetValue(key, out string? oldValue) ||
                    oldValue != Setting(values, key))
                    return true;
            }
            return false;
        }

        // Cards changed on disk from the menu are read again at the next launch.
        private static readonly int[] editedCards = new int[2];
        internal static void CardEdited(int slot) => Volatile.Write(ref editedCards[slot], 1);
        internal static bool InUse => instance is { } console && (console.running || console.paused);

        internal static string AbsolutePath(string path) =>
            string.IsNullOrWhiteSpace(path) ? string.Empty : Path.GetFullPath(path, AppContext.BaseDirectory);

        // The original standalone Program owns BIOS/expansion file loading.
        // Keep this cold-path function here; it is not an emulated memory subsystem.
        private static bool LoadFile(string path, Span<byte> destination, int offset = 0)
        {
            if (!File.Exists(path))
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"File not found: {path}");
                return false;
            }

            if (offset < 0 || offset > destination.Length)
                return false;

            byte[] data = File.ReadAllBytes(path);
            if (data.Length > destination.Length - offset)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"File exceeds memory region: {path}");
                return false;
            }

            data.AsSpan().CopyTo(destination.Slice(offset));
            return true;
        }

        private bool LoadBios(string selectedPath)
        {
            biosPath = string.Empty;
            if (string.IsNullOrWhiteSpace(selectedPath))
            {
                error = "Select a PlayStation 2 BIOS in the console settings.";
                return false;
            }

            string file = AbsolutePath(selectedPath);
            if (!File.Exists(file) || new FileInfo(file).Length > RAM.SIZE_ROM0)
            {
                error = "PlayStation 2 BIOS not found or exceeds ROM0: " + file;
                return false;
            }

            RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0).Clear();
            ConsoleOutput.PrintLine(ConsoleColor.White, $"Loading '{Path.GetFileName(file)}'...");
            if (!LoadFile(file, RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0)))
            {
                error = "Unable to load PlayStation 2 BIOS: " + file;
                return false;
            }

            foreach ((string extension, uint[] memory) in new (string, uint[])[]
            {
                (".ROM1", RAM.ROM1), (".ROM2", RAM.ROM2),
                (".EROM", RAM.EROM), (".NVM", RAM.NVM)
            })
            {
                string sidecar = Path.ChangeExtension(file, extension);
                Array.Clear(memory);
                if (File.Exists(sidecar))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.White, $"Loading '{Path.GetFileName(sidecar)}'...");
                    if (!LoadFile(sidecar, MemoryMarshal.AsBytes(memory.AsSpan())))
                    {
                        error = "Unable to load BIOS sidecar: " + sidecar;
                        return false;
                    }
                }
            }

            hw.FILEIO.Reset();
            if (hw.cdvd.InitializeNvram(Path.ChangeExtension(file, ".MEC")))
                ConsoleOutput.PrintLine(ConsoleColor.Green, "CDVD NVRAM initialized from BIOS sidecar.");
            else
                ConsoleOutput.PrintLine(ConsoleColor.Yellow, "CDVD NVRAM using default configuration.");
            hw.cdvd.ShowConsoleIDs();
            biosPath = file;
            error = string.Empty;
            return true;
        }

        internal static readonly int BiosStateSize =
            (int)RAM.SIZE_ROM0 + (int)RAM.SIZE_ROM1 + (int)RAM.SIZE_ROM2 + (int)RAM.SIZE_EROM + sizeof(uint);

        // The console's ROMs and its mechacon version (its NVRAM belongs to the drive).
        internal byte[] DumpBios()
        {
            byte[] data = new byte[BiosStateSize];
            int offset = 0;
            RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0).CopyTo(data);
            offset += (int)RAM.SIZE_ROM0;
            foreach (uint[] rom in (ReadOnlySpan<uint[]>)[RAM.ROM1, RAM.ROM2, RAM.EROM])
            {
                Buffer.BlockCopy(rom, 0, data, offset, rom.Length * 4);
                offset += rom.Length * 4;
            }
            BitConverter.TryWriteBytes(data.AsSpan(offset), hw.cdvd.MechaconVersion);
            return data;
        }

        // A save state continues on the BIOS it was made with, before its processors and drive are
        // restored. The next launch takes the settings' again.
        internal void RestoreBios(byte[] data)
        {
            int offset = (int)RAM.SIZE_ROM0;
            uint mechacon = BitConverter.ToUInt32(data, BiosStateSize - sizeof(uint));
            // By ROM0: programs write to the other ROMs' addresses, and those keep it.
            bool same = mechacon == hw.cdvd.MechaconVersion && data.AsSpan(0, offset).SequenceEqual(RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0));
            foreach (uint[] rom in (ReadOnlySpan<uint[]>)[RAM.ROM1, RAM.ROM2, RAM.EROM])
            {
                Buffer.BlockCopy(data, offset, rom, 0, rom.Length * 4);
                offset += rom.Length * 4;
            }
            if (same) return;
            // The NVRAM file is the replaced BIOS's own.
            hw.cdvd.ReleaseNvramFile();
            data.AsSpan(0, (int)RAM.SIZE_ROM0).CopyTo(RAM.Bytes(RAM.ROM0, RAM.SIZE_ROM0));
            hw.FILEIO.Reset();
            hw.cdvd.SelectBios(mechacon);
            ee.ResetCache(ee.EE_ROM0_JitCache);
            ee.ResetCache(ee.EE_ROM0_Cache, ee.EE_ROM0_XCache);
            iop.ResetCache(iop.IOP_ROM0_JitCache);
            iop.ResetCache(iop.IOP_ROM0_Cache, iop.IOP_ROM0_XCache);
            biosPath = StateBios;
        }

        // Device configuration is applied during Init or at the scheduler boundary
        // following a committed PX86 settings change; never from Start().
        internal void LoadSettings(bool coldStart = false)
        {
            // First: what is asked for from here on is for the next time.
            settingsPending = false;
            debugger.BeginWork();
            Dictionary<string, string> values = ReadConsoleSettings();

            // Internal resolution: the GS renderer applies a change between frames.
            PX86.PS2Emulator.GS.Vulkan.VkSurfaceCache.RequestedRenderScale =
                PX86.Menus.ConsoleSettings.Playstation2.RenderScaleOf(Setting(values, "render_size"));
            PX86.PS2Emulator.GS.Vulkan.VkSurfaceCache.RequestedRenderLines =
                PX86.Menus.ConsoleSettings.Playstation2.RenderLinesOf(Setting(values, "render_size"));

            string selectedBios = AbsolutePath(Setting(values, "bios_file"));
            // The ROMs of a running or paused machine stay (a restart arrives here still running).
            if (selectedBios != biosPath && (coldStart || !running && !paused))
                LoadBios(selectedBios);

            if (Changed(values, "console_id_override", "console_id_override_enabled") &&
                Enabled(values, "console_id_override_enabled"))
            {
                string text = Setting(values, "console_id_override").Replace("-", "").Replace(" ", "");
                if (text.Length == 16 && IsHex(text))
                    hw.cdvd.ChangeConsoleID(Convert.FromHexString(text));
                else
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Invalid console ID override.");
            }

            if (Changed(values, "ilink_id_override", "ilink_id_override_enabled") &&
                Enabled(values, "ilink_id_override_enabled"))
            {
                string text = Setting(values, "ilink_id_override").Replace("-", "").Replace(" ", "");
                if (text.Length == 16 && IsHex(text))
                    hw.cdvd.ChangeILinkID(Convert.FromHexString(text));
                else
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Invalid iLink ID override.");
            }

            expansionEnabled = Enabled(values, "expansion_packs_enabled");
            if (Changed(values, "expansion_packs_enabled", "bios_expansion_pack_file"))
            {
                expansionKernel = [];
                expansionKernelValid = true;
                string kernelPath = AbsolutePath(Setting(values, "bios_expansion_pack_file"));
                if (expansionEnabled && kernelPath.Length != 0)
                {
                    if (!File.Exists(kernelPath))
                    {
                        error = "PS2 expansion kernel not found: " + kernelPath;
                        expansionKernelValid = false;
                    }
                    else
                    {
                        FileInfo kernelFile = new FileInfo(kernelPath);
                        if (kernelFile.Length > RAM.SIZE_EE_EXPANSION_RAM)
                        {
                            error = "PS2 expansion kernel exceeds RAM: " + kernelPath;
                            expansionKernelValid = false;
                        }
                        else
                        {
                            expansionKernel = File.ReadAllBytes(kernelPath);
                        }
                    }
                }
            }
            bool eeCompiled = Setting(values, "ee_execution", "Recompiler") == "Recompiler";
            // A traced CPU is interpreted meanwhile.
            eeRecompiler = eeCompiled & !Debugger.ExecutionTrace.Apply(0, ref ee.BreakpointCount, (running || paused) && ee.runState->isBranching != 0);
            PS2Vulkan.DownloadsMayWait = eeRecompiler;
            ee.Recompile = eeRecompiler;
            // A running EE takes the mode at once: the interpreter's caches with it.
            if (running) ee.SetInterpreterCaches(!eeRecompiler);
            // Opt-in, inexact: a change drops the VU programs compiled under the other setting.
            hw.vif.SetVuFastMath(Enabled(values, "vu_fast_math"));
            iopRecompiler = Setting(values, "iop_execution", "Recompiler") == "Recompiler" &
                !Debugger.ExecutionTrace.Apply(1, ref iop.BreakpointCount, (running || paused) && iop.runState->isBranching != 0);
            if (running) iop.SetInterpreterCaches(!iopRecompiler);
            // A trace starting on a running console counts as breakpoints.
            if (ee.CachesLive && (ee.BreakpointCount | iop.BreakpointCount) != 0) MemoryLayout.CommitBreakpoints();

            if (Changed(values, "vu0_execution", "vu0_recompiler", "vu1_execution", "vu1_recompiler",
                "vu1_threaded", "vu0_chain_from_ee", "vu1_chain_from_ee", "vif_execution", "ee_execution"))
            {
                int mode0 = Setting(values, "vu0_execution", "Recompiler") != "Recompiler" ? 0 :
                    Setting(values, "vu0_recompiler", "smartV2") == "smartV2" ? 3 : 1;
                int mode1 = Setting(values, "vu1_execution", "Recompiler") != "Recompiler" ? 0 :
                    Setting(values, "vu1_recompiler", "smartV2") == "smartV2" ? 3 : 1;
                hw.vif.vu1ThreadMode = false;
                hw.vif.SetVuMode(mode0, mode1);
                hw.vif.vu1ThreadMode = mode1 != 0 && Enabled(values, "vu1_threaded");
                hw.vif.vifNativeMode = Setting(values, "vif_execution", "Native") == "Native";
                bool chain0 = eeCompiled && mode0 != 0 && Enabled(values, "vu0_chain_from_ee");
                bool chain1 = eeCompiled && mode1 != 0 && !hw.vif.vu1Threaded && Enabled(values, "vu1_chain_from_ee");
                JITx86.RebuildChain(chain0, chain1, hw.vif.vifNativeMode);
            }

            hw.spu2.x86Mode = Setting(values, "spu2_execution", "Native") == "Native";
            hw.cdvd.SetSeekTime(Enabled(values, "fast_disc_seek", true) ? 0u :
                uint.TryParse(Setting(values, "disc_seek_time"), out uint seekTime) ? seekTime : 100u);
            ee.Setx86Limit(EECycleLimit / 8);
            iop.Setx86Limit(IOPCycleLimit / 8);

            for (int slot = 0; slot < 2; slot++)
            {
                string prefix = slot == 0 ? "mc0" : "mc1";
                bool edited = Interlocked.Exchange(ref editedCards[slot], 0) != 0;
                if (!Changed(values, prefix + "_path", prefix + "_mode") && !edited)
                    continue;

                string path = AbsolutePath(Setting(values, prefix + "_path"));
                bool hadCard = (running || paused) && hw.sio2.memoryCards[slot, 0].HasCard;
                if (path.Length == 0)
                    hw.sio2.memoryCards[slot, 0].ConfigureStorage(string.Empty, false);
                else if (Setting(values, prefix + "_mode", "Folder Mode") == "Folder Mode")
                    hw.sio2.memoryCards[slot, 0].SetMCDir(path);
                else
                    hw.sio2.memoryCards[slot, 0].SetMCImage(path);
                // Another card: the console sees by its terminator that it has not been asked before.
                hw.sio2.memoryCards[slot, 0].Reset();
                if (hadCard) hw.sio2.memoryCards[slot, 0].Swap();
            }

            if (Changed(values, "host_path"))
            {
                string hostPath = AbsolutePath(Setting(values, "host_path"));
                if (!hw.FILEIO.SetHostFolder(hostPath))
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Host directory not found: " + hostPath);
            }

            if (Changed(values, "usb_keyboard_enabled", "usb_storage_path", "usb_storage_mode", "usb_storage_size", "usb_storage_read_only"))
                Usb.Configure(Enabled(values, "usb_keyboard_enabled", true),
                    AbsolutePath(Setting(values, "usb_storage_path")),
                    Setting(values, "usb_storage_mode", "Folder Mode") == "Folder Mode",
                    (long)Playstation2.SizeOf(Setting(values, "usb_storage_size", "1 GB"), "1 GB"),
                    Enabled(values, "usb_storage_read_only"), running || paused);

            if (Changed(values, "dev9_network_enabled", "dev9_hdd_mode", "dev9_hdd_path", "dev9_hdd_size"))
            {
                bool network = Enabled(values, "dev9_network_enabled", true);
                string hddPath = AbsolutePath(Setting(values, "dev9_hdd_path"));
                hw.dev9.CloseLan();
                hw.dev9.Configure(false, network);
                if (hddPath.Length != 0)
                {
                    if (Setting(values, "dev9_hdd_mode", "Folder Mode") == "Folder Mode")
                        hw.dev9.AttachHddFolder(hddPath, (uint)(Playstation2.SizeOf(Setting(values, "dev9_hdd_size", "40 GB"), "") / 512));
                    else
                        hw.dev9.AttachHddImage(hddPath);
                }
                if (network)
                    hw.dev9.OpenLan(); // DEV9's active backend is NAT/socket only.
            }

            foreach ((string key, string value) in values)
                appliedSettings[key] = value;
            debugger.EndWork();
        }

        private static bool IsHex(string text)
        {
            foreach (char c in text)
                if (!Uri.IsHexDigit(c))
                    return false;
            return true;
        }

        // A save state carries HLE RAM, and with it the host's FPS-limiter flag as it was when
        // the state was saved: loading one switched the limiter back on whatever the setting
        // says now. The flag is the host's, not the guest's -- it survives the load.
        private bool LoadStateKeepingHostSettings(string path)
        {
            bool fpsLimit = HLE_Ram.Registers->LimitFPS;
            bool loaded = SaveStates.SaveState.Load(path);
            HLE_Ram.Registers->LimitFPS = fpsLimit;
            Debugger.MemoryWatches.ResetStop();
            return loaded;
        }

        public void ApplyPatches() => CheatEngine.Load(PatchFile.Selected(Consoles.PS2, ConsoleName, gameFile));

        public void SetFpsLimit(bool enabled)
        {
            if (initialized)
                HLE_Ram.Registers->LimitFPS = enabled;
        }

        public void ApplyLiveSettings(bool fpsLimit)
        {
            if (!initialized)
                return;

            HLE_Ram.Registers->LimitFPS = fpsLimit;
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            KeyboardPad.ClearPressed();
            KeyboardPad.ResetBindings();

            Dictionary<string, string> values = ReadConsoleSettings();
            (PadControl Control, string Key)[] bindings =
            [
                (PadControl.L1, "l1"), (PadControl.L2, "l2"), (PadControl.L3, "l3"),
                (PadControl.R1, "r1"), (PadControl.R2, "r2"), (PadControl.R3, "r3"),
                (PadControl.Select, "select"), (PadControl.Start, "start"),
                (PadControl.AnalogButton, "analog"), (PadControl.Triangle, "triangle"),
                (PadControl.Circle, "circle"), (PadControl.Cross, "cross"),
                (PadControl.Square, "square"), (PadControl.DPadUp, "dpad_up"),
                (PadControl.DPadRight, "dpad_right"), (PadControl.DPadDown, "dpad_down"),
                (PadControl.DPadLeft, "dpad_left"), (PadControl.LeftStickUp, "left_stick_up"),
                (PadControl.LeftStickDown, "left_stick_down"), (PadControl.LeftStickLeft, "left_stick_left"),
                (PadControl.LeftStickRight, "left_stick_right"), (PadControl.RightStickUp, "right_stick_up"),
                (PadControl.RightStickDown, "right_stick_down"), (PadControl.RightStickLeft, "right_stick_left"),
                (PadControl.RightStickRight, "right_stick_right")
            ];
            foreach ((PadControl control, string name) in bindings)
            {
                string key = Setting(values, "key_" + name);
                if (key.Length == 0)
                    continue;
                if (key.StartsWith("Num", StringComparison.OrdinalIgnoreCase) && key.Length == 4 && char.IsDigit(key[3]))
                    key = "NumPad" + key[3];
                else if (key.StartsWith("VK", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(key.AsSpan(2), System.Globalization.NumberStyles.HexNumber, null, out int vk))
                    key = KeyboardPadKeyNames.FromWindowsKey(vk, 0, false) ?? key;
                KeyboardPad.Bind(control, key);
            }
            bool useUsb = Enabled(values, "usb_keyboard_enabled", true) &&
                Setting(values, "usb_keyboard_mode") == "Virtual Keyboard";
            KeyboardPad.SetInputMode(useUsb ? KeyboardInputMode.UsbKeyboard : KeyboardInputMode.Controller);
            int leftLevel = int.TryParse(Setting(values, "left_stick_input_level"), out int ll) ? ll : 100;
            int rightLevel = int.TryParse(Setting(values, "right_stick_input_level"), out int rl) ? rl : 100;
            int leftPartial = int.TryParse(Setting(values, "left_stick_partial_level"), out int lp) ? lp : 50;
            int rightPartial = int.TryParse(Setting(values, "right_stick_partial_level"), out int rp) ? rp : 50;
            KeyboardPad.ConfigureSticks(leftLevel, rightLevel,
                Setting(values, "key_left_stick_partial", "Shift"), leftPartial,
                Setting(values, "key_right_stick_partial", "Shift"), rightPartial,
                Enabled(values, "usb_keyboard_enabled", true) &&
                    Setting(values, "usb_keyboard_mode") == "Hot-Key Swap Inputs"
                    ? Setting(values, "usb_keyboard_hotkey", "Ctrl+F12") : string.Empty);
            settingsPending = true;
            if (!running)
                LoadSettings();
        }

        private string mountedDiscPath = string.Empty;
        public string? MountedDiscPath => initialized ? mountedDiscPath : null;
        public bool LiveControlsPaused => paused;

        public bool SwapDisc(string file, bool eject)
        {
            if (!initialized || (!eject && string.IsNullOrWhiteSpace(file))) return false;
            if (!hw.cdvd.SwapDisc(file, eject))
            {
                error = "Unable to mount PlayStation 2 disc: " + file;
                return false;
            }
            mountedDiscPath = file;
            return true;
        }

        public bool LoadGame(string file)
        {
            if (!initialized || string.IsNullOrWhiteSpace(file))
                return false;

            hw.cdvd.SetIso(file);
            if (!hw.cdvd.HasDisc)
            {
                mountedDiscPath = string.Empty;
                error = "Failed to mount PlayStation 2 disc: " + file;
                return false;
            }

            gameFile = file;
            mountedDiscPath = file;
            gameTitle = string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE)
                ? Path.GetFileNameWithoutExtension(file) : CrossThreadCMD.UI_GAME_TITLE;
            paused = false;
            error = string.Empty;
            return true;
        }

        public bool EjectGame()
        {
            if (!initialized)
            {
                error = "PS2 hardware has not been initialized.";
                return false;
            }

            hw.cdvd.SetIso(string.Empty);
            if (hw.cdvd.HasDisc)
            {
                error = "Unable to eject the PlayStation 2 disc.";
                return false;
            }

            gameFile = string.Empty;
            mountedDiscPath = string.Empty;
            error = string.Empty;
            return true;
        }

        public bool LoadFile(string file)
        {
            error = "ELF launch requires FastStart(file, 1).";
            return false;
        }

        private static string StateDirectory(string game)
        {
            string name = Path.GetFileName(game);
            if (string.IsNullOrWhiteSpace(name))
                return string.Empty;
            string hash = Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(name)));
            return Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, "SaveStates", hash);
        }

        internal static string StatePath(string game, int slot)
        {
            if (slot < 0 || slot >= 10)
                return string.Empty;
            string directory = StateDirectory(game);
            return directory.Length == 0 ? string.Empty : Path.Combine(directory, $"Slot{slot}.sav");
        }

        public (int Slot, string Name)[] GetSaveStateSlots(string game)
        {
            List<(int Slot, string Name)> slots = new();
            for (int i = 0; i < 10; i++)
            {
                if (File.Exists(StatePath(game, i)))
                    slots.Add((i, $"Slot {i}"));
            }
            return slots.ToArray();
        }

        public int GetSelectedSaveStateSlot(string game)
        {
            string directory = StateDirectory(game);
            if (directory.Length == 0)
                return -1;
            string file = Path.Combine(directory, "Slots.cfg");
            if (File.Exists(file) && int.TryParse(File.ReadAllText(file), out int slot) &&
                File.Exists(StatePath(game, slot)))
                return slot;
            return -1;
        }

        public bool SelectSaveStateSlot(string game, int slot)
        {
            string state = StatePath(game, slot);
            if (!File.Exists(state))
                return false;
            string directory = StateDirectory(game);
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, "Slots.cfg"), slot.ToString());
            return true;
        }

        public bool PrepareState(int slot)
        {
            string path = StatePath(gameFile, slot);
            if (!File.Exists(path))
            {
                error = "PS2 save-state slot not found: " + slot;
                return false;
            }
            pendingState = path;
            return true;
        }

        private int PrepareLaunch(bool freshBoot)
        {
            if (!initialized || renderer == null || renderer.vkRenderer == null)
            {
                if (error.Length == 0)
                    error = "PS2 hardware or Vulkan renderer was not initialized by Init().";
                return -2;
            }
            // Settings may have been saved from the main menu while this backend was
            // initialized but stopped. Apply them before the next launch/reset.
            if (freshBoot || !paused) debugger.ApplyAtReset();
            LoadSettings(freshBoot || !paused);
            ApplyPatches();
            if (!expansionKernelValid)
            {
                if (error.Length == 0)
                    error = "PS2 expansion kernel configuration is invalid.";
                return -2;
            }
            error = string.Empty;
            if (freshBoot || !paused)
            {
                UnifiedMemory.Clear(MemoryLayout.RUNNING);
                if ((ee.BreakpointCount | iop.BreakpointCount) != 0) MemoryLayout.CommitBreakpoints();
                // A fresh launch starts from empty interpreter caches, and only a CPU that
                // interprets has any.
                ee.SetInterpreterCaches(false);
                iop.SetInterpreterCaches(false);
            }
            ee.SetInterpreterCaches(!eeRecompiler);
            iop.SetInterpreterCaches(!iopRecompiler);
            if (freshBoot || !paused)
            {
                hw.Reset();
                ee.Reset();
                iop.Reset();
                // HWController.Reset() resets both VUs through VIF.
                renderer.Reset();
                expansionInitialized = false;
                workerPaused = false;
                CycleClock.Reset();
            }

            // Settings are refreshed at each launch; BIOS loading remains a cold-path operation.
            if (biosPath.Length == 0)
            {
                if (error.Length == 0)
                    error = "PlayStation 2 BIOS is not configured.";
                return -2;
            }
            if (freshBoot || !paused)
            {
                // A cold hardware reset clears expansion RAM; restore the already
                // loaded kernel into guest memory without reading files at launch.
                if (expansionEnabled && expansionKernel.Length != 0)
                    expansionKernel.AsSpan().CopyTo(RAM.Bytes(RAM.EE_EXPANSION_RAM, RAM.SIZE_EE_EXPANSION_RAM));
                ee.Position = unchecked((int)0xBFC00000);
                iop.Position = unchecked((int)0xBFC00000);
                ee.runState->FastBootELF = false;
            }
            if (!freshBoot && pendingState.Length != 0)
            {
                if (!LoadStateKeepingHostSettings(pendingState))
                {
                    error = "Unable to load PS2 state: " + pendingState;
                    return -1;
                }
                pendingState = string.Empty;
            }

            graphics.LinkResize(() => renderer.vkRenderer?.NoteSurfaceResized());
            graphics.LinkInput((key, lParam, control) =>
            {
                // One-shot GS cache rebuild at the current resolution (Ctrl+F9).
                if (key == 0x78 && control)
                {
                    if ((lParam.ToInt64() & (1L << 30)) == 0)
                        renderer.RequestSameScaleRebuild();
                    return;
                }
                RouteKey(key, lParam, true);
            },
                (key, lParam) => RouteKey(key, lParam, false), KeyboardPad.ClearPressed, null);
            rawShiftAvailable = graphics.LinkPhysicalShift((key, down) => KeyboardPad.RouteHostKey(key, down));
            if (GameConsole.Audio.Init(48000) < 0)
            {
                error = "PX86 audio initialization failed.";
                return -2;
            }
            GameConsole.Audio.Clear();
            GameConsole.Audio.SetConsoleVolume(ConsoleName);
            // A debugger step can pause between a branch and its delay slot.
            // The EE chain only accepts a fully committed PC on entry.
            // Nor in front of the delay slot of a branch that was not taken.
            if (paused && eeRecompiler && (ee.runState->isBranching != 0 ||
                Debugger.Grpc.Instruction(0, (uint)ee.Position - 4, out uint before) && Debugger.Grpc.Branches(before)))
            {
                int result = ee.Exec1();
                if (result < 0)
                    return result;
            }
            if (workerPaused)
            {
                vu1.ResumeVuThreadAfterState();
                workerPaused = false;
            }
            if (freshBoot || !paused)
                SetMetricsVisible(Settings.GetString("debug_metrics_enabled") == "1");
            paused = false;
            graphics.SetCaptionPlaying("[PS2] " + (gameTitle.Length == 0 ? "BIOS" : gameTitle));
            if (SystemMetrics.Enabled)
                graphics.ShowMetrics();
            running = true;
            return 0;
        }
        private static volatile bool rawShiftAvailable;

        private static void RouteKey(int key, IntPtr lParam, bool down)
        {
            int scanCode = (int)((lParam.ToInt64() >> 16) & 0xFF);
            bool extended = (lParam.ToInt64() & (1L << 24)) != 0;
            string? name = KeyboardPadKeyNames.FromWindowsKey(key, scanCode, extended);
            if (name == null) return;

            // Physical Shift transitions are supplied by raw keyboard input, which does
            // not include the simulated Shift releases Windows inserts for NumPad keys.
            if (rawShiftAvailable && (name == "LeftShift" || name == "RightShift")) return;
            KeyboardPad.RouteHostKey(name, down);
        }

        //============================================================================================================================================================== Start Emulator
        public int Start()
        {
            // A resumed game keeps the way it was launched, for Restart.
            if (!paused) fastBootEnabled = false;

            int prepared = PrepareLaunch(false);
            if (prepared != 0)
                return prepared;

            int result = RunEmulator();
            running = false;
            if (result < 0) Stop();

            return result;
        }

        public int FastStart(string file, int mode)
        {
            fastBootEnabled = true;
            fastBootMode = mode;

            if (mode != 0 && mode != 1)
            {
                error = "Unsupported PS2 fast-start mode.";
                return -1;
            }
            if (mode == 0 && (!initialized || !hw.cdvd.HasDisc))
            {
                error = "No PlayStation 2 disc is inserted.";
                return -1;
            }
            if (mode == 1 && string.IsNullOrWhiteSpace(file))
            {
                error = "No ELF executable was selected.";
                return -1;
            }

            // Inspect the selected host ELF before resetting hardware. Disc ELF
            // is resolved through the mounted CDVD after the BIOS handshake.
            ELF? elf = null;
            if (mode == 1 && !ELF.BootELF(file, out elf))
            {
                error = "Unable to open PS2 ELF: " + file;
                return -1;
            }

            pendingState = string.Empty;
            gameFile = file;
            SidePanel.SetActiveGameFileName(gameFile);
            gameTitle = string.IsNullOrWhiteSpace(CrossThreadCMD.UI_GAME_TITLE)
                ? Path.GetFileNameWithoutExtension(file) : CrossThreadCMD.UI_GAME_TITLE;

            int prepared = PrepareLaunch(true);
            if (prepared != 0)
                return prepared;

            int fastResult = RunFastBoot();
            if (fastResult != 0)
            {
                running = false;
                Stop();
                return fastResult;
            }

            if (mode == 0 && !ELF.BootDisk(out elf))
            {
                error = "Unable to locate or read BOOT2 ELF from the inserted disc's SYSTEM.CNF.";
                running = false;
                Stop();
                return -1;
            }

            if (elf == null || !ee.ExecPS2(elf))
            {
                error = "Unable to execute the selected PlayStation 2 ELF.";
                running = false;
                Stop();
                return -1;
            }

            ConsoleOutput.PrintLine(ConsoleColor.Green, $"[BOOT ELF] {elf.FileName} Entry=0x{elf.EntryPoint:X8}");
            int result = RunEmulator();
            running = false;
            if (result < 0) Stop();

            return result;
        }

        private int RunFastBoot()
        {
            bool wasFpsLimit = HLE_Ram.Registers->LimitFPS;

            HLE_Ram.Registers->LimitFPS = false;
            ee.runState->FastBootELF = true;
            int result = RunEmulator();
            if (result != EE.EE.FastBootReturn)
            {
                HLE_Ram.Registers->LimitFPS = wasFpsLimit;

                ee.runState->FastBootELF = false;
                if (result == 0)
                    error = "PS2 Fast Boot Error.";
                return result == 0 ? -1 : result;
            }

            SetOSDConfig();
            ee.runState->FastBootELF = false;
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, "ExecPS2() Caught For FastBoot");
            RAM.FlushRAM(RAM.EE, 0x00090000, 0x01FFFFFF);
            ee.InvalidateCacheRange(0x00090000, 0x01FFFFFF, RAM.EE);

            HLE_Ram.Registers->LimitFPS = wasFpsLimit;
            return 0;
        }

        private void SetOSDConfig()
        {
            int i = (hw.cdvd.DetectBiosVersion() >= 0x146 ? 0x2B0 : 0x300) >> 2;
            uint ps1 = RAM.NVM[i + 3] >> 24;
            uint n = RAM.NVM[i + 4];
            uint lang = (n >> 8) & 31;
            uint version = (n >> 13) & 7;
            uint tz = (n >> 24) | (((n >> 16) & 7) << 8);
            uint config = (n & 31) | (ps1 << 5) | (version << 13) |
                          ((lang < 8 ? lang : 1u) << 16) | (tz << 21);
            uint config2 = 2u | (((n >> 16) & 0x78) << 9) |
                           (2u << 16) | (lang << 24);

            RAM.EE[0x01FFFFF0 >> 2] = config;
            RAM.EE[0x01FFFFF4 >> 2] = config2;
            ConsoleOutput.PrintLine(ConsoleColor.Magenta, "[FASTBOOT] Set OSD Config");
            ee.GPr[(int)EE.EE.GprRegs.a0].u64_1 = 0x01FFFFF0;
            int result = ee.ExecSyscall(2048, 0x4A);
            if (result != EE.EE.EXC_AddressError_LoadFetch)
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"ExecSyscall(4A) Error: pc={ee.StoredPosition1:X8} {result}\n{ee.StoredRegDump}");
            if (version == 2)
            {
                ConsoleOutput.PrintLine(ConsoleColor.Magenta, "ExecSyscall(6E)...");
                ee.GPr[(int)EE.EE.GprRegs.a0].u64_1 = 0x01FFFFF4;
                ee.GPr[(int)EE.EE.GprRegs.a1].u64_1 = 4;
                ee.GPr[(int)EE.EE.GprRegs.a2].u64_1 = 0;
                result = ee.ExecSyscall(2048, 0x6E);
                if (result != EE.EE.EXC_AddressError_LoadFetch)
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"ExecSyscall(6E) Error: pc={ee.StoredPosition1:X8} {result}\n{ee.StoredRegDump}");
            }
        }

        public int Restart()
        {
            Stop();
            if (!CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Restarted))
            {
                error = "Restart could not queue breakpoint restoration: another command is pending.";
                return -2;
            }

            try
            {
                if (fastBootEnabled) return FastStart(fastBootMode == 0 && mountedDiscPath.Length != 0 ? mountedDiscPath : gameFile, fastBootMode);
                if (mountedDiscPath.Length != 0)
                {
                    gameFile = mountedDiscPath;
                    gameTitle = Path.GetFileNameWithoutExtension(gameFile);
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
        private int PauseEmulator()
        {
            PS2Vulkan.FinishDownloads();
            workerPaused = vu1.PauseVuThreadForState();
            paused = true;
            return 0;
        }

        private int RunEmulator()
        {
            uint eeBudget = EECycleLimit;
            uint iopBudget = IOPCycleLimit;
            uint spu2Cycles = IOPCycleLimit;
            uint cdvdRtcCycles = IOPCycleLimit;
            uint cdvdRtcSlice = 0;
            int metricsTurn = 0;
            long throttleTarget = 0;
            long second = Turbo.SecondTicks;
            long throttleRemainder = 0;
            ulong throttleVblanks = 0;
            ulong throttleRate = 0;
            ulong vblankSeen = renderer.VBlankStartCount;

            Diagnostics.RegisterEmulationThread();
            ee.Setx86Limit(EECycleLimit / 8);
            iop.Setx86Limit(IOPCycleLimit / 8);
            CycleClock.Start();
            CycleClock.Reset();

            while (true)
            {
                if (EmulationThread.Waiting)
                {
                    PS2Vulkan.FinishDownloads();
                    EmulationThread.Serve();
                }
                if (settingsPending)
                {
                    PS2Vulkan.FinishDownloads();
                    LoadSettings();
                }

                CrossThreadCMD.CMD command = (CrossThreadCMD.CMD)CrossThreadCMD.GameCMD;
                if (command != CrossThreadCMD.CMD.None)
                {
                    PS2Vulkan.FinishDownloads();
                    string message = CrossThreadCMD.GameMSG;
                    CrossThreadCMD.GameCMD = (int)CrossThreadCMD.CMD.None;
                    switch (command)
                    {
                        case CrossThreadCMD.CMD.Pause:
                            return PauseEmulator();
                        case CrossThreadCMD.CMD.Stop:
                            Stop();
                            CrossThreadCMD.SendUI("stop");
                            return 0;
                        case CrossThreadCMD.CMD.Restart:
                            GameConsole.Audio.Restarting();
                            return Restart();
                        case CrossThreadCMD.CMD.Restarted:
                            Debugger.Debugger.ReapplyBreakpoints();
                            break;
                        case CrossThreadCMD.CMD.Exit:
                            Stop();
                            return 0;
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
                                ConsoleOutput.PrintLine(ConsoleColor.Green, "PS2 state saved: " + message);
                            }
                            else
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS2 state save failed: " + message);
                            break;
                        case CrossThreadCMD.CMD.MemoryDump:
                            if (string.IsNullOrWhiteSpace(message))
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS2 memory dump path is empty.");
                                break;
                            }
                            try
                            {
                                string basePath = Path.ChangeExtension(message, null);
                                EE.EE.DumpMemory(basePath + "_ee");
                                IOP.IOP.DumpMemory(basePath + "_iop");
                            }
                            catch (IOException ex)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS2 memory dump failed: " + ex.Message);
                            }
                            catch (UnauthorizedAccessException ex)
                            {
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS2 memory dump access denied: " + ex.Message);
                            }
                            break;
                        case CrossThreadCMD.CMD.LoadState:
                            if (!CrossThreadCMD.TransferState(this, message, false))
                                ConsoleOutput.PrintLine(ConsoleColor.Red, "PS2 save-state load failed: " + message);
                            // The state brings its own VBlank count: restart the limiter's
                            // pacing from it, or a later count paces against the old one.
                            throttleTarget = 0;
                            iopOwed = 0;
                            break;
                        case CrossThreadCMD.CMD.SendKeyboardInput:
                            UsbKeyboard.SendMessage(message);
                            break;
                    }
                }

                eeBudget = EECycleLimit;
                // Reading the clock costs as much as some phases: one turn in a few stands for them all.
                bool metrics = SystemMetrics.Enabled && ++metricsTurn >= SystemMetrics.TurnsPerSample;
                if (metrics) metricsTurn = 0;
                long phaseStart = metrics ? FastClock.Now() : 0;

                //---------------------------------------------------------------------------------------------------------------- EE Runner
                ee.runState->SliceCycleBudget = (int)eeBudget;
                if (Debugger.MemoryWatches.Dirty) Debugger.MemoryWatches.Apply(ee, iop);
                // A DMA or device transfer hit a watch during the last slice: stop at its end.
                if (Debugger.MemoryWatches.TakeStopRequest() && !Grpc.DeviceWatchPasses())
                    return PauseEmulator();
                Debugger.MemoryWatches.ClearHit();
                uint countStart = ee.CPr[9];
                long result = eeRecompiler ? ee.RunX86Chain((int)eeBudget) : ee.RunX(eeBudget);
                if (iopRecompiler)
                    IOP.Recompiler.JITx86_R3000A.PrefetchNextBlock();
                // A memory watch's CDP options (condition, log, hits) may let it run on: the slice
                // ends at that instruction, which runs first in the next.
                if (result == EE.EE.BreakPointOperation && Grpc.WatchPasses())
                {
                    result = Math.Min(ee.CPr[9] - countStart, (uint)eeBudget);
                    Debugger.MemoryWatches.ClearHit();
                }
                if (result < 0)
                {
                    switch (result)
                    {
                        case EE.EE.FastBootReturn:
                            return EE.EE.FastBootReturn;
                        case EE.EE.BreakPointOperation:
                            return PauseEmulator();
                        default:
                            error = ee.GetExceptionDetails((int)result);
                            return (int)result;
                    }
                }

                long eeRan = result;
                if (eeRan < eeBudget && ee.runState->PollingMode)
                {
                    ee.CPr[9] += (uint)(eeBudget - eeRan);
                    eeRan = eeBudget;
                }
                SystemMetrics.EeCycles += eeRan;
                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Ee, result, phaseStart);

                //---------------------------------------------------------------------------------------------------------------- VU0 Runner
                long vuRan = 0;
                // A VU0 parked in a spin is left behind until something it reads changes
                // (the EE chain tail does the same; X86ChainInit).
                bool vu0Parked = vu0.runState->SmartGateRow != 0 &&
                    unchecked(ee.CPr[9] - vu0.runState->Count) < 0x40000000u;
                if (!(eeRecompiler && JITx86.ChainVu0Emitted) && vu0.Running && !vu0Parked)
                {
                    if (hw.vif.vu0SmartV2Mode)
                        vuRan = vu0.SmartV2RunX86Chain();
                    else if (hw.vif.vu0RecompilerMode)
                        vuRan = vu0.RunX86Chain();
                    else
                    {
                        int debt = unchecked((int)(ee.CPr[9] - vu0.runState->Count));
                        if (debt > 0)
                            vuRan = vu0.Run((uint)debt);
                    }
                }
                if (!vu0.Running)
                    vu0.runState->Count = ee.CPr[9];
                SystemMetrics.Vu0Cycles += vuRan;
                if (metrics && !(eeRecompiler && JITx86.ChainVu0Emitted))
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Vu0, vuRan, phaseStart);

                //---------------------------------------------------------------------------------------------------------------- VU1 Runner
                if (hw.vif.vu1Threaded)
                {
                    vu1.VuThreadPublishStop();
                    if (vu0.Vu1ControlPending)
                    {
                        bool resume = vu1.PauseVuThreadForState();
                        vu1.ApplyPendingVu0Control();
                        if (resume)
                            vu1.ResumeVuThreadAfterState();
                    }
                }
                if (!(eeRecompiler && JITx86.ChainVu1Emitted) &&
                    (vu1.Running || vu0.Vu1ControlPending) && !hw.vif.vu1Threaded)
                {
                    vuRan = 0;
                    if (hw.vif.vu1SmartV2Mode)
                        vuRan = vu1.SmartV2RunX86Chain();
                    else if (hw.vif.vu1SmartVuMode)
                        vuRan = vu1.SmartRunX86Chain();
                    else if (hw.vif.vu1RecompilerMode)
                        vuRan = vu1.RunX86Chain();
                    else
                    {
                        int debt = unchecked((int)(ee.CPr[9] - vu1.runState->Count));
                        vuRan = vu1.Run(debt > 0 ? (uint)debt : 0);
                    }
                    SystemMetrics.Vu1Cycles += vuRan;
                }
                if (!vu1.Running && !hw.vif.vu1Threaded)
                    vu1.runState->Count = ee.CPr[9];
                if (metrics && (!(eeRecompiler && JITx86.ChainVu1Emitted) || hw.vif.vu1Threaded))
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Vu1, vuRan, phaseStart);

                //---------------------------------------------------------------------------------------------------------------- IOP Runner
                // A slice ends at a block's end, past its budget: what the IOP ran beyond its share
                // comes off its next slice, or it (and the SPU2 it clocks) gains on the EE and the GS.
                iopOwed = Math.Min(iopOwed + eeRan, 2 * Math.Max(eeRan, eeBudget));
                long iopCycles = Math.Max(0, iopOwed / 8);
                countStart = iop.CPr[9];
                result = iopCycles == 0 ? 0 : iopRecompiler ? iop.RunX86Chain((int)iopCycles) : iop.RunX(iopCycles);
                if (result == IOP.IOP.BreakPointOperation && Grpc.WatchPasses())
                    result = Math.Min(iop.CPr[9] - countStart, (uint)iopCycles);
                if (result < 0)
                {
                    if (result == IOP.IOP.BreakPointOperation)
                        return PauseEmulator();
                    error = iop.GetExceptionDetails((int)result);
                    return (int)result;
                }

                long iopRan = result;
                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Iop, iopRan, phaseStart);
                if (iopRan < iopCycles && (iop.runState->PollingMode || iop.runState->isParked))
                {
                    iop.CPr[9] += (uint)(iopCycles - iopRan);
                    iopRan = iopCycles;
                }
                iopOwed -= iopRan * 8;
                SystemMetrics.IopCycles += iopRan;

                if (hw.spu2.x86Mode)
                    hw.spu2.AdvanceX86((int)iopRan);
                else
                    hw.spu2.Advance((int)iopRan);
                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Spu2, -1, phaseStart);

                // The chain tail already services VIF when it emits that step.
                if (!(eeRecompiler && JITx86.ChainVifEmitted) &&
                    (hw.vif.CheckQueueNeededX86 == null || hw.vif.CheckQueueNeededX86() != 0))
                    hw.vif.CheckQueue((uint)eeRan);
                if (metrics && !(eeRecompiler && JITx86.ChainVifEmitted))
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Vif, -1, phaseStart);

                hw.SystemAdvance((uint)eeRan, (uint)iopRan, eeBudget, iopBudget, spu2Cycles, cdvdRtcCycles);
                if (metrics)
                    phaseStart = SystemMetrics.Mark(ref SystemMetrics.Hw, -1, phaseStart);
                renderer.Advance((int)eeRan);
                if (metrics)
                    SystemMetrics.Mark(ref SystemMetrics.Gs, -1, phaseStart);

                //---------------------------------------------------------------------------------------------------------------- VBlank Runner
                if (renderer.VBlankStartCount != vblankSeen)
                {
                    vblankSeen = renderer.VBlankStartCount;
                    CheatEngine.ExecEngine();

                    // Paced by the vblank count alone: interrupts are held off while the pack has the EE,
                    // and any that is pending is taken when the program resumes.
                    if (expansionEnabled && !ee.runState->FastBootELF && !ee.runState->isInterrupted && (ee.CPr[12] & 6u) == 0)
                    {
                        int returnPc = ee.Position;
                        long returnSp = ee.GPr[29].s64_1;
                        uint returnStatus = ee.CPr[12];
                        ee.CPr[12] = returnStatus & ~1u;
                        ee.GPr[29].u64_1 = 0x05800000;
                        ee.Position = expansionInitialized ? 0x05400008 : 0x05400000;
                        do
                        {
                            result = eeRecompiler ? ee.RunX86Chain(EECycleLimit) : ee.RunX(EECycleLimit);
                            if (result < 0)
                            {
                                error = ee.GetExceptionDetails((int)result);
                                return (int)result;
                            }
                        }
                        while (!ee.runState->PollingMode);
                        expansionInitialized = true;
                        ee.Position = returnPc;
                        ee.GPr[29].s64_1 = returnSp;
                        ee.CPr[12] = returnStatus;
                    }
                }

                // The CDVD real-time clock is the one host-time domain the slice advances. It
                // counts whole seconds, so host time is taken every 64 slices (~0.5 ms), not
                // every slice; the elapsed time between reads is carried in full.
                cdvdRtcCycles = (++cdvdRtcSlice & 63) == 0 ? CycleClock.ElapsedCycles(CycleProcessor.CDVD) : 0;

                //---------------------------------------------------------------------------------------------------------------- FPS Limiter
                if (Turbo.SecondTicks != second)
                {
                    second = Turbo.SecondTicks;
                    throttleTarget = 0;
                }
                if (HLE_Ram.Registers->LimitFPS && second != 0)
                {
                    ulong vblanks = renderer.VBlankStartCount;
                    ulong rate = renderer.IsPalVideoMode ? 50UL : 60UL;

                    if (throttleTarget == 0 || rate != throttleRate || vblanks < throttleVblanks ||
                        vblanks - throttleVblanks > rate)
                    {
                        throttleTarget = Stopwatch.GetTimestamp();
                        throttleVblanks = vblanks;
                        throttleRate = rate;
                        throttleRemainder = 0;
                    }
                    else if (vblanks != throttleVblanks)
                    {
                        ulong fields = vblanks - throttleVblanks;
                        throttleVblanks = vblanks;

                        long scaled = (long)fields * second + throttleRemainder;
                        throttleTarget += scaled / (long)rate;
                        throttleRemainder = scaled % (long)rate;

                        long now = Stopwatch.GetTimestamp();
                        if (now > throttleTarget)
                        {
                            if (now - throttleTarget > Stopwatch.Frequency * 2 / (long)rate)
                            {
                                throttleTarget = now;
                                throttleRemainder = 0;
                            }
                        }
                        else
                        {
                            long waitTarget = throttleTarget - Stopwatch.Frequency / 4000;
                            while (HLE_Ram.Registers->LimitFPS && Turbo.Holds(waitTarget, second))
                                Thread.SpinWait(16);
                        }
                    }
                }
                else
                {
                    throttleTarget = 0;
                    throttleRemainder = 0;
                    throttleVblanks = 0;
                    throttleRate = 0;
                }
            }
        }

        //============================================================================================================================================================== Stop / Tear down
        public void Stop()
        {
            if (!initialized)
                return;
            vu1.StopVuThread();
            ee.CachesLive = false;
            // Nothing runs until the next launch, which sets up the caches its mode needs.
            ee.SetInterpreterCaches(false);
            iop.SetInterpreterCaches(false);
            hw.sio2.memoryCards[0, 0].FlushDirectoryChanges();
            hw.sio2.memoryCards[1, 0].FlushDirectoryChanges();
            Usb.CloseStorage();
            renderer.NoRender();
            hw.gif.ReleaseRingPages();
            KeyboardPad.ClearPressed();
            GameConsole.Audio.Stop();
            graphics.ClearConsoleCallbacks();
            graphics.HideMetrics();
            graphics.SetCaptionPlaying(string.Empty);
            graphics.SetCaptionRates(string.Empty);
            paused = false;
            workerPaused = false;
        }

        // The emulated machine itself stays: the native code emitted for it holds its addresses
        // for the life of the process. Init gives it a new renderer.
        public void TearDown()
        {
            if (!initialized)
                return;
            Stop();
            renderer.ReleaseRenderer();
            hw.dev9.CloseLan();
            hw.dev9.DetachHdd();
            hw.cdvd.SetIso(string.Empty);
            hw.cdvd.SaveNvramOverride();
            initialized = false;
        }
    }

    //============================================================================================================================================================== Console Registration
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.PS2, () => Program.instance ?? new Program(graphics, osMode), MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.PS2, "Playstation 2", "Console-01.png",
                new PX86.Menus.ConsoleSettings.Playstation2(),
            [
                new ConsoleMenuAction("Insert Disc", "insert_game", 1),
                new ConsoleMenuAction("Swap Disc", "swap_game", 1),
                new ConsoleMenuAction("Play (Fast Boot)", "fast_boot", 1),
                new ConsoleMenuAction("Boot ELF", "boot_file", 2),
                new ConsoleMenuAction("Play (Full Boot)", "full_boot", 1),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 1),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Boot BIOS", "boot_bios"),
                new ConsoleMenuAction("Launch File", "launch_file", filePatterns: "*.elf;*.exe")
            ], "Console-DVD.png");
        }
    }
}
