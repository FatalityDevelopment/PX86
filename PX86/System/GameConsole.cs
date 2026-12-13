using System;
using PX86.PINE;

namespace PX86
{
    public static class GameConsole
    {
        private static (Consoles Type, IConsoleBackend Backend, bool Ready)[] backends = [];

        public static volatile IConsoleBackend ActiveConsole = null!;
        public static IPINE? ActivePINE => ActiveConsole?.PINE;
        public static Consoles ActiveType { get; private set; }
        public static SidePanel SidePanel = null!;
        public static readonly AudioSystem Audio = new AudioSystem();
        public static readonly GameLink Link = new GameLink();

        public static void RegisterBackend(Consoles type, IConsoleBackend emulator)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                if (backends[i].Type == type)
                    return;
            }

            Array.Resize(ref backends, backends.Length + 1);
            backends[^1] = (type, emulator, false);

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

        public static void RegisterPINECallback(Action<byte, byte, byte[]> callback)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                IPINE? pine = backends[i].Backend.PINE;
                if (pine != null)
                    pine.PINECallback = callback;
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

        public static string PreInitKey(Consoles type) => "preinit_console_" + (byte)type;

        public static bool EnsureInitialized(Consoles type)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                if (backends[i].Type != type) continue;
                if (backends[i].Ready) return true;

                IConsoleBackend backend = backends[i].Backend;
                backend.Init();
                // Init() has no return value. A constructed side panel and no
                // reported error indicate that this backend finished initialization.
                string error = backend.ReadError();
                if (backend.SidePanel == null || !string.IsNullOrWhiteSpace(error))
                {
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Console initialization failed: " + type +
                        (string.IsNullOrWhiteSpace(error) ? string.Empty : " - " + error));
                    return false;
                }

                backends[i].Ready = true;
                if (ActiveConsole == backend) SidePanel = backend.SidePanel;
                return true;
            }
            return false;
        }

        public static bool Initialize(Consoles? required = null)
        {
            if (backends.Length == 0) return false;
            bool success = true;
            Dictionary<string, string> configured = Settings.GetAllValues();
            for (int i = 0; i < backends.Length; i++)
            {
                Consoles type = backends[i].Type;
                if (type != required && (!configured.TryGetValue(PreInitKey(type), out string? setting) || setting != "1"))
                    continue;
                if (!EnsureInitialized(type)) success = false;
            }
            return success;
        }

        public static void TearDown()
        {
            Audio.Stop();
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
        IPINE? PINE => null;
        IConsoleDebugger? DebuggerWindow => null;
        void Init();
        bool LoadGame(string romFile);
        bool LoadFile(string exeFile);
        bool EjectGame() => false;
        string? MountedDiscPath => null;
        bool LiveControlsPaused => false;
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
        int Start();
        int Restart();
        // The running console receives committed settings directly from Apply.
        void ApplyLiveSettings(bool fpsLimit) { }
        void ApplyMetricsSettings() { }
        // The side panel's FPS Limit toggle: this session only, nothing saved or reloaded.
        void SetFpsLimit(bool enabled) { }
        string ReadError();
        void TearDown();
    }

    // The in-process debugger reads the same emulator Debugger backing used by PINE.
    // Memory offsets are relative to the named backing, not CPU bus addresses.
    public interface IConsoleDebugger
    {
        (string Name, uint Start, int Length, int Processor)[] MemoryRegions();
        string[] Processors();
        byte[] ReadMemory(int region, uint offset, int length);
        // Processor-side assembly reads executable bytes by guest PC, not by Memory tab region.
        ulong ExecutionPC(int processor) => ulong.MaxValue;
        byte[] ReadExecution(int processor, ulong address, int length) => [];
        bool WriteMemory(int region, uint offset, byte[] data);
        string ReadRegisters(int processor);
        bool WriteRegister(int processor, string name, string value);
        (int Processor, uint Address, byte Type, byte Flags)[] Breakpoints();
        string Disassemble(int processor, byte[] data, int offset, out int width);
        string Disassemble(int processor, byte[] data, int offset, uint address, out int width) =>
            Disassemble(processor, data, offset, out width);
        bool Paused { get; }
    }

    public interface IConsoleRegistration
    {
        void Register(GraphicsSystem graphics, UserInterface? ui);
    }
}
