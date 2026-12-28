using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Code = PX86.CodeListArchive.Code;
using CodeList = PX86.CodeListArchive.CodeList;

namespace PX86.Menus
{
    // The code list a running game uses: its codes are turned on and off here, and another of the
    // game's lists can take its place. The lists themselves are kept on the library's page.
    internal sealed class CheatCodesPanel : UIPage
    {
        internal const int LayoutWidth = 420, LayoutHeight = 360;

        private enum View { List, Code }
        private enum Popup { None, Delete, Message }
        private enum Act { None, TickAll, Add, Edit, Delete, TurnOn, TurnOff, Close, Save, Cancel, Yes, No, OK }

        private const uint MainText = 0x00F7F2EC, SecondaryText = 0x00CEBEAE, MutedText = 0x00938176, DeadText = 0x00746C66, Divider = 0x0066503A, Face = 0x002C241E;
        private static readonly object ActTarget = new(), CodeTarget = new(), CheckTarget = new(), DropTarget = new(), DropRowTarget = new(), FieldTarget = new();
        private static readonly UIRect DropField = new(50, 38, 356, 22);
        private static readonly Act[] ListActs = [Act.TickAll, Act.Add, Act.Edit, Act.Delete, Act.TurnOn, Act.TurnOff, Act.Close], CodeActs = [Act.Save, Act.Cancel],
            AskActs = [Act.Yes, Act.No], MessageActs = [Act.OK];

        private readonly UIListPane codePane = new(new UIRect(14, 86, 392, 220), 22);
        private readonly UIListPane dropPane = new(new UIRect(50, 61, 356, 22), 22);
        private readonly CodeEditor editor = new(new UIRect(56, 38, 350, 22), new UIRect(14, 84, 192, 222), new UIRect(214, 84, 192, 222));

        private Action close = () => { };
        private Consoles type;
        private CodeListArchive archive = CodeListArchive.Open(default, string.Empty);
        private CodeGameInfo game;
        private List<CodeList> lists = new();
        private readonly HashSet<Code> ticked = new(ReferenceEqualityComparer.Instance);
        private List<Code> running = new(); // The codes the game has.
        private readonly List<PatchFile.Entry> turnedOff = new();
        private View view;
        private Popup popup;
        private string popupText = string.Empty, status = string.Empty;
        private bool dropped;
        private UITextBox? typing;
        private int edited;
        private UIListPane? clickedPane;
        private int clickedRow = -1;
        private long clickedAt;

        internal CheatCodesPanel() : base("CheatCodesPanel", "Cheat Codes") => DrawFrame = false;

        internal void Open(Consoles type, string console, string file, string title, IReadOnlyList<(string Title, string File)> games, Action close)
        {
            this.type = type;
            this.close = close;
            if (!CodeListArchive.SameFile(game.File ?? string.Empty, file)) turnedOff.Clear();
            string name = Path.GetFileName(file);
            game = new(string.IsNullOrWhiteSpace(title) ? Path.GetFileNameWithoutExtension(name) : title, string.Empty, name);
            archive = CodeListArchive.Open(type, console);
            archive.Refresh();
            archive.Follow(games);
            view = View.List;
            popup = Popup.None;
            dropped = false;
            typing = null;
            ticked.Clear();
            running = RunningCodes();
            ShowList(0);
        }

        internal void Leave()
        {
            typing = null;
            editor.Load(null);
            EndDrags();
        }

        private CodeList? List => archive.InUse(game.File);
        private Code? Selected => List is { } list && codePane.Selected >= 0 && codePane.Selected < list.Codes.Count && !list.Codes[codePane.Selected].Heading ? list.Codes[codePane.Selected] : null;

        // What the buttons work on: the checked codes, or the selected one when none is checked.
        private List<Code> Chosen => List is not { } list ? new() : ticked.Count != 0 ? list.Codes.FindAll(ticked.Contains) : Selected is { } code ? [code] : new();

