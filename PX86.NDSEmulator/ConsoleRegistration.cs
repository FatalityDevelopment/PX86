using PX86;

namespace PX86.NDSEmulator
{
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface? ui, OSMode osMode)
        {
            GameConsole.RegisterBackend(Consoles.NDS, () => new Program(graphics, osMode), Memory.MemoryLayout.TOTAL);
            ui?.RegisterConsole(Consoles.NDS, "Nintendo DS", "Console-12.png", new PX86.Menus.ConsoleSettings.NintendoDS(),
            [
                new ConsoleMenuAction("Play (Fast Boot)", "fast_boot", 4),
                new ConsoleMenuAction("Play (Full Boot)", "full_boot", 4) { Available = () => PX86.Menus.ConsoleSettings.NintendoDS.FullBoot },
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Quick Play", "quick_play", 4),
                new ConsoleMenuAction("────────", ""),
                new ConsoleMenuAction("Boot BIOS", "boot_bios") { Available = () => PX86.Menus.ConsoleSettings.NintendoDS.FullBoot }
            ], "Console-Default-NDS.png");
        }
    }
}
