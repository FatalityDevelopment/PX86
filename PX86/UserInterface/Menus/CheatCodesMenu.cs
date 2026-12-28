using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Code = PX86.CodeListArchive.Code;
using CodeList = PX86.CodeListArchive.CodeList;

namespace PX86.Menus
{
    // The code lists of a game, or of every game of the console: which list is in use, which of its
    // codes are on, and editing both. The library shows it over the menu, and a running game in its own window; there every
    // change reaches the game at once.
    internal sealed partial class CheatCodesMenu : UIPage
    {
        internal const string PageName = "CheatCodes";

        private enum View { Lists, Code, ListName, Online, Opened, Pick }
        private enum Popup { None, DeleteList, RemoveCode, Message, EmptyCart }
        private enum Act
        {
            None, NewList, RenameList, DeleteList, Import, SelectAll, AddCode, EditCode, RemoveCode, MoveUp, MoveDown,
            Cut, Copy, Paste, Online, Close, Save, Cancel, Search, Open, TakeCode, TickAll, Back, Done, RemovePicked, EmptyCart, NewPicked, AddPicked, Yes, No, OK
        }

        private readonly MainMenu mainMenu;
        private readonly Action showLibrary;
        private Consoles type;
        private string console = string.Empty;
        // The games to choose from, and the chosen one: -1 for all of them.
        private List<(string Title, string File)> games = new();
        private int game = -1;
        private CodeListArchive archive = CodeListArchive.Open(default, string.Empty);
        // The rows of the lists: with all games shown, each game's name comes before its lists.
        private readonly List<(CodeGameInfo Game, CodeList? List)> rows = new();
        // The game a new list is for.
        private CodeGameInfo? TargetOf(UIListPane pane) => pane.Selected >= 0 && pane.Selected < rows.Count ? rows[pane.Selected].Game : game >= 0 ? new(games[game].Title, string.Empty, Path.GetFileName(games[game].File)) : null;
        private CodeGameInfo? Target => TargetOf(listPane);
        private View view;
        private Popup popup;
        private string popupText = string.Empty, status = string.Empty;

        // Set while a running game's window shows the page.
        private Action? closeInGame, redraw;
        private IntPtr ownerWindow;
        private bool InGame => closeInGame != null;
        private string runningFile = string.Empty;
        private List<Code> running = new(); // The codes the running game has.
        private readonly List<PatchFile.Entry> turnedOff = new();

        private readonly UIListPane listPane = new(new UIRect(26, 62, 160, 286), 22);
        private readonly UIListPane codePane = new(new UIRect(196, 62, 232, 286), 22);
        private readonly UIListPane dataPane = new(new UIRect(438, 62, 176, 338), 13);
        private readonly UIListPane allPane = new(new UIRect(364, 34, 250, 20), 20), dropPane = new(new UIRect(364, 54, 250, 300), 20);
        private bool dropped;
        private readonly List<(int Code, string Text, bool Off)> data = new();
        private readonly UITextBox nameBox = new(new UIRect(84, 46, 530, 24), false, CodeListArchive.MaxCodeName);
        private readonly UITextBox codeBox = new(new UIRect(26, 100, 289, 300), true, 1024 * 1024), offBox = new(new UIRect(325, 100, 289, 300), true, 1024 * 1024);
        private UITextBox? typing; // The one being typed in.
        private int edited;       // The code in the editor, or -1 while adding one.
        private CodeList? renamed;

        private CodeList? List => listPane.Selected >= 0 && listPane.Selected < rows.Count ? rows[listPane.Selected].List : null;
        private Code? Selected => List is { } list && codePane.Selected >= 0 && codePane.Selected < list.Codes.Count ? list.Codes[codePane.Selected] : null;

        internal CheatCodesMenu(MainMenu mainMenu, Action showLibrary) : base(PageName, "Cheat Codes")
        {
            this.mainMenu = mainMenu;
            this.showLibrary = showLibrary;
            DrawFrame = false;
            OpaqueBackground = true;
        }

        internal void Open(Consoles type, string console, string file, string gameTitle)
        {
            closeInGame = redraw = null;
            ownerWindow = IntPtr.Zero;
            runningFile = string.Empty;
            Load(type, console, file, gameTitle);
        }

        internal void OpenInGame(Consoles type, string console, string file, string gameTitle, IntPtr window, Action close, Action changed)
        {
            closeInGame = close;
            redraw = changed;
            ownerWindow = window;
            if (runningFile != file) turnedOff.Clear();
            runningFile = file;
            Load(type, console, file, gameTitle);
            running = RunningCodes();
        }

