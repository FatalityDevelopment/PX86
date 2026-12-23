using System;

namespace PX86
{
    public sealed partial class UserInterface
    {
        private SidePanel? saveStatePanel;
        private string? activeSaveStateConsole;
        private string? activeGameTitle;
        private string? activeGameFileName;
        private Action<string?>? setHostGameTitle;
        private bool gameTitleDirty;

        // Register the native state popup without coupling it to the GS renderer.
        public void SetSaveStatePanel(SidePanel panel, string console)
        {
            if (panel == null) throw new ArgumentNullException(nameof(panel));
            SetSaveStateConsole(console);
            BindSaveStatePanel(panel);
        }

        // The window host binds its actual side panel automatically; callers
        // do not need to register the same panel twice.
        internal void BindSaveStatePanel(SidePanel? panel)
        {
            string? fileName;
            string? console;
            lock (stateLock)
            {
                saveStatePanel = panel;
                fileName = activeGameFileName;
                console = activeSaveStateConsole;
            }
            panel?.BindSettingsOverlay(this);
            if (console != null) panel?.SetSaveStateConsole(console);
            panel?.SetActiveGameFileName(fileName);
        }

        // The visible title is independent from the saved game's file identity.
        public void SetActiveGameTitle(string? title)
        {
            title = string.IsNullOrWhiteSpace(title) ? null : title.Trim();
            lock (stateLock)
            {
                activeGameTitle = title;
                gameTitleDirty = true;
            }
            SignalHost();
        }

        // The running game's library title, or its file name outside the library.
        internal string ActiveGameName
        {
            get
            {
                string? file;
                lock (stateLock) file = activeGameFileName;
                if (string.IsNullOrWhiteSpace(file)) return string.Empty;
                string title = mainMenu.GetGamePresence(file, (byte)GameConsole.ActiveType).Title;
                return string.IsNullOrWhiteSpace(title) ? System.IO.Path.GetFileNameWithoutExtension(file) : title;
            }
        }

        public void SetActiveGameFileName(string? fileName)
        {
            SidePanel? panel;
            lock (stateLock)
            {
                activeGameFileName = fileName;
                panel = saveStatePanel;
            }
            panel?.SetActiveGameFileName(fileName);
        }

        internal void BindGameTitleCaption(Action<string?>? callback)
        {
            lock (stateLock)
            {
                setHostGameTitle = callback;
                gameTitleDirty = true;
            }
            SignalHost();
        }

        private void ApplyActiveGameTitle()
        {
            Action<string?>? callback;
            string? title;
            lock (stateLock)
            {
                if (!gameTitleDirty) return;
                callback = setHostGameTitle;
                if (callback == null) return;
                title = activeGameTitle;
                gameTitleDirty = false;
            }
            callback(title);
        }

        // Change this when the active emulated console changes.
        public void SetSaveStateConsole(string console)
        {
            if (string.IsNullOrWhiteSpace(console)) throw new ArgumentException("Console name is required.", nameof(console));
            SidePanel? panel;
            lock (stateLock)
            {
                activeSaveStateConsole = console;
                panel = saveStatePanel;
            }
            panel?.SetSaveStateConsole(console);
        }

        // The emulator calls this after a successful save. The panel marshals
        // persistence and slot-list updates to its own window thread.
        public void SaveStateComplete()
        {
            SidePanel? panel;
            lock (stateLock) panel = saveStatePanel;
            panel?.SaveStateComplete();
        }
    }
}
