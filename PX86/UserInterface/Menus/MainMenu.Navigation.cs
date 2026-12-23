using System;
using System.Collections.Generic;

namespace PX86.Menus
{
    // Selectable regions of the library, game settings and dialogs, and how the
    // keyboard/controller focus moves through them.
    public sealed partial class MainMenu
    {
        private static readonly object ConsoleTarget = new(), ConsoleArrowTarget = new(), GameTarget = new(), GameCheckTarget = new(),
            GameScrollTarget = new(), ArtworkTarget = new(), ToolbarTarget = new(), SortTarget = new(), SlotTarget = new(),
            DiscDialogTarget = new(), DeleteDialogTarget = new(), EditorTarget = new(), EditorBackTarget = new(),
            PatchActionTarget = new(), PatchRowTarget = new(), PatchCheckTarget = new();

        // The console strip and the game list are one stop each: the directions change
        // their selection. Their per-item regions are for the mouse only.
        private const int SelectedPart = -1;
        private const int ToolbarSelectAll = 0, ToolbarRefresh = 1, ToolbarSearch = 2, ToolbarSort = 3, ToolbarList = 4, ToolbarDetailed = 5;
        private const int EditorTitle = 0, EditorExpansion = 1, EditorPatches = 2;

        private (object Owner, int Part)? focusRequest;
        // Holding a direction passes many games; the selection is saved once it rests.
        private double selectionSaveDelay;

        private bool LibrarySettled => settingsTransition == (editingGameSettings ? 1.0 : 0.0);

        internal override bool HasTextFocus => searchFocused || editField != 0;

        internal override bool NavigationModal => discConfirmation != DiscConfirmation.None || pendingDeleteIndex >= 0 ||
            quickSlotsOpen || sortMenuOpen || editingPatches;

        internal override int NavigationLayer
        {
            get
            {
                int level = editingPatches ? 2 : editingGameSettings ? 1 : 0;
                return NavigationModal && !editingPatches ? level + 10 : level;
            }
        }

        internal override (object Owner, int Part)? TakeFocusRequest()
        {
            var request = focusRequest;
            focusRequest = null;
            return request;
        }

        internal override (object Owner, int Part)? DefaultFocus
        {
            get
            {
                if (discConfirmation != DiscConfirmation.None) return (DiscDialogTarget, 1);
                if (pendingDeleteIndex >= 0) return (DeleteDialogTarget, 2);
                if (quickSlotsOpen) return (SlotTarget, Math.Max(0, Array.FindIndex(quickSlots, slot => slot.Slot == quickSlot)));
                if (sortMenuOpen) return (SortTarget, sortOrder);
                if (editingPatches) return workingCheats.Count > 0 ? (PatchRowTarget, Math.Max(0, selectedCheat)) : (PatchActionTarget, 2);
                if (editingGameSettings) return (EditorTarget, EditorTitle);
                return games.Length > 0 ? (GameTarget, SelectedPart) : (ConsoleTarget, SelectedPart);
            }
        }

        private static UIRect SortRowBounds(int index) =>
            new(SortMenuBounds.X + 7, SortMenuBounds.Y + 8 + index * 29, SortMenuBounds.Width - 14, 29);