        private void Load(Consoles type, string console, string file, string gameTitle)
        {
            this.type = type;
            this.console = console;
            games = [.. mainMenu.GamesOf(type)];
            string name = Path.GetFileName(file);
            game = games.FindIndex(known => string.Equals(Path.GetFileName(known.File), name, StringComparison.OrdinalIgnoreCase));
            if (game < 0 && name.Length != 0)
            {
                games.Insert(0, (string.IsNullOrWhiteSpace(gameTitle) ? Path.GetFileNameWithoutExtension(file) : gameTitle, file));
                game = 0;
            }
            archive = CodeListArchive.Open(type, console);
            archive.Refresh();
            archive.Follow(games);
            view = View.Lists;
            popup = Popup.None;
            dropped = false;
            cart.Clear();
            status = string.Empty;
            CloseField();
            ResetOnline();
            ShowGame(game);
        }

        // Shows one game's lists, or with -1 those of every game that has any.
        private void ShowGame(int index)
        {
            game = index;
            dropped = false;
            status = string.Empty;
            ShowRows(index < 0 ? null : archive.InUse(games[index].File));
        }

        private void ShowRows(CodeList? select)
        {
            rows.Clear();
            if (game >= 0)
                foreach (CodeList list in archive.Lists.Where(list => CodeListArchive.SameFile(list.Game.File, games[game].File))) rows.Add((list.Game, list));
            else
                foreach (var lists in archive.Lists.GroupBy(list => list.Game.File, StringComparer.OrdinalIgnoreCase)
                    .Select(lists => (Title: TitleOf(lists.First().Game), Lists: lists)).OrderBy(lists => lists.Title, StringComparer.CurrentCultureIgnoreCase))
                {
                    rows.Add((lists.Lists.First().Game with { Title = lists.Title }, null));
                    foreach (CodeList list in lists.Lists) rows.Add((list.Game, list));
                }
            int row = rows.FindIndex(row => row.List != null && row.List == select);
            if (row < 0) row = rows.FindIndex(row => row.List != null);
            listPane.Reset(rows.Count, row);
            pickPane.Reset(rows.Count, row);
            ShowList();
        }

        // As the library has it now, or as the list remembers it.
        private string TitleOf(CodeGameInfo info)
        {
            int known = games.FindIndex(entry => CodeListArchive.SameFile(entry.File, info.File));
            return known >= 0 ? games[known].Title : info.Title.Length != 0 ? info.Title : "Unknown Game";
        }

        private string GameName => game < 0 ? "All" : games[game].Title;

        private void ToggleDrop()
        {
            dropped = !dropped;
            typing = null;
            if (!dropped) return;
            allPane.Reset(1, game < 0 ? 0 : -1);
            dropPane.Place(new UIRect(364, 54, 250, Math.Min(15, games.Count) * 20));
            dropPane.Reset(games.Count, game);
        }

        internal void Leave()
        {
            CloseField();
            ResetOnline();
            dropped = false;
            cart.Clear();
            closeInGame = redraw = null;
        }

        public override void OnHide() => Leave();

        private void Close()
        {
            if (closeInGame is { } close) close();
            else showLibrary();
        }

        private void CloseField()
        {
            typing = null;
            nameBox.SetText(string.Empty);
            codeBox.SetText(string.Empty);
            offBox.SetText(string.Empty);
        }

        private void ShowList(int code = -1)
        {
            int count = List?.Codes.Count ?? 0;
            if (code < 0) codePane.Reset(count);
            else
            {
                codePane.SetCount(count);
                codePane.Select(Math.Min(code, count - 1));
            }
            data.Clear();
            for (int i = 0; i < count; i++)
                if (!List!.Codes[i].Heading)
                {
                    foreach (string line in List.Codes[i].Text.Split('\n')) data.Add((i, line, false));
                    if (List.Codes[i].Off.Length == 0) continue;
                    data.Add((i, "OFF", true));
                    foreach (string line in List.Codes[i].Off.Split('\n')) data.Add((i, line, true));
                }
            if (code < 0) dataPane.Reset(data.Count);
            else dataPane.SetCount(data.Count);
            ShowData();
        }

        private void SelectCode(int index)
        {
            codePane.Select(index);
            ShowData();
            status = ProblemOf(Selected) is { Length: > 0 } problem ? problem : Selected is { Author.Length: > 0 } code ? "Author: " + code.Author : string.Empty;
        }

