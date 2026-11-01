using PX86;

namespace PX86.NDSEmulator
{
    public sealed class ConsoleRegistration : IConsoleRegistration
    {
        public void Register(GraphicsSystem graphics, UserInterface ui)
        {
            // Placeholder backend is not ready; show the console as disabled.
            ui.RegisterConsole(Consoles.NDS, "Nintendo DS", "Console-12.png", null, [], "", false);
        }
    }
}