        internal override void CollectTargets(List<UITarget> targets)
        {
            const UITargetUse ownHover = UITargetUse.Both | UITargetUse.OwnHover;
            if (!LibrarySettled || importingGame != null) return;
            if (discConfirmation != DiscConfirmation.None)
            {
                targets.Add(new UITarget(DiscDialogTarget, 1, DiscYesBounds, ownHover));
                targets.Add(new UITarget(DiscDialogTarget, 2, DiscNoBounds, ownHover));
                targets.Add(new UITarget(DiscDialogTarget, 3, DiscCancelBounds, ownHover));
                return;
            }
            if (pendingDeleteIndex >= 0)
            {
                targets.Add(new UITarget(DeleteDialogTarget, 1, DeleteYesBounds, ownHover));
                targets.Add(new UITarget(DeleteDialogTarget, 2, DeleteNoBounds, ownHover));
                return;
            }
            if (editingPatches)
            {
                CollectPatchTargets(targets);
                return;
            }
            if (editingGameSettings)
            {
                targets.Add(new UITarget(EditorBackTarget, 0, GameSettingsBackBounds, ownHover));
                targets.Add(new UITarget(EditorTarget, EditorTitle, GameTitleBounds));
                if (!string.IsNullOrWhiteSpace(editedSettings.ExpansionPack))
                    targets.Add(new UITarget(EditorTarget, EditorExpansion, ExpansionEnabledBounds));
                targets.Add(new UITarget(EditorTarget, EditorPatches, PatchesEnabledBounds));
                return;
            }
            if (sortMenuOpen)
            {
                for (int i = 0; i < SortOptions.Length; i++)
                    targets.Add(new UITarget(SortTarget, i, SortRowBounds(i), ownHover));
                return;
            }
            if (quickSlotsOpen)
            {
                UIRect popup = QuickSlotDropdownBounds();
                for (int i = 0; i < quickSlots.Length; i++)
                    targets.Add(new UITarget(SlotTarget, i, new UIRect(popup.X + 3, popup.Y + 4 + (i - quickSlotScroll) * QuickSlotRowHeight,
                        popup.Width - 6, QuickSlotRowHeight), ownHover, popup));
                return;
            }
            CollectConsoleTargets(targets);
            CollectToolbarTargets(targets);
            if (games.Length > 0 && ConsoleAvailable()) CollectGameTargets(targets);
        }

        // The in-game settings window shows the same editor without its Back arrow.
        internal void CollectOverlayTargets(List<UITarget> targets)
        {
            CollectTargets(targets);
            targets.RemoveAll(target => ReferenceEquals(target.Owner, EditorBackTarget));
            if (!editingGameSettings || editingPatches) return;
            foreach (UIButton button in new[] { changeArtworkButton, browseExpansionButton, editPatchesButton })
                targets.Add(new UITarget(button, 0, button.Bounds));
        }

        private void CollectPatchTargets(List<UITarget> targets)
        {
            const UITargetUse ownHover = UITargetUse.Both | UITargetUse.OwnHover;
            if (workingCheats.Count > 0) targets.Add(new UITarget(PatchActionTarget, 1, PatchSelectAllBounds, ownHover));
            for (int i = 0; i < workingCheats.Count; i++)
            {
                float y = PatchListBounds.Y + (i - patchListOffset) * PatchRowHeight;
                targets.Add(new UITarget(PatchRowTarget, i, new UIRect(53, y + 1, 410, PatchRowHeight - 2), clip: PatchListBounds));
                targets.Add(new UITarget(PatchCheckTarget, i, new UIRect(57, y + 4, 23, 28), UITargetUse.Pointer, PatchListBounds));
            }
            targets.Add(new UITarget(PatchActionTarget, 2, PatchAddBounds, ownHover));
            if (selectedCheat >= 0)
            {
                targets.Add(new UITarget(PatchActionTarget, 3, PatchEditBounds, ownHover));
                targets.Add(new UITarget(PatchActionTarget, 4, PatchDeleteBounds, ownHover));
            }
            targets.Add(new UITarget(PatchActionTarget, 5, PatchSaveBounds, ownHover));
            targets.Add(new UITarget(PatchActionTarget, 6, PatchBackBounds, ownHover));
        }

        private void CollectConsoleTargets(List<UITarget> targets)
        {
            if (consoles.Length == 0) return;
            targets.Add(new UITarget(ConsoleTarget, SelectedPart, new UIRect(240, HeaderBottom, 160, ConsoleStripBottom - HeaderBottom - 2), UITargetUse.Navigation | UITargetUse.PageDrawn));
            if (consoles.Length == 1) return;
            UIRect strip = new(45, HeaderBottom, 550, ConsoleStripBottom - HeaderBottom);
            for (int i = 0; i < consoles.Length; i++)
            {
                double offset = WrappedDifference(i, displayedConsole);
                if (Math.Abs(offset) <= 2.45)
                    targets.Add(new UITarget(ConsoleTarget, i, new UIRect(320 + (float)(offset * 126) - 60, HeaderBottom, 120, ConsoleStripBottom - HeaderBottom - 2), UITargetUse.Pointer | UITargetUse.PageDrawn, strip));
            }
            targets.Add(new UITarget(ConsoleArrowTarget, 0, new UIRect(6, 42, 38, 32), UITargetUse.Pointer));
            targets.Add(new UITarget(ConsoleArrowTarget, 1, new UIRect(596, 42, 38, 32), UITargetUse.Pointer));
        }