        private static string ProblemOf(Code? code) => code?.Problem ?? (code?.OffProblem is { } off ? "OFF: " + off : string.Empty);

        private void ShowData()
        {
            int first = data.FindIndex(line => line.Code == codePane.Selected);
            if (first >= 0) dataPane.Show(first, data.FindLastIndex(line => line.Code == codePane.Selected));
        }

        private void SelectList(int index)
        {
            if (index == listPane.Selected) return;
            listPane.Select(index);
            ShowList();
            status = List?.Unreadable == true ? "This list's file could not be read." : string.Empty;
        }

        private void UseList(int index)
        {
            SelectList(index);
            if (List == null) return;
            archive.Use(List.Game.File, List.InUse || List.Unreadable ? null : List);
            ChoicesChanged();
        }

        private void ToggleCode(int index)
        {
            SelectCode(index);
            if (Selected is not { CanRun: true } code) return;
            code.On = !code.On;
            // Turning on a code while no list is in use means this one.
            if (code.On) UseIfNone(List!);
            ChoicesChanged();
        }

        private void ToggleAll()
        {
            if (List is not { } list) return;
            bool on = !AllOn(list);
            foreach (Code code in list.Codes) code.On = on && code.CanRun;
            if (on) UseIfNone(list);
            ChoicesChanged();
        }

        private void UseIfNone(CodeList list)
        {
            if (archive.InUse(list.Game.File) == null) archive.Use(list.Game.File, list);
        }

        private static bool AllOn(CodeList list) => list.Codes.Exists(code => code.CanRun) && list.Codes.TrueForAll(code => code.On || !code.CanRun);

        private void ChoicesChanged()
        {
            bool saved = List is not { Unreadable: false } list || archive.Save(list);
            if (!archive.SaveArchive() || !saved) status = "Your choices could not be saved.";
            Apply();
        }

        private List<Code> RunningCodes() => archive.InUse(runningFile)?.Codes.FindAll(code => code.On && code.CanRun) ?? new();

        // A code that stops running in the game has its OFF code run once.
        private void Apply()
        {
            if (!InGame) return;
            List<Code> now = RunningCodes();
            turnedOff.RemoveAll(entry => entry.Once!.Done || now.Exists(code => code.Off == entry.Code));
            foreach (Code code in running)
                if (code.Off.Length != 0 && code.OffProblem == null && !CheatText.ButtonPair(code.Text, code.Off) && !now.Exists(on => on.Text == code.Text))
                    turnedOff.Add(new PatchFile.Entry { Name = code.Name, Code = code.Off, Once = new() });
            running = now;
            CodeListArchive.Apply([.. turnedOff]);
        }

        // Writes the list after an edit, with the code at `select` chosen.
        private bool ListChanged(int select)
        {
            bool saved = archive.Save(List!);
            ShowList(Math.Max(0, select));
            if (!saved) Warn("The list could not be written. Your change is lost when PX86 closes this page.");
            ChoicesChanged();
            return saved;
        }

        private void AddList(string name, List<PatchFile.Entry> entries)
        {
            if (Target is not { } target || archive.Add(name, target, entries) is not { } list)
            {
                Warn("The list could not be written.");
                return;
            }
            ShowRows(list);
            Apply();
        }

        private void Warn(string message)
        {
            popup = Popup.Message;
            popupText = message;
            EndDrags();
        }

        private bool Enabled(Act act)
        {
            bool editable = List is { Unreadable: false };
            int index = codePane.Selected;
            return act switch
            {
                Act.NewList or Act.Import or Act.NewPicked => TargetOf(act == Act.NewPicked ? pickPane : listPane) != null,
                Act.Online => console.Length != 0,
                Act.RenameList or Act.DeleteList => List != null,
                Act.AddCode or Act.Paste => editable,
                Act.SelectAll => editable && List!.Codes.Exists(code => code.CanRun),
                Act.EditCode or Act.RemoveCode or Act.Cut or Act.Copy => Selected != null,
                Act.MoveUp => Selected != null && index > 0,
                Act.MoveDown => Selected != null && index < List!.Codes.Count - 1,
                Act.Search => !Working && searchBox.Text.Trim().Length != 0,
                Act.Open => !Working && Set != null,
                Act.TakeCode => ticked.Count != 0 || Shown is { } code && !InCart(code),
                Act.TickAll => shown.Exists(CanTick),
                Act.RemovePicked => cartPane.Selected >= 0,
                Act.EmptyCart => cart.Count != 0,
                Act.AddPicked => cart.Count != 0 && Picked is { Unreadable: false },
                _ => true
            };
        }

