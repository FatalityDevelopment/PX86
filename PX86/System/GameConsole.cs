using System;
using PX86.Grpc;

namespace PX86
{
    public static partial class GameConsole
    {
        private static (Consoles Type, Func<IConsoleBackend> Create, IConsoleBackend Backend, bool Ready)[] backends = [];
        private static int launched = -1; // the console whose game ran last

        public static volatile IConsoleBackend ActiveConsole = null!;
        public static GrpcAdapter? ActiveGrpc => ActiveConsole?.Grpc;
        public static Consoles ActiveType { get; private set; }
        public static SidePanel SidePanel = null!;
        public static readonly AudioSystem Audio = new AudioSystem();
        public static readonly GameplayRecorder Recorder = new();
        public static readonly GameLink Link = new GameLink();

        // memoryBytes: the console's section of UnifiedMemory (its MemoryLayout.TOTAL).
        public static void RegisterBackend(Consoles type, Func<IConsoleBackend> create, nuint memoryBytes)
        {
            UnifiedMemory.Require(memoryBytes);
            RegisterBackend(type, create);
        }

        public static void RegisterBackend(Consoles type, Func<IConsoleBackend> create)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                if (backends[i].Type == type)
                    return;
            }

            Array.Resize(ref backends, backends.Length + 1);
            backends[^1] = (type, create, create(), false);

        }

        public static void SwitchConsoles(Consoles type)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                if (backends[i].Type == type)
                {
                    ActiveConsole = backends[i].Backend;
                    ActiveType = type;
                    Link.SelectConsole(type);
                    SidePanel = backends[i].Ready ? ActiveConsole.SidePanel : null!;
                    return;
                }
            }
        }

        // Registration is cheap: hardware is allocated only when explicitly allowed
        // at startup or when a console is actually launched.
        public static (Consoles Type, string Name)[] RegisteredConsoles()
        {
            (Consoles Type, string Name)[] result = new (Consoles, string)[backends.Length];
            for (int i = 0; i < backends.Length; i++)
            {
                Consoles type = backends[i].Type;
                string name = ConsoleLibrary.GetRegisteredName(type);
                result[i] = (type, name.Length == 0 ? type.ToString() : name);
            }
            return result;
        }

        internal static IEnumerable<GrpcAdapter> GrpcAdapters =>
            backends.Select(entry => entry.Backend.Grpc).OfType<GrpcAdapter>();

        internal static IEnumerable<(Consoles Type, GrpcAdapter Adapter)> GrpcTargets =>
            backends.Where(entry => entry.Backend.Grpc != null).Select(entry => (entry.Type, entry.Backend.Grpc!));

        public const string NotCompatible = "Not compatible with the system's processor";

        public static string PreInitKey(Consoles type) => "preinit_console_" + (byte)type;

        public static int CheckProcessor(Consoles type)
        {
            int index = Array.FindIndex(backends, x => x.Type == type);
            return index < 0 ? -1 : backends[index].Backend.CheckProcessor();
        }

        // 0 = ready, -1 = failed, -3 = not compatible with the system's processor.
        public static int EnsureInitialized(Consoles type)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                if (backends[i].Type != type) continue;
                if (backends[i].Ready) return 0;

                IConsoleBackend backend = backends[i].Backend;
                int processor = backend.CheckProcessor();
                if (processor != 0)
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, type + " returned " + processor + ": " + NotCompatible);
                    return processor;
                }
                UnifiedMemory.Commit();
                backend.Init();
                // Init() has no return value. A constructed side panel and no
                // reported error indicate that this backend finished initialization.
                string error = backend.ReadError();
                if (backend.SidePanel == null || !string.IsNullOrWhiteSpace(error))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Console initialization failed: " + type +
                        (string.IsNullOrWhiteSpace(error) ? string.Empty : " - " + error));
                    return -1;
                }

                backends[i].Ready = true;
                if (ActiveConsole == backend) SidePanel = backend.SidePanel;
                return 0;
            }
            return -1;
        }

        public static bool Initialize(Consoles? required = null)
        {
            if (backends.Length == 0) return false;
            UnifiedMemory.Allocate();
            bool success = true;
            Dictionary<string, string> configured = Settings.GetAllValues();
            for (int i = 0; i < backends.Length; i++)
            {
                Consoles type = backends[i].Type;
                if (type != required && (!configured.TryGetValue(PreInitKey(type), out string? setting) || setting != "1" ||
                    backends[i].Backend.CheckProcessor() != 0))
                    continue;
                if (EnsureInitialized(type) != 0) success = false;
            }
            return success;
        }

        // A console closed: its memory goes back to the system -- the unified block's pages, and
        // what the managed heap no longer uses. Compacting moves the consoles' fixed arrays, which
        // writes every page of them, including those no game has touched: it only pays after a
        // whole console went (shutDown).
        public static void ReleaseMemory(bool shutDown = false)
        {
            if (!shutDown && launched >= 0) backends[launched].Backend.ReleaseMemory();
            UnifiedMemory.Release();
            GC.Collect(2, shutDown ? GCCollectionMode.Aggressive : GCCollectionMode.Forced, blocking: true, compacting: shutDown);
            ReleaseFreedHeap();
        }

        // A game is about to launch on this console. When the last one ran on another, that
        // console shuts down completely and starts over as newly registered: a new instance,
        // initialized again when next needed. Returns whether one was shut down.
        public static bool ShutDownPrevious(Consoles type)
        {
            int next = Array.FindIndex(backends, x => x.Type == type);
            int previous = launched;
            launched = next;
            if (previous < 0 || !backends[previous].Ready || previous == next && !backends[previous].Backend.VideoLost) return false;
            ShutDown(previous);
            return true;
        }

        // Also one whose initialization failed halfway.
        public static void ShutDown(Consoles type)
        {
            int index = Array.FindIndex(backends, x => x.Type == type);
            if (index >= 0) ShutDown(index);
        }

        private static void ShutDown(int index)
        {
            IConsoleBackend old = backends[index].Backend;
            UnifiedMemory.Commit();
            old.TearDown();
            IConsoleBackend fresh = backends[index].Create();
            backends[index].Backend = fresh;
            backends[index].Ready = false;
            if (ActiveConsole != old) return;
            ActiveConsole = fresh;
            SidePanel = null!;
        }

        public static bool IsInitialized(Consoles type) =>
            Array.Exists(backends, x => x.Type == type && x.Ready);

        public static void TearDown()
        {
            Recorder.StopAll();
            Audio.Stop();
            UnifiedMemory.Commit();
            Link.Dispose();
            for (int i = 0; i < backends.Length; i++)
                if (backends[i].Ready) backends[i].Backend.TearDown();
        }
    }


    // Menu actions are supplied by each console at registration. MediaMask uses
    // GameLibrary.MediaType bits: disc=1, executable=2, ROM=4; zero means no selection.
    public sealed class ConsoleMenuAction
    {
        public readonly string Caption;
        public readonly string Command;
        public readonly byte MediaMask;
        public readonly string AlternateCaption;
        public readonly string AlternateCommand;
        public readonly string ExecutableCommand;
        public readonly string FilePatterns;
        // Whether the console's settings allow the action now; without one, always.
        public Func<bool>? Available { get; init; }

        public ConsoleMenuAction(string caption, string command, byte mediaMask = 0, string alternateCaption = "", string alternateCommand = "", string executableCommand = "", string filePatterns = "")
        {
            Caption = caption;
            Command = command;
            MediaMask = mediaMask;
            AlternateCaption = alternateCaption;
            AlternateCommand = alternateCommand;
            ExecutableCommand = executableCommand;
            FilePatterns = filePatterns;
        }
    }

    public interface IConsoleBackend
    {
        SidePanel SidePanel { get; }
        GrpcAdapter? Grpc => null;
        IConsoleDebugger? DebuggerWindow => null;
        // Before Init(): 0, or -3 when the console cannot run on this processor.
        int CheckProcessor() => 0;
        void Init();
        bool LoadGame(string romFile);
        bool LoadFile(string exeFile);
        bool EjectGame() => false;
        string? MountedDiscPath => null;
        bool LiveControlsPaused => false;
        // While it runs. eject: through the tray, where an empty file only takes the disc out.
        // Otherwise the console is not told.
        bool SwapDisc(string file, bool eject) => false;
        (bool Inserted, int Port) ControllerPadState => (false, 1);
        bool SetControllerPadState(bool inserted, int port) => false;
        bool ControllerAnalogMode => false;
        bool SetControllerAnalogMode(bool enabled) => false;
        int FastStart(string file, int mode) => -2;
        (int Slot, string Name)[] GetSaveStateSlots(string gameFile);
        int GetSelectedSaveStateSlot(string gameFile);
        bool SelectSaveStateSlot(string gameFile, int slot);
        bool PrepareState(int slot);
        // Called on the console owner thread, including while its game loop is paused.
        bool TransferState(string path, bool save) => false;
        int Start();
        int Restart();
        // The running console receives committed settings directly from Apply.
        void ApplyLiveSettings(bool fpsLimit) { }
        void ApplyMetricsSettings() { }
        // The running game's cheats / patches, or which of them are on, changed.
        void ApplyPatches() { }
        // The side panel's FPS Limit toggle: this session only, nothing saved or reloaded.
        void SetFpsLimit(bool enabled) { }
        string ReadError();
        // Its renderer stopped for good: the next launch makes the console anew.
        bool VideoLost => false;
        // The game closed and the menu is back: what only a running game needs goes. The console
        // stays initialized and makes it again at the next launch.
        void ReleaseMemory() { }
        void TearDown();
    }

    // The in-process debugger reads the same emulator Debugger backing used by gRPC.
    // Memory offsets are relative to the named backing, not CPU bus addresses.
    public interface IConsoleDebugger
    {
        (string Name, uint Start, int Length, int Processor)[] MemoryRegions();
        string[] Processors();
        byte[] ReadMemory(int region, uint offset, int length);
        // Processor-side assembly reads executable bytes by guest PC, not by Memory tab region.
        ulong ExecutionPC(int processor) => ulong.MaxValue;
        byte[] ReadExecution(int processor, ulong address, int length) => [];
        // Bytes per address of a processor's code: 1 for byte-addressed CPUs, 2 for a DSP that
        // addresses 16-bit words. ReadExecution still returns bytes, from that address on.
        int AddressUnit(int processor) => 1;
        bool WriteMemory(int region, uint offset, byte[] data);
        string ReadRegisters(int processor);
        bool WriteRegister(int processor, string name, string value);
        // Space 0: a CPU address; n: an offset in the console's n-th physical space.
        (int Processor, int Space, uint Address, byte Type, byte Flags)[] Breakpoints();
        string Disassemble(int processor, byte[] data, int offset, out int width);
        string Disassemble(int processor, byte[] data, int offset, uint address, out int width) =>
            Disassemble(processor, data, offset, out width);
        // As another instruction set the processor switches to (thumb), whatever it is in now.
        string Disassemble(int processor, byte[] data, int offset, uint address, string isa, out int width) =>
            Disassemble(processor, data, offset, address, out width);
        bool Paused { get; }
    }

    public interface IConsoleRegistration
    {
        void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode);
    }
}