        private void ShowList(int select)
        {
            lists = archive.Lists.FindAll(list => CodeListArchive.SameFile(list.Game.File, game.File));
            int count = List?.Codes.Count ?? 0;
            codePane.SetCount(count);
            if (count != 0) SelectCode(Math.Clamp(select, 0, count - 1));
            else
            {
                codePane.Reset(0);
                status = string.Empty;
            }
            if (List?.Unreadable == true) status = "This list's file could not be read.";
        }

        private void SelectCode(int index)
        {
            codePane.Select(index);
            status = Selected is not { } code ? string.Empty : code.Problem ?? (code.OffProblem is { } off ? "OFF: " + off : code.Author.Length == 0 ? string.Empty : "Author: " + code.Author);
        }

        private void Tick(int index)
        {
            SelectCode(index);
            if (Selected is { } code && !ticked.Remove(code)) ticked.Add(code);
        }

        private bool AllTicked => List is { } list && ticked.Count != 0 && list.Codes.TrueForAll(code => code.Heading || ticked.Contains(code));

        private void ToggleDrop()
        {
            dropped = !dropped && lists.Count != 0;
            typing = null;
            if (!dropped) return;
            dropPane.Place(new UIRect(DropField.X, DropField.Y + DropField.Height + 1, DropField.Width, Math.Min(10, lists.Count) * dropPane.RowHeight));
            dropPane.Reset(lists.Count, lists.FindIndex(list => list == List));
        }

        private void Swap(CodeList list)
        {
            dropped = false;
            if (list == List) return;
            if (list.Unreadable)
            {
                Warn("This list's file could not be read.");
                return;
            }
            ticked.Clear();
            archive.Use(game.File, list);
            bool saved = archive.SaveArchive();
            codePane.Reset(0);
            ShowList(0);
            Apply();
            if (!saved) Warn("The list in use could not be changed.");
        }

        private void Turn(bool on)
        {
            foreach (Code code in Chosen) code.On = on && code.CanRun;
            Changed();
        }

        private void Changed()
        {
            if (!archive.Save(List!)) Warn("The list could not be written.");
            Apply();
        }

        private List<Code> RunningCodes() => List?.Codes.FindAll(code => code.On && code.CanRun) ?? new();

        // A code that stops running in the game has its OFF code run once.
        private void Apply()
        {
            List<Code> now = RunningCodes();
            turnedOff.RemoveAll(entry => entry.Once!.Done || now.Exists(code => code.Off == entry.Code));
            foreach (Code code in running)
                if (code.Off.Length != 0 && code.OffProblem == null && !CheatText.ButtonPair(code.Text, code.Off) && !now.Exists(on => on.Text == code.Text))
                    turnedOff.Add(new PatchFile.Entry { Name = code.Name, Code = code.Off, Once = new() });
            running = now;
            CodeListArchive.Apply([.. turnedOff]);
        }

        private void Warn(string message)
        {
            popup = Popup.Message;
            popupText = message;
            EndDrags();
        }

        private void Edit(int index)
        {
            view = View.Code;
            edited = index;
            editor.Load(index < 0 ? null : List!.Codes[index]);
            typing = editor.Name;
        }

        private void SaveCode()
        {
            if (editor.Read(type, List?.Codes ?? new(), edited, out UITextBox field, out string problem) is not { } code)
            {
                typing = field;
                Warn(problem);
                return;
            }
            // A game without a list gets its first one with its first code.
            if (List == null && archive.Add(archive.FreeName("My Codes", game), game, []) == null)
            {
                Warn("The list could not be written.");
                return;
            }
            List<Code> codes = List!.Codes;
            int at = edited;
            if (at >= 0)
            {
                if (ticked.Remove(codes[at])) ticked.Add(code);
                codes[at] = code;
            }
            else codes.Insert(at = codePane.Selected < 0 ? codes.Count : codePane.Selected + 1, code);
            StepBack();
            ShowList(at);
            Changed();
        }

        private void Delete()
        {
            int at = codePane.Selected;
            foreach (Code code in Chosen) List!.Codes.Remove(code);
            ticked.Clear();
            ShowList(at);
            Changed();
        }