        private void CollectToolbarTargets(List<UITarget> targets)
        {
            bool available = ConsoleAvailable();
            if (!detailedView && games.Length > 0 && available && savingLibrary == null)
                targets.Add(new UITarget(ToolbarTarget, ToolbarSelectAll, SelectAllBounds));
            if (!detailedView && selectedUnresolvedArtwork > 0 && CanRefreshArtwork())
                targets.Add(new UITarget(ToolbarTarget, ToolbarRefresh, BatchRefreshBounds));
            if (available)
            {
                targets.Add(new UITarget(ToolbarTarget, ToolbarSearch, SearchBounds));
                if (searchText.Length != 0)
                    targets.Add(new UITarget(ToolbarTarget, ToolbarSearch + 100, SearchClearBounds, UITargetUse.Pointer));
                if (savingLibrary == null && gameLibrary.Games.Length > 0)
                    targets.Add(new UITarget(ToolbarTarget, ToolbarSort, SortButtonBounds));
            }
            targets.Add(new UITarget(ToolbarTarget, ToolbarList, ListViewBounds));
            targets.Add(new UITarget(ToolbarTarget, ToolbarDetailed, DetailedViewBounds));
        }

        private void CollectGameTargets(List<UITarget> targets)
        {
            if (detailedView)
            {
                targets.Add(new UITarget(GameTarget, SelectedPart, DetailedArtworkRect(selectedGame), UITargetUse.Both | UITargetUse.PageDrawn,
                    DetailedArtworkBounds, new UIRect(20, ListTop, 431, LibraryHeight)));
                if (detailedScrollTarget > 0) targets.Add(new UITarget(GameScrollTarget, 0, DetailedUpBounds, UITargetUse.Pointer));
                if (detailedScrollTarget < games.Length - 1) targets.Add(new UITarget(GameScrollTarget, 1, DetailedDownBounds, UITargetUse.Pointer));
                if (games.Length > 1)
                    targets.Add(new UITarget(GameScrollTarget, 2, new UIRect(DetailedScrollbarX - 6, ListTop, 12, LibraryHeight), UITargetUse.Pointer));
            }
            else
            {
                UIRect list = new(12, ListTop, 440, visibleListRows * ListRowHeight);
                for (int i = gameOffset; i < Math.Min(games.Length, gameOffset + visibleListRows); i++)
                {
                    targets.Add(new UITarget(GameTarget, i, GameRowBounds(i), UITargetUse.Pointer));
                    targets.Add(new UITarget(GameCheckTarget, i, GameCheckBounds(i), UITargetUse.Pointer));
                }
                targets.Add(new UITarget(GameTarget, SelectedPart, GameRowBounds(selectedGame), UITargetUse.Navigation, list, new UIRect(25, ListTop, 426, list.Height)));
                if (savingLibrary == null)
                    targets.Add(new UITarget(GameCheckTarget, SelectedPart, GameCheckBounds(selectedGame), UITargetUse.Navigation, list));
                if (games.Length > visibleListRows)
                    targets.Add(new UITarget(GameScrollTarget, 2, new UIRect(ListScrollbarX - 6, ListTop, 12, list.Height), UITargetUse.Pointer));
            }
            if (hoveredArtwork >= 0 && hoveredArtwork < games.Length && CanRefreshArtwork())
                targets.Add(new UITarget(ArtworkTarget, hoveredArtwork, ArtworkRefreshBounds(hoveredArtwork), UITargetUse.Pointer,
                    detailedView ? DetailedArtworkBounds : null));
        }

        // How brightly a console in the strip, or the carousel's cover, is lit: 0 to 1.
        private float HighlightOf(object owner, int part, bool selected) =>
            Highlight is { } lit && ReferenceEquals(lit.Id.Owner, owner) && (lit.Id.Part == part || selected && lit.Id.Part == SelectedPart)
                ? lit.Strength : 0;

        private UIRect GameRowBounds(int index) =>
            new(25, ListTop + (index - gameOffset) * ListRowHeight + 1, 426, ListRowHeight - 2);

        private UIRect GameCheckBounds(int index) =>
            new(12, ListTop + (index - gameOffset) * ListRowHeight + ListRowHeight / 2.0f - 9, 12, 18);

