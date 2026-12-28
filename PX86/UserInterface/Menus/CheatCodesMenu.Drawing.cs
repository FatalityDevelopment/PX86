using System;
using System.Collections.Generic;
using System.Linq;
using Code = PX86.CodeListArchive.Code;
using CodeList = PX86.CodeListArchive.CodeList;

namespace PX86.Menus
{
    internal sealed partial class CheatCodesMenu
    {
        private const uint Background = 0x001F140D, Panel = 0x00302520, SelectedPanel = 0x00443931, Accent = 0x00EFB06A, Divider = 0x00483B32;
        private const uint MainText = 0x00F7F2EC, SecondaryText = 0x00CEBEAE, MutedText = 0x00938176;
        private static readonly UIRect Dialog = new(14, 6, 612, 436);
        private static readonly object ActTarget = new(), ListTarget = new(), ListUseTarget = new(), CodeTarget = new(), CodeCheckTarget = new(),
            GameTarget = new(), SetTarget = new(), FieldTarget = new(),
            OpenTarget = new(), CartTarget = new(), PickTarget = new(), DropTarget = new(), DropRowTarget = new(), AllTarget = new();
        private static readonly UIRect DropField = new(364, 9, 250, 23);

        private static UIRect Grid(float x, int column, int row, float width) => new(x + column * (width + 4), 354 + row * 24, width, 21);
        private static UIRect Foot(float x, float width) => new(x, 412, width, 23);

        private static UIRect ActBounds(Act act) => act switch
        {
            Act.NewList => Grid(26, 0, 0, 78),
            Act.RenameList => Grid(26, 1, 0, 78),
            Act.Import => Grid(26, 0, 1, 78),
            Act.DeleteList => Grid(26, 1, 1, 78),
            Act.SelectAll => new(198, 42, 20, 18),
            Act.AddCode => Grid(196, 0, 0, 55),
            Act.EditCode => Grid(196, 1, 0, 55),
            Act.RemoveCode => Grid(196, 2, 0, 55),
            Act.MoveUp => Grid(196, 3, 0, 55),
            Act.Cut => Grid(196, 0, 1, 55),
            Act.Copy => Grid(196, 1, 1, 55),
            Act.Paste => Grid(196, 2, 1, 55),
            Act.MoveDown => Grid(196, 3, 1, 55),
            Act.Online => Foot(26, 160),
            Act.TakeCode => Foot(26, 110),
            Act.TickAll => new(28, 151, 78, 18),
            Act.Search => new(504, 44, 110, 24),
            Act.Save or Act.Open or Act.Back => Foot(422, 94),
            Act.RemovePicked => Grid(26, 0, 1, 90),
            Act.EmptyCart => Grid(26, 1, 1, 90),
            Act.NewPicked => Grid(320, 0, 1, 90),
            Act.AddPicked => Foot(422, 94),
            Act.Yes => new(208, 272, 100, 32),
            Act.No => new(332, 272, 100, 32),
            Act.OK => new(270, 272, 100, 32),
            _ => Foot(520, 94)
        };

        private string Caption(Act act) => act switch
        {
            Act.NewList => "New",
            Act.RenameList => "Rename",
            Act.DeleteList => "Delete",
            Act.AddCode => "Add",
            Act.EditCode => "Edit",
            Act.RemoveCode or Act.RemovePicked => "Remove",
            Act.MoveUp => "Move Up",
            Act.MoveDown => "Move Down",
            Act.Online => "Search Online",
            Act.TakeCode => ticked.Count == 0 ? "Add Code" : "Add Selection",
            Act.EmptyCart => "Empty Cart",
            Act.NewPicked => "New List",
            Act.AddPicked => "Add to List",
            _ => act.ToString()
        };

        private static readonly Act[] ListActs = [Act.NewList, Act.RenameList, Act.Import, Act.DeleteList, Act.AddCode, Act.EditCode, Act.RemoveCode,
            Act.MoveUp, Act.MoveDown, Act.Cut, Act.Copy, Act.Paste, Act.Online, Act.Close, Act.SelectAll];
        private static readonly Act[] EditActs = [Act.Save, Act.Cancel], OnlineActs = [Act.Search, Act.Open, Act.Done],
            OpenedActs = [Act.TickAll, Act.TakeCode, Act.Back, Act.Done], PickActs = [Act.RemovePicked, Act.EmptyCart, Act.NewPicked, Act.AddPicked, Act.Cancel],
            AskActs = [Act.Yes, Act.No], MessageActs = [Act.OK];

