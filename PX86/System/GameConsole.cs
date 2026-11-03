using System;
using PX86.PINE;

namespace PX86
{
    public static class GameConsole
    {
        private static (Consoles Type, IConsoleBackend Backend)[] backends = [];

        public static volatile IConsoleBackend ActiveConsole = null!;
        public static IPINE? ActivePINE => ActiveConsole?.PINE;
        public static Consoles ActiveType { get; private set; }
        public static SidePanel SidePanel = null!;
        public static readonly AudioSystem Audio = new AudioSystem();

        public static void RegisterBackend(Consoles type, IConsoleBackend emulator)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                if (backends[i].Type == type)
                    return;
            }

            Array.Resize(ref backends, backends.Length + 1);
            backends[^1] = (type, emulator);

        }

        public static void SwitchConsoles(Consoles type)
        {
            for (int i = 0; i < backends.Length; i++)
            {
                if (backends[i].Type == type)
                {
                    ActiveConsole = backends[i].Backend;
                    ActiveType = type;
                    SidePanel = ActiveConsole.SidePanel;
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

        public static bool Initialize()
        {
            if (backends.Length == 0)
                return false;

            for (int i = 0; i < backends.Length; i++)
                backends[i].Backend.Init();

            return true;
        }

        public static void TearDown()
        {
            Audio.Stop();
            for (int i = 0; i < backends.Length; i++)
                backends[i].Backend.TearDown();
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
        void Init();
        bool LoadGame(string romFile);
        bool LoadFile(string exeFile);
        bool EjectGame() => false;
        int FastStart(string file, int mode) => -2;
        (int Slot, string Name)[] GetSaveStateSlots(string gameFile);
        int GetSelectedSaveStateSlot(string gameFile);
        bool SelectSaveStateSlot(string gameFile, int slot);
        bool PrepareState(int slot);
        int Start();
        int Restart();
        // The running console receives committed settings directly from Apply.
        void ApplyLiveSettings(bool fpsLimit) { }
        // The side panel's FPS Limit toggle: this session only, nothing saved or reloaded.
        void SetFpsLimit(bool enabled) { }
        string ReadError();
        void TearDown();
    }

    public interface IConsoleRegistration
    {
        void Register(GraphicsSystem graphics, UserInterface? ui);
    }
}