        private void Run(Act act)
        {
            if (!Enabled(act)) return;
            if (view == View.Lists && popup == Popup.None) status = string.Empty;
            switch (act)
            {
                case Act.NewList: EditListName(null); break;
                case Act.RenameList: EditListName(List); break;
                case Act.DeleteList:
                    popup = Popup.DeleteList;
                    popupText = $"Are you sure you wish to delete the list '{List!.Name}' and its codes?";
                    break;
                case Act.Import: Import(); break;
                case Act.SelectAll: ToggleAll(); break;
                case Act.AddCode: EditCode(-1); break;
                case Act.EditCode: EditCode(codePane.Selected); break;
                case Act.RemoveCode:
                    popup = Popup.RemoveCode;
                    popupText = $"Are you sure you wish to remove '{Selected!.Name}'?";
                    break;
                case Act.MoveUp: Move(-1); break;
                case Act.MoveDown: Move(1); break;
                case Act.Cut: if (Copy()) Remove(); break;
                case Act.Copy: if (Copy()) status = $"'{Selected!.Name}' copied."; break;
                case Act.Paste: Paste(); break;
                case Act.Online: OpenOnline(); break;
                case Act.Close: Close(); break;
                case Act.Save: if (view == View.Code) SaveCode(); else SaveListName(); break;
                case Act.Open: OpenSet(); break;
                case Act.TakeCode: TakeCodes(); break;
                case Act.Done: FinishOnline(); break;
                case Act.RemovePicked: RemovePicked(); break;
                case Act.EmptyCart:
                    popup = Popup.EmptyCart;
                    popupText = cart.Count == 1 ? "Are you sure you wish to put the code back?" : $"Are you sure you wish to put all {cart.Count} codes back?";
                    break;
                case Act.NewPicked:
                    newPicked = true;
                    EditListName(null);
                    break;
                case Act.AddPicked: AddPicked(Picked!); break;
                case Act.Search: Search(byDisc: false); break;
                case Act.TickAll: TickAll(); break;
                case Act.Cancel or Act.Back: StepBack(); break;
                case Act.Yes:
                    Popup asked = popup;
                    popup = Popup.None;
                    if (asked == Popup.DeleteList) DeleteList();
                    else if (asked == Popup.EmptyCart)
                    {
                        cart.Clear();
                        StepBack();
                    }
                    else Remove();
                    break;
                case Act.No or Act.OK: popup = Popup.None; break;
            }
        }

        private void Move(int by)
        {
            int index = codePane.Selected;
            List<Code> codes = List!.Codes;
            (codes[index], codes[index + by]) = (codes[index + by], codes[index]);
            ListChanged(index + by);
        }

        private bool Copy()
        {
            if (UserInterface.WriteClipboardText(CheatText.Write([Selected!]))) return true;
            status = "The clipboard is in use by another program.";
            return false;
        }

        private void Remove()
        {
            int index = codePane.Selected;
            if (Selected == null) return;
            List!.Codes.RemoveAt(index);
            ListChanged(index);
        }

        private void Paste()
        {
            List<PatchFile.Entry> entries = CheatText.Read(UserInterface.ReadClipboardText() ?? string.Empty, type);
            if (entries.TrueForAll(entry => entry.Code.Length == 0))
            {
                status = "There are no codes on the clipboard.";
                return;
            }
            int at = Selected == null ? List!.Codes.Count : codePane.Selected + 1;
            archive.Insert(List!, at, entries);
            if (ListChanged(at)) status = entries.Count == 1 ? $"'{List!.Codes[at].Name}' pasted." : $"{entries.Count} codes pasted.";
        }

