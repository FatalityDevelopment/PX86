using System;
using System.Collections.Generic;
using System.Linq;
using GameEntry = PX86.GameLibrary.GameEntry;

namespace PX86.Menus
{
    // Patches of the selected game: the list that chooses which are on, the
    // editor for one entry, and their popups. Adding, editing and deleting write the
    // game's patch file at once; Save in the list writes which entries are selected.
    public sealed partial class MainMenu
    {
        private static readonly UIRect PatchesEnabledBounds = new(516, 298, 99, 29);
        private static readonly UIRect PatchDialogBounds = new(26, 20, 588, 408);
        private static readonly UIRect PatchSelectAllBounds = new(51, 94, 139, 29);
        private static readonly UIRect PatchListBounds = new(48, 130, 422, 216);
        private const int PatchRowHeight = 36;
        private const int PatchVisibleRows = 6;
        private const int MaxPatchNameLength = 96;
        private const int MaxPatchCodeLength = 1024 * 1024;

        private enum PatchAction { None, SelectAll, Add, Edit, Delete, SaveList, Back, SaveCode, CancelCode, Yes, No, OK }
        private enum PatchPopup { None, Delete, Warning }

        private bool editingPatches;
        private List<PatchFile.Entry> patches = new();
        private readonly HashSet<string> checkedPatches = new(StringComparer.OrdinalIgnoreCase); // Names; saved by Save.
        private int selectedPatch = -1;
        private int patchListOffset;
        private PatchAction patchHover;
        private bool editingPatchCode;
        private int editedPatch; // The entry in the editor, or -1 while adding one.
        private readonly UITextBox patchNameBox = new(new UIRect(100, 92, 495, 26), false, MaxPatchNameLength);
        private readonly UITextBox patchCodeBox = new(new UIRect(100, 128, 495, 232), true, MaxPatchCodeLength);
        private UITextBox? patchField; // The one being typed in.
        private PatchPopup patchPopup;
        private string patchPopupText = string.Empty;

        private bool TypingPatch => patchPopup == PatchPopup.None && patchField != null;

        private static UIRect PatchActionBounds(PatchAction action) => action switch
        {
            PatchAction.SelectAll => PatchSelectAllBounds,
            PatchAction.Add => new(490, 131, 105, 32),
            PatchAction.Edit => new(490, 169, 105, 32),
            PatchAction.Delete => new(490, 207, 105, 32),
            PatchAction.SaveList => new(490, 330, 105, 32),
            PatchAction.Back => new(490, 369, 105, 32),
            PatchAction.SaveCode => new(380, 369, 105, 32),
            PatchAction.CancelCode => new(490, 369, 105, 32),
            PatchAction.Yes => DeleteYesBounds,
            PatchAction.No => DeleteNoBounds,
            _ => new(286, 272, 67, 32)
        };

        // What can be chosen now, in the open popup, the editor or the list.
        private IEnumerable<PatchAction> PatchActions()
        {
            if (patchPopup == PatchPopup.Delete) return [PatchAction.Yes, PatchAction.No];
            if (patchPopup == PatchPopup.Warning) return [PatchAction.OK];
            if (editingPatchCode) return [PatchAction.SaveCode, PatchAction.CancelCode];
            List<PatchAction> actions = [PatchAction.Add, PatchAction.SaveList, PatchAction.Back];
            if (patches.Count > 0) actions.Insert(0, PatchAction.SelectAll);
            if (selectedPatch >= 0) actions.AddRange([PatchAction.Edit, PatchAction.Delete]);
            return actions;
        }

        private PatchAction PatchActionAt(UIRenderContext canvas, int x, int y)
        {
            foreach (PatchAction action in PatchActions())
                if (canvas.HitTest(PatchActionBounds(action), x, y)) return action;
            return PatchAction.None;
        }

        // ---- The patch file and the saved selection ----

        private string PatchPath => CurrentGame() is { } game && ConsoleAvailable()
            ? PatchFile.PathFor(consoles[selectedConsole].Name, game.FilePath) : string.Empty;

