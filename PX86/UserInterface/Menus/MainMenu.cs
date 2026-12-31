using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using GameEntry = PX86.GameLibrary.GameEntry;
using PX86.GameDatabase;

namespace PX86.Menus
{
    /// <summary>The host-only console carousel and persistent game-library menu.</summary>
    public sealed partial class MainMenu : UIPage
    {
        // Windows GDI COLORREF colors (BGR).
        private const uint Background = 0x001F140D;
        private const uint Header = 0x00292119;
        private const uint Panel = 0x00302520;
        private const uint SelectedPanel = 0x00443931;
        private const uint MainText = 0x00F7F2EC;
        private const uint SecondaryText = 0x00CEBEAE;
        private const uint MutedText = 0x00938176;
        private const uint Accent = 0x00EFB06A;
        private const uint Divider = 0x00483B32;
        private const int ConsoleStripBottom = 88;
        private const int HeaderBottom = 21; // Exit, the stream and Settings; the consoles are below.
        private const int ListTop = 125;
        private const int LibraryHeight = 288;
        private int visibleListRows = 6;
        private int ListRowHeight => LibraryHeight / visibleListRows;
        private const int ListScrollbarX = 463;
        private const int DetailedScrollbarX = 453;
        private static readonly UIRect SelectAllBounds = new(13, 114, 53, 14);
        private static readonly UIRect BatchRefreshBounds = new(68, 114, 14, 11);
        private static readonly UIRect SearchBounds = new(141, 96, 131, 19);
        private static readonly UIRect SearchClearBounds = new(253, 96, 19, 19);
        private static readonly UIRect SortButtonBounds = new(277, 96, 48, 19);
        private static readonly UIRect SortMenuBounds = new(257, 117, 198, 192);
        private static readonly UIRect ListViewBounds = new(330, 96, 20, 19);
        private static readonly UIRect DetailedViewBounds = new(354, 96, 20, 19);
        internal static readonly string[] SortOptions =
        [
            "Name: A-Z", "Name: Z-A", "Most Played", "Least Played", "Longest Played", "Shortest Played"
        ];
        private static readonly UIRect DeleteDialogBounds = new(134, 145, 372, 174);
        private static readonly UIRect DiscDialogBounds = new(100, 139, 440, 180);
        private static readonly UIRect DiscYesBounds = new(170, 270, 83, 32);
        private static readonly UIRect DiscNoBounds = new(278, 270, 83, 32);
        private static readonly UIRect DiscCancelBounds = new(386, 270, 83, 32);
        private static readonly UIRect DeleteYesBounds = new(245, 272, 67, 32);
        private static readonly UIRect DeleteNoBounds = new(330, 272, 67, 32);
        private static readonly UIRect GameTitleBounds = new(329, 156, 286, 30);
        private static readonly UIRect GameSettingsBackBounds = new(22, 94, 34, 29);
        private static readonly UIRect DetailedUpBounds = new(20, 125, 28, 33);
        private static readonly UIRect DetailedDownBounds = new(20, 379, 28, 33);
        private static readonly UIRect DetailedArtworkBounds = new(38, 127, 181, 284);
        private static readonly UIRect DetailedDragMargin = new(20, 158, 28, 221);
        private static readonly UIRect ExpansionEnabledBounds = new(516, 225, 99, 29);
        private static readonly byte[] DefaultDVDArtwork = LoadDefaultDVDArtwork();
        private static readonly byte[] DefaultExecutableArtwork = LoadDefaultExecutableArtwork();
        private static readonly byte[] InsertedDiscIcon = LoadEmbeddedArtwork("PX86.Resources.Consoles.Console-InsertedDisc.png");

        private readonly ConsoleLibrary consoleLibrary = new();
        private readonly MenuFog fog = new();
        private GameLibrary gameLibrary = new();
        // Keep searchable metadata for all consoles; saved covers are read
        // and decoded on demand, independent of library navigation.
        private GameLibrary[] allGameLibraries = [];

        internal (string Name, string File)[] DiscLibrary(Consoles type)
        {
            for (int i = 0; i < allGameLibraries.Length && i < consoles.Length; i++)
                if (consoles[i].ConsoleType == (byte)type)
                    return (allGameLibraries[i].Games ?? []).Where(game => game.MediaType == 0 &&
                        !string.IsNullOrWhiteSpace(game.FilePath)).OrderBy(game => game.Name, StringComparer.OrdinalIgnoreCase)
                        .Select(game => (game.Name, game.FilePath)).ToArray();
            return [];
        }

        internal (string Title, string File)[] GamesOf(Consoles type)
        {
            for (int i = 0; i < allGameLibraries.Length && i < consoles.Length; i++)
                if (consoles[i].ConsoleType == (byte)type)
                    return [.. (allGameLibraries[i].Games ?? []).Where(game => !string.IsNullOrWhiteSpace(game.FilePath))
                        .Select(game => (string.IsNullOrWhiteSpace(game.Name) ? System.IO.Path.GetFileNameWithoutExtension(game.FilePath) : game.Name, game.FilePath))
                        .OrderBy(game => game.Item1, StringComparer.CurrentCultureIgnoreCase)];
            return [];
        }

        public (string Title, long DatabaseId, bool HasArtwork, string ArtworkKey) GetGamePresence(string filePath, byte consoleType, bool resolveArtworkKey = false)
        {
            for (int i = 0; i < allGameLibraries.Length && i < consoles.Length; i++)
            {
                if (consoles[i].ConsoleType != consoleType) continue;
                foreach (GameEntry game in allGameLibraries[i].Games)
                    if (string.Equals(game.FilePath, filePath, StringComparison.OrdinalIgnoreCase))
                    {
                        // Hash original encoded bytes, never the decoded thumbnail.
                        bool hasArtwork = game.ArtworkLength > 0;
                        // GB can intentionally use a GBC cover via the existing
                        // compatibility resolver; retain that legacy route.
                        byte[] encoded = resolveArtworkKey && consoleType != (byte)Consoles.GameBoy && hasArtwork
                            ? game.Artwork : [];
                        string artworkKey = encoded.Length > 0
                            ? "art:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(encoded))
                            : string.Empty;
                        return (game.Name, game.DatabaseId, hasArtwork, artworkKey);
                    }
                break;
            }
            return (Path.GetFileNameWithoutExtension(filePath), 0, false, string.Empty);
        }


        private Task<List<GameInfo>>? importingGame;
        private Task<List<GameInfo>>? refreshingArtwork;
        private byte refreshingArtworkConsole;
        private int hoveredArtwork = -1;
        private readonly Queue<GameInfo> pendingImports = new();
        private bool importActive;
        private double importCompletedSeconds;
        private int importPercent;
        private string importStage = string.Empty, progressTitle = "IMPORTING GAMES";
        private int importedGameCount;
        private int importedArtworkCount;
        private int skippedGameCount;
        private int existingGameCount;
        private int pickedGameCount;
        private Task<bool>? savingLibrary;
        private string savingLibraryPath = string.Empty;
        private string saveSuccess = string.Empty;
        private string saveFailure = string.Empty;
        private ConsoleLibrary.ConsoleEntry[] consoles = [];
        private GameEntry[] games = [];
        private string gameLibraryPath = string.Empty;
        private readonly UIButton consoleSettingsButton;
        private readonly UIButton applicationSettingsButton;
        private readonly UIButton exitButton;
        private readonly UIButton streamButton;
        private readonly UIButton gameSettingsButton;
        private readonly UIButton cheatCodesButton;
        private readonly UIButton addButton;
        private readonly UIButton addFolderButton;
        private readonly UIButton deleteButton;
        private readonly Dictionary<Consoles, List<(ConsoleMenuAction Action, UIButton Button)>> consoleActions = new();
        private readonly UIDropdown quickSlotSelector;
        private int quickSlotScroll;
        private int quickSlotHover = -1;
        private const int QuickSlotVisibleRows = 6;
        private const int QuickSlotRowHeight = 23;
        private (int Slot, string Name)[] quickSlots = [];
        private string quickGameKey = string.Empty;
        private int quickSlot = -1;
        private bool quickSlotsOpen;

        private readonly UIButton saveSettingsButton;
        private readonly UIButton cancelSettingsButton;
        private readonly UIButton changeArtworkButton;
        private readonly UIButton browseExpansionButton;
        private readonly UIButton editPatchesButton;
        private int selectedConsole;
        private double displayedConsole;
        private int targetConsole;
        private int selectedGame;
        private double displayedGame;
        private double detailedScrollTarget;
        private bool carouselSelectionPendingSave;
        private int gameOffset;
        private int pendingGameSelection = -1;
        private string? pendingGamePath;
        private bool detailedView;
        private string searchText = string.Empty;
        private bool searchFocused;
        private int searchCaret;
        private bool searchSelectAll;
        private int selectedUnresolvedArtwork;
        private int sortOrder;
        private bool sortMenuOpen;
        private int sortHover = -1;
        private bool draggingConsole;
        private bool movedConsole;
        private float dragStartX;
        private double dragStartPosition;
        private bool draggingGame;
        private bool movedGame;
        private float dragStartY;
        private double dragStartGamePosition;
        private bool draggingListScrollbar;
        private bool draggingDetailedScrollbar;
        private float scrollbarGrabOffset;
        private float detailedScrollbarGrabOffset;
        // Checked entries are identified by path, not row index, so sorting cannot change the selection.
        private readonly HashSet<string> checkedGamePaths = new(StringComparer.OrdinalIgnoreCase);
        private string[] pendingDeletePaths = [];
        private double fogRed;
        private double fogGreen;
        private double fogBlue;
        private double loadingRotation;
        private int pendingDeleteIndex = -1;
        private int deleteHover;
        private bool editingGameSettings;
        private double settingsTransition;
        private bool gameSettingsBackHover;
        private string editedGameTitle = string.Empty;
        private byte[] editedArtwork = [];
        private bool artworkChanged;
        private GameLibrary.GameSettings editedSettings;
        private int editField;
        private int editCaret;
        private bool editSelectAll;
        private string status = "Choose a console, then select a game.";
        private bool playSessionActive;
        private string playSessionPath = string.Empty;
        private byte playSessionConsoleType;
        private long playSessionTicks;
        private Task? statsSaving;
        private string pendingPlayPath = string.Empty;
        // A game was asked for: the menu takes nothing else until it runs or could not start.
        private volatile bool starting;
        private int startingCompletions;
        private bool Locked => starting || refreshingArtwork != null;
        private static readonly UIRect StartingBounds = new(130, 192, 380, 76);
        private byte pendingPlayConsoleType;
        // Runtime-only disc selection. This is never written into Games.gdb.
        private readonly ConcurrentDictionary<Consoles, string> insertedDiscs = new();
        private readonly ConcurrentDictionary<Consoles, bool> manuallyInsertedDiscs = new();
        private Consoles? pendingManualInsert;
        private string lastDiscPath = string.Empty;
        private enum DiscConfirmation { None, FastBoot, FullBoot, BootBios, MissingFile, Notice, AddPrograms }
        private DiscConfirmation discConfirmation;
        private string requestedDiscPath = string.Empty;
        private string requestedDiscTitle = string.Empty;
        private int discDialogHover;
        private string noticeTitle = string.Empty;
        private string noticeText = string.Empty;
        private volatile Tuple<string, string>? requestedNotice;
        // Does what needed the missing file, with the one that was located.
        private Action<string>? missingFileFound;

        private (UIRect Bounds, string Caption, int Choice)[] DiscDialogButtons => discConfirmation switch
        {
            DiscConfirmation.Notice => [(DiscNoBounds, "OKAY", 1)],
            DiscConfirmation.MissingFile => [(new UIRect(224, 270, 83, 32), "Locate", 1), (new UIRect(332, 270, 83, 32), "Cancel", 3)],
            DiscConfirmation.AddPrograms => [(new UIRect(224, 350, 83, 32), "Add", 1), (new UIRect(332, 350, 83, 32), "Cancel", 3)],
            _ => [(DiscYesBounds, "Yes", 1), (DiscNoBounds, "No", 2), (DiscCancelBounds, "Cancel", 3)]
        };

        private int DiscDialogChoiceAt(UIRenderContext canvas, int x, int y)
        {
            foreach (var button in DiscDialogButtons)
                if (canvas.HitTest(button.Bounds, x, y)) return button.Choice;
            return 0;
        }
        private readonly Queue<(string Command, string File, string Title)> discCommands = new();
        private bool discSequenceActive;
        private Consoles discSequenceConsole;

        // The host reports successful media operations. The menu never mounts media itself.
        public void SetInsertedDisc(Consoles type, string path)
        {
            insertedDiscs[type] = path;
            if (string.IsNullOrEmpty(path)) manuallyInsertedDiscs[type] = false;
        }

        public bool IsDiscManuallyInserted(Consoles type) =>
            manuallyInsertedDiscs.TryGetValue(type, out bool manual) && manual;

        private string InsertedDisc(Consoles type) =>
            insertedDiscs.TryGetValue(type, out string? path) ? path : string.Empty;

        // Intentional integration points only: the menu never changes emulator state.
        public Action<string>? SystemSettingsRequested;
        public Action? ApplicationSettingsRequested;
        public Action? ExitRequested;
        public Action? StreamRequested;
        internal Action<Consoles, string, string, string>? CheatCodesRequested;
        // The automatic check found a new version.
        internal Action? UpdateFound;
        public Action<string, string?>? ActiveGameTitleRequested;

        public MainMenu() : base("MainMenu", "Library")
        {
            DrawFrame = false;
            OpaqueBackground = true;

            consoleSettingsButton = new UIButton("Console Settings", new UIRect(471, 118, 158, 23), OpenSystemSettings) { MenuStyle = true };
            applicationSettingsButton = new UIButton("Settings", new UIRect(546, 1, 76, 20), () => ApplicationSettingsRequested?.Invoke()) { MenuStyle = true };
            exitButton = new UIButton("Exit", new UIRect(10, 1, 48, 20), () => ExitRequested?.Invoke()) { MenuStyle = true };
            streamButton = new UIButton("Go Live", new UIRect(278, 1, 84, 20), () => StreamRequested?.Invoke()) { Light = GoLiveLight };
            gameSettingsButton = new UIButton("Game Settings", new UIRect(471, 142, 158, 23), () => OpenGameSettings()) { MenuStyle = true };
            cheatCodesButton = new UIButton("Cheat Codes", new UIRect(471, 166, 158, 23), OpenCheatCodes) { MenuStyle = true };
            addButton = new UIButton("Add", new UIRect(471, 196, 56, 23), AddGame) { MenuStyle = true };
            addFolderButton = new UIButton("Add Folder", new UIRect(531, 196, 98, 23), AddFolder) { MenuStyle = true };
            deleteButton = new UIButton("Delete", new UIRect(471, 220, 158, 23), DeleteGame) { MenuStyle = true };
            saveSettingsButton = new UIButton("Save Changes", new UIRect(382, 355, 129, 32), SaveGameSettings) { MenuStyle = true };
            cancelSettingsButton = new UIButton("Cancel", new UIRect(514, 355, 102, 32), CancelGameSettings) { MenuStyle = true };
            changeArtworkButton = new UIButton("Change", new UIRect(47, 302, 119, 30), ChangeArtwork) { MenuStyle = true };
            browseExpansionButton = new UIButton("Browse", new UIRect(446, 225, 68, 30), BrowseExpansionPack) { MenuStyle = true };
            editPatchesButton = new UIButton("Edit", new UIRect(446, 297, 68, 31), OpenPatchEditor) { MenuStyle = true };
            Add(consoleSettingsButton);
            Add(applicationSettingsButton);
            Add(exitButton);
            Add(streamButton);
            Add(gameSettingsButton);
            Add(cheatCodesButton);
            Add(addButton);
            Add(addFolderButton);
            Add(deleteButton);
            Add(saveSettingsButton);
            Add(cancelSettingsButton);
            Add(changeArtworkButton);
            Add(browseExpansionButton);
            Add(editPatchesButton);
            quickSlotSelector = new UIDropdown(new UIRect(548, 320, 81, 25), () =>
            {
                RefreshQuickSlots();
                quickSlotsOpen = quickSlots.Length != 0 && !quickSlotsOpen;
                quickSlotHover = -1;
                if (quickSlotsOpen)
                {
                    int selectedIndex = Array.FindIndex(quickSlots, slot => slot.Slot == quickSlot);
                    quickSlotHover = selectedIndex;
                    quickSlotScroll = Math.Clamp(selectedIndex - QuickSlotVisibleRows / 2, 0, Math.Max(0, quickSlots.Length - QuickSlotVisibleRows));
                }
                UpdateButtons();
            }) { Visible = false };
            Add(quickSlotSelector);
            UpdateButtons();
        }

        public override void OnShow()
        {
            detailedView = PX86.Settings.GetU8("game_library_view_mode") != 0;
            int savedRows = PX86.Settings.GetU8("game_library_visible_rows");
            visibleListRows = savedRows >= 3 && savedRows <= 10 ? savedRows : 6;
            int savedSort = PX86.Settings.GetU8("game_library_sort_order");
            sortOrder = savedSort < SortOptions.Length ? savedSort : 0;
            if (allGameLibraries.Length == 0) LoadConsoleLibrary();
            else LoadGameLibrary();
            UpdateCheck.StartAutomatic();
        }

        public override void OnHide()
        {
            starting = false;
            searchFocused = false;
            searchSelectAll = false;
            draggingConsole = false;
            draggingGame = false;
            draggingListScrollbar = false;
            draggingDetailedScrollbar = false;
            sortMenuOpen = false;
            quickSlotsOpen = false;
            discConfirmation = DiscConfirmation.None;
            quickGameKey = string.Empty;
            editingGameSettings = false;
            ClosePatches();
            settingsTransition = 0;
            editedArtwork = [];
            editField = 0;
            UpdateButtons();
            UIRasterCache.ClearArtwork();
            SaveMenuSettings();
        }

        public override void OnCloseRequested() => SaveMenuSettings();

        private void SaveMenuSettings()
        {
            // In one write: a launch waits for it.
            Dictionary<string, string> values = new() { ["game_library_view_mode"] = detailedView ? "1" : "0" };
            if (consoles.Length > 0)
            {
                values["last_selected_console"] = ((uint)selectedConsole).ToString();
                AddSelectedGame(values);
            }
            PX86.Settings.SetValues(values);
        }

        private void SaveSelectedGame()
        {
            Dictionary<string, string> values = new();
            AddSelectedGame(values);
            PX86.Settings.SetValues(values);
        }

        private void AddSelectedGame(Dictionary<string, string> values)
        {
            if (!ConsoleAvailable() || selectedGame < 0 || selectedGame >= games.Length) return;

            byte type = consoles[selectedConsole].ConsoleType;
            values[$"last_selected_game_index_{type}"] = ((uint)selectedGame).ToString();
            values[$"last_selected_game_path_{type}"] = games[selectedGame].FilePath ?? string.Empty;
        }

        private void RestoreSelectedGame(bool finished = false)
        {
            if (pendingGameSelection < 0 || games.Length == 0) return;

            int index = -1;

            if (!string.IsNullOrEmpty(pendingGamePath))
                index = Array.FindIndex(games, game => string.Equals(game.FilePath, pendingGamePath, StringComparison.OrdinalIgnoreCase));

            // Prefer the saved file path; use the index as a fallback after loading.
            if (index < 0 && (finished || (string.IsNullOrEmpty(pendingGamePath) && pendingGameSelection < games.Length)))
                index = Math.Clamp(pendingGameSelection, 0, games.Length - 1);

            if (index < 0) return;

            selectedGame = index;
            displayedGame = index;
            detailedScrollTarget = index;
            gameOffset = Math.Clamp(index - visibleListRows / 2, 0, Math.Max(0, games.Length - visibleListRows));
            pendingGameSelection = -1;
            pendingGamePath = null;
            UpdateButtons();
        }

