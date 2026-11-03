using PX86.PINE;
using PX86;
using System.Threading;

namespace PX86.PS1Emulator
{
    public sealed unsafe partial class Program : IConsoleBackend
    {
        public IPINE PINE { get; } = new Debugger.PINE();

        public static Program? instance;

        private readonly GraphicsSystem gs;
        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;
        public string ErrorMessageString = string.Empty;
        public Program(GraphicsSystem graphics)
        {
            instance = this;
            gs = graphics;
        }

        public string ReadError()
        {
            return ErrorMessageString;
        }
        public void Init()
        {

        }

        private void SetupSidePanel()
        {

        }

        public bool LoadGame(string romFile)
        {
            return false;
        }

        public bool LoadFile(string exeFile)
        {
            return false;
        }

        public (int Slot, string Name)[] GetSaveStateSlots(string gameFile) => [];
        public int GetSelectedSaveStateSlot(string gameFile) => -1;
        public bool SelectSaveStateSlot(string gameFile, int slot) => false;
        public bool PrepareState(int slot) => false;

        public int Restart()
        {
            // No executable core or command loop exists in this backend yet.
            return -1;
        }

        public int Start()
        {

            return -1;
        }

        public void TearDown()
        { 

        }
    }
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface ui)
        {
            // Placeholder backend is not ready; show the console as disabled.
            ui.RegisterConsole(Consoles.PS1, "Playstation 1", "Console-00.png", null, [], "Console-DVD.png", false);
        }
    }
}