        private bool Enabled(Act act)
        {
            bool usable = List is { Unreadable: false };
            return act switch
            {
                Act.TickAll => usable && List!.Codes.Exists(code => !code.Heading),
                Act.Add => usable || lists.Count == 0 && game.File.Length != 0,
                Act.Edit => usable && Chosen.Count == 1,
                Act.Delete => usable && Chosen.Count != 0,
                Act.TurnOn => usable && Chosen.Exists(code => !code.On && code.CanRun),
                Act.TurnOff => usable && Chosen.Exists(code => code.On),
                _ => true
            };
        }

        private void Run(Act act)
        {
            if (!Enabled(act)) return;
            switch (act)
            {
                case Act.TickAll:
                    bool clear = AllTicked;
                    ticked.Clear();
                    if (!clear) ticked.UnionWith(List!.Codes.Where(code => !code.Heading));
                    break;
                case Act.Add: Edit(-1); break;
                case Act.Edit: Edit(List!.Codes.IndexOf(Chosen[0])); break;
                case Act.Delete:
                    List<Code> chosen = Chosen;
                    popup = Popup.Delete;
                    popupText = chosen.Count == 1 ? $"Are you sure you wish to delete '{chosen[0].Name}'?" : $"Are you sure you wish to delete these {chosen.Count} codes?";
                    break;
                case Act.TurnOn: Turn(true); break;
                case Act.TurnOff: Turn(false); break;
                case Act.Close: close(); break;
                case Act.Save: SaveCode(); break;
                case Act.Cancel: StepBack(); break;
                case Act.Yes:
                    popup = Popup.None;
                    Delete();
                    break;
                case Act.No or Act.OK: popup = Popup.None; break;
            }
        }

        private void StepBack()
        {
            if (popup != Popup.None) popup = Popup.None;
            else if (dropped) dropped = false;
            else if (view == View.List) close();
            else
            {
                view = View.List;
                typing = null;
                editor.Load(null);
            }
        }

        // Drawing

        private static UIRect Foot(float x, float width) => new(x, 334, width, 20);

        private static UIRect ActBounds(Act act) => act switch
        {
            Act.TickAll => new(16, 65, 20, 18),
            Act.Add => Foot(14, 46),
            Act.Edit => Foot(64, 46),
            Act.Delete => Foot(114, 50),
            Act.TurnOn => Foot(222, 62),
            Act.TurnOff or Act.Save => Foot(288, 62),
            Act.Yes => new(110, 204, 94, 24),
            Act.No => new(216, 204, 94, 24),
            Act.OK => new(163, 204, 94, 24),
            _ => Foot(354, 52)
        };

        private static string Caption(Act act) => act switch
        {
            Act.TurnOn => "Turn On",
            Act.TurnOff => "Turn Off",
            _ => act.ToString()
        };

        private Act[] ViewActs => view == View.List ? ListActs : CodeActs;
        private Act[] Acts => popup == Popup.Message ? MessageActs : popup != Popup.None ? AskActs : dropped ? [] : ViewActs;

        public override void Draw(UIRenderContext canvas)
        {
            canvas.Fill(new UIRect(0, 0, 640, 448), 0x00231B14);
            canvas.Fill(new UIRect(2, 2, LayoutWidth - 4, LayoutHeight - 4), Face);
            canvas.DrawText(view == View.List ? "CODE LIST" : edited < 0 ? "ADD CODE" : "EDIT CODE", new UIRect(14, 7, 160, 22), 15, true, MainText, true);
            canvas.DrawTextRight(game.Title, new UIRect(176, 8, 230, 20), 11, false, SecondaryText);
            canvas.DrawLine(12, 32, 408, 32, Divider);
            if (view == View.List) DrawList(canvas);
            else
            {
                canvas.DrawText("Name:", new UIRect(16, 38, 40, 22), 11, true, SecondaryText, true);
                editor.Name.Draw(canvas, typing == editor.Name);
                canvas.DrawText("CODE ON", new UIRect(14, 65, 192, 18), 11, true, SecondaryText);
                editor.On.Draw(canvas, typing == editor.On);
                canvas.DrawText("CODE OFF (optional)", new UIRect(214, 65, 192, 18), 11, true, SecondaryText);
                editor.Off.Draw(canvas, typing == editor.Off);
            }
            canvas.DrawLine(12, 328, 408, 328, Divider);
            foreach (Act act in ViewActs)
                if (act != Act.TickAll) DrawAct(canvas, act);
            if (dropped)
            {
                dropPane.Draw(canvas);
                for (int i = dropPane.Top; i < dropPane.End; i++)
                    canvas.DrawText(lists[i].Name, Inside(dropPane.Row(i), 8), 11, lists[i] == List, lists[i].Unreadable ? MutedText : MainText, true);
            }
            if (popup == Popup.None) return;
            canvas.Tint(new UIRect(0, 0, LayoutWidth, LayoutHeight), 0x00000000, 140);
            canvas.DrawOverlayFrame(new UIRect(60, 116, 300, 124), Face);
            canvas.DrawText(popup == Popup.Delete ? "DELETE CODE" : "CODE LIST", new UIRect(76, 122, 268, 22), 14, true, MainText);
            canvas.DrawLine(76, 146, 344, 146, Divider);
            canvas.DrawParagraph(popupText, new UIRect(76, 150, 268, 50), 12, MainText);
            foreach (Act act in Acts) DrawAct(canvas, act);
        }