        internal override void OnNavigationFocus(object owner, int part)
        {
            if (ReferenceEquals(owner, GameTarget) || ReferenceEquals(owner, GameCheckTarget))
                ShowSelectedGame();
            else if (ReferenceEquals(owner, SlotTarget))
                quickSlotScroll = Math.Clamp(Math.Clamp(quickSlotScroll, part - QuickSlotVisibleRows + 1, part),
                    0, Math.Max(0, quickSlots.Length - QuickSlotVisibleRows));
            else if (ReferenceEquals(owner, PatchRowTarget) && part < workingCheats.Count)
            {
                // Edit and Delete act on the selected cheat, so it follows the focus.
                selectedCheat = part;
                patchListOffset = Math.Clamp(Math.Clamp(patchListOffset, part - PatchVisibleRows + 1, part),
                    0, Math.Max(0, workingCheats.Count - PatchVisibleRows));
            }
        }

        private void ShowSelectedGame()
        {
            if (detailedView || games.Length == 0) return;
            gameOffset = Math.Clamp(Math.Clamp(gameOffset, selectedGame - visibleListRows + 1, selectedGame),
                0, Math.Max(0, games.Length - visibleListRows));
        }

        internal override bool OnNavigate(UITarget focus, NavigationCommand command)
        {
            bool select = command == NavigationCommand.Select;
            if (command is NavigationCommand.NextArea or NavigationCommand.PreviousArea)
                return !NavigationModal && !editingGameSettings && FocusArea(AreaOf(focus.Owner), command == NavigationCommand.NextArea ? 1 : AreaCount - 1);
            // Exit, the stream and Settings sit side by side above the consoles.
            bool exit = ReferenceEquals(focus.Owner, exitButton), live = ReferenceEquals(focus.Owner, streamButton);
            bool stream = streamButton.Visible && streamButton.Enabled;
            if (exit || live || ReferenceEquals(focus.Owner, applicationSettingsButton))
            {
                if (command == NavigationCommand.Down) focusRequest = (ConsoleTarget, SelectedPart);
                else if (command == NavigationCommand.Right && (exit || live)) focusRequest = (exit && stream ? streamButton : applicationSettingsButton, 0);
                else if (command == NavigationCommand.Left && !exit) focusRequest = (!live && stream ? streamButton : exitButton, 0);
                return !select;
            }
            if (ReferenceEquals(focus.Owner, ToolbarTarget) && command == NavigationCommand.Up)
            {
                focusRequest = (ConsoleTarget, SelectedPart);
                return true;
            }
            if (ReferenceEquals(focus.Owner, ConsoleTarget))
            {
                if (command is NavigationCommand.Left or NavigationCommand.Right)
                {
                    if (consoles.Length < 2) return false;
                    ShiftConsole(command == NavigationCommand.Left ? -1 : 1);
                    return true;
                }
                if (command == NavigationCommand.Up)
                {
                    focusRequest = (exitButton, 0);
                    return true;
                }
                if (!select && command != NavigationCommand.Down || games.Length == 0) return select;
                focusRequest = (GameTarget, SelectedPart);
                return true;
            }
            if (ReferenceEquals(focus.Owner, PatchRowTarget) && select)
            {
                CheatRow row = workingCheats[focus.Part];
                row.Enabled = !row.Enabled;
                workingCheats[focus.Part] = row;
                return true;
            }

            bool check = ReferenceEquals(focus.Owner, GameCheckTarget);
            if (!check && !ReferenceEquals(focus.Owner, GameTarget)) return false;
            switch (command)
            {
                case NavigationCommand.Up:
                case NavigationCommand.Down:
                    if (MoveGameSelection(command == NavigationCommand.Up ? -1 : 1)) return true;
                    if (command == NavigationCommand.Up) focusRequest = (ToolbarTarget, ToolbarSearch);
                    return true;
                case NavigationCommand.Left:
                    // Leaves the list for the toolbar from any game, past its checkbox.
                    focusRequest = !check && !detailedView && savingLibrary == null ? (GameCheckTarget, SelectedPart) : (ToolbarTarget, ToolbarSearch);
                    return true;
                case NavigationCommand.PageUp:
                case NavigationCommand.PageDown:
                case NavigationCommand.First:
                case NavigationCommand.Last:
                    int page = detailedView ? 5 : visibleListRows;
                    MoveGameSelection(Math.Clamp(command switch
                    {
                        NavigationCommand.PageUp => -page,
                        NavigationCommand.PageDown => page,
                        NavigationCommand.First => -games.Length,
                        _ => games.Length
                    }, -selectedGame, games.Length - 1 - selectedGame));
                    return true;
                case NavigationCommand.Right:
                    if (check)
                    {
                        focusRequest = (GameTarget, SelectedPart);
                        return true;
                    }
                    return FocusGameAction();
                default:
                    if (check) ToggleGameCheck(selectedGame);
                    else FocusGameAction();
                    return true;
            }
        }

