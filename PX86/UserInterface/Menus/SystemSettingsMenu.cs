using System;
using System.Collections.Generic;
using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    // Keep the existing registered page name for console settings integrations.
    public sealed class SystemSettingsMenu : SettingsMenuBase
    {
        private readonly Dictionary<string, ConsoleSettingsPage> consolePages = new(StringComparer.OrdinalIgnoreCase);

        public SystemSettingsMenu(MainMenu mainMenu, Action returnToLibrary) : base("SystemSettingsMenu", "Console Settings", mainMenu, returnToLibrary)
        {
        }

        public void AddConsole(ConsoleSettingsPage page)
        {
            if (page == null) throw new ArgumentNullException(nameof(page));
            if (string.IsNullOrWhiteSpace(page.ConsoleName)) throw new ArgumentException("Console settings must declare a console name.", nameof(page));
            if (!consolePages.TryAdd(page.ConsoleName, page))
                throw new ArgumentException($"Settings already registered for console '{page.ConsoleName}'.");
        }

        internal ConsoleSettingsPage? GetConsolePage(string consoleName)
        {
            return consolePages.TryGetValue(consoleName, out ConsoleSettingsPage? page) ? page : null;
        }

        public void SelectConsole(string consoleName)
        {
            SelectPage(consoleName != null && consolePages.TryGetValue(consoleName, out ConsoleSettingsPage? page) ? page : null);
        }
    }
}
