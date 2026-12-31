using PX86;

namespace PX86.SEGASaturnEmulator
{
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.Saturn, () => new Program(graphics, osMode), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.Saturn, PX86.Menus.ConsoleSettings.SEGASaturn.Console, "Console-13.png",
                new PX86.Menus.ConsoleSettings.SEGASaturn(), [
                    new ConsoleMenuAction("Insert Disc", "insert_game", 1),
                    new ConsoleMenuAction("Swap Disc", "swap_game", 1),
                    new ConsoleMenuAction("Play (Fast Boot)", "fast_boot", 1),
                    new ConsoleMenuAction("Play (Full Boot)", "full_boot", 1) { Available = () => PX86.Menus.ConsoleSettings.SEGASaturn.FullBoot },
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Quick Play", "quick_play", 1),
                    new ConsoleMenuAction("────────", ""),
                    new ConsoleMenuAction("Boot BIOS", "boot_bios") { Available = () => PX86.Menus.ConsoleSettings.SEGASaturn.FullBoot }
                ], "Console-DVD.png");
        }
    }
}