        private void DrawAct(UIRenderContext canvas, Act act)
        {
            bool enabled = Enabled(act);
            canvas.DrawOverlayButton(ActBounds(act), enabled);
            canvas.DrawText(Caption(act), ActBounds(act), 12, false, enabled ? MainText : DeadText);
        }

        private static UIRect Inside(UIRect row, float left) => new(row.X + left, row.Y, row.Width - left - 4, row.Height);
        private static UIRect CheckOf(UIRect row) => new(row.X + 2, row.Y, 20, row.Height);
        private static UIRect StateOf(UIRect row) => new(row.X + row.Width - 36, row.Y + 4, 32, row.Height - 8);

        private static void DrawCheck(UIRenderContext canvas, UIRect bounds, bool on)
        {
            UIRect box = new(bounds.X + bounds.Width / 2 - 6, bounds.Y + bounds.Height / 2 - 6, 12, 12);
            canvas.DrawOverlayFrame(box, on ? 0x00F2F2F2u : UIRenderContext.OverlayList);
            if (on) canvas.DrawText("✓", box, 10, true, 0x00251C16);
        }

        private void DrawList(UIRenderContext canvas)
        {
            CodeList? list = List;
            canvas.DrawText("List:", new UIRect(16, 38, 34, 22), 11, true, SecondaryText, true);
            canvas.DrawOverlayField(DropField, dropped, lists.Count != 0);
            canvas.DrawText(list?.Name ?? (lists.Count == 0 ? "This game has no lists yet" : "Choose a list"), new UIRect(DropField.X + 8, DropField.Y, DropField.Width - 32, DropField.Height),
                12, list != null, list != null ? MainText : MutedText, true);
            float x = DropField.X + DropField.Width - 14, y = DropField.Y + DropField.Height / 2 - 2;
            canvas.DrawLine(x - 4, y, x, y + 4, lists.Count == 0 ? DeadText : SecondaryText, 1.5f);
            canvas.DrawLine(x, y + 4, x + 4, y, lists.Count == 0 ? DeadText : SecondaryText, 1.5f);

            DrawCheck(canvas, ActBounds(Act.TickAll), AllTicked);
            canvas.DrawText("Select All", new UIRect(40, 65, 80, 18), 11, false, Enabled(Act.TickAll) ? SecondaryText : DeadText, true);
            if (list != null) canvas.DrawTextRight($"{list.Codes.Count(code => code.On)} of {list.Codes.Count(code => !code.Heading)} on", new UIRect(280, 65, 122, 18), 11, false, SecondaryText);
            codePane.Draw(canvas);
            if (codePane.Count == 0)
                canvas.DrawParagraph(list != null ? "This list has no codes yet." : lists.Count != 0 ? "Choose one of this game's lists above." : "Add a code here, or make a list on the Cheat Codes page in the library.",
                    new UIRect(74, 172, 272, 44), 12, MutedText);
            for (int i = codePane.Top; i < codePane.End; i++)
            {
                Code code = list!.Codes[i];
                UIRect row = codePane.Row(i);
                if (code.Heading)
                {
                    canvas.DrawText(code.Name, Inside(row, 6), 11, true, SecondaryText, true);
                    continue;
                }
                DrawCheck(canvas, CheckOf(row), ticked.Contains(code));
                UIRect name = Inside(row, 26), state = StateOf(row);
                canvas.DrawText(code.Name, new(name.X, name.Y, state.X - name.X - 6, name.Height), 12, code.On, code.On ? 0x00FFFFFFu : code.CanRun ? SecondaryText : DeadText, true);
                if (code.On) canvas.Fill(state, 0x00F2F2F2);
                canvas.DrawText(code.On ? "ON" : "OFF", state, 9, code.On, code.On ? 0x00251C16u : DeadText);
            }
            canvas.DrawText(status, new UIRect(16, 309, 390, 17), 10, false, SecondaryText, true);
        }