        private void SelectionChanged()
        {
            pendingGameSelection = -1;
            pendingGamePath = null;
        }

        public override bool WantsAnimation() => true;

        // Request frames more frequently during the settings slide while
        // leaving the regular main menu at its existing animation cadence.
        public override int AnimationMinimumDelayMs() =>
            settingsTransition != (editingGameSettings ? 1.0 : 0.0) ? 8 : 16;

        public override void OnAnimationFrame(double elapsedSeconds, double deltaSeconds)
        {
            UpdateStreamButton();
            if (starting && Volatile.Read(ref CrossThreadCMD.UICompletions) != startingCompletions && !CrossThreadCMD.UIHandling) starting = false;
            // It waits until nothing is being done here that leaving the page would undo.
            if (UpdateCheck.HasNews && NavigationLayer == 0 && !HasTextFocus && LibrarySettled && !discSequenceActive && importingGame == null &&
                savingLibrary == null && !draggingConsole && !draggingGame && !draggingListScrollbar && !draggingDetailedScrollbar)
                UpdateFound?.Invoke();
            if (requestedNotice is { } requested)
            {
                requestedNotice = null;
                ShowNotice(requested.Item1.ToUpperInvariant(), requested.Item2);
            }
            if (CrossThreadCMD.ReadAck(out bool succeeded))
            {
                if (pendingManualInsert.HasValue)
                {
                    if (!succeeded) manuallyInsertedDiscs[pendingManualInsert.Value] = false;
                    pendingManualInsert = null;
                }
                if (discSequenceActive)
                {
                    if (succeeded) SendNextDiscCommand();
                    else
                    {
                        discCommands.Clear();
                        discSequenceActive = false;
                        status = "The disc operation failed.";
                    }
                }
                UpdateButtons();
            }

            SaveRestedSelection(deltaSeconds);
            string mounted = ConsoleAvailable() ? InsertedDisc((Consoles)consoles[selectedConsole].ConsoleType) : string.Empty;
            if (!string.Equals(mounted, lastDiscPath, StringComparison.OrdinalIgnoreCase))
            {
                lastDiscPath = mounted;
                UpdateButtons();
            }
            uint targetFog = SelectedBackColor();
            double fogBlend = 1 - Math.Exp(-Math.Clamp(deltaSeconds, 0, 0.08) * 5.5);
            fogRed += (((targetFog >> 16) & 255) - fogRed) * fogBlend;
            fogGreen += (((targetFog >> 8) & 255) - fogGreen) * fogBlend;
            fogBlue += ((targetFog & 255) - fogBlue) * fogBlend;

            double previousTransition = settingsTransition;
            // Fast carousel-like slide: elapsed-time animation, with deceleration in Draw().
            // Avoid the old long, constant-speed travel and the slow smoothstep start.
            double transitionStep = Math.Clamp(deltaSeconds, 0, 0.1) / 0.24;
            settingsTransition = editingGameSettings
                ? Math.Min(1, settingsTransition + transitionStep)
                : Math.Max(0, settingsTransition - transitionStep);

            if (previousTransition != settingsTransition && (settingsTransition == 0 || settingsTransition == 1))
            {
                if (settingsTransition == 0 && !editingGameSettings) editedArtwork = [];
                UpdateButtons();
            }

            if (savingLibrary?.IsCompleted == true)
            {
                if (gameLibraryPath == savingLibraryPath)
                {
                    bool success = savingLibrary.IsCompletedSuccessfully && savingLibrary.Result;
                    status = success ? saveSuccess : saveFailure;
                }
                savingLibrary = null;
                UpdateButtons();
            }

            if (refreshingArtwork?.IsCompleted == true)
            {
                Task<List<GameInfo>> completed = refreshingArtwork;
                refreshingArtwork = null;
                int consoleIndex = Array.FindIndex(consoles, console => console.ConsoleType == refreshingArtworkConsole);
                int updated = 0;
                if (completed.IsCompletedSuccessfully && consoleIndex >= 0)
                {
                    GameLibrary library = allGameLibraries[consoleIndex];
                    Dictionary<string, int> indices = new(StringComparer.OrdinalIgnoreCase);
                    for (int i = 0; i < library.Games.Length; i++)
                        indices.TryAdd(library.Games[i].FilePath ?? string.Empty, i);
                    foreach (GameInfo resolved in completed.Result)
                    {
                        if (resolved.Artwork.Length == 0) continue;
                        if (!indices.TryGetValue(resolved.FilePath, out int index) || !NeedsArtworkRefresh(library.Games[index])) continue;

                        GameEntry entry = library.Games[index];
                        entry.Artwork = resolved.Artwork;
                        if (resolved.DatabaseId > 0) entry.DatabaseId = resolved.DatabaseId;
                        library.Games[index] = entry;
                        updated++;
                    }
                    if (updated > 0)
                    {
                        string success = $"Artwork refreshed: {updated}/{completed.Result.Count}.";
                        string failure = "Artwork updated, but saving the library failed.";
                        if (consoleIndex == selectedConsole)
                        {
                            // Artwork changes neither title nor sort order.
                            games = searchText.Length == 0 ? library.Games : library.Games.Where(MatchesSearch).ToArray();
                            SaveGameLibrary(success, failure);
                        }
                        else
                        {
                            GameLibrary snapshot = new(consoles[consoleIndex].ConsoleType);
                            snapshot.Games = (GameEntry[])library.Games.Clone();
                            string path = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", consoles[consoleIndex].Name, "Games.gdb");
                            savingLibraryPath = path;
                            saveSuccess = success;
                            saveFailure = failure;
                            Task<bool>? previousSave = savingLibrary;
                            savingLibrary = previousSave == null
                                ? Task.Run(() => snapshot.Save(path))
                                : previousSave.ContinueWith(_ => snapshot.Save(path), TaskScheduler.Default);
                        }
                    }
                }
                if (updated == 0)
                    status = completed.IsCompletedSuccessfully ? "No artwork received from GameDB." : "GameDB artwork refresh failed.";
                importCompletedSeconds = 1.5;
                Volatile.Write(ref importPercent, 100);
                Volatile.Write(ref importStage, updated > 0 ? $"Artwork refreshed: {updated}/{completed.Result.Count}." : status);
                hoveredArtwork = -1;
                UpdateButtons();
            }

            if (chosenGames.Count + chosenPrograms.Count != 0 && CanImportGames())
            {
                HashSet<string> ask = new(chosenPrograms.Except(chosenGames, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
                string[] paths = [.. chosenGames, .. ask];
                chosenGames.Clear();
                chosenPrograms.Clear();
                BeginGameImport(() => GameDB.WithoutTracks(paths), $"Identifying games (0/{paths.Length})", true, ask.Contains);
            }

            if (importingGame?.IsCompleted == true)
            {
                Task<List<GameInfo>> completed = importingGame;
                importingGame = null;
                if (completed.IsCompletedSuccessfully)
                {
                    skippedGameCount = Math.Max(0, pickedGameCount - existingGameCount - completed.Result.Count);
                    HoldPrograms(completed.Result);
                    QueueImports(completed.Result);
                    if (pendingImports.Count == 0)
                    {
                        status = programs.Length != 0 ? string.Empty : existingGameCount == 0 ? "No supported games found." : "No new games found.";
                        importActive = false;
                        ShowImportedGames();
                    }
                }
                else
                {
                    status = "Could not inspect the selected files.";
                    importActive = false;
                }
                UpdateButtons();
            }

            if (pendingImports.Count > 0 && savingLibrary == null)
                CompleteGameImport();

            if (importActive && importingGame == null && pendingImports.Count == 0 &&
                savingLibrary == null)
            {
                importActive = false;
                importCompletedSeconds = existingGameCount == 0 && programs.Length == 0 ? 1.0 : 0;
                Volatile.Write(ref importPercent, 100);
                Volatile.Write(ref importStage, "Import complete");
                ShowImportedGames();
            }
            else if (!importActive && importCompletedSeconds > 0)
            {
                importCompletedSeconds = Math.Max(0, importCompletedSeconds - Math.Clamp(deltaSeconds, 0, 0.08));
            }

            double fraction = 1 - Math.Exp(-Math.Clamp(deltaSeconds, 0, 0.08) * 18);
            if (!draggingConsole)
            {
                displayedConsole += (targetConsole - displayedConsole) * fraction;
                if (Math.Abs(targetConsole - displayedConsole) < 0.001)
                    displayedConsole = targetConsole;
            }
            if (!draggingGame)
            {
                displayedGame += (detailedScrollTarget - displayedGame) * fraction;
                if (Math.Abs(detailedScrollTarget - displayedGame) < 0.001)
                    displayedGame = detailedScrollTarget;
            }
            if (detailedView && games.Length > 0)
            {
                UpdateCarouselFocus();
                if (carouselSelectionPendingSave && !draggingGame && !draggingDetailedScrollbar &&
                    Math.Abs(detailedScrollTarget - displayedGame) < 0.001)
                {
                    SaveSelectedGame();
                    carouselSelectionPendingSave = false;
                }
            }
        }

        public override void Draw(UIRenderContext canvas)
        {
            uint fogColor = (uint)((int)fogRed << 16 | (int)fogGreen << 8 | (int)fogBlue);
            fog.Draw(canvas, fogColor);
            canvas.DrawLine(21, ConsoleStripBottom, 619, ConsoleStripBottom, Divider);
            DrawCarousel(canvas);

            int saved = canvas.PushClip(new UIRect(0, 89, 640, 325));
            // Fast at the start of either direction, easing to a stop at the destination.
            // Entering: ease out toward Settings. Returning: ease out toward Library.
            double t = settingsTransition;
            double progress = editingGameSettings ? 1 - Math.Pow(1 - t, 4) : Math.Pow(t, 4);

            if (settingsTransition < 1)
            {
                UIRenderContext library = canvas.Offset((float)(-640 * progress), 0);
                DrawLibraryBody(library);
                if (settingsTransition > 0 || editingGameSettings) DrawLibraryTransitionButtons(library);
            }

            if (settingsTransition > 0)
            {
                UIRenderContext settings = canvas.Offset((float)(640 * (1 - progress)), 0);
                DrawGameSettings(settings);
                if (settingsTransition < 1 || !editingGameSettings) DrawGameSettingsTransitionButtons(settings);
            }

            canvas.PopClip(saved);
            canvas.DrawLine(20, 414, 620, 414, Divider);
            DrawCredits(canvas);
        }

        // These are visual-only during the slide; the live controls become clickable once settled.
        private void DrawLibraryTransitionButtons(UIRenderContext canvas)
        {
            consoleSettingsButton.Draw(canvas, false);
            gameSettingsButton.Draw(canvas, false);
            cheatCodesButton.Draw(canvas, false);
            addButton.Draw(canvas, false);
            addFolderButton.Draw(canvas, false);
            deleteButton.Draw(canvas, false);
            foreach (var group in consoleActions.Values)
                foreach (var item in group)
                    if (item.Button.Visible) item.Button.Draw(canvas, false);
        }

        private void DrawGameSettingsTransitionButtons(UIRenderContext canvas)
        {
            saveSettingsButton.Draw(canvas, false);
            cancelSettingsButton.Draw(canvas, false);
            changeArtworkButton.Draw(canvas, false);
            browseExpansionButton.Draw(canvas, false);
            editPatchesButton.Draw(canvas, false);
        }

        private void DrawLibraryBody(UIRenderContext canvas)
        {
            if (!detailedView)
            {
                bool canCheck = ConsoleAvailable() && savingLibrary == null && importingGame == null && games.Length > 0;
                // Share the same X as the row checkboxes. Keep the subdued label
                // to its right, below the heading rather than beside LIBRARY.
                DrawLibraryCheckbox(canvas, 16, 120, canCheck && checkedGamePaths.Count == games.Length, canCheck);
                canvas.DrawText("Select All", new UIRect(25, 115, 40, 13), 8, false, MutedText);
                if (selectedUnresolvedArtwork > 0)
                    DrawRefreshIcon(canvas, BatchRefreshBounds, 3.8f, 1.2f, 2.5f,
                        CanRefreshArtwork() ? MainText : MutedText);
            }
            canvas.DrawText("LIBRARY", new UIRect(detailedView ? 24 : 38, 93, 100, 22), 17, true, MainText, true);
            DrawSearch(canvas);
            DrawSortButton(canvas);
            DrawViewToggle(canvas);
            string countText = checkedGamePaths.Count > 0
                ? $"{checkedGamePaths.Count} SELECTED" : games.Length == 1 ? "1 GAME" : $"{games.Length} GAMES";
            canvas.DrawText(countText, new UIRect(378, 96, 79, 19), 8, false, SecondaryText);
            if (importingGame != null || refreshingArtwork != null) DrawSpinner(canvas, 450, 120, 4);
            canvas.DrawLine(463, 112, 463, 389, Divider);
            // Small divider separates the global Settings and library-management controls.
            canvas.DrawLine(490, 192, 614, 192, Divider);
            if (ConsoleAvailable() && consoleActions.TryGetValue((Consoles)consoles[selectedConsole].ConsoleType, out var menuActions))
            {
                // The sole full-width divider separates PX86's actions from console-owned actions.
                if (menuActions.Exists(item => item.Action.Command.Length != 0))
                    canvas.DrawLine(482, 247, 624, 247, Divider);
                foreach (var item in menuActions)
                {
                    if (item.Action.Command.Length == 0)
                    {
                        int lineY = (int)item.Button.Bounds.Y + 4;
                        canvas.DrawLine(490, lineY, 614, lineY, Divider);
                    }
                }
            }

            if (!ConsoleAvailable())
            {
                canvas.DrawText(consoles.Length == 0 ? "NO CONSOLES AVAILABLE" : "CONSOLE UNAVAILABLE",
                    new UIRect(45, 245, 385, 34), 20, true, MainText);
            }
            else if (games.Length == 0)
            {
                canvas.DrawText(searchText.Length == 0 ? "NO GAMES ADDED" : "NO MATCHING GAMES", new UIRect(45, 232, 385, 34), 20, true, MainText);
                canvas.DrawText(searchText.Length == 0 ? "Select Add or Add Folder to build your library." : "Change or clear your search.",
                    new UIRect(42, 272, 392, 24), 13, false, SecondaryText);
            }
            else if (detailedView)
            {
                DrawDetailedView(canvas, games);
                DrawDetailedScrollbar(canvas);
            }
            else
            {
                for (int row = 0; row < visibleListRows && gameOffset + row < games.Length; row++)
                    DrawGameRow(canvas, games[gameOffset + row], gameOffset + row, ListTop + row * ListRowHeight,
                        row < visibleListRows - 1 && gameOffset + row + 1 < games.Length);

                DrawListScrollbar(canvas);
            }

        }

        public override void DrawOverlay(UIRenderContext canvas)
        {
            if (starting)
            {
                if (GameConsole.IsInitialized(GameConsole.ActiveType)) return;
                canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 125);
                canvas.BlurBackdrop(StartingBounds);
                canvas.Tint(StartingBounds, Background, 210);
                canvas.DrawText("Initializing console, please wait...", StartingBounds, 16, true, MainText);
                return;
            }

            if (editingPatches)
            {
                DrawPatchEditor(canvas);
                return;
            }

            if (sortMenuOpen)
            {
                DrawSortMenu(canvas);
                return;
            }

            if (quickSlotsOpen && quickSlots.Length != 0)
            {
                DrawQuickSlotDropdown(canvas);
                return;
            }

            if (importActive || importCompletedSeconds > 0 || refreshingArtwork != null)
            {
                DrawImportProgress(canvas);
                return;
            }

            if (discConfirmation != DiscConfirmation.None)
            {
                DrawDiscConfirmation(canvas);
                return;
            }

            if (pendingDeleteIndex < 0 || pendingDeleteIndex >= games.Length) return;

            DrawDialog(canvas, "DELETE FROM LIBRARY", pendingDeletePaths.Length > 1
                ? $"Are you sure you wish to delete {pendingDeletePaths.Length} games from this library?"
                : $"Are you sure you wish to delete '{games[pendingDeleteIndex].Name}'?");
            DrawDialogButton(canvas, "Yes", DeleteYesBounds, deleteHover == 1);
            DrawDialogButton(canvas, "No", DeleteNoBounds, deleteHover == 2);
        }

        private static void DrawDialog(UIRenderContext canvas, string title, string message)
        {
            // Frost the live fog and menu beneath the dialog, then darken it
            // enough for the text to stay readable.
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 125);
            canvas.Tint(new UIRect(130, 141, 380, 182), Panel, 48);
            canvas.BlurBackdrop(DeleteDialogBounds);
            canvas.Tint(DeleteDialogBounds, Background, 185);
            canvas.Tint(new UIRect(137, 148, 366, 38), SelectedPanel, 48);
            canvas.Tint(new UIRect(136, 145, 368, 1), SecondaryText, 65);
            canvas.DrawLine(153, 189, 486, 189, Divider);
            canvas.Tint(new UIRect(136, 318, 368, 1), SecondaryText, 40);
            canvas.DrawText(title, new UIRect(163, 160, 314, 24), 16, true, MainText);
            canvas.DrawParagraph(message, new UIRect(164, 202, 313, 58), 14, MainText);
        }

        private static void DrawDialogButton(UIRenderContext canvas, string caption, UIRect bounds, bool hovered)
        {
            if (hovered) canvas.Tint(bounds, Accent, 85);
            canvas.DrawText(caption, bounds, 14, hovered, hovered ? MainText : SecondaryText);
        }

        private void DrawDiscConfirmation(UIRenderContext canvas)
        {
            if (discConfirmation == DiscConfirmation.AddPrograms)
            {
                DrawPrograms(canvas);
                return;
            }
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 125);
            canvas.BlurBackdrop(DiscDialogBounds);
            canvas.Tint(DiscDialogBounds, Background, 210);
            canvas.Tint(new UIRect(105, 145, 430, 38), SelectedPanel, 48);
            canvas.DrawLine(116, 189, 524, 189, Divider);
            canvas.DrawText(discConfirmation switch { DiscConfirmation.MissingFile => "MISSING FILE", DiscConfirmation.Notice => noticeTitle, _ => "DISC IN TRAY" }, new UIRect(132, 151, 376, 30), 16, true, MainText);
            string message = discConfirmation == DiscConfirmation.Notice ? noticeText
                : discConfirmation == DiscConfirmation.MissingFile ? $"The file of '{requestedDiscTitle}' is missing:\n{requestedDiscPath}"
                : discConfirmation == DiscConfirmation.BootBios
                ? "A game disc is currently inserted, do you wish to eject first to start the BIOS?"
                : $"Selected disc for {(discConfirmation == DiscConfirmation.FastBoot ? "Fast" : "Full")} boot is not the same inserted disc. Do you wish to swap discs?";
            canvas.DrawParagraph(message, new UIRect(126, 202, 389, 57), 13, MainText);
            foreach (var (bounds, caption, choice) in DiscDialogButtons)
            {
                bool hovered = discDialogHover == choice;
                if (hovered) canvas.Tint(bounds, Accent, 85);
                canvas.DrawText(caption, bounds, 14, hovered, hovered ? MainText : SecondaryText);
            }
        }

        // Shown with the next frame of the menu.
        public void RequestNotice(string title, string text) => requestedNotice = Tuple.Create(title, text);

        private void ShowNotice(string title, string text)
        {
            noticeTitle = title;
            noticeText = text;
            OpenDiscConfirmation(DiscConfirmation.Notice);
        }

        internal static string AddedText(int added, int existing) =>
            $"{added} {(added == 1 ? "game" : "games")} added, {existing} already existed.";

