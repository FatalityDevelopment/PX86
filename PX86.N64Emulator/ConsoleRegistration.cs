using PX86;

namespace PX86.N64Emulator
{
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui)
        {
            var backend = new Program(graphics);
            GameConsole.RegisterBackend(Consoles.N64, backend);
            ui?.RegisterConsole(Consoles.N64, "Nintendo 64", "Console-N64-System.png", new PX86.Menus.ConsoleSettings.Nintendo64(backend.GetOutputResolution),
            [
                new ConsoleMenuAction("Play", "play_rom", 4),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 4)
            ], "Console-Default-N64.png", true);
        }
    }
}
