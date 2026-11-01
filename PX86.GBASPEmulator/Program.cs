using PX86.PINE;
using PX86;
using System.Threading;

namespace PX86.GBASPEmulator
{
    public sealed unsafe partial class Program : IConsoleBackend
    {
        public IPINE PINE { get; } = new Debugger.PINE();

        private readonly GraphicsSystem gs;
        public SidePanel SidePanel = null!;
        SidePanel IConsoleBackend.SidePanel => SidePanel;
        public string ErrorMessageString = string.Empty;
        public Program(GraphicsSystem graphics)
        {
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
            GameConsole.RegisterBackend(Consoles.GBA, new Program(graphics));
            ui.RegisterConsole(Consoles.GBA, "GameBoy Advance SP", null, null,
            [
                new ConsoleMenuAction("Play", "play_rom", 5),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 5)
            ], null);
        }
    }
}