        private CodeGameInfo PatchGame => CurrentGame() is { } game ? new(game.Name ?? string.Empty, string.Empty, System.IO.Path.GetFileName(game.FilePath)) : new(string.Empty, string.Empty, string.Empty);

        private bool LoadPatches()
        {
            List<PatchFile.Entry>? loaded = PatchFile.Load(PatchPath, (Consoles)consoles[selectedConsole].ConsoleType, PatchGame);
            patches = loaded ?? new();
            return loaded != null;
        }

        // Games.gdb keeps the names of the selected entries, one per line.
        private HashSet<string> SavedPatchNames() =>
            new((editedSettings.Patches ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

        private int CountPatches(HashSet<string> names) => patches.Count(patch => names.Contains(patch.Name));

        private void StorePatchSelection(HashSet<string> names)
        {
            string value = string.Join('\n', patches.Where(patch => names.Contains(patch.Name)).Select(patch => patch.Name));
            if (value == (editedSettings.Patches ?? string.Empty) || CurrentGame() is not { } game) return;
            editedSettings.Patches = value;
            game.Settings.Patches = value;
            PatchFile.Choose(PatchPath, game.Settings);
            games[selectedGame] = game;
            int index = Array.FindIndex(gameLibrary.Games, entry => string.Equals(entry.FilePath, game.FilePath, StringComparison.OrdinalIgnoreCase));
            if (index >= 0) gameLibrary.Games[index] = game;
            SaveGameLibrary("Patches saved.", "Patches updated, but saving the selection failed.");
        }

        private bool WritePatches(List<PatchFile.Entry> updated)
        {
            if (!PatchFile.Save(PatchPath, (Consoles)consoles[selectedConsole].ConsoleType, PatchGame, updated))
            {
                WarnPatch("The patch file could not be written. Nothing was changed.");
                return false;
            }
            patches = updated;
            return true;
        }

        // ---- Opening and closing ----

        private void OpenPatchEditor()
        {
            if (!editingGameSettings) return;
            ClosePatches();
            editingPatches = true;
            editField = 0;
            editSelectAll = false;
            if (!LoadPatches())
            {
                editingPatches = false;
                status = "The patch file could not be read.";
            }
            checkedPatches.UnionWith(SavedPatchNames());
            UpdateButtons();
        }

        private void SavePatchEditor()
        {
            StorePatchSelection(checkedPatches);
            BackPatchEditor();
        }

        private void BackPatchEditor()
        {
            ClosePatches();
            UpdateButtons();
        }

        private void ClosePatches()
        {
            editingPatches = false;
            checkedPatches.Clear();
            selectedPatch = -1;
            patchListOffset = 0;
            patchHover = PatchAction.None;
            patchPopup = PatchPopup.None;
            ClosePatchCode();
        }

        private void OpenPatchCode(int index)
        {
            editedPatch = index;
            editingPatchCode = true;
            patchHover = PatchAction.None;
            patchNameBox.SetText(index < 0 ? string.Empty : patches[index].Name);
            patchCodeBox.SetText(index < 0 ? string.Empty : patches[index].Code);
            patchField = patchNameBox;
        }

        private void ClosePatchCode()
        {
            editingPatchCode = false;
            patchField = null;
            patchHover = PatchAction.None;
            patchNameBox.SetText(string.Empty);
            patchCodeBox.SetText(string.Empty);
        }

        private void WarnPatch(string message)
        {
            patchPopup = PatchPopup.Warning;
            patchPopupText = message;
            patchHover = PatchAction.None;
            patchNameBox.EndDrag();
            patchCodeBox.EndDrag();
        }

        // Refuses with a popup, and the cursor on the problem, until the entry is valid.
        private bool SavePatchCode()
        {
            string name = patchNameBox.Text.Trim(), code = patchCodeBox.Text;
            if (name.Length == 0)
            {
                patchField = patchNameBox;
                WarnPatch("Enter a name before saving.");
                return false;
            }
            int same = patches.FindIndex(patch => string.Equals(patch.Name, name, StringComparison.OrdinalIgnoreCase));
            if (same >= 0 && same != editedPatch)
            {
                patchField = patchNameBox;
                WarnPatch($"There is already a patch named '{patches[same].Name}'. Enter a different name.");
                return false;
            }
            int blank = PatchFile.BlankLine(code);
            if (blank >= 0)
            {
                patchField = patchCodeBox;
                patchCodeBox.GoToLine(blank);
                WarnPatch(string.IsNullOrWhiteSpace(code) ? "Enter the code before saving."
                    : $"Line {blank + 1} of the code is blank. Blank lines are not permitted; remove it before saving.");
                return false;
            }

            List<PatchFile.Entry> updated = new(patches);
            PatchFile.Entry entry = new() { Name = name, Code = code };
            string? previous = editedPatch < 0 ? null : patches[editedPatch].Name;
            if (previous == null) updated.Add(entry);
            else updated[editedPatch] = entry;
            if (!WritePatches(updated)) return false;

            // A renamed entry stays selected, here and in the saved selection.
            if (previous != null && previous != name)
            {
                HashSet<string> saved = SavedPatchNames();
                if (saved.Remove(previous)) saved.Add(name);
                if (checkedPatches.Remove(previous)) checkedPatches.Add(name);
                StorePatchSelection(saved);
            }
            ShowPatch(previous == null ? patches.Count - 1 : editedPatch);
            ClosePatchCode();
            return true;
        }

        private void DeletePatch()
        {
            patchPopup = PatchPopup.None;
            if (selectedPatch < 0 || selectedPatch >= patches.Count) return;
            string name = patches[selectedPatch].Name;
            List<PatchFile.Entry> updated = new(patches);
            updated.RemoveAt(selectedPatch);
            if (!WritePatches(updated)) return;
            checkedPatches.Remove(name);
            StorePatchSelection(SavedPatchNames());
            ShowPatch(Math.Min(selectedPatch, patches.Count - 1));
        }

        private void ShowPatch(int index)
        {
            selectedPatch = index;
            patchListOffset = Math.Clamp(Math.Clamp(patchListOffset, index - PatchVisibleRows + 1, Math.Max(0, index)),
                0, Math.Max(0, patches.Count - PatchVisibleRows));
        }

        private void TogglePatch(int index)
        {
            string name = patches[index].Name;
            if (!checkedPatches.Remove(name)) checkedPatches.Add(name);
        }

        // ---- Drawing ----

        private void DrawPatchEditor(UIRenderContext canvas, bool overlay = false)
        {
            string title = !editingPatchCode ? "PATCHES" : editedPatch < 0 ? "ADD PATCH" : "EDIT PATCH";
            if (overlay)
            {
                // The in-game window already has a panel, with its tabs above this page.
                canvas.DrawText(title, new UIRect(49, 53, 280, 24), 15, true, MainText, true);
            }
            else
            {
                // Keep the animated menu visible through a heavily frosted glass panel.
                canvas.BlurBackdrop(new UIRect(0, 0, 640, 448));
                canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 108);
                canvas.Tint(PatchDialogBounds, Background, 213);
                canvas.Tint(new UIRect(30, 24, 580, 58), SelectedPanel, 67);
                canvas.DrawLine(27, 20, 613, 20, SecondaryText);
                canvas.DrawLine(27, 427, 613, 427, Divider);
                canvas.DrawLine(26, 21, 26, 427, Divider);
                canvas.DrawLine(613, 21, 613, 427, Divider);
                canvas.DrawText(title, new UIRect(49, 35, 280, 32), 20, true, MainText, true);
            }
            canvas.DrawLine(44, 81, 595, 81, Divider);

            if (editingPatchCode) DrawPatchCode(canvas);
            else DrawPatchList(canvas, overlay ? 53 : 40);

            if (patchPopup == PatchPopup.Delete)
                DrawDialog(canvas, "DELETE PATCH", patchPopupText);
            else if (patchPopup == PatchPopup.Warning)
                DrawDialog(canvas, "PATCHES", patchPopupText);
            if (patchPopup != PatchPopup.None)
                foreach (PatchAction action in PatchActions())
                    DrawDialogButton(canvas, action.ToString(), PatchActionBounds(action), patchHover == action);
        }

        private void DrawPatchCode(UIRenderContext canvas)
        {
            canvas.DrawText("Name:", new UIRect(49, 92, 48, 26), 13, true, SecondaryText, true);
            patchNameBox.Draw(canvas, patchField == patchNameBox);
            canvas.DrawText("Code:", new UIRect(49, 128, 48, 26), 13, true, SecondaryText, true);
            patchCodeBox.Draw(canvas, patchField == patchCodeBox);
            DrawPatchAction(canvas, "Save", PatchAction.SaveCode, true);
            DrawPatchAction(canvas, "Cancel", PatchAction.CancelCode, true);
        }

        private void DrawPatchList(UIRenderContext canvas, float countY)
        {
            int count = CountPatches(checkedPatches);
            canvas.DrawText($"{count} SELECTED", new UIRect(332, countY, 137, 24), 12, true, SecondaryText);

            if (canvas.NeutralColors) canvas.DrawOverlayFrame(PatchListBounds, UIRenderContext.OverlayList);
            else canvas.Tint(PatchListBounds, Panel, 115);
            canvas.DrawLine(480, 100, 480, 405, Divider);
            canvas.DrawLine(49, 126, 469, 126, Divider);

            bool any = patches.Count > 0;
            if (patchHover == PatchAction.SelectAll && any) canvas.Tint(PatchSelectAllBounds, Accent, 43);
            DrawSettingsCheckbox(canvas, new UIRect(54, 94, 21, 29), any && count == patches.Count, string.Empty, any);
            canvas.DrawText("Select All", new UIRect(80, 96, 103, 26), 13, false, any ? MainText : MutedText, true);

            if (!any) canvas.DrawText("No patches added yet.", new UIRect(65, 224, 385, 34), 15, false, SecondaryText);
            for (int row = 0; row < PatchVisibleRows && row + patchListOffset < patches.Count; row++)
            {
                int index = row + patchListOffset;
                UIRect bounds = new(53, PatchListBounds.Y + row * PatchRowHeight, 410, PatchRowHeight);
                if (index == selectedPatch) canvas.Tint(bounds, Accent, 46);
                DrawSettingsCheckbox(canvas, new UIRect(59, bounds.Y + 3, 21, 29), checkedPatches.Contains(patches[index].Name), string.Empty);
                canvas.DrawText(patches[index].Name, new UIRect(89, bounds.Y + 5, 365, 27), 13, false, MainText, true);
                canvas.DrawLine(56, bounds.Y + bounds.Height - 1, 461, bounds.Y + bounds.Height - 1, Divider);
            }
            if (patches.Count > PatchVisibleRows)
            {
                float thumbHeight = Math.Max(14, PatchListBounds.Height * PatchVisibleRows / patches.Count);
                float thumbY = PatchListBounds.Y + (PatchListBounds.Height - thumbHeight) * patchListOffset / (patches.Count - PatchVisibleRows);
                canvas.Tint(new UIRect(466, thumbY, 3, thumbHeight), Accent, 130);
            }

            DrawPatchAction(canvas, "Add", PatchAction.Add, true);
            DrawPatchAction(canvas, "Edit", PatchAction.Edit, selectedPatch >= 0);
            DrawPatchAction(canvas, "Delete", PatchAction.Delete, selectedPatch >= 0);
            canvas.DrawLine(494, 256, 590, 256, Divider);
            DrawPatchAction(canvas, "Save", PatchAction.SaveList, true);
            DrawPatchAction(canvas, "Back", PatchAction.Back, true);
        }

        private void DrawPatchAction(UIRenderContext canvas, string caption, PatchAction action, bool enabled)
        {
            UIRect bounds = PatchActionBounds(action);
            if (canvas.NeutralColors) canvas.DrawOverlayButton(bounds, enabled);
            if (patchHover == action && enabled) canvas.Tint(bounds, Accent, 55);
            canvas.DrawText(caption, new UIRect(bounds.X + 12, bounds.Y, bounds.Width - 24, bounds.Height), 14, false, enabled ? MainText : MutedText, true);
        }

        // ---- Input ----

        private void RunPatchAction(PatchAction action)
        {
            patchHover = PatchAction.None;
            switch (action)
            {
                case PatchAction.SelectAll:
                    bool all = CountPatches(checkedPatches) != patches.Count;
                    checkedPatches.Clear();
                    if (all) checkedPatches.UnionWith(patches.Select(patch => patch.Name));
                    break;
                case PatchAction.Add: OpenPatchCode(-1); break;
                case PatchAction.Edit: OpenPatchCode(selectedPatch); break;
                case PatchAction.Delete:
                    patchPopup = PatchPopup.Delete;
                    patchPopupText = $"Are you sure you wish to delete '{patches[selectedPatch].Name}'?";
                    break;
                case PatchAction.SaveList: SavePatchEditor(); break;
                case PatchAction.Back: BackPatchEditor(); break;
                case PatchAction.SaveCode: SavePatchCode(); break;
                case PatchAction.CancelCode: ClosePatchCode(); break;
                case PatchAction.Yes: DeletePatch(); break;
                case PatchAction.No:
                case PatchAction.OK: patchPopup = PatchPopup.None; break;
            }
        }

        // One step back: out of the popup, the editor, then the list.
        internal bool StepBackFromPatches()
        {
            if (!editingPatches) return false;
            if (patchPopup != PatchPopup.None) patchPopup = PatchPopup.None;
            else if (editingPatchCode) ClosePatchCode();
            else BackPatchEditor();
            return true;
        }

        // Saves whatever is open, for the in-game window's Apply. False leaves it open.
        private bool ApplyPatches()
        {
            if (!editingPatches) return true;
            if (patchPopup != PatchPopup.None || editingPatchCode && !SavePatchCode()) return false;
            SavePatchEditor();
            return true;
        }

        internal bool EditingPatches => editingPatches;
        internal bool PatchPopupOpen => editingPatches && patchPopup != PatchPopup.None;

        private void HandlePatchPointerDown(UIRenderContext canvas, int x, int y)
        {
            PatchAction action = PatchActionAt(canvas, x, y);
            if (action != PatchAction.None)
            {
                RunPatchAction(action);
                return;
            }
            if (patchPopup != PatchPopup.None) return;
            if (editingPatchCode)
            {
                patchField = canvas.HitTest(patchNameBox.Bounds, x, y) ? patchNameBox :
                    canvas.HitTest(patchCodeBox.Bounds, x, y) ? patchCodeBox : null;
                patchField?.PointerDown(canvas, x, y, ShiftDown);
                return;
            }
            if (!canvas.HitTest(PatchListBounds, x, y)) return;
            int index = (int)((canvas.ToVirtualY(y) - PatchListBounds.Y) / PatchRowHeight) + patchListOffset;
            if (index < 0 || index >= patches.Count) return;
            selectedPatch = index;
            if (canvas.HitTest(new UIRect(57, PatchListBounds.Y + (index - patchListOffset) * PatchRowHeight, 29, PatchRowHeight), x, y))
                TogglePatch(index);
        }

        private static bool ShiftDown => Input.HostKeyboard.IsDown(0x10);

        private bool PatchPointerMove(UIRenderContext canvas, int x, int y) => TypingPatch && patchField!.PointerMove(canvas, x, y);

        private void EndPatchDrag()
        {
            patchNameBox.EndDrag();
            patchCodeBox.EndDrag();
        }

        private bool PatchPointerHover(UIRenderContext canvas, int x, int y)
        {
            PatchAction next = PatchActionAt(canvas, x, y);
            if (next == patchHover) return false;
            patchHover = next;
            return true;
        }

        private bool PatchInteractiveAt(UIRenderContext canvas, int x, int y)
        {
            if (PatchActionAt(canvas, x, y) != PatchAction.None) return true;
            if (patchPopup != PatchPopup.None) return false;
            if (editingPatchCode) return canvas.HitTest(patchNameBox.Bounds, x, y) || canvas.HitTest(patchCodeBox.Bounds, x, y);
            return patches.Count > 0 && canvas.HitTest(PatchListBounds, x, y);
        }

        private void ScrollPatches(int steps)
        {
            if (patchPopup != PatchPopup.None) return;
            if (editingPatchCode) patchCodeBox.Scroll(-steps * 3);
            else patchListOffset = Math.Clamp(patchListOffset - steps, 0, Math.Max(0, patches.Count - PatchVisibleRows));
        }

        // The in-game window's Game tab scrolls only here.
        internal void OverlayWheel(int steps)
        {
            if (editingPatches) ScrollPatches(steps);
        }

        private void PatchKeyDown(int key, bool control)
        {
            if (key == 0x1B) // Escape leaves the field first.
            {
                if (TypingPatch) patchField = null;
                else StepBackFromPatches();
            }
            else if (!TypingPatch) return;
            else if (control && key == 0x53) SavePatchCode(); // Ctrl+S
            else if (key == 0x09 || key == 0x0D && patchField == patchNameBox) // Tab, Enter
                patchField = patchField == patchNameBox ? patchCodeBox : patchNameBox;
            else patchField!.KeyDown(key, control, ShiftDown);
        }

        // ---- Navigation ----

        private int PatchLayer => patchPopup != PatchPopup.None ? 4 : editingPatchCode ? 3 : 2;

        private (object Owner, int Part) PatchDefaultFocus =>
            patchPopup == PatchPopup.Delete ? (PatchActionTarget, (int)PatchAction.No) :
            patchPopup == PatchPopup.Warning ? (PatchActionTarget, (int)PatchAction.OK) :
            editingPatchCode ? (PatchFieldTarget, 0) :
            patches.Count > 0 ? (PatchRowTarget, Math.Max(0, selectedPatch)) : (PatchActionTarget, (int)PatchAction.Add);

        private void CollectPatchTargets(List<UITarget> targets)
        {
            if (patchPopup == PatchPopup.None && editingPatchCode)
            {
                targets.Add(new UITarget(PatchFieldTarget, 0, patchNameBox.Bounds, UITargetUse.Navigation));
                targets.Add(new UITarget(PatchFieldTarget, 1, patchCodeBox.Bounds, UITargetUse.Navigation));
            }
            else if (patchPopup == PatchPopup.None)
                for (int i = 0; i < patches.Count; i++)
                {
                    float y = PatchListBounds.Y + (i - patchListOffset) * PatchRowHeight;
                    targets.Add(new UITarget(PatchRowTarget, i, new UIRect(53, y + 1, 410, PatchRowHeight - 2), clip: PatchListBounds));
                    targets.Add(new UITarget(PatchCheckTarget, i, new UIRect(57, y + 4, 23, 28), UITargetUse.Pointer, PatchListBounds));
                }
            foreach (PatchAction action in PatchActions())
                targets.Add(new UITarget(PatchActionTarget, (int)action, PatchActionBounds(action), UITargetUse.Both | UITargetUse.OwnHover));
        }

        // A controller cannot type: Up, Down and Select leave the field, not add a line to it.
        internal override void OnNavigateText(NavigationCommand command)
        {
            if (!TypingPatch) base.OnNavigateText(command);
            else if (command is NavigationCommand.Left or NavigationCommand.Right)
                patchField!.KeyDown(command == NavigationCommand.Left ? 0x25 : 0x27, false, false);
            else patchField = null;
        }
    }
}