        private Act[] ViewActs => view switch
        {
            View.Lists => ListActs,
            View.Online => OnlineActs,
            View.Opened => OpenedActs,
            View.Pick => PickActs,
            _ => EditActs
        };

        private Act[] Acts => popup == Popup.Message ? MessageActs : popup != Popup.None ? AskActs : dropped ? [] : ViewActs;
        private bool HasDrop => view is View.Lists or View.Pick;

        public override void Draw(UIRenderContext canvas)
        {
            if (InGame)
            {
                canvas.Fill(new UIRect(0, 0, 640, 448), 0x00231B14);
                canvas.Fill(new UIRect(2, 2, 636, 444), 0x002C241E);
            }
            else
            {
                mainMenu.Draw(canvas);
                foreach (UIControl control in mainMenu.Controls)
                    if (control.Visible) control.Draw(canvas, false);
                canvas.BlurBackdrop(new UIRect(0, 0, 640, 448));
                canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 108);
                canvas.Tint(Dialog, Background, 213);
            }
            string heading = view switch
            {
                View.Code => edited < 0 ? "ADD CODE" : "EDIT CODE",
                View.ListName => renamed == null ? "NEW LIST" : "RENAME LIST",
                View.Online or View.Opened => "SEARCH ONLINE",
                View.Pick => "ADD TO WHICH LIST?",
                _ => "CHEAT CODES"
            };
            canvas.DrawText(heading, new UIRect(26, 9, 260, 23), 16, true, MainText, true);
            if (HasDrop) DrawDropField(canvas);
            else if (view is View.Online or View.Opened)
            {
                canvas.DrawTextRight(CheatArchives.Site, new UIRect(474, 11, 140, 20), 11, false, SecondaryText);
                canvas.DrawTextRight(cart.Count == 1 ? "1 code in the cart" : $"{cart.Count} codes in the cart", new UIRect(290, 11, 180, 20), 11, cart.Count != 0, cart.Count != 0 ? Accent : MutedText);
            }
            else canvas.DrawTextRight((renamed?.Game ?? TargetOf(newPicked ? pickPane : listPane)) is { } shownGame ? TitleOf(shownGame) : string.Empty, new UIRect(290, 11, 324, 20), 12, false, SecondaryText);
            canvas.DrawLine(24, 37, 616, 37, Divider);

            if (view == View.Lists) DrawLists(canvas);
            else if (view is View.Online or View.Opened) DrawOnline(canvas);
            else if (view == View.Pick) DrawPick(canvas);
            else DrawEditor(canvas);

            float statusLeft = view == View.Lists ? 196 : view == View.Opened ? 146 : 26;
            canvas.DrawText(status, new UIRect(statusLeft, 413, (view == View.Lists ? 512 : 414) - statusLeft, 21), 11, false, Accent, true);
            canvas.DrawLine(24, 406, 616, 406, Divider);
            foreach (Act act in ViewActs)
                if (act is not (Act.SelectAll or Act.TickAll)) DrawAct(canvas, act, Enabled(act));
            if (dropped && HasDrop) DrawDrop(canvas);