        // Input

        private IEnumerable<UIListPane> Panes => popup != Popup.None || view != View.List ? [] : dropped ? [dropPane] : [codePane];
        private IEnumerable<UITextBox> Fields => popup != Popup.None || view != View.Code ? [] : [editor.Name, editor.On, editor.Off];

        private bool Twice(UIListPane pane, int row)
        {
            bool twice = pane == clickedPane && row == clickedRow && Environment.TickCount64 - clickedAt < 500;
            clickedPane = pane;
            clickedRow = twice ? -1 : row;
            clickedAt = Environment.TickCount64;
            return twice;
        }

        public override bool OnPointerDown(UIRenderContext canvas, int x, int y)
        {
            foreach (Act act in Acts)
                if (canvas.HitTest(ActBounds(act), x, y))
                {
                    Run(act);
                    return true;
                }
            if (popup != Popup.None) return true;
            if (view == View.List && canvas.HitTest(DropField, x, y))
            {
                ToggleDrop();
                return true;
            }
            typing = Fields.FirstOrDefault(box => canvas.HitTest(box.Bounds, x, y));
            typing?.PointerDown(canvas, x, y, Input.HostKeyboard.IsDown(0x10));
            foreach (UIListPane pane in Panes)
            {
                if (pane.PressBar(canvas, x, y)) return true;
                int row = pane.RowAt(canvas, x, y);
                if (row < 0) continue;
                if (pane == dropPane) Swap(lists[row]);
                else if (canvas.HitTest(CheckOf(pane.Row(row)), x, y)) Tick(row);
                else
                {
                    bool twice = Twice(pane, row);
                    SelectCode(row);
                    if (twice && Selected is { CanRun: true } code)
                    {
                        code.On = !code.On;
                        Changed();
                    }
                }
                return true;
            }
            dropped = false;
            return true;
        }

        public override bool OnPointerMove(UIRenderContext canvas, int x, int y)
        {
            bool moved = typing?.PointerMove(canvas, x, y) == true;
            foreach (UIListPane pane in Panes) moved |= pane.Drag(canvas, y);
            return moved;
        }

        public override bool OnPointerUp(UIRenderContext canvas, int x, int y)
        {
            EndDrags();
            return true;
        }

        public override void OnPointerCancel() => EndDrags();

        private void EndDrags()
        {
            codePane.EndDrag();
            dropPane.EndDrag();
            foreach (UITextBox box in (UITextBox[])[editor.Name, editor.On, editor.Off]) box.EndDrag();
        }

        public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps)
        {
            foreach (UITextBox box in Fields)
                if (box != editor.Name && canvas.HitTest(box.Bounds, x, y)) box.Scroll(-steps * 3);
            foreach (UIListPane pane in Panes)
                if (canvas.HitTest(pane.Bounds, x, y)) pane.Scroll(-steps * 3);
            return true;
        }

        internal override bool HasTextFocus => popup == Popup.None && typing != null;
        public override bool CapturesHostKeyboard() => true;