        // Asks for the file of a game that is gone. False: it is there.
        private bool FileMissing(string path, string title, Action<string> found)
        {
            if (path.Length == 0 || Path.Exists(path)) return false;
            missingFileFound = found;
            OpenDiscConfirmation(DiscConfirmation.MissingFile, path, title);
            return true;
        }

        private void LocateMissingFile(string missing)
        {
            Action<string>? found = missingFileFound;
            missingFileFound = null;
            var console = consoles[selectedConsole];
            if (PX86.UserInterface.PickMovedFile(console, missing) is { } file) UseMovedFile(missing, file, found);
        }

        private void UseMovedFile(string missing, string file, Action<string>? found)
        {
            const string Title = "MISSING FILE";
            var console = consoles[selectedConsole];
            int index = Array.FindIndex(gameLibrary.Games, game => string.Equals(game.FilePath, missing, StringComparison.OrdinalIgnoreCase));
            GameInfo? game = GameDB.IdentifyGameFile(file);
            if (game?.ConsoleType != console.ConsoleType || index >= 0 && game.MediaType != gameLibrary.Games[index].MediaType)
            {
                ShowNotice(Title, $"'{Path.GetFileName(file)}' is not a {console.Name} game that can take its place.");
                return;
            }
            if (index >= 0)
            {
                if (!gameLibrary.MoveGame(console.Name, missing, file))
                {
                    ShowNotice(Title, $"'{Path.GetFileName(file)}' is already in the library as another game.");
                    return;
                }
                SortLibraryEntries();
                SelectionChanged();
                selectedGame = Math.Max(0, Array.FindIndex(games, entry => string.Equals(entry.FilePath, file, StringComparison.OrdinalIgnoreCase)));
                displayedGame = detailedScrollTarget = selectedGame;
                gameOffset = Math.Clamp(selectedGame - visibleListRows / 2, 0, Math.Max(0, games.Length - visibleListRows));
                quickGameKey = string.Empty;
                SaveMenuSettings();
                SaveGameLibrary("Game file located.", "Game file located, but saving the library failed.");
            }
            found?.Invoke(file);
        }

        private void OpenDiscConfirmation(DiscConfirmation confirmation, string path = "", string title = "")
        {
            discConfirmation = confirmation;
            requestedDiscPath = path;
            requestedDiscTitle = title;
            discDialogHover = 0;
            UpdateButtons();
        }

        private void CompleteDiscConfirmation(int choice)
        {
            DiscConfirmation confirmation = discConfirmation;
            discConfirmation = DiscConfirmation.None;
            discDialogHover = 0;
            if (confirmation is DiscConfirmation.Notice or DiscConfirmation.AddPrograms)
            {
                if (confirmation == DiscConfirmation.AddPrograms) ClosePrograms(choice == 1);
                UpdateButtons();
                return;
            }
            if (confirmation == DiscConfirmation.MissingFile)
            {
                string missing = requestedDiscPath;
                requestedDiscPath = requestedDiscTitle = string.Empty;
                if (choice == 1) LocateMissingFile(missing);
                else missingFileFound = null;
                UpdateButtons();
                return;
            }
            if (choice == 1)
            {
                if (confirmation == DiscConfirmation.BootBios)
                {
                    BeginDiscSequence(
                        ("eject_game", string.Empty, string.Empty),
                        ("boot_bios", string.Empty, string.Empty));
                }
                else if (confirmation == DiscConfirmation.FastBoot)
                {
                    BeginDiscSequence(
                        ("eject_game", string.Empty, string.Empty),
                        ("insert_game", requestedDiscPath, requestedDiscTitle),
                        ("fast_boot", requestedDiscPath, requestedDiscTitle));
                }
                else if (confirmation == DiscConfirmation.FullBoot)
                {
                    BeginDiscSequence(
                        ("eject_game", string.Empty, string.Empty),
                        ("insert_game", requestedDiscPath, requestedDiscTitle),
                        ("full_boot", requestedDiscPath, requestedDiscTitle));
                }
            }
            else if (choice == 2)
            {
                if (confirmation == DiscConfirmation.BootBios)
                {
                    SendRunnerMessage("boot_bios", string.Empty, string.Empty);
                }
                else if (confirmation == DiscConfirmation.FastBoot || confirmation == DiscConfirmation.FullBoot)
                {
                    Consoles active = (Consoles)consoles[selectedConsole].ConsoleType;
                    string path = InsertedDisc(active);
                    string title = GetGamePresence(path, (byte)active).Title;
                    SendRunnerMessage(confirmation == DiscConfirmation.FastBoot ? "fast_boot" : "full_boot", path, title);
                }
            }
            requestedDiscPath = string.Empty;
            requestedDiscTitle = string.Empty;
            UpdateButtons();
        }

        private void BeginDiscSequence(params (string Command, string File, string Title)[] commands)
        {
            if (discSequenceActive) return;
            // Before the first step: it may eject another disc.
            foreach (var step in commands)
                if (FileMissing(step.File, step.Title, found => BeginDiscSequence(Array.ConvertAll(commands,
                        command => command.File == step.File ? (command.Command, found, command.Title) : command)))) return;
            discCommands.Clear();
            discSequenceConsole = (Consoles)consoles[selectedConsole].ConsoleType;
            foreach (var command in commands)
                discCommands.Enqueue(command);
            discSequenceActive = discCommands.Count != 0;
            SendNextDiscCommand();
            UpdateButtons();
        }

        private void SendNextDiscCommand()
        {
            if (!ConsoleAvailable() || (Consoles)consoles[selectedConsole].ConsoleType != discSequenceConsole)
            {
                discCommands.Clear();
                discSequenceActive = false;
                status = "Disc operation cancelled because the active console changed.";
                return;
            }
            if (discCommands.Count == 0)
            {
                discSequenceActive = false;
                return;
            }

            var command = discCommands.Dequeue();
            if (!SendRunnerMessage(command.Command, command.File, command.Title))
            {
                discCommands.Clear();
                discSequenceActive = false;
            }
            else if (discCommands.Count == 0)
            {
                discSequenceActive = false;
            }
        }