            if (popup == Popup.None) return;
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 140);
            UIRect box = new(130, 141, 380, 182);
            if (InGame) canvas.DrawOverlayFrame(box, 0x002C241E);
            else canvas.Fill(box, SelectedPanel, 6);
            canvas.DrawText(popup == Popup.DeleteList ? "DELETE LIST" : popup == Popup.RemoveCode ? "REMOVE CODE" : popup == Popup.EmptyCart ? "EMPTY CART" : "CHEAT CODES", new UIRect(150, 152, 340, 28), 16, true, MainText);
            canvas.DrawLine(150, 184, 490, 184, Divider);
            canvas.DrawParagraph(popupText, new UIRect(152, 194, 336, 70), 14, MainText);
            foreach (Act act in Acts) DrawAct(canvas, act, true);
        }

        private void DrawAct(UIRenderContext canvas, Act act, bool enabled)
        {
            canvas.Fill(ActBounds(act), InGame ? UIRenderContext.PanelButton : 0x00342A22u, 8);
            canvas.DrawText(Caption(act), ActBounds(act), act is Act.MoveUp or Act.MoveDown ? 11 : 12, false, enabled ? MainText : 0x00746C66u);
        }

        private static void DrawCheck(UIRenderContext canvas, UIRect bounds, bool on, bool enabled)
        {
            UIRect box = new(bounds.X + bounds.Width / 2 - 6, bounds.Y + bounds.Height / 2 - 6, 12, 12);
            if (canvas.NeutralColors) canvas.DrawOverlayFrame(box, on ? 0x00F2F2F2u : UIRenderContext.OverlayList);
            else
            {
                canvas.Fill(box, enabled ? 0x00806C5Au : Divider, 3);
                canvas.Fill(new UIRect(box.X + 1, box.Y + 1, 10, 10), on ? Accent : 0x00251C16u, 2);
            }
            if (on) canvas.DrawText("✓", box, 10, true, 0x00251C16);
        }

        private static UIRect RemoveOf(UIRect row) => new(row.X + row.Width - 47, row.Y + 2, 43, row.Height - 4);
        private static UIRect CheckOf(UIRect row) => new(row.X + 2, row.Y, 20, row.Height);
        private static UIRect TextOf(UIRect row, float left) => new(row.X + left, row.Y, row.Width - left - 4, row.Height);

        private void DrawLists(UIRenderContext canvas)
        {
            canvas.DrawText("Lists", new UIRect(28, 42, 150, 18), 12, true, SecondaryText, true);
            DrawListRows(canvas, listPane, true);
            CodeList? list = List;
            DrawCheck(canvas, ActBounds(Act.SelectAll), list != null && AllOn(list), Enabled(Act.SelectAll));
            canvas.DrawText("Codes", new UIRect(222, 42, 60, 18), 12, true, SecondaryText, true);
            if (list != null)
                canvas.DrawTextRight($"{list.Codes.Count(code => code.On)} of {list.Codes.Count(code => !code.Heading)} on{(list.InUse ? "" : ", list not in use")}",
                    new UIRect(268, 42, 158, 18), 10, false, list.InUse ? MutedText : Accent);
            codePane.Draw(canvas);
            if (list?.Codes.Count == 0) canvas.DrawParagraph("This list has no codes yet.", new UIRect(208, 180, 208, 40), 12, MutedText);
            for (int i = codePane.Top; i < codePane.End; i++)
            {
                Code code = list!.Codes[i];
                UIRect row = codePane.Row(i);
                if (!code.Heading) DrawCheck(canvas, CheckOf(row), code.On, code.CanRun);
                if (code.Off.Length != 0) canvas.DrawTextRight("ON/OFF", new UIRect(row.X, row.Y, row.Width - 4, row.Height), 8, false, MutedText);
                UIRect name = TextOf(row, code.Heading ? 6 : 24);
                if (code.Off.Length != 0) name = new(name.X, name.Y, name.Width - 36, name.Height);
                canvas.DrawText(code.Name, name, 12, code.Heading, code.Heading ? SecondaryText : code.CanRun ? MainText : MutedText, true);
            }

            canvas.DrawText("Data", new UIRect(440, 42, 150, 18), 12, true, SecondaryText, true);
            dataPane.Draw(canvas);
            for (int i = dataPane.Top; i < dataPane.End; i++)
            {
                UIRect row = dataPane.Row(i);
                bool chosen = data[i].Code == codePane.Selected;
                if (chosen) canvas.Tint(row, Accent, 46);
                canvas.DrawText(data[i].Text, TextOf(row, data[i].Off ? 14 : 6), 11, false, data[i].Off ? MutedText : chosen ? MainText : SecondaryText, true);
            }
        }

        // Every game's lists under its name, or those of one game. The mark shows the list in use.
        private void DrawListRows(UIRenderContext canvas, UIListPane pane, bool marks)
        {
            pane.Draw(canvas);
            if (rows.Count == 0) canvas.DrawParagraph("No lists yet.", new UIRect(pane.Bounds.X + 10, 180, pane.Bounds.Width - 20, 40), 12, MutedText);
            for (int i = pane.Top; i < pane.End; i++)
            {
                UIRect row = pane.Row(i);
                var (owner, list) = rows[i];
                if (list == null)
                {
                    canvas.DrawText(owner.Title, TextOf(row, 6), 11, true, SecondaryText, true);
                    continue;
                }
                if (marks)
                {
                    bool used = list.InUse;
                    UIRect mark = CheckOf(row);
                    canvas.DrawRing(mark.X + 10, mark.Y + mark.Height / 2, 5, used ? Accent : 0x00806C5A);
                    if (used) canvas.Fill(new UIRect(mark.X + 7, mark.Y + mark.Height / 2 - 3, 6, 6), Accent, 6);
                }
                canvas.DrawText(list.Name, TextOf(row, marks || game < 0 ? 24 : 6), 12, false, list.Unreadable ? MutedText : MainText, true);
            }
        }

        private void DrawDropField(UIRenderContext canvas)
        {
            if (canvas.NeutralColors) canvas.DrawOverlayField(DropField, dropped);
            else canvas.Fill(DropField, 0x00342A22, 4);
            canvas.DrawText(GameName, new UIRect(DropField.X + 8, DropField.Y, DropField.Width - 32, DropField.Height), 12, false, MainText, true);
            float x = DropField.X + DropField.Width - 14, y = DropField.Y + DropField.Height / 2 - 2;
            canvas.DrawLine(x - 4, y, x, y + 4, SecondaryText, 1.5f);
            canvas.DrawLine(x, y + 4, x + 4, y, SecondaryText, 1.5f);
        }

        private void DrawDrop(UIRenderContext canvas)
        {
            canvas.Fill(new UIRect(364, 34, 250, 20 + dropPane.Bounds.Height), canvas.NeutralColors ? 0x00302822u : 0x002A211Bu);
            allPane.Draw(canvas);
            canvas.DrawText("All", TextOf(allPane.Row(0), 6), 11, true, MainText, true);
            if (games.Count == 0) return;
            dropPane.Draw(canvas);
            for (int i = dropPane.Top; i < dropPane.End; i++)
                canvas.DrawText(games[i].Title, TextOf(dropPane.Row(i), 6), 11, false, MainText, true);
        }

        private void DrawEditor(UIRenderContext canvas)
        {
            canvas.DrawText("Name:", new UIRect(28, 46, 54, 24), 12, true, SecondaryText, true);
            nameBox.Draw(canvas, typing == nameBox);
            if (view != View.Code) return;
            canvas.DrawText("ON", new UIRect(28, 80, 150, 18), 12, true, SecondaryText, true);
            codeBox.Draw(canvas, typing == codeBox);
            canvas.DrawText("OFF (optional)", new UIRect(327, 80, 200, 18), 12, true, SecondaryText, true);
            offBox.Draw(canvas, typing == offBox);
        }

        private void DrawOnline(UIRenderContext canvas)
        {
            float opening = Opening();
            if (opening <= 0) DrawFound(canvas, true);
            else if (opening >= 1) DrawOpened(canvas);
            else
            {
                // The games leave to the left while the opened set comes in from the right.
                int clip = canvas.PushClip(new UIRect(24, 38, 592, 367));
                setPane.Place(SetsOpened);
                DrawFound(canvas.Offset(-350 * opening, 0), false);
                DrawOpened(canvas.Offset(350 * (1 - opening), 0));
                setPane.Place(view == View.Opened ? SetsOpened : SetsClosed);
                canvas.PopClip(clip);
            }
        }

        private void DrawFound(UIRenderContext canvas, bool withSets)
        {
            if (withSets) searchBox.Draw(canvas, typing == searchBox);
            if (withSets) DrawAct(canvas, Act.Search, Enabled(Act.Search));
            canvas.DrawText("Games", new UIRect(28, 72, 150, 18), 12, true, SecondaryText, true);
            gamePane.Draw(canvas);
            for (int i = gamePane.Top; i < gamePane.End; i++)
                DrawTwoLines(canvas, gamePane.Row(i), found[i].Title, found[i].Details + (found[i].Codes == 1 ? ", 1 code" : $", {found[i].Codes} codes"));
            if (!withSets) return;
            canvas.DrawText("Code Sets", new UIRect(378, 72, 150, 18), 12, true, SecondaryText, true);
            DrawSets(canvas);
        }

        private void DrawSets(UIRenderContext canvas)
        {
            setPane.Draw(canvas);
            for (int i = setPane.Top; i < setPane.End; i++)
                DrawTwoLines(canvas, setPane.Row(i), sets[i].Device, (sets[i].Codes.Count == 1 ? "1 code" : $"{sets[i].Codes.Count} codes") +
                    (sets[i].CannotRun == 0 ? "" : $", {sets[i].CannotRun} need a value or cannot run"));
        }

        // The set's codes, those in the cart checked, and the chosen one beside them.
        private void DrawOpened(UIRenderContext canvas)
        {
            canvas.DrawText("Code Sets", new UIRect(28, 42, 150, 18), 12, true, SecondaryText, true);
            DrawSets(canvas);
            DrawCheck(canvas, new UIRect(28, 151, 20, 18), AllTicked, Enabled(Act.TickAll));
            canvas.DrawText("Select All", new UIRect(50, 151, 60, 18), 10, false, Enabled(Act.TickAll) ? SecondaryText : MutedText, true);
            canvas.DrawText("Codes", new UIRect(110, 151, 70, 18), 12, true, SecondaryText);
            openPane.Draw(canvas);
            for (int i = openPane.Top; i < openPane.End; i++)
            {
                UIRect row = openPane.Row(i);
                if (shown[i].Code is not { } code)
                {
                    canvas.DrawText(shown[i].Heading, TextOf(row, 6), 11, true, SecondaryText, true);
                    continue;
                }
                bool taken = InCart(code);
                DrawCheck(canvas, CheckOf(row), ticked.Contains(code), !taken);
                UIRect remove = RemoveOf(row), name = TextOf(row, 24);
                if (taken)
                {
                    canvas.DrawTextRight("In cart", new UIRect(row.X, row.Y, remove.X - row.X - 5, row.Height), 8, true, Accent);
                    if (canvas.NeutralColors) canvas.DrawOverlayFrame(remove, UIRenderContext.OverlayList);
                    else canvas.Fill(remove, 0x00483B32, 3);
                    canvas.DrawText("Remove", remove, 9, false, MainText);
                }
                else if (code.Off.Length != 0) canvas.DrawTextRight("ON/OFF", new UIRect(row.X, row.Y, row.Width - 4, row.Height), 8, false, MutedText);
                canvas.DrawText(code.Name, taken ? new(name.X, name.Y, remove.X - name.X - 40, name.Height) : code.Off.Length == 0 ? name : new(name.X, name.Y, name.Width - 36, name.Height), 11, false, code.Problem == null ? MainText : MutedText, true);
            }
            if (Shown is not { } chosen) return;
            canvas.DrawText(chosen.Name, new UIRect(274, 42, 340, 22), 14, true, MainText, true);
            canvas.DrawText("Author: " + chosen.Author, new UIRect(274, 64, 340, 18), 11, false, SecondaryText, true);
            if (chosen.Note.Length != 0) canvas.DrawParagraph(chosen.Note, new UIRect(274, 84, 340, 46), 10, MutedText);
            canvas.DrawText("CODE ON", new UIRect(274, 133, 166, 18), 12, true, SecondaryText);
            onText.Draw(canvas, typing == onText);
            bool off = chosen.Off.Length != 0;
            canvas.DrawText("CODE OFF", new UIRect(448, 133, 166, 18), 12, true, off ? SecondaryText : 0x00746C66u);
            if (off) offText.Draw(canvas, typing == offText);
            else
            {
                if (canvas.NeutralColors) canvas.DrawOverlayFrame(offText.Bounds, 0x002C241E);
                else canvas.Tint(offText.Bounds, Panel, 60);
                canvas.DrawParagraph("No OFF code is available for this one.", new UIRect(offText.Bounds.X + 14, 256, offText.Bounds.Width - 28, 44), 11, 0x00746C66);
            }
        }

        private void DrawPick(UIRenderContext canvas)
        {
            canvas.DrawText(cart.Count == 1 ? "Cart (1 code)" : $"Cart ({cart.Count} codes)", new UIRect(28, 42, 250, 18), 12, true, SecondaryText, true);
            cartPane.Draw(canvas);
            for (int i = cartPane.Top; i < cartPane.End; i++)
                DrawTwoLines(canvas, cartPane.Row(i), cart[i].Code.Name, cart[i].From);
            canvas.DrawText("Lists", new UIRect(322, 42, 250, 18), 12, true, SecondaryText, true);
            DrawListRows(canvas, pickPane, false);
            if (!Enabled(Act.NewPicked)) canvas.DrawText("Choose a game above for a new list.", new UIRect(418, 378, 196, 21), 10, false, MutedText, true);
        }

        private static void DrawTwoLines(UIRenderContext canvas, UIRect row, string first, string second)
        {
            canvas.DrawText(first, new UIRect(row.X + 6, row.Y, row.Width - 10, 16), 11, false, MainText, true);
            canvas.DrawText(second, new UIRect(row.X + 6, row.Y + 14, row.Width - 10, 12), 9, false, MutedText, true);
        }

        private int clickedRow = -1;
        private UIListPane? clickedPane;
        private long clickedAt;

        private IEnumerable<UIListPane> Panes => popup != Popup.None ? [] : dropped ? [allPane, dropPane] : view switch
        {
            View.Lists => [listPane, codePane, dataPane],
            View.Online => [gamePane, setPane],
            View.Opened => [setPane, openPane],
            View.Pick => [cartPane, pickPane],
            _ => []
        };
        private IEnumerable<UITextBox> Fields => popup != Popup.None || dropped ? [] : view == View.Online ? [searchBox] : view == View.Code ? [nameBox, codeBox, offBox] : view == View.ListName ? [nameBox] :
            view == View.Opened && Shown is { } code ? (code.Off.Length == 0 ? [onText] : [onText, offText]) : [];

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
            if (HasDrop && canvas.HitTest(DropField, x, y))
            {
                ToggleDrop();
                return true;
            }
            typing = Fields.FirstOrDefault(box => canvas.HitTest(box.Bounds, x, y));
            if (typing != null)
            {
                typing.PointerDown(canvas, x, y, Input.HostKeyboard.IsDown(0x10));
                return true;
            }
            foreach (UIListPane pane in Panes)
            {
                if (pane.PressBar(canvas, x, y)) return true;
                int row = pane.RowAt(canvas, x, y);
                if (row < 0) continue;
                bool check = canvas.HitTest(CheckOf(pane.Row(row)), x, y);
                if (pane == allPane) ShowGame(-1);
                else if (pane == dropPane) ShowGame(row);
                else if (pane == gamePane) SelectGame(row);
                else if (pane == setPane)
                {
                    SelectSet(row);
                    if (Twice(pane, row) && view == View.Online) Run(Act.Open);
                }
                else if (pane == openPane)
                {
                    bool taken = shown[row].Code is { } code && InCart(code);
                    if (taken ? canvas.HitTest(RemoveOf(pane.Row(row)), x, y) : check || Twice(pane, row)) Tick(row);
                    else if (shown[row].Code != null) ShowCode(row);
                }
                else if (pane == cartPane) pane.Select(row);
                else if (pane == pickPane)
                {
                    pane.Select(row);
                    if (Twice(pane, row)) Run(Act.AddPicked);
                }
                else if (pane == dataPane) SelectCode(data[row].Code);
                else if (pane == listPane)
                {
                    if (check) UseList(row);
                    else SelectList(row);
                }
                else if (check && !List!.Codes[row].Heading) ToggleCode(row);
                else
                {
                    bool twice = Twice(pane, row);
                    SelectCode(row);
                    if (twice) Run(Act.EditCode);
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
            foreach (UIListPane pane in (UIListPane[])[listPane, codePane, dataPane, allPane, dropPane, gamePane, setPane, openPane, cartPane, pickPane]) pane.EndDrag();
            foreach (UITextBox box in (UITextBox[])[nameBox, codeBox, offBox, searchBox, onText, offText]) box.EndDrag();
        }

        public override bool IsInteractiveAt(UIRenderContext canvas, int x, int y) =>
            popup == Popup.None && HasDrop && canvas.HitTest(DropField, x, y) || Acts.Any(act => Enabled(act) && canvas.HitTest(ActBounds(act), x, y)) || Fields.Any(box => canvas.HitTest(box.Bounds, x, y)) ||
            Panes.Any(pane => pane.RowAt(canvas, x, y) >= 0);

        public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps)
        {
            foreach (UITextBox box in Fields)
                if (box != nameBox && box != searchBox && canvas.HitTest(box.Bounds, x, y)) box.Scroll(-steps * 3);
            foreach (UIListPane pane in Panes)
                if (canvas.HitTest(pane.Bounds, x, y)) pane.Scroll(-steps * 3);
            return true;
        }

        internal override bool HasTextFocus => popup == Popup.None && typing != null;
        public override bool CapturesHostKeyboard() => true;
        public override bool WantsAnimation() => !InGame;
        public override void OnAnimationFrame(double elapsedSeconds, double deltaSeconds) => Poll();

        public override bool OnHostKeyDown(int key, bool control)
        {
            if (key == 0x1B) // Escape leaves a field first.
            {
                if (HasTextFocus) typing = null;
                else StepBack();
                return true;
            }
            if (popup != Popup.None) return true;
            if (typing != null)
            {
                bool enter = key == 0x0D && typing != codeBox && typing != offBox;
                if (control && key == 0x53 && view is (View.Code or View.ListName) || enter && view == View.ListName) Run(Act.Save); // Ctrl+S
                else if (enter && view == View.Online) Run(Act.Search);
                else if ((key == 0x09 || enter) && view == View.Code) typing = typing == nameBox ? codeBox : typing == codeBox ? offBox : nameBox;
                else if (key != 0x09) typing.KeyDown(key, control, Input.HostKeyboard.IsDown(0x10));
                return true;
            }
            if (view != View.Lists || dropped) return true;
            Run(key switch
            {
                0x2E => Act.RemoveCode,
                0x41 when control => Act.AddCode,
                0x45 when control => Act.EditCode,
                0x58 when control => Act.Cut,
                0x43 when control => Act.Copy,
                0x56 when control => Act.Paste,
                0x55 when control => Act.MoveUp,
                0x44 when control => Act.MoveDown,
                _ => Act.None
            });
            return true;
        }

        public override bool OnHostKeyUp(int key) => true;

        public override bool OnHostCharacter(char character)
        {
            if (HasTextFocus && !char.IsControl(character)) typing!.Insert(character.ToString());
            return true;
        }

        internal override int NavigationLayer => (popup != Popup.None ? 16 : dropped ? 8 : 0) + (int)view;
        internal override bool NavigationModal => true;

        internal override (object Owner, int Part)? DefaultFocus =>
            popup == Popup.Message ? (ActTarget, (int)Act.OK) : popup != Popup.None ? (ActTarget, (int)Act.No) :
            dropped ? (game < 0 ? AllTarget : DropRowTarget, Math.Max(0, game)) :
            view == View.Opened ? (OpenTarget, Math.Max(0, openPane.Selected)) :
            view == View.Pick ? (pickPane.Count > 0 ? (PickTarget, Math.Max(0, pickPane.Selected)) : (ActTarget, (int)(Enabled(Act.NewPicked) ? Act.NewPicked : Act.Cancel))) :
            view == View.Online ? (gamePane.Count > 0 ? (GameTarget, Math.Max(0, gamePane.Selected)) : (FieldTarget, 0)) :
            view != View.Lists ? (FieldTarget, 0) :
            codePane.Count > 0 ? (CodeTarget, Math.Max(0, codePane.Selected)) :
            listPane.Count > 0 ? (ListTarget, Math.Max(0, listPane.Selected)) : (ActTarget, (int)Act.NewList);

        internal override void CollectTargets(List<UITarget> targets)
        {
            int index = 0;
            if (popup == Popup.None && !dropped && HasDrop) targets.Add(new UITarget(DropTarget, 0, DropField));
            foreach (UITextBox box in Fields) targets.Add(new UITarget(FieldTarget, index++, box.Bounds, UITargetUse.Navigation));
            foreach (UIListPane pane in Panes)
            {
                object? owner = pane == listPane ? ListTarget : pane == codePane ? CodeTarget : pane == gamePane ? GameTarget : pane == setPane ? SetTarget :
                    pane == allPane ? AllTarget : pane == dropPane ? DropRowTarget : pane == openPane ? OpenTarget : pane == cartPane ? CartTarget : pane == pickPane ? PickTarget : null;
                if (owner == null) continue;
                for (int i = 0; i < pane.Count; i++)
                {
                    UIRect row = pane.Row(i);
                    if (pane == openPane && shown[i].Code == null) continue;
                    targets.Add(new UITarget(owner, i, row, clip: pane.Bounds, column: pane.Bounds));
                    if (pane == openPane && InCart(shown[i].Code!)) targets.Add(new UITarget(OpenTarget, i, RemoveOf(row), UITargetUse.Pointer, pane.Bounds));
                    if (pane == listPane && rows[i].List != null || pane == codePane && !List!.Codes[i].Heading)
                        targets.Add(new UITarget(pane == listPane ? ListUseTarget : CodeCheckTarget, i, CheckOf(row), UITargetUse.Pointer, pane.Bounds));
                }
            }
            foreach (Act act in Acts)
                if (Enabled(act)) targets.Add(new UITarget(ActTarget, (int)act, ActBounds(act)));
        }

        internal override void OnNavigationFocus(object owner, int part)
        {
            if (ReferenceEquals(owner, ListTarget) && part < listPane.Count) SelectList(part);
            else if (ReferenceEquals(owner, CodeTarget) && part < codePane.Count) SelectCode(part);
            else if (ReferenceEquals(owner, GameTarget) && part < gamePane.Count) gamePane.Show(part);
            else if (ReferenceEquals(owner, SetTarget) && part < setPane.Count) SelectSet(part);
            else if (ReferenceEquals(owner, OpenTarget) && part < openPane.Count) ShowCode(part);
            else if (ReferenceEquals(owner, CartTarget) && part < cartPane.Count) cartPane.Select(part);
            else if (ReferenceEquals(owner, PickTarget) && part < pickPane.Count) pickPane.Select(part);
            else if (ReferenceEquals(owner, DropRowTarget) && part < dropPane.Count) dropPane.Show(part);
        }

        internal override bool OnNavigate(UITarget focus, NavigationCommand command)
        {
            bool list = ReferenceEquals(focus.Owner, ListTarget), code = ReferenceEquals(focus.Owner, CodeTarget);
            // Down from the last row, or Up into a pane, crosses its edge to the buttons.
            if (command == NavigationCommand.Down && (list && focus.Part == listPane.Count - 1 || code && focus.Part == codePane.Count - 1))
            {
                request = (ActTarget, (int)(list ? Act.NewList : Act.AddCode));
                return true;
            }
            if (command == NavigationCommand.Up && ReferenceEquals(focus.Owner, ActTarget) && (Act)focus.Part is Act.NewList or Act.RenameList or Act.AddCode or Act.EditCode or Act.RemoveCode or Act.MoveUp)
            {
                bool left = (Act)focus.Part is Act.NewList or Act.RenameList;
                UIListPane pane = left ? listPane : codePane;
                if (view == View.Lists && pane.Count != 0) request = (left ? ListTarget : CodeTarget, Math.Max(0, pane.Selected));
                return true;
            }
            if (command != NavigationCommand.Select) return false;
            if (list) UseList(focus.Part);
            else if (code) ToggleCode(focus.Part);
            else if (ReferenceEquals(focus.Owner, OpenTarget)) Tick(focus.Part);
            else return false;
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