        // Tab order: Exit, Settings, consoles, toolbar, games, then the actions beside them.
        private const int AreaCount = 6;

        private int AreaOf(object owner)
        {
            if (ReferenceEquals(owner, exitButton) || ReferenceEquals(owner, streamButton)) return 0;
            if (ReferenceEquals(owner, applicationSettingsButton)) return 1;
            if (ReferenceEquals(owner, ConsoleTarget)) return 2;
            if (ReferenceEquals(owner, ToolbarTarget)) return 3;
            return ReferenceEquals(owner, GameTarget) || ReferenceEquals(owner, GameCheckTarget) ? 4 : 5;
        }

        private bool FocusArea(int area, int step)
        {
            do area = (area + step) % AreaCount;
            while (area == 4 && games.Length == 0 || area == 5 && !consoleSettingsButton.Enabled);
            if (area == 5 && FocusGameAction()) return true;
            focusRequest = area switch
            {
                0 => (exitButton, 0),
                1 => (applicationSettingsButton, 0),
                2 => (ConsoleTarget, SelectedPart),
                3 => (ToolbarTarget, ConsoleAvailable() ? ToolbarSearch : ToolbarList),
                4 => (GameTarget, SelectedPart),
                _ => (consoleSettingsButton, 0)
            };
            return true;
        }

        private bool MoveGameSelection(int step)
        {
            if (detailedView)
            {
                double next = Math.Round(detailedScrollTarget, MidpointRounding.AwayFromZero) + step;
                if (next < 0 || next > games.Length - 1) return false;
                detailedScrollTarget = next;
                return true;
            }
            int index = selectedGame + step;
            if (index < 0 || index >= games.Length) return false;
            SelectionChanged();
            selectedGame = index;
            pendingDeleteIndex = -1;
            ShowSelectedGame();
            UpdateButtons();
            selectionSaveDelay = 0.4;
            return true;
        }

        // From a game, Select goes to how it starts: the first boot action it supports.
        private bool FocusGameAction()
        {
            if (!ConsoleAvailable() || !consoleActions.TryGetValue((Consoles)consoles[selectedConsole].ConsoleType, out var actions)) return false;
            UIButton? best = null;
            foreach (var (action, button) in actions)
            {
                if (!button.Visible || !button.Enabled) continue;
                if (action.Command is "fast_boot" or "full_boot")
                {
                    best = button;
                    break;
                }
                if (action.MediaMask != 0) best ??= button;
            }
            if (best == null && gameSettingsButton.Visible && gameSettingsButton.Enabled) best = gameSettingsButton;
            if (best == null) return false;
            focusRequest = (best, 0);
            return true;
        }

        private void SaveRestedSelection(double deltaSeconds)
        {
            if (selectionSaveDelay <= 0) return;
            selectionSaveDelay -= deltaSeconds;
            if (selectionSaveDelay <= 0) SaveSelectedGame();
        }

        // Back steps outward: actions and toolbar, games, consoles, Exit.
        internal override void OnNavigateBack(object? owner)
        {
            if (sortMenuOpen)
            {
                sortMenuOpen = false;
                sortHover = -1;
                return;
            }
            if (!LibrarySettled || editingGameSettings) return;
            if (ReferenceEquals(owner, ConsoleTarget)) focusRequest = (exitButton, 0);
            else if (games.Length == 0 || ReferenceEquals(owner, GameTarget) || ReferenceEquals(owner, GameCheckTarget) || ReferenceEquals(owner, exitButton) || ReferenceEquals(owner, streamButton))
                focusRequest = (ConsoleTarget, SelectedPart);
            else focusRequest = (GameTarget, SelectedPart);
        }
    }
}
