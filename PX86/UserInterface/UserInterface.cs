using System;
using System.Collections.Generic;
using System.Threading;
using PX86.Menus;
using PX86.Menus.ConsoleSettings;

namespace PX86
{
    /// <summary>
    /// Host-owned interface manager. Pages are registered by name, not linked to one another.
    /// The overlay is independent of emulated GS registers, GPU VRAM and Vulkan draws.
    /// </summary>
    public sealed partial class UserInterface
    {
        // The UI owns the native window for its entire lifetime. Console
        // renderers borrow Handle; stopping a console never destroys the HWND.
        public readonly Window window;
        internal void DisplayModeToggled(bool borderless) => appSettings.Page.SaveDisplayMode(borderless);
        private readonly MainMenu mainMenu;
        private readonly SystemSettingsMenu consoleSettings;
        private readonly ApplicationSettingsMenu appSettings;
        private readonly NetworkConfigMenu networkConfig;
        private readonly Queue<(bool Start, long Ticks, string? File)> trackingCommands = new();

        public void StartTracking(string? file = null)
        {
            lock (stateLock) trackingCommands.Enqueue((true, System.Diagnostics.Stopwatch.GetTimestamp(), file));
            SignalHost();
        }
        public (string Title, long DatabaseId, bool HasArtwork, string ArtworkKey) GetGamePresence(string filePath, byte consoleType) =>
            mainMenu.GetGamePresence(filePath, consoleType, resolveArtworkKey: true);

        public void StopTracking()
        {
            lock (stateLock) trackingCommands.Enqueue((false, System.Diagnostics.Stopwatch.GetTimestamp(), null));
            SignalHost();
        }
        private void ApplyTrackingCommands()
        {
            while (true)
            {
                (bool Start, long Ticks, string? File) command;
                lock (stateLock)
                {
                    if (trackingCommands.Count == 0) return;
                    command = trackingCommands.Dequeue();
                }
                if (command.Start)
                {
                    if (!string.IsNullOrEmpty(command.File)) mainMenu.PrepareTracking(command.File);
                    mainMenu.StartPlaySession(command.Ticks);
                }
                else mainMenu.EndPlaySession(command.Ticks);
            }
        }
        private readonly object stateLock = new();
        private readonly Dictionary<string, UIPage> pages = new(StringComparer.Ordinal);
        private readonly NativeWindowProc windowProc;
        private Action? notifyHost;
        private string? requestedPage;
        private UIPage? activePage;
        private bool requestedVisible;
        private bool requestedExit;
        private bool displayedVisible;
        private readonly ManualResetEventSlim pagePresented = new(false);
        private string? presentedPage;

        public UserInterface(int width = 1024, int height = 768)
        {
            windowProc = WindowProc;

            // Add new menus here. Each menu is responsible only for its own controls.
            StartupSplash splash = new();
            Register(splash);
            mainMenu = new MainMenu();
            mainMenu.ActiveGameTitleRequested = (console, title) => { SetSaveStateConsole(console); SetActiveGameTitle(title); };
            Register(mainMenu);
            consoleSettings = new SystemSettingsMenu(mainMenu, () => Show("MainMenu"));
            Register(consoleSettings);
            networkConfig = new NetworkConfigMenu(mainMenu, () => Show(consoleSettings.Name));
            Register(networkConfig);
            mainMenu.SystemSettingsRequested = ShowConsoleSettings;
            window = new Window(true, width, height, borderless: ApplicationSettingsPage.SavedBorderless);
            appSettings = new ApplicationSettingsMenu(mainMenu, () => Show("MainMenu"), window.SetDisplayMode);
            Register(appSettings);
            mainMenu.ApplicationSettingsRequested = () => Show(appSettings.Name);
            mainMenu.ExitRequested = window.RequestClose;
            mainMenu.StreamRequested = ShowGoLive;
            Register(new GoLiveMenu(this));
            CheatCodesMenu codeLists = new(mainMenu, () => Show("MainMenu"));
            Register(codeLists);
            mainMenu.CheatCodesRequested = (type, console, file, title) =>
            {
                codeLists.Open(type, console, file, title);
                Show(codeLists.Name);
            };
            Register(new UpdateMenu(mainMenu, () => Show("MainMenu"), window.RequestRestart));
            mainMenu.UpdateFound = ShowUpdate;
            FirstBootMenu firstBoot = new(splash, () => Show("MainMenu"), window.SetDisplayMode, mainMenu.ImportGames);
            Register(firstBoot);
            appSettings.Page.FirstBootRequested = () => { firstBoot.FromSettings = true; Show(firstBoot.Name); };
            appSettings.Page.PipelinesRequested = () => { firstBoot.FromSettings = firstBoot.PipelinesOnly = true; Show(firstBoot.Name); };
            appSettings.Page.RestartRequested = window.RequestRestart;
            appSettings.Page.InstallRequested = () => { UpdateInstall.Start(); Show(UpdateMenu.PageName); };
            window.SetUserInterface(this);
        }

