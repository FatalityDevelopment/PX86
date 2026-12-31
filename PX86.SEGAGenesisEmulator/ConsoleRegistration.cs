using PX86;

namespace PX86.SEGAGenesisEmulator
{
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.Sega, () => new Program(graphics, osMode), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.Sega, "SEGA Genesis", "Console-08.png", new PX86.Menus.ConsoleSettings.SEGAGenesis(),
            [
                new ConsoleMenuAction("Play", "play_rom", 4),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 4)
            ], "Console-Default-Sega.png");
        }
    }
}