        public override bool OnHostKeyDown(int key, bool control)
        {
            if (key == 0x1B) // Escape leaves a field first.
            {
                if (HasTextFocus) typing = null;
                else StepBack();
            }
            else if (popup != Popup.None) return true;
            else if (typing != null)
            {
                if (control && key == 0x53) Run(Act.Save); // Ctrl+S
                else if (key == 0x09 || key == 0x0D && typing == editor.Name) typing = editor.After(typing);
                else typing.KeyDown(key, control, Input.HostKeyboard.IsDown(0x10));
            }
            else if (view == View.List && !dropped && key == 0x2E) Run(Act.Delete);
            return true;
        }

        public override bool OnHostKeyUp(int key) => true;

        public override bool OnHostCharacter(char character)
        {
            if (HasTextFocus && !char.IsControl(character)) typing!.Insert(character.ToString());
            return true;
        }

        internal override int NavigationLayer => (popup != Popup.None ? 4 : dropped ? 2 : 0) + (int)view;
        internal override bool NavigationModal => true;

        internal override (object Owner, int Part)? DefaultFocus =>
            popup == Popup.Message ? (ActTarget, (int)Act.OK) : popup != Popup.None ? (ActTarget, (int)Act.No) :
            dropped ? (DropRowTarget, Math.Max(0, dropPane.Selected)) : view == View.Code ? (FieldTarget, 0) :
            codePane.Count != 0 ? (CodeTarget, Math.Max(0, codePane.Selected)) : lists.Count != 0 ? (DropTarget, 0) : (ActTarget, (int)(Enabled(Act.Add) ? Act.Add : Act.Close));

        internal override void CollectTargets(List<UITarget> targets)
        {
            int index = 0;
            if (view == View.List && popup == Popup.None && !dropped && lists.Count != 0) targets.Add(new UITarget(DropTarget, 0, DropField));
            foreach (UITextBox box in Fields) targets.Add(new UITarget(FieldTarget, index++, box.Bounds, UITargetUse.Navigation));
            foreach (UIListPane pane in Panes)
                for (int i = 0; i < pane.Count; i++)
                {
                    UIRect row = pane.Row(i);
                    targets.Add(new UITarget(pane == codePane ? CodeTarget : DropRowTarget, i, row, clip: pane.Bounds, column: pane.Bounds));
                    if (pane == codePane && !List!.Codes[i].Heading) targets.Add(new UITarget(CheckTarget, i, CheckOf(row), UITargetUse.Pointer, pane.Bounds));
                }
            foreach (Act act in Acts)
                if (Enabled(act)) targets.Add(new UITarget(ActTarget, (int)act, ActBounds(act)));
        }

        internal override void OnNavigationFocus(object owner, int part)
        {
            if (ReferenceEquals(owner, CodeTarget) && part < codePane.Count) SelectCode(part);
            else if (ReferenceEquals(owner, DropRowTarget) && part < dropPane.Count) dropPane.Show(part);
        }

        internal override bool OnNavigate(UITarget focus, NavigationCommand command)
        {
            bool code = ReferenceEquals(focus.Owner, CodeTarget);
            // Down from the last code goes on to the buttons, and Up from them back to the codes.
            if (command == NavigationCommand.Down && code && focus.Part == codePane.Count - 1)
            {
                request = (ActTarget, (int)(Enabled(Act.TurnOn) ? Act.TurnOn : Enabled(Act.TurnOff) ? Act.TurnOff : Act.Close));
                return true;
            }
            if (command == NavigationCommand.Up && view == View.List && popup == Popup.None && codePane.Count != 0 && ReferenceEquals(focus.Owner, ActTarget) && (Act)focus.Part != Act.TickAll)
            {
                request = (CodeTarget, Math.Max(0, codePane.Selected));
                return true;
            }
            if (command != NavigationCommand.Select || !code) return false;
            Tick(focus.Part);
            return true;
        }

        private (object Owner, int Part)? request;

        internal override (object Owner, int Part)? TakeFocusRequest()
        {
            var taken = request;
            request = null;
            return taken;
        }

        // A controller cannot type: Up, Down and Select leave the field.
        internal override void OnNavigateText(NavigationCommand command)
        {
            if (command is NavigationCommand.Left or NavigationCommand.Right)
                typing!.KeyDown(command == NavigationCommand.Left ? 0x25 : 0x27, false, false);
            else typing = null;
        }
    }
}