        // Only over the library itself, never over a game that is starting.
        private void ShowUpdate()
        {
            lock (stateLock)
            {
                if (!requestedVisible || requestedExit || requestedPage != mainMenu.Name) return;
                presentedPage = null;
                pagePresented.Reset();
                requestedPage = UpdateMenu.PageName;
            }
            UpdateCheck.Told();
            SignalHost();
        }

        // The host reports the actual tray state after media operations succeed.
        public void SetInsertedDisc(Consoles type, string path)
        {
            mainMenu.SetInsertedDisc(type, path);
            SignalHost();
        }

        // Over the library, from any thread.
        public void ShowNotice(string title, string text)
        {
            mainMenu.RequestNotice(title, text);
            Show(mainMenu.Name);
        }

        internal (string Name, string File)[] DiscLibrary(Consoles type) => mainMenu.DiscLibrary(type);

        public bool IsDiscManuallyInserted(Consoles type) => mainMenu.IsDiscManuallyInserted(type);

        // Console projects supply their own identity, artwork references,
        // settings and actions. The host does not select an icon for a console.
        public void ShowConsoleSettings(string consoleName)
        {
            consoleSettings.SelectConsole(consoleName);
            Show(consoleSettings.Name);
        }

        // Call after every console project has registered so the settings checklist
        // enumerates the backends actually available in this build.
        public void RegisterConsole(Consoles type, string name, string iconResource, ConsoleSettingsPage? settings, ConsoleMenuAction[] actions, string defaultGameArtwork = "", bool enabled = true)
        {
            ConsoleLibrary.Register(type, name, iconResource, defaultGameArtwork, enabled);
            if (settings != null)
            {
                settings.BindWindow(window);
                settings.NetworkConfiguratorRequested = cards =>
                {
                    networkConfig.Open(cards);
                    Show(networkConfig.Name);
                };
                consoleSettings.AddConsole(settings);
                SettingsPage.RegisterPage(type, settings);
            }
            mainMenu.RegisterConsoleActions(type, actions);
        }

        public void Register(UIPage page)
        {
            if (page == null)
            {
                throw new ArgumentNullException(nameof(page));
            }

            lock (stateLock)
            {
                if (!pages.TryAdd(page.Name, page))
                {
                    throw new ArgumentException("A UI page with this name is already registered: " + page.Name);
                }
            }

            SignalHost();
        }

        public void Show(string name)
        {
            if (string.IsNullOrWhiteSpace(name))
            {
                throw new ArgumentException("A registered page name is required.", nameof(name));
            }

            lock (stateLock)
            {
                if (!pages.ContainsKey(name))
                {
                    throw new ArgumentException("Unknown UI page: " + name, nameof(name));
                }

                if (!requestedVisible || requestedPage != name)
                {
                    presentedPage = null;
                    pagePresented.Reset();
                }

                requestedPage = name;
                requestedVisible = true;
                requestedExit = false;
            }

            SignalHost();

            // Show() owns the first-frame acknowledgment. Callers do not need
            // to coordinate with the UI window thread themselves. Waiting on
            // that same thread would deadlock its own paint/message loop.
            if (Environment.CurrentManagedThreadId != Volatile.Read(ref windowThreadManagedId))
                pagePresented.Wait(5000);
        }

        // Wait for the current page's finite sequence, not its continuous
        // background animation. The UI window thread continues rendering.
        public void FinishAnimation()
        {
            if (Environment.CurrentManagedThreadId == Volatile.Read(ref windowThreadManagedId))
                throw new InvalidOperationException("FinishAnimation cannot wait on the UI window thread.");

            UIPage? page;
            lock (stateLock)
                page = requestedVisible && requestedPage != null ? pages[requestedPage] : null;

            if (page == null) return;

            while (window.Enabled && !page.IsAnimationComplete())
            {
                lock (stateLock)
                {
                    if (!requestedVisible || requestedPage != page.Name) return;
                }
                Thread.SpinWait(64);
            }
        }

        public void Hide()
        {
            UIPage? page;

            lock (stateLock)
            {
                page = requestedVisible && requestedPage != null ? pages[requestedPage] : null;
                requestedVisible = false;
                requestedExit = false;
                presentedPage = null;
                pagePresented.Reset();
            }

            page?.OnCloseRequested();
            SignalHost();
        }

        // Finish the current page with a short fade instead of hiding instantly.
        // The overlay remains visible until the UI window thread completes it.
        public void Exit()
        {
            UIPage? page;

            lock (stateLock)
            {
                if (!requestedVisible)
                {
                    return;
                }

                requestedExit = true;
                page = requestedPage == null ? null : pages[requestedPage];
            }

            page?.OnCloseRequested();
            // Render surface ownership must change synchronously. The console
            // can begin Start() immediately after Exit() returns.
            window.ReleaseUserInterfacePresentation();
        }

        public bool IsVisible()
        {
            lock (stateLock)
            {
                return requestedVisible;
            }
        }

        public string? CurrentPage()
        {
            lock (stateLock)
            {
                return requestedVisible ? requestedPage : null;
            }
        }

        private void SignalHost()
        {
            Action? notifier;

            lock (stateLock)
            {
                notifier = notifyHost;
            }

            notifier?.Invoke();
        }
    }
}