        private void Import()
        {
            if (UserInterface.PickCodeListFile(ownerWindow) is not { Length: > 0 } path) return;
            try
            {
                List<PatchFile.Entry>? entries = CheatText.Import(path, type);
                if (entries == null || entries.TrueForAll(entry => entry.Code.Length == 0)) Warn($"No codes were found in '{Path.GetFileName(path)}'.");
                else AddList(archive.FreeName(Path.GetFileNameWithoutExtension(path), Target!.Value), entries);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
            {
                Warn($"'{Path.GetFileName(path)}' could not be read.");
            }
        }

        private void DeleteList()
        {
            if (List is not { } list) return;
            if (!archive.Delete(list)) Warn("The list could not be deleted.");
            ShowRows(archive.Lists.Find(other => CodeListArchive.SameFile(other.Game.File, list.Game.File)));
            Apply();
        }

        private void EditListName(CodeList? list)
        {
            view = View.ListName;
            renamed = list;
            nameBox.SetText(list?.Name ?? string.Empty);
            typing = nameBox;
        }

        private void SaveListName()
        {
            string name = nameBox.Text.Trim();
            if (name.Length > CodeListArchive.MaxListName) name = name[..CodeListArchive.MaxListName].Trim();
            typing = nameBox;
            if (archive.NameProblem(name, renamed?.Game ?? TargetOf(newPicked ? pickPane : listPane)!.Value, renamed) is { } problem)
            {
                Warn(problem);
                return;
            }
            if (newPicked)
            {
                CodeGameInfo target = TargetOf(pickPane)!.Value;
                newPicked = false;
                if (archive.Add(name, target, []) is { } made)
                {
                    ShowRows(made);
                    AddPicked(made);
                }
                else
                {
                    view = View.Pick;
                    CloseField();
                    Warn("The list could not be written.");
                }
                return;
            }
            CodeList? list = renamed;
            StepBack();
            if (list == null) AddList(name, []);
            else
            {
                if (name != list.Name && !archive.Rename(list, name)) Warn("The list could not be renamed.");
                ShowRows(list);
            }
        }

        private void EditCode(int index)
        {
            view = View.Code;
            edited = index;
            nameBox.SetText(index < 0 ? string.Empty : List!.Codes[index].Name);
            codeBox.SetText(index < 0 ? string.Empty : List!.Codes[index].Text);
            offBox.SetText(index < 0 ? string.Empty : List!.Codes[index].Off);
            typing = nameBox;
            status = index < 0 ? string.Empty : ProblemOf(List!.Codes[index]);
        }

        // Refuses with a popup, and the cursor on the problem, until the code is valid.
        private void SaveCode()
        {
            string name = CheatText.Name(nameBox.Text), text = codeBox.Text.TrimEnd('\n', ' '), off = offBox.Text.TrimEnd('\n', ' ');
            if (name.Length == 0)
            {
                typing = nameBox;
                Warn("Enter a name for the code.");
                return;
            }
            List<Code> codes = List!.Codes;
            int same = codes.FindIndex(code => string.Equals(code.Name, name, StringComparison.OrdinalIgnoreCase));
            if (same >= 0 && same != edited)
            {
                typing = nameBox;
                Warn($"There is already a code named '{codes[same].Name}'.");
                return;
            }
            if (text.Length == 0 && off.Length != 0)
            {
                typing = codeBox;
                Warn("Enter the ON code too.");
                return;
            }
            foreach (UITextBox box in (UITextBox[])[codeBox, offBox])
            {
                string lines = box == codeBox ? text : off;
                int blank = lines.Length == 0 ? -1 : PatchFile.BlankLine(lines);
                if (blank < 0) continue;
                typing = box;
                box.GoToLine(blank);
                Warn($"Line {blank + 1} of the {(box == codeBox ? "ON" : "OFF")} code is blank. Remove it before saving.");
                return;
            }
            int at = edited;
            Code saved = new(name, CheatText.ToEngine(type, text), off.Length == 0 ? off : CheatText.ToEngine(type, off), at < 0 ? null : codes[at].Author);
            if (at >= 0)
            {
                saved.On = codes[at].On && saved.CanRun;
                codes[at] = saved;
            }
            else codes.Insert(at = Selected == null ? codes.Count : codePane.Selected + 1, saved);
            StepBack();
            if (ListChanged(at)) status = ProblemOf(saved);
        }

        // One step back: out of the popup, an editor or the search, then the page.
        private void StepBack()
        {
            if (popup != Popup.None) popup = Popup.None;
            else if (dropped) dropped = false;
            else if (view == View.Lists) Close();
            else if (view == View.Opened) CloseSet();
            else if (view == View.Online && cart.Count != 0) FinishOnline();
            else if (view == View.Pick) view = found.Count == 0 && cart.Count == 0 ? View.Lists : View.Online;
            else
            {
                if (view == View.Online) ResetOnline();
                view = newPicked ? View.Pick : View.Lists;
                newPicked = false;
                CloseField();
            }
            if (popup == Popup.None) status = string.Empty;
        }
    }
}