        private void DrawImportProgress(UIRenderContext canvas)
        {
            int percent = Math.Clamp(Volatile.Read(ref importPercent), 0, 100);
            string stage = Volatile.Read(ref importStage) ?? string.Empty;
            UIRect dialog = new(91, 167, 458, 135);
            UIRect track = new(118, 253, 404, 19);

            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 115);
            canvas.Tint(dialog, Background, 236);
            canvas.DrawLine(92, 168, 548, 168, Accent);
            canvas.DrawText(progressTitle, new UIRect(116, 185, 310, 28), 19, true, MainText, true);
            canvas.DrawText(percent + "%", new UIRect(435, 185, 84, 28), 20, true, Accent);
            canvas.DrawText(stage, new UIRect(118, 222, 405, 23), 12, false, SecondaryText, true);
            canvas.Fill(track, Panel, 4);
            if (percent > 0)
                canvas.Fill(new UIRect(120, 255, 400f * percent / 100, 15), Accent, 3);
            canvas.DrawLine(118, 280, 522, 280, Divider);
        }

        private void DrawGameSettings(UIRenderContext canvas, bool overlay = false)
        {
            if (!overlay)
            {
                uint backInk = gameSettingsBackHover ? Accent : SecondaryText;
                canvas.DrawLine(42, 101, 34, 109, backInk, 2);
                canvas.DrawLine(34, 109, 42, 117, backInk, 2);
                canvas.DrawLine(35, 109, 49, 109, backInk, 2);
            }
            canvas.DrawText("GAME SETTINGS", new UIRect(overlay ? 35 : 59, 99, 555, 22), 15, true, MainText, true);
            canvas.DrawLine(27, 126, 614, 126, Divider);

            GameEntry? game = CurrentGame();
            if (game == null) return;

            canvas.Tint(new UIRect(36, 144, 140, 153), Panel, 55);
            if (!DrawGameArtwork(canvas, "settings:" + ArtworkKey(selectedGame), editedArtwork, game.Value.MediaType, new UIRect(38, 146, 136, 149), gameIndex: artworkChanged ? -1 : selectedGame))
                canvas.DrawText("NO ARTWORK", new UIRect(39, 211, 134, 25), 11, false, MutedText);

            canvas.DrawTextRight("Game Title:", new UIRect(185, 155, 132, 31), 12, true, SecondaryText);
            if (canvas.NeutralColors) canvas.DrawOverlayField(GameTitleBounds, editField == 1);
            else canvas.Tint(GameTitleBounds, Panel, editField == 1 ? (byte)122 : (byte)64);
            canvas.DrawText(editField == 1 ? editedGameTitle.Insert(Math.Clamp(editCaret, 0, editedGameTitle.Length), "│") : editedGameTitle, new UIRect(336, 159, 272, 24), 13, false, MainText, true);
            canvas.DrawLine(330, 186, 614, 186, editField == 1 ? Accent : Divider);

            canvas.DrawTextRight("Expansion Pack:", new UIRect(185, 224, 132, 31), 12, true, SecondaryText);
            canvas.DrawText(string.IsNullOrWhiteSpace(editedSettings.ExpansionPack) ? "None" : Path.GetFileName(editedSettings.ExpansionPack), new UIRect(329, 228, 114, 24), 11, false, string.IsNullOrWhiteSpace(editedSettings.ExpansionPack) ? MutedText : MainText, true);
            DrawSettingsCheckbox(canvas, ExpansionEnabledBounds, editedSettings.ExpansionEnabled, "Enabled", !string.IsNullOrWhiteSpace(editedSettings.ExpansionPack));

            canvas.DrawTextRight("Patches:", new UIRect(185, 297, 132, 31), 12, true, SecondaryText);
            canvas.DrawText($"{CountPatches(SavedPatchNames())} Selected", new UIRect(329, 301, 114, 24), 11, false, SecondaryText, true);
            DrawSettingsCheckbox(canvas, PatchesEnabledBounds, editedSettings.PatchesEnabled, "Enabled");

            canvas.DrawLine(37, 346, 613, 346, Divider);
            canvas.DrawText($"{game.Value.TimesPlayed:N0} times played     {FormatPlayTime(game.Value)} played", new UIRect(41, 390, 310, 18), 11, false, SecondaryText, true);
        }

        private static void DrawSettingsCheckbox(UIRenderContext canvas, UIRect bounds, bool checkedValue, string caption, bool available = true)
        {
            DrawCheckSquare(canvas, new UIRect(bounds.X + 2, bounds.Y + 5, 16, 16), checkedValue, available);
            if (caption.Length > 0)
                canvas.DrawText(caption, new UIRect(bounds.X + 24, bounds.Y, bounds.Width - 24, bounds.Height), 12, false, available ? MainText : MutedText, true);
        }

        private static void DrawCheckSquare(UIRenderContext canvas, UIRect square, bool checkedValue, bool available = true)
        {
            float edge = square.Width - 1;
            uint border = canvas.NeutralColors ? (available ? 0x00D8D8D8u : 0x00777777u) : (available ? 0x00D7BFA6u : 0x0075685Eu);
            canvas.Fill(square, canvas.NeutralColors ? 0x00242424u : (available ? 0x002B211Bu : 0x003B3530u));
            canvas.DrawLine(square.X, square.Y, square.X + edge, square.Y, border);
            canvas.DrawLine(square.X, square.Y + edge, square.X + edge, square.Y + edge, border);
            canvas.DrawLine(square.X, square.Y, square.X, square.Y + edge, border);
            canvas.DrawLine(square.X + edge, square.Y, square.X + edge, square.Y + edge, border);
            if (available && checkedValue) canvas.DrawText("✓", square, square.Width < 16 ? 10 : 13, true, MainText);
        }

        // Keep the tiny selection mark in the unused margin, without obscuring artwork.
        private static void DrawLibraryCheckbox(UIRenderContext canvas, float x, float y, bool checkedValue, bool available = true)
        {
            const float size = 5;
            uint border = Mix(Background, MutedText, available ? 0.46 : 0.23);
            canvas.DrawLine(x, y, x + size, y, border);
            canvas.DrawLine(x, y + size, x + size, y + size, border);
            canvas.DrawLine(x, y, x, y + size, border);
            canvas.DrawLine(x + size, y, x + size, y + size, border);
            if (available && checkedValue)
            {
                canvas.DrawLine(x + 1, y + 3, x + 2, y + 4, Accent);
                canvas.DrawLine(x + 2, y + 4, x + 4, y + 1, Accent);
            }
        }

        private void DrawSearch(UIRenderContext canvas)
        {
            canvas.Tint(SearchBounds, Panel, 135);
            canvas.DrawLine(SearchBounds.X, SearchBounds.Y + SearchBounds.Height,
                SearchBounds.X + SearchBounds.Width, SearchBounds.Y + SearchBounds.Height, searchFocused ? Accent : Divider);
            string text = searchText.Length == 0 && !searchFocused ? "Search..." : searchText;
            if (searchFocused) text = searchText.Insert(Math.Clamp(searchCaret, 0, searchText.Length), "│");
            UIRect textBounds = new(SearchBounds.X + 4, SearchBounds.Y, SearchBounds.Width - 25, SearchBounds.Height);
            if (searchFocused && searchSelectAll) canvas.Tint(textBounds, Accent, 55);
            int clip = canvas.PushClip(textBounds);
            // Keep the insertion point visible in a narrow toolbar field.
            if (searchFocused && text.Length > 21)
            {
                int start = Math.Clamp(searchCaret - 16, 0, text.Length - 21);
                text = text.Substring(start, Math.Min(21, text.Length - start));
            }
            canvas.DrawText(text, textBounds, 10, false, searchText.Length == 0 && !searchFocused ? MutedText : MainText, true);
            canvas.PopClip(clip);
            if (searchText.Length != 0)
            {
                canvas.DrawLine(259, 102, 266, 109, SecondaryText, 1.4f);
                canvas.DrawLine(266, 102, 259, 109, SecondaryText, 1.4f);
            }
        }

        private void DrawViewToggle(UIRenderContext canvas)
        {
            uint listInk = detailedView ? MutedText : Accent;
            uint detailInk = detailedView ? Accent : MutedText;
            for (int i = 0; i < 3; i++)
                canvas.DrawLine(334, 100 + i * 4, 346, 100 + i * 4, listInk, 1.5f);
            canvas.DrawLine(334, 112, 346, 112, listInk);
            canvas.DrawLine(358, 100, 370, 100, detailInk, 1.5f);
            canvas.DrawLine(358, 100, 358, 108, detailInk, 1.5f);
            canvas.DrawLine(370, 100, 370, 108, detailInk, 1.5f);
            canvas.DrawLine(358, 108, 370, 108, detailInk, 1.5f);
            canvas.DrawLine(358, 112, 370, 112, detailInk);
        }

        private void DrawSortButton(UIRenderContext canvas)
        {
            bool enabled = ConsoleAvailable() && importingGame == null && savingLibrary == null && gameLibrary.Games.Length > 0;
            canvas.Tint(SortButtonBounds, Panel, sortMenuOpen ? (byte)135 : (byte)65);
            canvas.DrawText("SORT", new UIRect(279, 96, 32, 19), 10, sortMenuOpen, enabled ? (sortMenuOpen ? Accent : SecondaryText) : MutedText);
            uint ink = enabled ? Accent : MutedText;
            canvas.DrawLine(313, 103, 317, 108, ink);
            canvas.DrawLine(317, 108, 321, 103, ink);
            if (sortMenuOpen) canvas.DrawLine(278, 115, 324, 115, Accent, 2);
        }

        private void DrawSortMenu(UIRenderContext canvas)
        {
            canvas.BlurBackdrop(SortMenuBounds);
            canvas.Tint(SortMenuBounds, Background, 224);
            canvas.DrawLine(SortMenuBounds.X + 1, SortMenuBounds.Y, SortMenuBounds.X + SortMenuBounds.Width - 1, SortMenuBounds.Y, Accent);
            for (int i = 0; i < SortOptions.Length; i++)
            {
                UIRect row = SortRowBounds(i);
                if (i == sortHover) canvas.Tint(row, Accent, 57);
                if (i == sortOrder) canvas.Fill(new UIRect(row.X + 2, row.Y + 6, 3, 17), Accent, 1);
                canvas.DrawText(SortOptions[i], new UIRect(row.X + 14, row.Y + 3, row.Width - 19, 22), 12, i == sortOrder, i == sortOrder ? MainText : SecondaryText);
            }
        }

        private bool MatchesSearch(GameEntry game) =>
            (game.Name ?? string.Empty).Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileNameWithoutExtension((game.FilePath ?? string.Empty).AsSpan()).Contains(searchText.AsSpan(), StringComparison.OrdinalIgnoreCase);

        private void SortLibraryEntries()
        {
            int mode = sortOrder < 2 ? 0 : sortOrder < 4 ? 1 : 2;
            bool ascending = sortOrder == 0 || sortOrder == 3 || sortOrder == 5;
            gameLibrary.Sort(mode, ascending);
            GameEntry[] entries = gameLibrary.Games ?? [];
            games = searchText.Length == 0 ? entries : entries.Where(MatchesSearch).ToArray();
            if (checkedGamePaths.Count > 0) checkedGamePaths.IntersectWith(games.Select(entry => entry.FilePath));
        }

        private void SetSearchText(string text)
        {
            if (string.Equals(searchText, text, StringComparison.Ordinal)) return;
            string? selectedPath = CurrentGame()?.FilePath;
            searchText = text;
            GameEntry[] entries = ConsoleAvailable() ? gameLibrary.Games ?? [] : [];
            games = searchText.Length == 0 ? entries : entries.Where(MatchesSearch).ToArray();
            checkedGamePaths.Clear();
            SelectionChanged();
            selectedGame = Array.FindIndex(games, entry => string.Equals(entry.FilePath, selectedPath, StringComparison.OrdinalIgnoreCase));
            if (selectedGame < 0) selectedGame = 0;
            displayedGame = detailedScrollTarget = selectedGame;
            gameOffset = Math.Clamp(selectedGame - visibleListRows / 2, 0, Math.Max(0, games.Length - visibleListRows));
            carouselSelectionPendingSave = false;
            hoveredArtwork = -1;
            UpdateButtons();
        }

        private void SelectSort(int order)
        {
            sortMenuOpen = false;
            sortHover = -1;
            if (order < 0 || order >= SortOptions.Length) return;
            sortOrder = order;
            PX86.Settings.SetValue("game_library_sort_order", (uint)sortOrder);
            SortLibraryEntries();
            SelectionChanged();
            selectedGame = 0;
            displayedGame = 0;
            detailedScrollTarget = 0;
            gameOffset = 0;
            pendingDeleteIndex = -1;
            UpdateButtons();
            SaveSelectedGame();
        }

        private void DrawListScrollbar(UIRenderContext canvas)
        {
            if (games.Length <= visibleListRows) return;

            int trackHeight = visibleListRows * ListRowHeight;
            int thumbHeight = Math.Max(22, trackHeight * visibleListRows / games.Length);
            int scrollRange = games.Length - visibleListRows;
            float thumbTop = ListTop + (trackHeight - thumbHeight) * gameOffset / (float)scrollRange;

            // The library/action divider doubles as the clickable scroll track.
            canvas.DrawLine(ListScrollbarX, ListTop, ListScrollbarX, ListTop + trackHeight, Divider, 3);
            canvas.Tint(new UIRect(ListScrollbarX - 4, thumbTop, 8, thumbHeight), Accent, 74);
            canvas.Fill(new UIRect(ListScrollbarX - 1, thumbTop + 2, 3, thumbHeight - 4), Accent, 2);
        }

        private void DrawDetailedScrollbar(UIRenderContext canvas)
        {
            if (games.Length <= 1) return;

            const int trackHeight = LibraryHeight;
            int thumbHeight = Math.Max(24, trackHeight / games.Length);
            float thumbTop = ListTop + (trackHeight - thumbHeight) * (float)(displayedGame / (games.Length - 1));
            canvas.DrawLine(DetailedScrollbarX, ListTop, DetailedScrollbarX, ListTop + trackHeight, Divider, 3);
            canvas.Tint(new UIRect(DetailedScrollbarX - 4, thumbTop, 8, thumbHeight), Accent, 74);
            canvas.Fill(new UIRect(DetailedScrollbarX - 1, thumbTop + 2, 3, thumbHeight - 4), Accent, 2);
        }

        private void ScrollDetailedTo(UIRenderContext canvas, int y)
        {
            if (games.Length <= 1) return;

            const int trackHeight = LibraryHeight;
            int thumbHeight = Math.Max(24, trackHeight / games.Length);
            float thumbTop = canvas.ToVirtualY(y) - ListTop - detailedScrollbarGrabOffset;
            double position = Math.Clamp(thumbTop / (trackHeight - thumbHeight), 0, 1);
            detailedScrollTarget = position * (games.Length - 1);
            displayedGame = detailedScrollTarget;
            UpdateCarouselFocus();
        }

        private void ScrollListTo(UIRenderContext canvas, int y)
        {
            int scrollRange = games.Length - visibleListRows;
            if (scrollRange <= 0) return;

            int trackHeight = visibleListRows * ListRowHeight;
            int thumbHeight = Math.Max(22, trackHeight * visibleListRows / games.Length);
            float thumbStart = canvas.ToVirtualY(y) - ListTop - scrollbarGrabOffset;
            gameOffset = Math.Clamp((int)Math.Round(thumbStart * scrollRange / (trackHeight - thumbHeight)), 0, scrollRange);
        }

        private static void DrawCredits(UIRenderContext canvas)
        {
            // Transparent vector-derived PNGs use the project's existing
            // embedded Console-*.png resource rule; nothing loads from disk.
            if (!canvas.DrawImage("Resources/Consoles/Console-Credit-Gtlcpimp.png", new UIRect(24, 420, 196, 26)))
                canvas.DrawText("Created by Gtlcpimp", new UIRect(24, 423, 195, 18), 10, false, MutedText, true);

            if (!canvas.DrawImage("Resources/Consoles/Console-Credit-Fatality.png", new UIRect(452, 420, 196, 26)))
                canvas.DrawText("Powered by Fatality", new UIRect(452, 423, 163, 18), 10, false, MutedText);
        }

        private void DrawLoading(UIRenderContext canvas)
        {
            // A small rotating sweep remains animated while ISO and HTTP work
            // proceeds asynchronously. All drawing stays on the UI thread.
            DrawSpinner(canvas, 238, 252, 27);
            canvas.DrawText("Loading library...", new UIRect(85, 295, 306, 24), 14, false, SecondaryText);
        }

        private void DrawSpinner(UIRenderContext canvas, float cx, float cy, float radius)
        {
            for (int i = 0; i < 12; i++)
            {
                double angle = loadingRotation + i * Math.PI / 6;
                float x = cx + (float)Math.Cos(angle) * (radius * 0.7f);
                float y = cy + (float)Math.Sin(angle) * (radius * 0.7f);
                float x2 = cx + (float)Math.Cos(angle) * radius;
                float y2 = cy + (float)Math.Sin(angle) * radius;
                canvas.DrawLine(x, y, x2, y2, Mix(Panel, Accent, (i + 1) / 12.0), radius >= 16 ? 3 : 2);
            }
        }

        private static byte[] LoadDefaultDVDArtwork()
        {
            // The project already embeds Resources/Consoles/Console-*.png.
            using Stream? stream = typeof(MainMenu).Assembly.GetManifestResourceStream("PX86.Resources.Consoles.Console-DVD.png");
            if (stream == null) return [];

            using MemoryStream image = new();
            stream.CopyTo(image);
            return image.ToArray();
        }

        private static byte[] LoadDefaultExecutableArtwork()
        {
            using Stream? stream = typeof(MainMenu).Assembly.GetManifestResourceStream("PX86.Resources.Consoles.Console-Executable.png");
            if (stream == null) return [];

            using MemoryStream image = new();
            stream.CopyTo(image);
            return image.ToArray();
        }

        private static byte[] LoadEmbeddedArtwork(string resourceName)
        {
            using Stream? stream = typeof(MainMenu).Assembly.GetManifestResourceStream(resourceName);
            if (stream == null) return [];

            using MemoryStream image = new();
            stream.CopyTo(image);
            return image.ToArray();
        }

        private bool DrawGameArtwork(UIRenderContext canvas, string key, byte[]? artwork, byte mediaType, UIRect bounds, float alpha = 1.0f, int gameIndex = -1)
        {
            if (artwork != null && artwork.Length > 0 && canvas.DrawArtwork(key, artwork, bounds, alpha))
                return true;
            return DrawFallbackArtwork(canvas, mediaType, bounds, alpha);
        }

        private bool DrawLibraryArtwork(UIRenderContext canvas, GameEntry game, UIRect bounds, float alpha = 1.0f)
        {
            if (game.Cover != null && canvas.DrawLibraryArtwork(game.Cover, bounds, alpha)) return true;
            return DrawFallbackArtwork(canvas, game.MediaType, bounds, alpha);
        }

        private bool DrawFallbackArtwork(UIRenderContext canvas, byte mediaType, UIRect bounds, float alpha)
        {
            if (mediaType == 1 && DefaultExecutableArtwork.Length > 0)
                return canvas.DrawArtwork("default-executable", DefaultExecutableArtwork, bounds, alpha);

            // All disc-based games use one shared fallback, regardless of console.
            if (mediaType == 0 && DefaultDVDArtwork.Length > 0)
                return canvas.DrawArtwork("default-dvd", DefaultDVDArtwork, bounds, alpha);

            byte consoleType = consoles[selectedConsole].ConsoleType;
            byte[] fallback = ConsoleLibrary.GetRegisteredGameArtwork(consoleType);
            if (fallback.Length > 0)
                return canvas.DrawArtwork($"default-console:{consoleType}", fallback, bounds, alpha);

            return false;
        }

        private const uint GoLiveLight = 0x0060C860, LiveLight = 0x004848F0, PausedLight = 0x0040B8F0;
        private void UpdateStreamButton()
        {
            GameplayRecorder recorder = GameConsole.Recorder;
            bool live = recorder.Streaming;
            streamButton.Caption = !live ? "Go Live" : recorder.Paused ? "Paused" : "Live";
            streamButton.Light = !live ? GoLiveLight : recorder.Paused ? PausedLight : LiveLight;
            streamButton.Enabled = live || recorder.CanStartFromLibrary;
            streamButton.Visible = applicationSettingsButton.Visible && recorder.OfferedInLibrary;
        }

        private void DrawCarousel(UIRenderContext canvas)
        {
            if (consoles.Length == 0) return;

            for (int index = 0; index < consoles.Length; index++)
            {
                double offset = WrappedDifference(index, displayedConsole);
                double distance = Math.Abs(offset);
                if (distance > 2.45) continue;

                ConsoleLibrary.ConsoleEntry console = consoles[index];
                float scale = (float)Math.Max(0.43, 1 - 0.23 * distance);
                double visibility = Math.Pow(Math.Max(0, 1 - distance / 2.6), 1.25);
                float alpha = (float)(visibility * (console.Enabled ? 1 : 0.28));
                float cx = 320 + (float)(offset * 126);
                float w = 56 * scale, h = 43 * scale;

                // Icon, label and glow share the same center; the glow and the brighter,
                // bold label mark the selected console.
                if (index == selectedConsole)
                    canvas.Glow(new UIRect(cx - 80, 11, 160, 76), console.BackColor, (float)Math.Max(0, 1 - distance / 2.5) * (console.Enabled ? 1.0f : 0.45f));
                // The highlighted console's own glow brightens; another one lights up in its color.
                float lit = HighlightOf(ConsoleTarget, index, index == selectedConsole);
                if (lit > 0)
                    canvas.Glow(index == selectedConsole ? new UIRect(cx - 95, 6, 190, 86) : new UIRect(cx - 68, 14, 136, 70),
                        console.BackColor, lit * (index == selectedConsole ? 1.0f : 0.9f));
                UIRect artwork = new(cx - w / 2, HeaderBottom + 1 + (43 - h) / 2, w, h);
                if (console.Artwork == null || console.Artwork.Length == 0 ||
                    !canvas.DrawArtwork($"console:{index}", console.Artwork, artwork, alpha))
                    canvas.Fill(artwork, Mix(Header, Panel, alpha), 4);

                uint ink = Mix(Background, console.Enabled ? MainText : MutedText, visibility);
                canvas.DrawText(console.Name ?? string.Empty,
                    new UIRect(cx - 83 * scale, 64, 166 * scale, 20),
                    Math.Max(10, (int)Math.Round(14 * scale)), distance < 0.45, ink);
            }

            if (consoles.Length > 1)
            {
                canvas.DrawText("‹", new UIRect(6, 32, 38, 42), 27, false, SecondaryText);
                canvas.DrawText("›", new UIRect(596, 32, 38, 42), 27, false, SecondaryText);
            }
        }

        private static bool NeedsArtworkRefresh(GameEntry game) =>
            game.MediaType != 1 && game.ArtworkLength == 0;

        private UIRect DetailedArtworkRect(int index)
        {
            double relative = index - displayedGame;
            double distance = Math.Abs(relative);
            float scale = (float)Math.Pow(0.8, distance);
            float width = 174 * scale, height = 198 * scale;
            float extension = (float)(29 * Math.Min(distance, 1) + 22 * Math.Clamp(distance - 1, 0, 1));
            float top = relative < 0 ? 166.0f - extension : 364.0f + extension - height;
            return new UIRect(40 + (174 - width) / 2, top, width, height);
        }

        private UIRect ArtworkRefreshBounds(int index)
        {
            if (!detailedView)
            {
                int size = Math.Min(18, ListRowHeight - 6);
                return new UIRect(80 - size - 2, ListTop + (index - gameOffset + 1) * ListRowHeight - size - 3, size, size);
            }

            UIRect artwork = DetailedArtworkRect(index);
            return new UIRect(artwork.X + artwork.Width - 33, artwork.Y + artwork.Height - 33, 26, 26);
        }

        private void DrawArtworkRefresh(UIRenderContext canvas, int index)
        {
            if (hoveredArtwork != index || refreshingArtwork != null || savingLibrary != null ||
                index < 0 || index >= games.Length || !NeedsArtworkRefresh(games[index])) return;

            UIRect bounds = ArtworkRefreshBounds(index);
            DrawRefreshIcon(canvas, bounds, detailedView ? 7.5f : 5.2f,
                detailedView ? 1.8f : 1.5f, detailedView ? 4.4f : 3.2f, MainText);
        }

        private static void DrawRefreshIcon(UIRenderContext canvas, UIRect bounds, float radius, float thickness, float headSize, uint ink)
        {
            canvas.Fill(bounds, SelectedPanel, (int)(bounds.Width / 2));
            float cx = bounds.X + bounds.Width / 2;
            float cy = bounds.Y + bounds.Height / 2;
            float start = -2.4f;
            float end = 2.65f;
            const int segments = 15;
            for (int segment = 0; segment < segments; segment++)
            {
                float a = start + (end - start) * segment / segments;
                float b = start + (end - start) * (segment + 1) / segments;
                canvas.DrawLine(cx + MathF.Cos(a) * radius, cy + MathF.Sin(a) * radius,
                    cx + MathF.Cos(b) * radius, cy + MathF.Sin(b) * radius, ink, thickness);
            }

            float tipX = cx + MathF.Cos(end) * radius;
            float tipY = cy + MathF.Sin(end) * radius;
            float tangentX = -MathF.Sin(end);
            float tangentY = MathF.Cos(end);
            float normalX = MathF.Cos(end);
            float normalY = MathF.Sin(end);
            canvas.DrawLine(tipX, tipY,
                tipX - tangentX * headSize + normalX * headSize * 0.55f,
                tipY - tangentY * headSize + normalY * headSize * 0.55f, ink, thickness);
            canvas.DrawLine(tipX, tipY,
                tipX - tangentX * headSize - normalX * headSize * 0.55f,
                tipY - tangentY * headSize - normalY * headSize * 0.55f, ink, thickness);
        }

        private bool CanRefreshArtwork() => ConsoleAvailable() && refreshingArtwork == null &&
            importingGame == null && savingLibrary == null && pendingImports.Count == 0 && !importActive;

        private void BeginArtworkRefresh(int index)
        {
            if (!CanRefreshArtwork()) return;
            GameEntry[] entries;
            if (index >= 0)
            {
                if (index >= games.Length || !NeedsArtworkRefresh(games[index])) return;
                entries = [games[index]];
            }
            else
            {
                entries = games.Where(entry => checkedGamePaths.Contains(entry.FilePath) && NeedsArtworkRefresh(entry)).ToArray();
            }
            if (entries.Length == 0) return;
            refreshingArtworkConsole = consoles[selectedConsole].ConsoleType;
            progressTitle = "REFRESHING BOX ART";
            importCompletedSeconds = 0;
            Volatile.Write(ref importPercent, 0);
            Volatile.Write(ref importStage, "Connecting to GameDB...");
            refreshingArtwork = GameDB.ResolveLibraryArtworkAsync(entries, refreshingArtworkConsole, (fraction, stage) =>
            {
                Volatile.Write(ref importPercent, (int)(fraction * 100));
                Volatile.Write(ref importStage, stage);
            });
            hoveredArtwork = -1;
            status = $"Checking GameDB for artwork ({entries.Length})...";
            UpdateButtons();
        }

        private int ArtworkAtPointer(UIRenderContext canvas, int x, int y)
        {
            if (!ConsoleAvailable() || editingGameSettings || importingGame != null || refreshingArtwork != null ||
                savingLibrary != null || games.Length == 0 || settingsTransition != 0 ||
                pendingDeleteIndex >= 0 || sortMenuOpen) return -1;

            if (!detailedView)
            {
                for (int row = 0; row < visibleListRows && gameOffset + row < games.Length; row++)
                {
                    int index = gameOffset + row;
                    if (NeedsArtworkRefresh(games[index]) &&
                        canvas.HitTest(new UIRect(38, ListTop + row * ListRowHeight + 2, 42, ListRowHeight - 4), x, y))
                        return index;
                }
                return -1;
            }

            // Hit-test the nearest card first; it is drawn over farther cards.
            if (!canvas.HitTest(DetailedArtworkBounds, x, y)) return -1;
            int closest = -1;
            double distance = double.MaxValue;
            for (int index = Math.Max(0, (int)Math.Floor(displayedGame) - 2);
                index <= Math.Min(games.Length - 1, (int)Math.Floor(displayedGame) + 3); index++)
            {
                double offset = Math.Abs(index - displayedGame);
                if (offset > 2.1 || offset >= distance || !canvas.HitTest(DetailedArtworkRect(index), x, y)) continue;
                closest = index;
                distance = offset;
            }
            return closest >= 0 && NeedsArtworkRefresh(games[closest]) ? closest : -1;
        }

        private void DrawGameRow(UIRenderContext canvas, GameEntry game, int index, int top, bool dividerBelow)
        {
            bool selected = index == selectedGame;
            int height = ListRowHeight;
            if (selected) canvas.Tint(new UIRect(25, top + 1, 426, height - 2), Accent, 49);
            if (dividerBelow) canvas.DrawLine(27, top + height - 1, 445, top + height - 1, selected ? SelectedPanel : Divider);
            if (selected) canvas.Fill(new UIRect(25, top + 3, 3, height - 6), Accent, 1);
            DrawLibraryCheckbox(canvas, 16, top + height / 2.0f - 2.5f, checkedGamePaths.Contains(game.FilePath));
            UIRect artwork = new(38, top + 2, 42, height - 4);
            if (!DrawLibraryArtwork(canvas, game, artwork))
            {
                if (height >= 43)
                {
                    canvas.DrawText("GAME", new UIRect(38, top + height / 2 - 16, 42, 17), 11, true, Accent);
                    canvas.DrawText("ART", new UIRect(38, top + height / 2, 42, 15), 10, false, SecondaryText);
                }
                else canvas.DrawText("NO ART", artwork, 9, false, SecondaryText);
            }

            string count = game.TimesPlayed == 1 ? "1 time played" : $"{game.TimesPlayed:N0} times played";
            if (height >= 43)
            {
                float line = height / 3.0f;
                canvas.DrawText(game.Name, new UIRect(90, top + 1, 347, line), 13, true, selected ? MainText : SecondaryText, true);
                canvas.DrawText("Media Type: " + MediaTypeName(game.MediaType), new UIRect(90, top + line, 347, line), 10, false, SecondaryText, true);
                canvas.DrawText($"{count}     •     {FormatPlayTime(game)} played", new UIRect(90, top + line * 2, 347, line - 1), 10, false, MutedText, true);
            }
            else
            {
                float line = height / 2.0f;
                canvas.DrawText(game.Name, new UIRect(90, top + 1, 347, line), 11, true, selected ? MainText : SecondaryText, true);
                canvas.DrawText($"{MediaTypeName(game.MediaType)}  •  {count}  •  {FormatPlayTime(game)} played",
                    new UIRect(90, top + line, 347, line - 1), 9, false, MutedText, true);
            }
            DrawArtworkRefresh(canvas, index);
            if (IsInsertedDisc(game)) DrawInsertedDisc(canvas, 431, top + height / 2.0f);
        }

        private void DrawDetailedView(UIRenderContext canvas, GameEntry[] games)
        {
            // Larger covers with wider separation; keep the outer cards clipped
            // beneath the library toolbar and above the footer.
            Span<int> visible = stackalloc int[6];
            int visibleCount = 0;
            int midpoint = (int)Math.Floor(displayedGame);
            for (int i = Math.Max(0, midpoint - 2); i <= Math.Min(games.Length - 1, midpoint + 3); i++)
                if (Math.Abs(i - displayedGame) <= 2.1) visible[visibleCount++] = i;
            for (int i = 1; i < visibleCount; i++)
            {
                int value = visible[i];
                int j = i - 1;
                while (j >= 0 && Math.Abs(visible[j] - displayedGame) < Math.Abs(value - displayedGame))
                {
                    visible[j + 1] = visible[j];
                    j--;
                }
                visible[j + 1] = value;
            }

            int artworkClip = canvas.PushClip(DetailedArtworkBounds);
            for (int n = 0; n < visibleCount; n++)
            {
                int index = visible[n];
                double relative = index - displayedGame;
                double distance = Math.Abs(relative);
                float scale = (float)Math.Pow(0.8, distance);
                float opacity = (float)Math.Max(0.5, 1 - distance * 0.22);
                float width = 174 * scale, height = 198 * scale;
                float extension = (float)(29 * Math.Min(distance, 1) + 22 * Math.Clamp(distance - 1, 0, 1));
                float top = relative < 0 ? 166.0f - extension : 364.0f + extension - height;
                UIRect artworkRect = new(40 + (174 - width) / 2, top, width, height);
                GameEntry game = games[index];
                if (!DrawLibraryArtwork(canvas, game, artworkRect, opacity))
                    canvas.DrawText("NO ARTWORK", artworkRect, Math.Max(10, (int)(13 * scale)), false, Mix(Panel, SecondaryText, opacity));
                DrawArtworkRefresh(canvas, index);
            }
            canvas.PopClip(artworkClip);

            // Up/down affordances also work by clicking, even without a mouse wheel.
            uint up = detailedScrollTarget > 0 ? Accent : MutedText;
            uint down = detailedScrollTarget < games.Length - 1 ? Accent : MutedText;
            canvas.DrawLine(24, 146, 33, 136, up, 2);
            canvas.DrawLine(33, 136, 42, 146, up, 2);
            canvas.DrawLine(24, 390, 33, 401, down, 2);
            canvas.DrawLine(33, 401, 42, 390, down, 2);

            GameEntry focused = games[selectedGame];
            canvas.DrawParagraph(focused.Name, new UIRect(226, 150, 207, 105), 17, MainText, true);
            canvas.DrawText("Media Type: " + MediaTypeName(focused.MediaType), new UIRect(226, 264, 207, 20), 13, false, SecondaryText, true);
            // The covers stay untouched; the rule under the title shows that they are highlighted.
            canvas.DrawLine(226, 304, 432, 304, Mix(Divider, Accent, HighlightOf(GameTarget, SelectedPart, true)));
            canvas.DrawText(focused.TimesPlayed == 1 ? "Played 1 time" : $"Played {focused.TimesPlayed:N0} times",
                new UIRect(226, 318, 205, 19), 12, false, MainText, true);
            canvas.DrawText($"Total time: {FormatPlayTime(focused)}",
                new UIRect(226, 342, 205, 19), 12, false, SecondaryText, true);
            if (IsInsertedDisc(focused)) DrawInsertedDisc(canvas, 420, 350);
        }

        private bool IsInsertedDisc(GameEntry game)
        {
            return game.MediaType == 0 && ConsoleAvailable() &&
                string.Equals(game.FilePath, InsertedDisc((Consoles)consoles[selectedConsole].ConsoleType),
                    StringComparison.OrdinalIgnoreCase);
        }

        private static void DrawInsertedDisc(UIRenderContext canvas, float x, float y)
        {
            if (InsertedDiscIcon.Length > 0)
                canvas.DrawArtwork("inserted-disc-icon", InsertedDiscIcon, new UIRect(x - 10, y - 10, 20, 20));
        }

        private static string FormatPlayTime(GameEntry game)
        {
            return game.HoursPlayed < 3600000
                ? $"{game.HoursPlayed / 60000} min"
                : $"{game.HoursPlayed / 3600000.0:0.00} hrs";
        }

        internal void PrepareTracking(string file)
        {
            if (string.IsNullOrWhiteSpace(file) || !ConsoleAvailable()) return;
            int gameIndex = Array.FindIndex(gameLibrary.Games, game => string.Equals(game.FilePath, file, StringComparison.OrdinalIgnoreCase));
            if (gameIndex < 0) return;
            pendingPlayPath = gameLibrary.Games[gameIndex].FilePath;
            pendingPlayConsoleType = consoles[selectedConsole].ConsoleType;
        }

        internal void StartPlaySession(long ticks)
        {
            if (playSessionActive) return;
            if (string.IsNullOrWhiteSpace(pendingPlayPath))
            {
                if (string.IsNullOrWhiteSpace(playSessionPath)) return;
                playSessionTicks = ticks;
                playSessionActive = true;
                return;
            }
            int consoleIndex = Array.FindIndex(consoles, console => console.ConsoleType == pendingPlayConsoleType);
            if (consoleIndex < 0) return;
            GameLibrary library = allGameLibraries[consoleIndex];
            int index = Array.FindIndex(library.Games, game => string.Equals(game.FilePath, pendingPlayPath, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;

            GameEntry game = library.Games[index];
            game.TimesPlayed++;
            library.Games[index] = game;
            if (consoleIndex == selectedConsole && searchText.Length != 0)
            {
                int visibleIndex = Array.FindIndex(games, entry => string.Equals(entry.FilePath, game.FilePath, StringComparison.OrdinalIgnoreCase));
                if (visibleIndex >= 0) games[visibleIndex] = game;
            }

            ConsoleLibrary.ConsoleEntry console = consoles[consoleIndex];
            console.TimesPlayed++;
            consoles[consoleIndex] = console;
            consoleLibrary.Consoles[consoleIndex] = console;

            playSessionPath = pendingPlayPath;
            playSessionConsoleType = console.ConsoleType;
            pendingPlayPath = string.Empty;
            playSessionTicks = ticks;
            playSessionActive = true;
            SavePlayStats();
        }

        private void AddPlaySessionTime(long ticks)
        {
            if (!playSessionActive) return;

            long frequency = System.Diagnostics.Stopwatch.Frequency;
            long elapsed = (long)((ticks - playSessionTicks) * (1000.0 / frequency));
            if (elapsed <= 0) return;
            playSessionTicks = ticks;

            int consoleIndex = Array.FindIndex(consoles, console => console.ConsoleType == playSessionConsoleType);
            if (consoleIndex < 0) return;
            GameLibrary library = allGameLibraries[consoleIndex];
            int index = Array.FindIndex(library.Games, game => string.Equals(game.FilePath, playSessionPath, StringComparison.OrdinalIgnoreCase));
            if (index < 0) return;

            GameEntry game = library.Games[index];
            game.HoursPlayed += (ulong)elapsed;
            library.Games[index] = game;
            if (consoleIndex == selectedConsole && searchText.Length != 0)
            {
                int visibleIndex = Array.FindIndex(games, entry => string.Equals(entry.FilePath, game.FilePath, StringComparison.OrdinalIgnoreCase));
                if (visibleIndex >= 0) games[visibleIndex] = game;
            }

            ConsoleLibrary.ConsoleEntry consoleEntry = consoles[consoleIndex];
            consoleEntry.HoursPlayed += (ulong)elapsed;
            consoles[consoleIndex] = consoleEntry;
            consoleLibrary.Consoles[consoleIndex] = consoleEntry;
        }

        internal void EndPlaySession(long ticks)
        {
            if (!playSessionActive)
            {
                pendingPlayPath = string.Empty;
                return;
            }
            AddPlaySessionTime(ticks);
            playSessionActive = false;
            pendingPlayPath = string.Empty;
            SavePlayStats();
            if (statsSaving != null && !statsSaving.IsCompleted)
                statsSaving.GetAwaiter().GetResult();
        }

        private void SavePlayStats()
        {
            // Only the played game's fixed-size statistics changed. Do not
            // clone the full library or resave its embedded artwork.
            int consoleIndex = Array.FindIndex(consoles, console => console.ConsoleType == playSessionConsoleType);
            if (consoleIndex < 0) return;
            GameLibrary library = allGameLibraries[consoleIndex];
            int gameIndex = Array.FindIndex(library.Games, game => string.Equals(game.FilePath, playSessionPath, StringComparison.OrdinalIgnoreCase));
            if (gameIndex < 0) return;
            GameLibrary gameSnapshot = new(playSessionConsoleType) { Games = [library.Games[gameIndex]] };
            ConsoleLibrary consoleSnapshot = new() { Consoles = (ConsoleLibrary.ConsoleEntry[])consoles.Clone() };
            string path = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", consoles[consoleIndex].Name, "Games.gdb");
            Task previous = statsSaving ?? Task.CompletedTask;
            statsSaving = Task.Run(async () =>
            {
                await previous.ConfigureAwait(false);
                if (!gameSnapshot.SaveStatistics(path))
                    ConsoleOutput.PrintLine(ConsoleColor.Red, "Unable to update game play statistics; Games.gdb was not rewritten.");
                consoleSnapshot.Save();
            });
        }

        private static string MediaTypeName(byte mediaType)
        {
            return mediaType switch
            {
                0 => "Game Disc", 1 => "Executable File", 2 => "ROM", _ => "Unknown"
            };
        }

        private string ArtworkKey(int index) => $"game:{selectedConsole}:{index}";
        private GameEntry[] CurrentGames() => games;

        private GameEntry? CurrentGame()
        {
            return selectedGame >= 0 && selectedGame < games.Length ? games[selectedGame] : null;
        }

        private void ShiftConsole(int steps)
        {
            if (steps == 0 || consoles.Length <= 1) return;
            SaveSelectedGame();
            targetConsole += steps;
            selectedConsole = Mod(targetConsole, consoles.Length);
            GameConsole.SwitchConsoles((Consoles)consoles[selectedConsole].ConsoleType);
            LoadGameLibrary();
        }

        private void LoadConsoleLibrary()
        {
            consoleLibrary.Load();
            consoles = consoleLibrary.Consoles ?? [];
            allGameLibraries = new GameLibrary[consoles.Length];
            // Read metadata and artwork locations, not encoded cover payloads.
            for (int i = 0; i < consoles.Length; i++)
            {
                ConsoleLibrary.ConsoleEntry console = consoles[i];
                GameLibrary library = new(console.ConsoleType);
                string path = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", console.Name, "Games.gdb");
                library.Load(path);
                allGameLibraries[i] = library;
            }

            string lastSelectedValue = PX86.Settings.GetString("last_selected_console");
            bool hasSavedSelection = uint.TryParse(lastSelectedValue, out uint lastSelected) && lastSelected < (uint)consoles.Length;
            selectedConsole = hasSavedSelection ? (int)lastSelected : Array.FindIndex(consoles, console => console.Enabled);
            if (selectedConsole < 0) selectedConsole = 0;
            targetConsole = selectedConsole;
            displayedConsole = selectedConsole;

            if (consoles.Length > 0)
                GameConsole.SwitchConsoles((Consoles)consoles[selectedConsole].ConsoleType);

            uint color = SelectedBackColor();
            fogRed = (color >> 16) & 255;
            fogGreen = (color >> 8) & 255;
            fogBlue = color & 255;
            LoadGameLibrary();
        }

        private uint SelectedBackColor()
        {
            return selectedConsole >= 0 && selectedConsole < consoles.Length
                ? consoles[selectedConsole].BackColor
                : ConsoleLibrary.GetDefaultBackColor(255);
        }

        private bool ConsoleAvailable()
        {
            return selectedConsole >= 0 && selectedConsole < consoles.Length && consoles[selectedConsole].Enabled;
        }

        private void LoadGameLibrary()
        {
            searchText = string.Empty;
            searchCaret = 0;
            searchFocused = false;
            searchSelectAll = false;
            hoveredArtwork = -1;
            draggingGame = false;
            draggingDetailedScrollbar = false;
            carouselSelectionPendingSave = false;
            checkedGamePaths.Clear();
            pendingDeletePaths = [];
            sortMenuOpen = false;
            games = [];
            gameLibraryPath = string.Empty;
            selectedGame = gameOffset = 0;
            displayedGame = 0;
            detailedScrollTarget = 0;
            pendingGameSelection = -1;
            pendingGamePath = null;
            pendingDeleteIndex = -1;

            if (!ConsoleAvailable())
            {
                status = consoles.Length == 0 ? "No consoles in library." : "Console Unavailable";
                UpdateButtons();
                return;
            }

            byte selectedType = consoles[selectedConsole].ConsoleType;
            string?[] savedSelection = PX86.Settings.GetValues([$"last_selected_game_index_{selectedType}", $"last_selected_game_path_{selectedType}"]);
            uint.TryParse(savedSelection[0], out uint savedIndex);
            pendingGameSelection = savedIndex > (uint)int.MaxValue ? int.MaxValue : (int)savedIndex;
            pendingGamePath = savedSelection[1];
            gameLibraryPath = Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", consoles[selectedConsole].Name, "Games.gdb");
            gameLibrary = allGameLibraries[selectedConsole];
            games = gameLibrary.Games ?? [];
            SortLibraryEntries();
            RestoreSelectedGame(true);
            status = string.Empty;
            UpdateButtons();
        }

        // The centered artwork is always the selected game in carousel mode.
        // List mode retains its explicitly clicked selection while scrolling.
        private void UpdateCarouselFocus()
        {
            if (!detailedView || games.Length == 0) return;

            int focused = Math.Clamp((int)Math.Round(displayedGame, MidpointRounding.AwayFromZero), 0, games.Length - 1);
            if (focused == selectedGame) return;

            SelectionChanged();
            selectedGame = focused;
            pendingDeleteIndex = -1;
            carouselSelectionPendingSave = true;
            UpdateButtons(refreshCheckedArtwork: false);
        }

        private void ScrollGames(int steps)
        {
            if (games.Length == 0 || steps == 0) return;

            if (detailedView)
            {
                detailedScrollTarget = Math.Clamp(detailedScrollTarget + steps, 0, games.Length - 1);
            }
            else
            {
                gameOffset = Math.Clamp(gameOffset + steps, 0, Math.Max(0, games.Length - visibleListRows));
            }
        }

        private static int Mod(int n, int length) => (n % length + length) % length;

        private double WrappedDifference(int item, double position)
        {
            double difference = item - position;
            while (difference > consoles.Length / 2.0) difference -= consoles.Length;
            while (difference < -consoles.Length / 2.0) difference += consoles.Length;
            return difference;
        }

        private static uint Mix(uint from, uint to, double opacity)
        {
            double t = Math.Clamp(opacity, 0, 1);
            int b = (int)((from & 255) * (1 - t) + (to & 255) * t);
            int g = (int)(((from >> 8) & 255) * (1 - t) + ((to >> 8) & 255) * t);
            int r = (int)(((from >> 16) & 255) * (1 - t) + ((to >> 16) & 255) * t);
            return (uint)(b | g << 8 | r << 16);
        }

        public override bool OnPointerDown(UIRenderContext canvas, int x, int y)
        {
            if (Locked) return true;
            if (settingsTransition > 0 && settingsTransition < 1) return true;
            if (importingGame != null) return true;

            if (discConfirmation != DiscConfirmation.None)
            {
                if (DiscDialogChoiceAt(canvas, x, y) is > 0 and int choice) CompleteDiscConfirmation(choice);
                return true;
            }
            if (pendingDeleteIndex >= 0)
            {
                if (canvas.HitTest(DeleteYesBounds, x, y)) ConfirmDelete();
                else if (canvas.HitTest(DeleteNoBounds, x, y)) CancelDelete();
                else if (!canvas.HitTest(DeleteDialogBounds, x, y)) CancelDelete();
                return true;
            }

            if (editingGameSettings)
            {
                if (editingPatches)
                {
                    HandlePatchPointerDown(canvas, x, y);
                    return true;
                }

                if (canvas.HitTest(GameSettingsBackBounds, x, y))
                {
                    CancelGameSettings();
                    return true;
                }

                if (canvas.HitTest(GameTitleBounds, x, y))
                {
                    editField = 1;
                    editCaret = editedGameTitle.Length;
                    editSelectAll = false;
                }
                else
                {
                    editField = 0;
                    if (!string.IsNullOrWhiteSpace(editedSettings.ExpansionPack) && canvas.HitTest(ExpansionEnabledBounds, x, y))
                        editedSettings.ExpansionEnabled = !editedSettings.ExpansionEnabled;
                    if (canvas.HitTest(PatchesEnabledBounds, x, y)) editedSettings.PatchesEnabled = !editedSettings.PatchesEnabled;
                }
                return true;
            }

            if (sortMenuOpen)
            {
                for (int i = 0; i < SortOptions.Length; i++)
                {
                    if (canvas.HitTest(new UIRect(SortMenuBounds.X + 7, SortMenuBounds.Y + 8 + i * 29, SortMenuBounds.Width - 14, 29), x, y))
                    {
                        SelectSort(i);
                        return true;
                    }
                }
                sortMenuOpen = false;
                sortHover = -1;
                return true;
            }

            if (ConsoleAvailable() && canvas.HitTest(SearchBounds, x, y))
            {
                searchFocused = true;
                searchSelectAll = false;
                if (searchText.Length != 0 && canvas.HitTest(SearchClearBounds, x, y))
                    SetSearchText(string.Empty);
                searchCaret = searchText.Length;
                return true;
            }
            searchFocused = false;
            searchSelectAll = false;

            if (!detailedView && selectedUnresolvedArtwork > 0 && canvas.HitTest(BatchRefreshBounds, x, y))
            {
                BeginArtworkRefresh(-1);
                return true;
            }

            int artworkIndex = ArtworkAtPointer(canvas, x, y);
            if (artworkIndex >= 0 && canvas.HitTest(ArtworkRefreshBounds(artworkIndex), x, y))
            {
                BeginArtworkRefresh(artworkIndex);
                return true;
            }

            if (canvas.HitTest(SortButtonBounds, x, y))
            {
                if (ConsoleAvailable() && importingGame == null && savingLibrary == null && gameLibrary.Games.Length > 0)
                    sortMenuOpen = true;
                return true;
            }

            if (!detailedView && games.Length > 0 && ConsoleAvailable() &&
                savingLibrary == null && importingGame == null &&
                canvas.HitTest(SelectAllBounds, x, y))
            {
                ToggleSelectAll();
                return true;
            }

            if (canvas.HitTest(ListViewBounds, x, y))
            {
                if (carouselSelectionPendingSave) SaveSelectedGame();
                carouselSelectionPendingSave = false;
                detailedView = false;
                detailedScrollTarget = selectedGame;
                displayedGame = selectedGame;
                PX86.Settings.SetValue("game_library_view_mode", 0u);
                return true;
            }
            if (canvas.HitTest(DetailedViewBounds, x, y))
            {
                detailedView = true;
                detailedScrollTarget = selectedGame;
                displayedGame = selectedGame;
                PX86.Settings.SetValue("game_library_view_mode", 1u);
                return true;
            }
            if (consoles.Length > 1 && canvas.HitTest(new UIRect(0, HeaderBottom, 45, ConsoleStripBottom - HeaderBottom), x, y))
            {
                ShiftConsole(-1);
                return true;
            }
            if (consoles.Length > 1 && canvas.HitTest(new UIRect(595, HeaderBottom, 45, ConsoleStripBottom - HeaderBottom), x, y))
            {
                ShiftConsole(1);
                return true;
            }
            if (consoles.Length > 1 && canvas.HitTest(new UIRect(45, HeaderBottom, 550, ConsoleStripBottom - HeaderBottom), x, y))
            {
                draggingConsole = true;
                movedConsole = false;
                dragStartX = canvas.ToVirtualX(x);
                dragStartPosition = displayedConsole;
                return true;
            }
            if (detailedView && games.Length > 1 &&
                canvas.HitTest(new UIRect(DetailedScrollbarX - 9, ListTop, 18, LibraryHeight), x, y))
            {
                const int trackHeight = LibraryHeight;
                int thumbHeight = Math.Max(24, trackHeight / games.Length);
                float thumbTop = ListTop + (trackHeight - thumbHeight) * (float)(displayedGame / (games.Length - 1));
                float pointerY = canvas.ToVirtualY(y);
                detailedScrollbarGrabOffset = pointerY >= thumbTop && pointerY < thumbTop + thumbHeight
                    ? pointerY - thumbTop : thumbHeight / 2.0f;
                draggingDetailedScrollbar = true;
                ScrollDetailedTo(canvas, y);
                return true;
            }
            if (!detailedView && games.Length > visibleListRows &&
                canvas.HitTest(new UIRect(ListScrollbarX - 9, ListTop, 18, visibleListRows * ListRowHeight), x, y))
            {
                int trackHeight = visibleListRows * ListRowHeight;
                int thumbHeight = Math.Max(22, trackHeight * visibleListRows / games.Length);
                float thumbTop = ListTop + (trackHeight - thumbHeight) * gameOffset / (float)(games.Length - visibleListRows);
                float pointerY = canvas.ToVirtualY(y);
                scrollbarGrabOffset = pointerY >= thumbTop && pointerY < thumbTop + thumbHeight
                    ? pointerY - thumbTop : thumbHeight / 2.0f;
                draggingListScrollbar = true;
                ScrollListTo(canvas, y);
                return true;
            }
            if (detailedView)
            {
                if (games.Length == 0) return false;
                if (canvas.HitTest(DetailedUpBounds, x, y))
                {
                    ScrollGames(-1);
                    return true;
                }
                if (canvas.HitTest(DetailedDownBounds, x, y))
                {
                    ScrollGames(1);
                    return true;
                }
                if (canvas.HitTest(DetailedArtworkBounds, x, y) ||
                    canvas.HitTest(DetailedDragMargin, x, y))
                {
                    draggingGame = true;
                    movedGame = false;
                    dragStartY = canvas.ToVirtualY(y);
                    dragStartGamePosition = displayedGame;
                    return true;
                }
                return false;
            }
            for (int row = 0; row < visibleListRows && row + gameOffset < games.Length; row++)
            {
                if (canvas.HitTest(new UIRect(12, ListTop + row * ListRowHeight, 439, ListRowHeight), x, y))
                {
                    int index = gameOffset + row;
                    if (canvas.HitTest(new UIRect(12, ListTop + row * ListRowHeight + ListRowHeight / 2.0f - 9, 12, 18), x, y))
                    {
                        if (savingLibrary == null && importingGame == null)
                            ToggleGameCheck(index);
                        return true;
                    }
                    SelectionChanged();
                    selectedGame = index;
                    pendingDeleteIndex = -1;
                    UpdateButtons();
                    SaveSelectedGame();
                    return true;
                }
            }
            return false;
        }

        public override bool OnPointerMove(UIRenderContext canvas, int x, int y)
        {
            if (settingsTransition > 0 && settingsTransition < 1) return false;
            if (draggingProgramScrollbar)
            {
                ScrollProgramsTo(canvas, y);
                return true;
            }
            if (editingPatches) return PatchPointerMove(canvas, x, y);
            if (editingGameSettings) return false;
            if (pendingDeleteIndex >= 0 || importingGame != null) return false;

            if (draggingListScrollbar)
            {
                ScrollListTo(canvas, y);
                return true;
            }
            if (draggingDetailedScrollbar)
            {
                ScrollDetailedTo(canvas, y);
                return true;
            }

            if (draggingGame)
            {
                if (games.Length == 0) return false;
                float dragDeltaY = canvas.ToVirtualY(y) - dragStartY;
                if (!movedGame && Math.Abs(dragDeltaY) < 5) return false;

                movedGame = true;
                detailedScrollTarget = Math.Clamp(dragStartGamePosition - dragDeltaY / 84.0, 0, games.Length - 1);
                displayedGame = detailedScrollTarget;
                UpdateCarouselFocus();
                return true;
            }

            if (!draggingConsole) return false;

            float offset = canvas.ToVirtualX(x) - dragStartX;
            if (!movedConsole && Math.Abs(offset) < 5) return false;

            movedConsole = true;
            displayedConsole = dragStartPosition - offset / 126.0;
            return true;
        }

        public override bool OnPointerHover(UIRenderContext canvas, int x, int y)
        {
            if (discConfirmation != DiscConfirmation.None)
            {
                int hover = DiscDialogChoiceAt(canvas, x, y);
                if (discDialogHover == hover) return false;
                discDialogHover = hover;
                return true;
            }
            if (pendingDeleteIndex >= 0)
            {
                int hover = canvas.HitTest(DeleteYesBounds, x, y) ? 1 :
                    canvas.HitTest(DeleteNoBounds, x, y) ? 2 : 0;
                if (deleteHover == hover) return false;
                deleteHover = hover;
                return true;
            }
            if (editingPatches)
            {
                return PatchPointerHover(canvas, x, y);
            }

            if (editingGameSettings)
            {
                bool hover = canvas.HitTest(GameSettingsBackBounds, x, y);
                if (hover == gameSettingsBackHover) return false;
                gameSettingsBackHover = hover;
                return true;
            }

            if (sortMenuOpen)
            {
                int nextSortHover = -1;
                for (int i = 0; i < SortOptions.Length; i++)
                    if (canvas.HitTest(new UIRect(SortMenuBounds.X + 7, SortMenuBounds.Y + 8 + i * 29, SortMenuBounds.Width - 14, 29), x, y))
                    {
                        nextSortHover = i;
                        break;
                    }
                if (nextSortHover == sortHover) return false;
                sortHover = nextSortHover;
                return true;
            }

            if (quickSlotsOpen)
            {
                UIRect bounds = QuickSlotDropdownBounds();
                int hover = -1;
                if (canvas.HitTest(bounds, x, y))
                {
                    int row = (int)((canvas.ToVirtualY(y) - bounds.Y - 4) / QuickSlotRowHeight);
                    if (row >= 0 && row < Math.Min(QuickSlotVisibleRows, quickSlots.Length)) hover = row + quickSlotScroll;
                }
                if (quickSlotHover != hover)
                {
                    quickSlotHover = hover;
                    return true;
                }
            }

            int artwork = ArtworkAtPointer(canvas, x, y);
            bool artworkChanged = hoveredArtwork != artwork;
            hoveredArtwork = artwork;

            int next = 0;
            if (pendingDeleteIndex >= 0)
            {
                if (canvas.HitTest(DeleteYesBounds, x, y)) next = 1;
                else if (canvas.HitTest(DeleteNoBounds, x, y)) next = 2;
            }

            if (deleteHover == next) return artworkChanged;
            deleteHover = next;
            return true;
        }

        public override bool OnPointerUp(UIRenderContext canvas, int x, int y)
        {
            EndPatchDrag();
            if (draggingProgramScrollbar)
            {
                draggingProgramScrollbar = false;
                return true;
            }
            if (settingsTransition > 0 && settingsTransition < 1) return true;
            if (editingGameSettings) return true;
            if (importingGame != null) return true;
            if (pendingDeleteIndex >= 0) return true;

            if (draggingListScrollbar)
            {
                draggingListScrollbar = false;
                ScrollListTo(canvas, y);
                return true;
            }
            if (draggingDetailedScrollbar)
            {
                draggingDetailedScrollbar = false;
                ScrollDetailedTo(canvas, y);
                detailedScrollTarget = Math.Round(detailedScrollTarget, MidpointRounding.AwayFromZero);
                UpdateCarouselFocus();
                return true;
            }

            if (draggingGame)
            {
                draggingGame = false;
                if (movedGame)
                    detailedScrollTarget = Math.Round(detailedScrollTarget, MidpointRounding.AwayFromZero);
                UpdateCarouselFocus();
                movedGame = false;
                return true;
            }

            if (!draggingConsole) return false;
            draggingConsole = false;

            if (movedConsole)
            {
                targetConsole = (int)Math.Round(displayedConsole);
                int next = Mod(targetConsole, consoles.Length);
                if (next != selectedConsole)
                {
                    SaveSelectedGame();
                    selectedConsole = next;
                    GameConsole.SwitchConsoles((Consoles)consoles[selectedConsole].ConsoleType);
                    LoadGameLibrary();
                }
            }
            else
            {
                for (int index = 0; index < consoles.Length; index++)
                {
                    double offset = WrappedDifference(index, displayedConsole);
                    float center = 320 + (float)(offset * 126);
                    if (!canvas.HitTest(new UIRect(center - 60, HeaderBottom, 120, ConsoleStripBottom - HeaderBottom), x, y)) continue;

                    int steps = Mod(index - selectedConsole, consoles.Length);
                    if (steps > consoles.Length / 2) steps -= consoles.Length;
                    ShiftConsole(steps);
                    break;
                }
            }

            if (movedConsole) PX86.Settings.SetValue("last_selected_console", (uint)selectedConsole);
            movedConsole = false;
            return true;
        }

        public override void OnPointerCancel()
        {
            EndPatchDrag();
            draggingConsole = false;
            movedConsole = false;
            draggingGame = false;
            movedGame = false;
            draggingListScrollbar = false;
            draggingDetailedScrollbar = false;
        }

        public override bool IsInteractiveAt(UIRenderContext canvas, int x, int y)
        {
            if (settingsTransition > 0 && settingsTransition < 1) return false;
            if (importingGame != null) return false;

            if (editingGameSettings)
            {
                if (editingPatches)
                    return PatchInteractiveAt(canvas, x, y);
                return canvas.HitTest(GameSettingsBackBounds, x, y) || canvas.HitTest(GameTitleBounds, x, y) ||
                    (!string.IsNullOrWhiteSpace(editedSettings.ExpansionPack) && canvas.HitTest(ExpansionEnabledBounds, x, y)) ||
                    canvas.HitTest(PatchesEnabledBounds, x, y);
            }

            if (pendingDeleteIndex >= 0)
                return canvas.HitTest(DeleteYesBounds, x, y) || canvas.HitTest(DeleteNoBounds, x, y);

            if (sortMenuOpen) return canvas.HitTest(SortMenuBounds, x, y) || canvas.HitTest(SortButtonBounds, x, y);
            if (ConsoleAvailable() && canvas.HitTest(SearchBounds, x, y)) return true;
            if (!detailedView && selectedUnresolvedArtwork > 0 && CanRefreshArtwork() && canvas.HitTest(BatchRefreshBounds, x, y)) return true;
            if (canvas.HitTest(SortButtonBounds, x, y)) return ConsoleAvailable() && importingGame == null && savingLibrary == null && gameLibrary.Games.Length > 0;

            if (consoles.Length > 1 && canvas.HitTest(new UIRect(0, HeaderBottom, 640, ConsoleStripBottom - HeaderBottom), x, y)) return true;
            if (canvas.HitTest(ListViewBounds, x, y)) return true;
            if (canvas.HitTest(DetailedViewBounds, x, y)) return true;
            if (!detailedView && games.Length > 0 && ConsoleAvailable() &&
                savingLibrary == null &&
                canvas.HitTest(SelectAllBounds, x, y)) return true;
            if (games.Length == 0 || !ConsoleAvailable()) return false;

            if (detailedView)
            {
                bool previous = detailedScrollTarget > 0 && canvas.HitTest(DetailedUpBounds, x, y);
                bool next = detailedScrollTarget < games.Length - 1 && canvas.HitTest(DetailedDownBounds, x, y);
                bool drag = canvas.HitTest(DetailedArtworkBounds, x, y) ||
                    canvas.HitTest(DetailedDragMargin, x, y);
                bool scrollbar = games.Length > 1 &&
                    canvas.HitTest(new UIRect(DetailedScrollbarX - 9, ListTop, 18, LibraryHeight), x, y);
                return previous || next || drag || scrollbar;
            }

            if (games.Length > visibleListRows &&
                canvas.HitTest(new UIRect(ListScrollbarX - 9, ListTop, 18, visibleListRows * ListRowHeight), x, y)) return true;

            for (int row = 0; row < visibleListRows && row + gameOffset < games.Length; row++)
                if (canvas.HitTest(new UIRect(12, ListTop + row * ListRowHeight, 439, ListRowHeight), x, y)) return true;

            return false;
        }

        public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps)
        {
            if (Locked) return true;
            if (discConfirmation != DiscConfirmation.None)
            {
                if (discConfirmation == DiscConfirmation.AddPrograms) ScrollPrograms(-steps * 3);
                return true;
            }
            if (quickSlotsOpen && (canvas.HitTest(QuickSlotDropdownBounds(), x, y) ||
                canvas.HitTest(quickSlotSelector.Bounds, x, y)))
            {
                quickSlotScroll = Math.Clamp(quickSlotScroll - steps, 0, Math.Max(0, quickSlots.Length - QuickSlotVisibleRows));
                quickSlotHover = -1;
                return true;
            }
            if (settingsTransition > 0 && settingsTransition < 1) return true;
            if (sortMenuOpen) return true;
            if (editingPatches)
            {
                ScrollPatches(steps);
                return true;
            }
            if (editingGameSettings) return true;
            if (importingGame != null) return true;
            if (pendingDeleteIndex >= 0) return true;

            if (canvas.HitTest(new UIRect(0, 0, 640, ConsoleStripBottom), x, y))
            {
                ShiftConsole(-steps);
                return true;
            }
            if (canvas.HitTest(new UIRect(20, ListTop, 447, detailedView ? LibraryHeight : visibleListRows * ListRowHeight), x, y))
            {
                ScrollGames(-steps);
                return true;
            }
            return false;
        }

        public override bool CapturesHostKeyboard() => Locked || searchFocused || discConfirmation != DiscConfirmation.None || pendingDeleteIndex >= 0 || editingGameSettings ||
            quickSlotsOpen || (settingsTransition > 0 && settingsTransition < 1);

        public override bool OnHostKeyUp(int key) => Locked || searchFocused || discConfirmation != DiscConfirmation.None || pendingDeleteIndex >= 0 || quickSlotsOpen;

        public override bool OnHostKeyDown(int key, bool controlDown)
        {
            if (Locked) return true;
            if (discConfirmation != DiscConfirmation.None)
            {
                if (key == 0x1B) CompleteDiscConfirmation(3);
                return true;
            }
            if (quickSlotsOpen)
            {
                if (key == 0x1B) // Escape
                {
                    quickSlotsOpen = false;
                    quickSlotSelector.Open = false;
                }
                else if (key == 0x26 || key == 0x28) // Up / Down
                {
                    int current = quickSlotHover >= 0 ? quickSlotHover :
                        Array.FindIndex(quickSlots, slot => slot.Slot == quickSlot);
                    quickSlotHover = Math.Clamp(current + (key == 0x26 ? -1 : 1), 0, quickSlots.Length - 1);
                    quickSlotScroll = Math.Clamp(quickSlotHover, Math.Min(quickSlotScroll, quickSlotHover),
                        Math.Max(0, quickSlots.Length - QuickSlotVisibleRows));
                    if (quickSlotHover >= quickSlotScroll + QuickSlotVisibleRows)
                        quickSlotScroll = quickSlotHover - QuickSlotVisibleRows + 1;
                }
                else if (key == 0x0D && quickSlotHover >= 0) SelectQuickSlot(quickSlotHover); // Enter
                return true;
            }
            if (pendingDeleteIndex >= 0)
            {
                if (key == 0x1B) CancelDelete();
                return true;
            }
            if (settingsTransition > 0 && settingsTransition < 1) return true;
            if (!editingGameSettings)
            {
                if (!searchFocused) return false;
                if (importingGame != null) return true;
                if (controlDown && key == 0x41)
                {
                    searchSelectAll = true;
                    return true;
                }
                if (controlDown && key == 0x56)
                {
                    string? clipboard = PX86.UserInterface.ReadClipboardText();
                    if (!string.IsNullOrEmpty(clipboard)) InsertSearchText(new string(clipboard.Where(c => !char.IsControl(c)).ToArray()));
                    return true;
                }
                switch (key)
                {
                    case 0x1B:
                    case 0x0D:
                        searchFocused = searchSelectAll = false;
                        break;
                    case 0x08:
                    case 0x2E:
                        if (searchSelectAll)
                        {
                            searchCaret = 0;
                            searchSelectAll = false;
                            SetSearchText(string.Empty);
                        }
                        else if (key == 0x08 && searchCaret > 0)
                            SetSearchText(searchText.Remove(--searchCaret, 1));
                        else if (key == 0x2E && searchCaret < searchText.Length)
                            SetSearchText(searchText.Remove(searchCaret, 1));
                        break;
                    case 0x25:
                        searchCaret = searchSelectAll ? 0 : Math.Max(0, searchCaret - 1);
                        searchSelectAll = false;
                        break;
                    case 0x27:
                        searchCaret = searchSelectAll ? searchText.Length : Math.Min(searchText.Length, searchCaret + 1);
                        searchSelectAll = false;
                        break;
                    case 0x24:
                        searchCaret = 0;
                        searchSelectAll = false;
                        break;
                    case 0x23:
                        searchCaret = searchText.Length;
                        searchSelectAll = false;
                        break;
                }
                return true;
            }

            if (editingPatches)
            {
                PatchKeyDown(key, controlDown);
                return true;
            }

            if (key == 0x1B) // Escape
            {
                if (editField != 0) editField = 0;
                else CancelGameSettings();
                return true;
            }

            if (editField == 0) return true;

            string value = editedGameTitle;
            editCaret = Math.Clamp(editCaret, 0, value.Length);

            if (controlDown && key == 0x41) // Ctrl+A
            {
                editSelectAll = true;
                return true;
            }

            if (controlDown && key == 0x56) // Ctrl+V
            {
                string? clipboard = PX86.UserInterface.ReadClipboardText();
                if (!string.IsNullOrEmpty(clipboard))
                {
                    clipboard = clipboard.Replace("\r", "").Replace("\n", " ");
                    int available = 256 - (editSelectAll ? 0 : value.Length);
                    if (available > 0) InsertEditedText(clipboard[..Math.Min(clipboard.Length, available)]);
                }
                return true;
            }

            switch (key)
            {
                case 0x08: // Backspace
                    if (editSelectAll)
                    {
                        SetEditedText(string.Empty);
                        editCaret = 0;
                        editSelectAll = false;
                    }
                    else if (editCaret > 0)
                    {
                        value = value.Remove(--editCaret, 1);
                        SetEditedText(value);
                    }
                    break;

                case 0x2E: // Delete
                    if (editSelectAll)
                    {
                        SetEditedText(string.Empty);
                        editCaret = 0;
                        editSelectAll = false;
                    }
                    else if (editCaret < value.Length) SetEditedText(value.Remove(editCaret, 1));
                    break;

                case 0x25: // Left
                    editSelectAll = false;
                    if (editCaret > 0) editCaret--;
                    break;

                case 0x27: // Right
                    editSelectAll = false;
                    if (editCaret < value.Length) editCaret++;
                    break;

                case 0x24: // Home
                    editSelectAll = false;
                    editCaret = 0;
                    break;

                case 0x23: // End
                    editSelectAll = false;
                    editCaret = value.Length;
                    break;

                case 0x0D: // Enter finishes the edit.
                    editField = 0;
                    break;
            }

            // The host is focused during editing. Do not route the same key to
            // Console keyboard/pad controls or emulator diagnostic hotkeys.
            return true;
        }

        public override bool OnHostCharacter(char character)
        {
            if (Locked) return true;
            if (quickSlotsOpen || pendingDeleteIndex >= 0 || discConfirmation != DiscConfirmation.None) return true;
            if (settingsTransition > 0 && settingsTransition < 1) return true;
            if (!editingGameSettings)
            {
                if (!searchFocused) return false;
                if (importingGame != null) return true;
                if (!char.IsControl(character)) InsertSearchText(character.ToString());
                return true;
            }
            if (editingPatches)
            {
                if (TypingPatch && !char.IsControl(character)) patchField!.Insert(character.ToString());
                return true;
            }
            if (editField == 0 || char.IsControl(character)) return true;

            string value = editedGameTitle;
            if (editSelectAll || value.Length < 256) InsertEditedText(character.ToString());
            return true;
        }

        private void InsertSearchText(string text)
        {
            int available = 256 - (searchSelectAll ? 0 : searchText.Length);
            if (available <= 0 || text.Length == 0) return;
            text = text[..Math.Min(text.Length, available)];
            if (searchSelectAll)
            {
                searchCaret = text.Length;
                searchSelectAll = false;
                SetSearchText(text);
                return;
            }
            string updated = searchText.Insert(searchCaret, text);
            searchCaret += text.Length;
            SetSearchText(updated);
        }

        private void InsertEditedText(string text)
        {
            string value = editedGameTitle;
            if (editSelectAll)
            {
                SetEditedText(text);
                editCaret = text.Length;
                editSelectAll = false;
                return;
            }
            editCaret = Math.Clamp(editCaret, 0, value.Length);
            SetEditedText(value.Insert(editCaret, text));
            editCaret += text.Length;
        }

        private void SetEditedText(string text) => editedGameTitle = text;

        private void RefreshQuickSlots()
        {
            GameEntry? game = CurrentGame();
            if (game == null || !ConsoleAvailable() || GameConsole.ActiveConsole == null ||
                GameConsole.ActiveType != (Consoles)consoles[selectedConsole].ConsoleType)
            {
                quickSlots = [];
                quickSlot = -1;
                return;
            }

            quickSlots = GameConsole.ActiveConsole.GetSaveStateSlots(game.Value.FilePath);
            if (quickSlots.Length == 0)
            {
                quickSlot = -1;
                return;
            }
            quickSlot = GameConsole.ActiveConsole.GetSelectedSaveStateSlot(game.Value.FilePath);
            if (!Array.Exists(quickSlots, entry => entry.Slot == quickSlot))
            {
                quickSlot = quickSlots[0].Slot;
                GameConsole.ActiveConsole.SelectSaveStateSlot(game.Value.FilePath, quickSlot);
            }
        }

        private UIRect QuickSlotDropdownBounds()
        {
            int count = Math.Min(QuickSlotVisibleRows, quickSlots.Length);
            float height = 8 + count * QuickSlotRowHeight;
            // A combo's list opens upward when insufficient room exists below.
            // Keep its right edge flush with the selector and inside the actions column.
            float top = quickSlotSelector.Bounds.Y + quickSlotSelector.Bounds.Height;
            if (top + height > 411) top = quickSlotSelector.Bounds.Y - height;
            return new UIRect(quickSlotSelector.Bounds.X + quickSlotSelector.Bounds.Width - 158, top, 158, height);
        }

        private void DrawQuickSlotDropdown(UIRenderContext canvas)
        {
            if (!quickSlotsOpen || quickSlots.Length == 0) return;
            UIRect bounds = QuickSlotDropdownBounds();
            canvas.Fill(bounds, 0x00231D1Au, 1);
            canvas.DrawLine(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y, Accent);
            canvas.DrawLine(bounds.X, bounds.Y + bounds.Height - 1, bounds.X + bounds.Width, bounds.Y + bounds.Height - 1, Divider);
            canvas.DrawLine(bounds.X, bounds.Y, bounds.X, bounds.Y + bounds.Height, Divider);
            canvas.DrawLine(bounds.X + bounds.Width - 1, bounds.Y, bounds.X + bounds.Width - 1, bounds.Y + bounds.Height, Divider);
            int count = Math.Min(QuickSlotVisibleRows, quickSlots.Length);
            for (int row = 0; row < count; row++)
            {
                int index = row + quickSlotScroll;
                UIRect line = new(bounds.X + 3, bounds.Y + 4 + row * QuickSlotRowHeight, bounds.Width - 6, QuickSlotRowHeight);
                if (index == quickSlotHover || quickSlots[index].Slot == quickSlot)
                    canvas.Tint(line, Accent, index == quickSlotHover ? (byte)95 : (byte)45);
                canvas.DrawText($"Slot {quickSlots[index].Slot}: {quickSlots[index].Name}",
                    new UIRect(line.X + 4, line.Y, line.Width - 8, line.Height), 10, false, MainText, true);
            }
        }

        public override bool BlocksUnderlyingControls => Locked || discConfirmation != DiscConfirmation.None || pendingDeleteIndex >= 0;

        public override bool OnOverlayPointerDown(UIRenderContext canvas, int x, int y)
        {
            if (Locked) return true;
            // This runs before regular UI buttons, which bypass OnPointerDown.
            if (!canvas.HitTest(SearchBounds, x, y))
                searchFocused = searchSelectAll = false;
            if (discConfirmation != DiscConfirmation.None)
            {
                if (DiscDialogChoiceAt(canvas, x, y) is > 0 and int choice) CompleteDiscConfirmation(choice);
                else if (discConfirmation == DiscConfirmation.AddPrograms) PressPrograms(canvas, x, y);
                return true;
            }
            if (pendingDeleteIndex >= 0)
            {
                if (canvas.HitTest(DeleteYesBounds, x, y)) ConfirmDelete();
                else if (canvas.HitTest(DeleteNoBounds, x, y)) CancelDelete();
                return true;
            }
            if (!quickSlotsOpen) return false;
            if (canvas.HitTest(quickSlotSelector.Bounds, x, y))
            {
                quickSlotsOpen = false;
                quickSlotSelector.Open = false;
                quickSlotHover = -1;
                return true;
            }
            UIRect bounds = QuickSlotDropdownBounds();
            if (!canvas.HitTest(bounds, x, y))
            {
                quickSlotsOpen = false;
                quickSlotSelector.Open = false;
                quickSlotHover = -1;
                return true;
            }
            int row = (int)((canvas.ToVirtualY(y) - bounds.Y - 4) / QuickSlotRowHeight);
            if (row >= 0 && row < Math.Min(QuickSlotVisibleRows, quickSlots.Length) &&
                quickSlotScroll + row < quickSlots.Length)
                SelectQuickSlot(quickSlotScroll + row);
            return true;
        }

        public override bool IsOverlayInteractiveAt(UIRenderContext canvas, int x, int y)
            => discConfirmation != DiscConfirmation.None &&
                DiscDialogChoiceAt(canvas, x, y) != 0 ||
                discConfirmation == DiscConfirmation.AddPrograms && (canvas.HitTest(ProgramAllBounds, x, y) || canvas.HitTest(ProgramListBounds, x, y) || canvas.HitTest(ProgramScrollBounds, x, y)) ||
                quickSlotsOpen && canvas.HitTest(QuickSlotDropdownBounds(), x, y);

        private void UpdateButtons(bool refreshCheckedArtwork = true)
        {
            if (refreshCheckedArtwork)
            {
                selectedUnresolvedArtwork = 0;
                if (checkedGamePaths.Count > 0)
                    foreach (GameEntry game in games)
                        if (checkedGamePaths.Contains(game.FilePath) && NeedsArtworkRefresh(game)) selectedUnresolvedArtwork++;
            }
            bool available = !discSequenceActive && discConfirmation == DiscConfirmation.None && pendingDeleteIndex < 0 && savingLibrary == null && importingGame == null && refreshingArtwork == null;
            bool consoleAvailable = ConsoleAvailable();
            GameEntry? currentGame = CurrentGame();
            bool selected = available && consoleAvailable && currentGame != null;
            byte mediaType = currentGame?.MediaType ?? 255;
            bool libraryVisible = !editingGameSettings && settingsTransition == 0;
            string currentConsoleName = consoleAvailable ? consoles[selectedConsole].Name : string.Empty;
            string quickKey = currentConsoleName + "|" + (currentGame?.FilePath ?? string.Empty);
            if (quickGameKey != quickKey)
            {
                quickGameKey = quickKey;
                RefreshQuickSlots();
                quickSlotsOpen = false;
                quickSlotScroll = 0;
                quickSlotHover = -1;
            }
            if (!available || !consoleAvailable || !libraryVisible)
            {
                sortMenuOpen = false;
                sortHover = -1;
            }
            bool settingsVisible = editingGameSettings && settingsTransition == 1;
            consoleSettingsButton.Visible = libraryVisible;
            applicationSettingsButton.Visible = libraryVisible && pendingDeleteIndex < 0;
            exitButton.Visible = applicationSettingsButton.Visible;
            UpdateStreamButton();
            applicationSettingsButton.Enabled = true;
            gameSettingsButton.Visible = cheatCodesButton.Visible = libraryVisible;
            addButton.Visible = addFolderButton.Visible = libraryVisible;
            deleteButton.Visible = libraryVisible;
            consoleSettingsButton.Enabled = available && consoleAvailable &&
                consoleActions.ContainsKey((Consoles)consoles[selectedConsole].ConsoleType);
            gameSettingsButton.Enabled = cheatCodesButton.Enabled = selected;
            addButton.Enabled = addFolderButton.Enabled = available && consoleAvailable && pendingImports.Count == 0;
            deleteButton.Enabled = selected;
            Consoles activeType = consoleAvailable ? (Consoles)consoles[selectedConsole].ConsoleType : (Consoles)255;
            foreach (var group in consoleActions)
            {
                bool active = group.Key == activeType;
                string mountedDisc = InsertedDisc(group.Key);
                bool discInserted = mountedDisc.Length != 0;
                bool hasTrayControls = false, hasROMBoot = false;
                foreach (var item in group.Value)
                {
                    if (item.Action.Command == "insert_game") hasTrayControls = true;
                    if ((item.Action.MediaMask & 4) != 0 && (item.Action.Command is "fast_boot" or "full_boot")) hasROMBoot = true;
                }

                // Keep the standard disc menu visible when the library has no selection.
                // Media requirements still determine whether an action is enabled.
                bool showDiscDefaults = hasTrayControls && currentGame == null;
                // The NDS boot menu remains visible even when no cartridge is selected.
                bool showROMDefaults = hasROMBoot && currentGame == null;

                // Build a row layout from registered actions, not console identity.
                // Insert/Eject and Swap share one row when both are registered.
                int visibleHeight = 0;
                int visibleRows = 0;
                foreach (var item in group.Value)
                {
                    ConsoleMenuAction action = item.Action;
                    bool separator = action.Command.Length == 0;
                    bool mediaMatches = selected && (action.MediaMask & (1 << mediaType)) != 0;
                    bool discBoot = (action.MediaMask & 1) != 0 && (action.Command is "fast_boot" or "full_boot");
                    bool visible = separator || action.MediaMask == 0 || mediaMatches ||
                        action.Command == "insert_game" || action.Command == "swap_game" ||
                        (discBoot && discInserted) ||
                        (showDiscDefaults && (discBoot || action.Command == "quick_play")) ||
                        (showROMDefaults && (action.Command is "fast_boot" or "full_boot" or "quick_play"));
                    if (!visible || action.Command == "swap_game") continue;
                    visibleRows++;
                    visibleHeight += separator ? (hasTrayControls ? 4 : 9) : (hasTrayControls ? 24 : 25);
                }

                const int actionStart = 251;
                const int actionEnd = 405;
                int rowY = actionStart;
                int gaps = Math.Max(0, visibleRows - 1);
                int remaining = Math.Max(0, actionEnd - actionStart - visibleHeight);
                int gap = gaps == 0 ? 0 : remaining / gaps;
                int extraGap = gaps == 0 ? 0 : remaining % gaps;
                int placed = 0;
                int discRowY = rowY;

                foreach (var item in group.Value)
                {
                    ConsoleMenuAction action = item.Action;
                    bool separator = action.Command.Length == 0;
                    bool mediaMatches = action.MediaMask == 0 ||
                        (selected && (action.MediaMask & (1 << mediaType)) != 0);
                    bool selectedDisc = selected && mediaType == 0;
                    bool discControl = action.Command == "insert_game";
                    bool swapControl = action.Command == "swap_game";
                    bool discBoot = (action.MediaMask & 1) != 0 && (action.Command is "fast_boot" or "full_boot");
                    bool visible = separator || mediaMatches || discControl || swapControl ||
                        (discBoot && discInserted) ||
                        (showDiscDefaults && (discBoot || action.Command == "quick_play")) ||
                        (showROMDefaults && (action.Command is "fast_boot" or "full_boot" or "quick_play"));
                    bool shown = active && libraryVisible && visible;
                    item.Button.Visible = shown && !separator;
                    item.Button.Enabled = shown && !separator && available && consoleAvailable &&
                        (discControl ? (discInserted || selectedDisc) :
                         swapControl ? (discInserted && selectedDisc) :
                         discBoot ? (discInserted || selectedDisc) : mediaMatches) &&
                        (action.Available?.Invoke() ?? true) &&
                        (action.Command != "quick_play" || quickSlots.Length != 0);
                    item.Button.Caption = discControl && discInserted ? "Eject Disc" : action.Caption;
                    item.Button.Compact = discControl || swapControl;

                    if (!hasTrayControls && selected && action.AlternateCaption.Length != 0 &&
                        IsInsertedDisc(currentGame!.Value))
                        item.Button.Caption = action.AlternateCaption;

                    if (!shown) continue;
                    if (swapControl)
                    {
                        item.Button.Bounds = new UIRect(552, discRowY, 77, 24);
                        continue;
                    }

                    int height = separator ? (hasTrayControls ? 4 : 9) : (hasTrayControls ? 24 : 25);
                    int width = action.Command == "quick_play" ? 90 : discControl ? 77 : 158;
                    item.Button.Bounds = new UIRect(471, rowY, width, height);
                    if (discControl) discRowY = rowY;
                    placed++;
                    rowY += height;
                    if (placed < visibleRows)
                    {
                        rowY += gap;
                        if (extraGap > 0)
                        {
                            rowY++;
                            extraGap--;
                        }
                    }
                }
            }

            UIButton? quick = null;
            if (consoleActions.TryGetValue(activeType, out var activeActions))
                foreach (var item in activeActions)
                    if (item.Action.Command == "quick_play") quick = item.Button;
            bool showQuick = libraryVisible && selected && quick != null && quick.Visible;
            bool hasQuickSlots = quickSlots.Length != 0;
            quickSlotSelector.Visible = showQuick && hasQuickSlots;
            quickSlotSelector.Enabled = showQuick && hasQuickSlots;
            if (!showQuick || !hasQuickSlots) quickSlotsOpen = false;
            if (quick != null)
            {
                quickSlotSelector.Bounds = new UIRect(561, quick.Bounds.Y + 1, 68, quick.Bounds.Height - 2);
                quickSlotSelector.Value = quickSlot < 0 ? "None" : $"Slot {quickSlot}";
                quickSlotSelector.Open = quickSlotsOpen;
            }

            saveSettingsButton.Visible = settingsVisible && !editingPatches;
            cancelSettingsButton.Visible = settingsVisible && !editingPatches;
            changeArtworkButton.Visible = settingsVisible && !editingPatches;
            browseExpansionButton.Visible = settingsVisible && !editingPatches;
            editPatchesButton.Visible = settingsVisible && !editingPatches;
        }

        private void AddGame()
        {
            if (!CanImportGames()) return;
            searchFocused = false;
            string[] paths = PX86.UserInterface.PickLibraryFiles(consoles[selectedConsole]);
            if (paths.Length != 0) BeginGameImport(() => GameDB.WithoutTracks(paths), $"Identifying games (0/{paths.Length})", true);
        }

        // Every game in a folder and its subfolders. Each goes to its own console, as with files.
        private void AddFolder()
        {
            if (!CanImportGames()) return;
            searchFocused = false;
            if (PX86.UserInterface.PickSettingsFolder("a folder with games") is not { } folder) return;
            BeginGameImport(() => GameDB.GameFilesIn(folder), "Looking for games", ask: _ => true, folder: folder);
        }

        // Games First Boot chose. They wait for the library to open.
        private readonly HashSet<string> chosenGames = new(StringComparer.OrdinalIgnoreCase), chosenPrograms = new(StringComparer.OrdinalIgnoreCase);
        internal void ImportGames(IEnumerable<(Consoles Console, string Path)> chosen, IEnumerable<string> found)
        {
            foreach (var (_, path) in chosen) chosenGames.Add(path);
            chosenPrograms.UnionWith(found);
        }

        private bool CanImportGames() => ConsoleAvailable() && savingLibrary == null &&
            importingGame == null && refreshingArtwork == null && pendingImports.Count == 0;

        // The open console first: every other one has its library loaded.
        private void QueueImports(List<GameInfo> found)
        {
            byte activeType = consoles[selectedConsole].ConsoleType;
            foreach (GameInfo game in found.OrderBy(game => game.ConsoleType is { } type && type != activeType ? type : -1)) pendingImports.Enqueue(game);
        }

        private void StartImportCounts(string stage)
        {
            importedGameCount = 0;
            importedArtworkCount = 0;
            skippedGameCount = 0;
            existingGameCount = 0;
            pickedGameCount = 0;
            importActive = true;
            progressTitle = "IMPORTING GAMES";
            importCompletedSeconds = 0;
            Volatile.Write(ref importPercent, 0);
            Volatile.Write(ref importStage, stage);
        }

        // picked: the files were chosen one by one, so those that are no games are counted.
        // ask: the executables among them that are only added after asking.
        private void BeginGameImport(Func<string[]> find, string stage, bool picked = false, Predicate<string>? ask = null, string folder = "")
        {
            StartImportCounts(stage);
            programs = [];
            askAbout = ask;
            askFolder = folder;
            HashSet<string> known = new(StringComparer.OrdinalIgnoreCase);
            foreach (GameLibrary library in allGameLibraries)
                foreach (GameEntry game in library.Games ?? []) known.Add(GameLibrary.NormalizeFilePath(game.FilePath));
            importingGame = Task.Run(() =>
            {
                string[] files = find(), added = Array.FindAll(files, file => !known.Contains(GameLibrary.NormalizeFilePath(file)));
                Volatile.Write(ref existingGameCount, files.Length - added.Length);
                if (picked) Volatile.Write(ref pickedGameCount, files.Length);
                return GameDB.ResolveGameFilesAsync(added, default, (percent, stage) =>
                {
                    Volatile.Write(ref importPercent, percent);
                    Volatile.Write(ref importStage, stage);
                });
            });
            status = stage;
            UpdateButtons();
        }

        private void ShowImportedGames()
        {
            if (programs.Length != 0) OpenDiscConfirmation(DiscConfirmation.AddPrograms);
            else if (existingGameCount != 0) ShowNotice("ADD GAMES", AddedText(importedGameCount, existingGameCount));
        }

        private void CompleteGameImport()
        {
            // Results may belong to different consoles. A library is always loaded
            // and written on its own before the next console is selected.
            int added = 0;
            string lastPath = string.Empty;
            byte currentConsole = consoles[selectedConsole].ConsoleType;
            GameLibrary.ImportBatch? batch = null;

            while (pendingImports.Count > 0)
            {
                GameInfo game = pendingImports.Peek();
                byte consoleType = game.ConsoleType ?? currentConsole;
                int target = Array.FindIndex(consoles, console => console.Enabled && console.ConsoleType == consoleType);
                if (target < 0)
                {
                    pendingImports.Dequeue();
                    skippedGameCount++;
                    continue;
                }

                if (target != selectedConsole)
                {
                    if (added > 0) break;
                    SaveSelectedGame();
                    selectedConsole = target;
                    targetConsole = target;
                    displayedConsole = target;
                    GameConsole.SwitchConsoles((Consoles)consoleType);
                    PX86.Settings.SetValue("last_selected_console", (uint)selectedConsole);
                    LoadGameLibrary();
                    return;
                }

                pendingImports.Dequeue();
                Volatile.Write(ref importPercent, 95 + Math.Min(4, importedGameCount / 25));
                Volatile.Write(ref importStage, $"Adding to library ({importedGameCount} added, {pendingImports.Count} remaining)");
                batch ??= new GameLibrary.ImportBatch(gameLibrary.Games ?? []);
                if (batch.Contains(game.FilePath)) existingGameCount++;
                else if (batch.Add(game))
                {
                    added++;
                    importedGameCount++;
                    if (game.Artwork.Length > 0) importedArtworkCount++;
                    lastPath = game.FilePath;
                }
                else skippedGameCount++;
            }

            if (added > 0)
            {
                batch!.Commit(gameLibrary);
                games = gameLibrary.Games ?? [];
                SortLibraryEntries();
                SelectionChanged();
                selectedGame = Array.FindIndex(games, entry => string.Equals(entry.FilePath, lastPath, StringComparison.OrdinalIgnoreCase));
                if (selectedGame < 0) selectedGame = 0;
                gameOffset = Math.Clamp(selectedGame - visibleListRows / 2, 0, Math.Max(0, games.Length - visibleListRows));
                displayedGame = selectedGame;
                detailedScrollTarget = selectedGame;
                SaveMenuSettings();
                SaveGameLibrary($"Imported {importedGameCount} games, {importedArtworkCount} covers ({skippedGameCount} skipped).", "Some games could not be saved.");
                return;
            }

            if (pendingImports.Count == 0)
            {
                Volatile.Write(ref importPercent, 99);
                Volatile.Write(ref importStage, "Finishing library update...");
                status = $"Imported {importedGameCount} games, {importedArtworkCount} covers ({skippedGameCount} skipped).";
            }
            UpdateButtons();
        }

        private void ToggleGameCheck(int index)
        {
            if (index < 0 || index >= games.Length) return;

            string path = games[index].FilePath;
            if (!checkedGamePaths.Add(path))
                checkedGamePaths.Remove(path);
            UpdateButtons();
        }

        private void ToggleSelectAll()
        {
            if (games.Length == 0) return;

            if (checkedGamePaths.Count == games.Length)
            {
                checkedGamePaths.Clear();
            }
            else
            {
                checkedGamePaths.Clear();
                foreach (GameEntry game in games)
                    checkedGamePaths.Add(game.FilePath);
            }
            UpdateButtons();
        }

        private void DeleteGame()
        {
            if (!ConsoleAvailable() || gameLibraryPath.Length == 0 || games.Length == 0) return;
            if (selectedGame < 0 || selectedGame >= games.Length) return;

            List<string> paths = new();
            if (checkedGamePaths.Count > 0)
            {
                foreach (GameEntry game in games)
                    if (checkedGamePaths.Contains(game.FilePath))
                        paths.Add(game.FilePath);
            }
            else
            {
                paths.Add(games[selectedGame].FilePath);
            }

            if (paths.Count == 0) return;
            pendingDeletePaths = paths.ToArray();
            pendingDeleteIndex = Array.FindIndex(games, game =>
                string.Equals(game.FilePath, pendingDeletePaths[0], StringComparison.OrdinalIgnoreCase));
            deleteHover = 0;
            UpdateButtons();
        }

        private void ConfirmDelete()
        {
            if (pendingDeleteIndex < 0 || pendingDeletePaths.Length == 0) return;

            HashSet<string> removing = new(pendingDeletePaths, StringComparer.OrdinalIgnoreCase);
            List<GameEntry> kept = new(gameLibrary.Games.Length - pendingDeletePaths.Length);
            foreach (GameEntry game in gameLibrary.Games)
                if (!removing.Contains(game.FilePath))
                    kept.Add(game);

            int deleted = gameLibrary.Games.Length - kept.Count;
            if (deleted == 0)
            {
                CancelDelete();
                return;
            }

            gameLibrary.Games = kept.ToArray();
            SortLibraryEntries();
            checkedGamePaths.Clear();
            SelectionChanged();
            selectedGame = Math.Clamp(selectedGame, 0, Math.Max(0, games.Length - 1));
            displayedGame = selectedGame;
            detailedScrollTarget = selectedGame;
            gameOffset = Math.Clamp(gameOffset, 0, Math.Max(0, games.Length - visibleListRows));
            pendingDeleteIndex = -1;
            pendingDeletePaths = [];
            deleteHover = 0;
            SaveMenuSettings();
            SaveGameLibrary($"Removed {deleted} game{(deleted == 1 ? "" : "s")}.", "Games removed, but saving the library failed.");
        }

        private void CancelDelete()
        {
            pendingDeleteIndex = -1;
            pendingDeletePaths = [];
            deleteHover = 0;
            UpdateButtons();
        }

        private void SaveGameLibrary(string success, string failure)
        {
            // Serialize a fixed snapshot off the UI thread. The user cannot
            // mutate this library again until that write has completed.
            GameLibrary snapshot = new(consoles[selectedConsole].ConsoleType);
            snapshot.Games = (GameEntry[])gameLibrary.Games.Clone();
            string path = gameLibraryPath;

            saveSuccess = success;
            saveFailure = failure;
            savingLibraryPath = path;
            status = "Saving game library...";
            Task<bool>? previousSave = savingLibrary;
            savingLibrary = previousSave == null
                ? Task.Run(() => snapshot.Save(path))
                : previousSave.ContinueWith(_ => snapshot.Save(path), TaskScheduler.Default);
            UpdateButtons();
        }

        private void OpenSystemSettings()
        {
            if (!ConsoleAvailable()) return;
            if (SystemSettingsRequested == null) status = "Console Settings has no handler connected.";
            else SystemSettingsRequested(consoles[selectedConsole].Name);
        }

        // The in-game popup uses this exact editor and its controls; it does
        // not open or draw the library menu behind the running game.
        internal bool BeginOverlayGameSettings(string? activeFile)
        {
            if (string.IsNullOrWhiteSpace(activeFile)) return false;
            int consoleIndex = -1;
            // The launch path is authoritative, not the highlighted library row.
            for (int i = 0; i < allGameLibraries.Length; i++)
            {
                GameEntry[] entries = allGameLibraries[i].Games ?? [];
                if (!entries.Any(entry => string.Equals(entry.FilePath, activeFile, StringComparison.OrdinalIgnoreCase))) continue;
                consoleIndex = i;
                break;
            }
            if (consoleIndex < 0)
            {
                // A stored relative path and an absolute launch path can identify
                // the same game. Only accept a filename fallback when unambiguous.
                string fileName = Path.GetFileName(activeFile);
                int matchingConsole = -1;
                int matches = 0;
                for (int i = 0; i < allGameLibraries.Length; i++)
                {
                    if ((Consoles)consoles[i].ConsoleType != GameConsole.ActiveType) continue;
                    foreach (GameEntry entry in allGameLibraries[i].Games ?? [])
                    {
                        if (!string.Equals(Path.GetFileName(entry.FilePath), fileName, StringComparison.OrdinalIgnoreCase)) continue;
                        matchingConsole = i;
                        matches++;
                    }
                }
                if (matches != 1) return false;
                consoleIndex = matchingConsole;
            }
            if (selectedConsole != consoleIndex || games.Length == 0 || searchText.Length != 0)
            {
                selectedConsole = consoleIndex;
                targetConsole = consoleIndex;
                LoadGameLibrary();
            }
            selectedGame = Array.FindIndex(games, entry => string.Equals(entry.FilePath, activeFile, StringComparison.OrdinalIgnoreCase));
            if (selectedGame < 0)
            {
                string fileName = Path.GetFileName(activeFile);
                selectedGame = Array.FindIndex(games, entry => string.Equals(Path.GetFileName(entry.FilePath), fileName, StringComparison.OrdinalIgnoreCase));
            }
            if (selectedGame < 0) return false;
            displayedGame = selectedGame;
            detailedScrollTarget = selectedGame;
            gameOffset = Math.Clamp(selectedGame - visibleListRows / 2, 0, Math.Max(0, games.Length - visibleListRows));
            OpenGameSettings(overlay: true);
            if (!editingGameSettings) return false;
            settingsTransition = 1;
            UpdateButtons();
            return true;
        }

        internal void DrawOverlayGameSettings(UIRenderContext canvas)
        {
            if (!editingGameSettings)
            {
                canvas.DrawText("No game selected.", new UIRect(50, 200, 540, 38), 17, false, SecondaryText);
                return;
            }
            if (editingPatches)
            {
                DrawPatchEditor(canvas, overlay: true);
            }
            else
            {
                DrawGameSettings(canvas, overlay: true);
                changeArtworkButton.Draw(canvas, false);
                browseExpansionButton.Draw(canvas, false);
                editPatchesButton.Draw(canvas, false);
                if (status.Length != 0)
                    canvas.DrawText(status, new UIRect(355, 389, 258, 18), 9, false, SecondaryText, true);
            }
        }

        internal bool OverlayGameSettingsPointerDown(UIRenderContext canvas, int x, int y)
        {
            if (!editingGameSettings) return false;
            if (!editingPatches)
            {
                if (canvas.HitTest(changeArtworkButton.Bounds, x, y)) { ChangeArtwork(); return true; }
                if (canvas.HitTest(browseExpansionButton.Bounds, x, y)) { BrowseExpansionPack(); return true; }
                if (canvas.HitTest(editPatchesButton.Bounds, x, y)) { OpenPatchEditor(); return true; }
                if (canvas.HitTest(GameSettingsBackBounds, x, y)) return true;
            }
            return OnPointerDown(canvas, x, y);
        }

        internal bool ApplyOverlayGameSettings()
        {
            if (!editingGameSettings) return true;
            if (!ApplyPatches()) return false;
            SaveGameSettings();
            return !editingGameSettings;
        }

        internal void ResetOverlayGameSettings()
        {
            settingsTransition = 0;
            if (!editingGameSettings) editedArtwork = [];
            UpdateButtons();
        }

        internal void CancelOverlayGameSettings()
        {
            if (editingGameSettings) CancelGameSettings();
            settingsTransition = 0;
            editedArtwork = [];
            UpdateButtons();
        }

        private void OpenCheatCodes()
        {
            if (CurrentGame() is { } game && ConsoleAvailable())
                CheatCodesRequested?.Invoke((Consoles)consoles[selectedConsole].ConsoleType, consoles[selectedConsole].Name, game.FilePath, game.Name ?? string.Empty);
        }

        private void OpenGameSettings(bool overlay = false)
        {
            GameEntry? game = CurrentGame();
            if (game == null || !ConsoleAvailable() || (!overlay && savingLibrary != null)) return;

            editedGameTitle = game.Value.Name ?? string.Empty;
            editedArtwork = game.Value.Artwork ?? [];
            artworkChanged = false;
            editedSettings = game.Value.Settings;
            if (string.IsNullOrWhiteSpace(editedSettings.ExpansionPack)) editedSettings.ExpansionEnabled = false;
            ClosePatches();
            LoadPatches();
            editingGameSettings = true;
            gameSettingsBackHover = false;
            editField = 0;
            editSelectAll = false;
            status = string.Empty;
            draggingGame = false;
            draggingConsole = false;
            draggingListScrollbar = false;
            UpdateButtons();
        }

        private void BrowseExpansionPack()
        {
            if (!editingGameSettings || editingPatches) return;
            string? path = PX86.UserInterface.PickExpansionPackFile();
            if (!string.IsNullOrEmpty(path)) editedSettings.ExpansionPack = path;
        }

        private void ChangeArtwork()
        {
            if (!editingGameSettings || editingPatches) return;

            string? path = PX86.UserInterface.PickArtworkFile();
            if (string.IsNullOrEmpty(path)) return;

            try
            {
                if (new FileInfo(path).Length > 16 * 1024 * 1024)
                {
                    status = "Artwork must be smaller than 16 MB.";
                    return;
                }

                editedArtwork = File.ReadAllBytes(path);
                artworkChanged = true;
                status = string.Empty;
            }
            catch (IOException)
            {
                status = "Could not read the selected artwork.";
            }
            catch (UnauthorizedAccessException)
            {
                status = "The selected artwork cannot be accessed.";
            }
        }

        private void CancelGameSettings()
        {
            editingGameSettings = false;
            gameSettingsBackHover = false;
            ClosePatches();
            editField = 0;
            editSelectAll = false;
            // An uncommitted artwork edit never changes the resident game entry.
            UpdateButtons();
        }

        private void SaveGameSettings()
        {
            if (!editingGameSettings || editingPatches || !ConsoleAvailable()) return;
            if (selectedGame < 0 || selectedGame >= games.Length) return;

            string name = editedGameTitle.Trim();
            if (name.Length == 0)
            {
                status = "Game title cannot be empty.";
                return;
            }

            GameEntry game = games[selectedGame];
            if (string.IsNullOrWhiteSpace(editedSettings.ExpansionPack)) editedSettings.ExpansionEnabled = false;
            game.Name = name;
            if (artworkChanged)
            {
                game.Artwork = editedArtwork;
            }
            game.Settings = editedSettings;
            PatchFile.Choose(PatchPath, game.Settings);
            games[selectedGame] = game;
            int libraryIndex = Array.FindIndex(gameLibrary.Games, entry => string.Equals(entry.FilePath, game.FilePath, StringComparison.OrdinalIgnoreCase));
            if (libraryIndex >= 0) gameLibrary.Games[libraryIndex] = game;

            editingGameSettings = false;
            editField = 0;
            SortLibraryEntries();
            selectedGame = Array.FindIndex(games, entry => string.Equals(entry.FilePath, game.FilePath, StringComparison.OrdinalIgnoreCase));
            if (selectedGame < 0) selectedGame = 0;
            displayedGame = selectedGame;
            detailedScrollTarget = selectedGame;
            gameOffset = Math.Clamp(selectedGame - visibleListRows / 2, 0, Math.Max(0, games.Length - visibleListRows));
            SaveSelectedGame();
            SaveGameLibrary("Game settings saved.", "Game settings updated, but saving failed.");
            UpdateButtons();
        }

        // Button order, labels, media applicability and commands come from the
        // selected console's registration; PX86 only executes the UI request.
        public void RegisterConsoleActions(Consoles type, ConsoleMenuAction[] actions)
        {
            if (consoleActions.ContainsKey(type)) return;

            List<(ConsoleMenuAction Action, UIButton Button)> buttons = new();
            consoleActions.Add(type, buttons);
            int top = 251;
            bool compact = Array.Exists(actions, entry => entry.Command == "insert_game");
            for (int i = 0; i < actions.Length; i++)
            {
                ConsoleMenuAction action = actions[i];
                bool separator = action.Command.Length == 0;
                int height = separator ? (compact ? 4 : 9) : (compact ? 24 : 25);
                UIButton button = new UIButton(action.Caption, new UIRect(471, top, action.Command == "quick_play" ? 90 : 158, height),
                    () => RunConsoleAction(type, action)) { MenuStyle = true, Visible = false };
                buttons.Add((action, button));
                if (!separator) Add(button);
                top += separator ? height : height + (compact ? 1 : 2);
            }
            // The value field is a distinct control to the right of Quick Play.
            // Keep it above all console action buttons for rendering and hit-testing.
            Controls.Remove(quickSlotSelector);
            Add(quickSlotSelector);
            UpdateButtons();
        }

        private void SelectQuickSlot(int option)
        {
            if (option < 0 || option >= quickSlots.Length || !ConsoleAvailable()) return;
            GameEntry? game = CurrentGame();
            if (game == null) return;
            int slot = quickSlots[option].Slot;
            if (!GameConsole.ActiveConsole.SelectSaveStateSlot(game.Value.FilePath, slot)) return;
            quickSlot = slot;
            quickSlotsOpen = false;
            quickSlotHover = -1;
            UpdateButtons();
        }

        private void RunConsoleAction(Consoles type, ConsoleMenuAction action)
        {
            if (!ConsoleAvailable() || (Consoles)consoles[selectedConsole].ConsoleType != type) return;

            if (action.Command.Length == 0 || discSequenceActive || action.Available?.Invoke() == false) return;
            GameEntry? game = CurrentGame();
            if (action.Command == "quick_play" && (quickSlot < 0 || quickSlots.Length == 0)) return;
            string mountedDisc = InsertedDisc(type);
            bool discInserted = mountedDisc.Length != 0;
            bool selectedDisc = game != null && game.Value.MediaType == 0;

            // ROM/cartridge boot actions use the registered media mask, without a disc tray.
            if ((action.MediaMask & 1) == 0 && (action.Command is "fast_boot" or "full_boot"))
            {
                if (game != null && (action.MediaMask & (1 << game.Value.MediaType)) != 0)
                    SendRunnerMessage(action.Command, game.Value.FilePath, game.Value.Name);
                return;
            }

            switch (action.Command)
            {
                case "boot_bios":
                    if (discInserted)
                        OpenDiscConfirmation(DiscConfirmation.BootBios);
                    else
                        SendRunnerMessage("boot_bios", string.Empty, string.Empty);
                    return;

                case "fast_boot":
                    if (!selectedDisc && !discInserted) return;
                    if (selectedDisc && discInserted &&
                        !string.Equals(game!.Value.FilePath, mountedDisc, StringComparison.OrdinalIgnoreCase))
                    {
                        OpenDiscConfirmation(DiscConfirmation.FastBoot, game.Value.FilePath, game.Value.Name);
                        return;
                    }
                    string fastPath = selectedDisc ? game!.Value.FilePath : mountedDisc;
                    string fastTitle = selectedDisc ? game!.Value.Name : GetGamePresence(fastPath, (byte)type).Title;
                    SendRunnerMessage("fast_boot", fastPath, fastTitle);
                    return;

                case "full_boot":
                    if (!selectedDisc && !discInserted) return;
                    if (selectedDisc && discInserted &&
                        !string.Equals(game!.Value.FilePath, mountedDisc, StringComparison.OrdinalIgnoreCase))
                    {
                        OpenDiscConfirmation(DiscConfirmation.FullBoot, game.Value.FilePath, game.Value.Name);
                        return;
                    }
                    string fullPath = selectedDisc ? game!.Value.FilePath : mountedDisc;
                    string fullTitle = selectedDisc ? game!.Value.Name : GetGamePresence(fullPath, (byte)type).Title;
                    SendRunnerMessage("full_boot", fullPath, fullTitle);
                    return;

                case "insert_game":
                    if (discInserted)
                        SendRunnerMessage("eject_game", string.Empty, string.Empty);
                    else if (selectedDisc) InsertDisc(type, game!.Value.FilePath, game.Value.Name);
                    return;

                case "swap_game":
                    if (discInserted && selectedDisc)
                        BeginDiscSequence(
                            ("eject_game", string.Empty, string.Empty),
                            ("insert_game", game!.Value.FilePath, game.Value.Name));
                    return;
            }

            if (action.Command == "quick_play" && selectedDisc)
            {
                if (discInserted && !string.Equals(mountedDisc, game!.Value.FilePath, StringComparison.OrdinalIgnoreCase))
                {
                    status = "Eject or swap the inserted disc before Quick Play.";
                    return;
                }
                if (!discInserted)
                {
                    BeginDiscSequence(
                        ("insert_game", game!.Value.FilePath, game.Value.Name),
                        ("quick_play", game.Value.FilePath, game.Value.Name));
                    return;
                }
            }

            if (action.MediaMask != 0 &&
                (game == null || (action.MediaMask & (1 << game.Value.MediaType)) == 0)) return;

            if (action.FilePatterns.Length != 0)
            {
                string? file = PX86.UserInterface.PickLaunchFile(action.FilePatterns);
                if (!string.IsNullOrWhiteSpace(file))
                    SendRunnerMessage(action.Command, file, Path.GetFileNameWithoutExtension(file));
                return;
            }

            if (action.AlternateCommand.Length != 0 && game != null)
            {
                if (IsInsertedDisc(game.Value))
                    SendRunnerMessage(action.AlternateCommand, string.Empty, string.Empty);
                else if (game.Value.MediaType == 0)
                    SendRunnerMessage(action.Command, game.Value.FilePath, game.Value.Name);
                return;
            }

            if (game == null || action.MediaMask == 0)
            {
                SendRunnerMessage(action.Command, string.Empty, string.Empty);
                return;
            }

            string command = game.Value.MediaType == 1 && action.ExecutableCommand.Length != 0
                ? action.ExecutableCommand : action.Command;
            SendRunnerMessage(command, game.Value.FilePath, game.Value.Name);
        }

        private void InsertDisc(Consoles type, string path, string title)
        {
            if (FileMissing(path, title, found => InsertDisc(type, found, title)) || !SendRunnerMessage("insert_game", path, title)) return;
            manuallyInsertedDiscs[type] = true;
            pendingManualInsert = type;
        }

        private bool SendRunnerMessage(string command, string filePath, string gameTitle)
        {
            if (command != "boot_bios" && command != "eject_game" && string.IsNullOrWhiteSpace(filePath))
            {
                status = "No file selected.";
                return false;
            }

            if (FileMissing(filePath, gameTitle, found => SendRunnerMessage(command, found, gameTitle))) return false;

            // The UI owns the producer side of the host-core mailbox.
            // The emulator takes a stable snapshot and clears UI_MSG_READY after consumption.
            int completions = Volatile.Read(ref CrossThreadCMD.UICompletions);
            if (!CrossThreadCMD.SendUI(command, filePath, gameTitle, (command == "quick_play") ? quickSlot : -1))
            {
                status = "The previous command is still pending.";
                return false;
            }
            if (command is not ("insert_game" or "eject_game"))
            {
                startingCompletions = completions;
                starting = true;
            }
            SaveMenuSettings();
            // The host command table is currently stub-only. Launch confirmation
            // and play-time tracking will be linked when an emulator can boot.
            return true;
        }

    }
}
