using System;
using System.Collections.Generic;
using System.Linq;
using PX86.Menus.ConsoleSettings;

namespace PX86.Menus
{
    // The network configurations saved on the memory cards, a page for each slot.
    internal sealed class NetworkConfigMenu : UIPage
    {
        private enum Popup { None, Delete, Unsaved, Message }
        private enum Act { AddNew, Save, Delete, Cancel, Close, Yes, Discard, Back, OK }

        private const uint Background = 0x001F140D, Panel = 0x00302520, SelectedPanel = 0x00443931, Accent = 0x00EFB06A, Divider = 0x00483B32;
        private const uint MainText = 0x00F7F2EC, SecondaryText = 0x00CEBEAE, MutedText = 0x00938176, DisabledText = 0x00746C66;
        private const int Slots = 2, MaxName = 32;
        private static readonly UIRect Editor = new(236, 78, 378, 320);
        private static readonly object ActTarget = new(), TabTarget = new(), RowTarget = new(), FieldTarget = new(), CheckTarget = new();
        private static readonly string[] Labels = ["Name", "IP Address", "Subnet Mask", "Gateway", "Primary DNS", "Secondary DNS"];
        private static readonly float[] FieldTops = [90, 164, 192, 220, 294, 322];
        private static readonly UIRect[] Checks = [new(504, 136, 98, 20), new(504, 266, 98, 20)];

        private readonly MainMenu mainMenu;
        private readonly Action close;
        private INetworkConfigurator cards = null!;
        private int slot;
        private List<NetworkConfiguration>? found;
        private string problem = string.Empty, status = string.Empty, popupText = string.Empty;
        private Popup popup;
        private Action? next; // What waits for the answer about unsaved changes.

        private readonly UIListPane list = new(new UIRect(26, 98, 200, 270), 24);
        private readonly UITextBox[] boxes = [.. FieldTops.Select((top, i) => new UITextBox(new UIRect(352, top, 250, 23), false, i == 0 ? MaxName : 15))];
        private readonly bool[] automatic = new bool[2]; // The addresses and the DNS servers.
        private readonly string[] typed = new string[6]; // Comes back when Automatic is unchecked again.
        private UITextBox? typing;
        private bool adding;

        internal NetworkConfigMenu(MainMenu mainMenu, Action close) : base("NetworkConfig", "Network Configuration")
        {
            this.mainMenu = mainMenu;
            this.close = close;
            DrawFrame = false;
            OpaqueBackground = true;
        }

        internal void Open(INetworkConfigurator cards)
        {
            this.cards = cards;
            popup = Popup.None;
            next = null;
            ShowSlot(0);
        }

        private NetworkConfiguration? Selected => !adding && found != null && list.Selected >= 0 && list.Selected < found.Count ? found[list.Selected] : null;
        private bool Editing => adding || Selected is { Readable: true };

        private void ShowSlot(int index)
        {
            slot = index;
            Reload(0);
            status = string.Empty;
        }

        private void Reload(int select)
        {
            adding = false;
            found = cards.Read(slot, out problem);
            int count = found?.Count ?? 0;
            list.Reset(count, Math.Min(select, count - 1));
            LoadEditor();
        }

        private void LoadEditor()
        {
            NetworkConfiguration shown = Selected ?? new();
            string[] values = ValuesOf(shown);
            for (int i = 0; i < boxes.Length; i++)
            {
                boxes[i].SetText(values[i]);
                typed[i] = values[i];
            }
            automatic[0] = shown.Automatic;
            automatic[1] = shown.DnsAutomatic;
            typing = null;
        }

        private static string[] ValuesOf(NetworkConfiguration shown) => [shown.Name, shown.Address, shown.SubnetMask, shown.Gateway, shown.Dns1, shown.Dns2];

        private bool Changed
        {
            get
            {
                if (!Editing) return false;
                NetworkConfiguration saved = Selected ?? new();
                return automatic[0] != saved.Automatic || automatic[1] != saved.DnsAutomatic || !ValuesOf(saved).SequenceEqual(boxes.Select(box => box.Text));
            }
        }

        private bool FieldEnabled(int field) => field == 0 || !automatic[field < 4 ? 0 : 1];

        private void SetAutomatic(int group, bool on)
        {
            automatic[group] = on;
            for (int i = group == 0 ? 1 : 4; i < (group == 0 ? 4 : 6); i++)
            {
                if (on) typed[i] = boxes[i].Text;
                boxes[i].SetText(on ? string.Empty : i == 2 && typed[i].Length == 0 ? "255.255.255.0" : typed[i]);
            }
            typing = null;
            status = string.Empty;
            // DNS servers are only handed out along with an address.
            if (group == 0 && !on && automatic[1]) SetAutomatic(1, false);
        }

        private void SelectRow(int row)
        {
            if (row == list.Selected) return;
            adding = false;
            list.SetCount(found!.Count);
            list.Select(row);
            LoadEditor();
            status = string.Empty;
        }

        private void Guard(Action then)
        {
            if (!Changed)
            {
                then();
                return;
            }
            next = then;
            Ask(Popup.Unsaved, adding ? "The new network configuration has not been saved." : $"The changes to '{Selected!.Name}' have not been saved.");
        }

        private void Ask(Popup kind, string text)
        {
            popup = kind;
            popupText = text;
            EndDrags();
        }

        private void AddNew()
        {
            adding = true;
            list.SetCount(found!.Count + 1);
            list.Select(found.Count);
            LoadEditor();
            status = string.Empty;
            typing = boxes[0];
        }

        private bool Save()
        {
            for (int i = 0; i < boxes.Length; i++)
                if (ProblemOf(i) is { } wrong)
                {
                    typing = boxes[i];
                    Ask(Popup.Message, wrong);
                    return false;
                }
            string[] values = [.. boxes.Select((box, i) => i == 0 ? box.Text.Trim() : AddressOf(box.Text))];
            NetworkConfiguration changed = (Selected ?? new()) with
            {
                Name = values[0], Automatic = automatic[0], DnsAutomatic = automatic[1],
                Address = values[1], SubnetMask = values[2], Gateway = values[3], Dns1 = values[4], Dns2 = values[5]
            };
            string failed = cards.Save(slot, changed);
            if (failed.Length != 0)
            {
                Ask(Popup.Message, failed);
                return false;
            }
            Reload(list.Selected);
            status = $"'{values[0]}' is saved.";
            return true;
        }

        private string? ProblemOf(int field)
        {
            if (!FieldEnabled(field)) return null;
            string text = boxes[field].Text.Trim();
            if (field == 0)
            {
                if (text.Length == 0) return "Enter a name for the network configuration.";
                // One a game gave stays as it is.
                if (text == Selected?.Name) return null;
                if (!text.All(letter => letter is >= ' ' and <= '~' and not (',' or '"' or '\\'))) return "The name can only have English letters, numbers and signs, without commas, quotation marks and backslashes.";
                return found!.Exists(other => other != Selected && other.Name.Equals(text, StringComparison.OrdinalIgnoreCase)) ? $"There is already a network configuration named '{text}'." : null;
            }
            if (text.Length == 0) return field == 5 ? null : $"Enter the {Labels[field]}, or check Automatic.";
            if (!NetworkSettings.IsIPv4(text) || AddressOf(text) == "0.0.0.0") return $"The {Labels[field]} is not valid. It has four numbers from 0 to 255, like {(field == 2 ? "255.255.255.0" : "192.168.0.10")}.";
            if (field != 2) return null;
            uint mask = AddressOf(text).Split('.').Aggregate(0u, (all, part) => all << 8 | uint.Parse(part));
            return (~mask & ~mask + 1) == 0 ? null : "The Subnet Mask is not valid. Most networks use 255.255.255.0.";
        }

        private static string AddressOf(string text) => text.Trim() is { Length: > 0 } address ? string.Join('.', address.Split('.').Select(int.Parse)) : string.Empty;

        private void Run(Act act)
        {
            if (!Enabled(act)) return;
            switch (act)
            {
                case Act.AddNew: Guard(AddNew); break;
                case Act.Save: Save(); break;
                case Act.Cancel: Reload(0); status = string.Empty; break;
                case Act.Delete: Ask(Popup.Delete, $"Are you sure you wish to delete '{Selected!.Name}' from the memory card?"); break;
                case Act.Close: Guard(close); break;
                case Act.Yes:
                    Popup asked = popup;
                    popup = Popup.None;
                    if (asked == Popup.Unsaved)
                    {
                        if (Save()) Proceed();
                        break;
                    }
                    string failed = cards.Delete(slot, Selected!), name = Selected!.Name;
                    Reload(list.Selected);
                    status = failed.Length == 0 ? $"'{name}' is deleted." : string.Empty;
                    if (failed.Length != 0) Ask(Popup.Message, failed);
                    break;
                case Act.Discard:
                    popup = Popup.None;
                    LoadEditor();
                    Proceed();
                    break;
                case Act.Back or Act.OK: popup = Popup.None; break;
            }
        }

        private void Proceed()
        {
            Action? then = next;
            next = null;
            then?.Invoke();
        }

        private Act[] Acts => popup switch
        {
            Popup.Message => [Act.OK],
            Popup.Delete => [Act.Yes, Act.Back],
            Popup.Unsaved => [Act.Yes, Act.Discard, Act.Back],
            _ => PageActs
        };
        private Act[] PageActs => found == null ? [Act.Close] : adding ? [Act.AddNew, Act.Save, Act.Cancel, Act.Close] :
            Selected == null ? [Act.AddNew, Act.Close] : Selected.Readable ? [Act.AddNew, Act.Save, Act.Delete, Act.Close] : [Act.AddNew, Act.Delete, Act.Close];

        private bool Enabled(Act act) => act switch
        {
            Act.AddNew => !adding,
            Act.Save => adding || Changed,
            _ => true
        };

        private UIRect ActBounds(Act act) => act switch
        {
            Act.AddNew => new(26, 375, 200, 23),
            Act.Save => new(392, 366, 101, 23),
            Act.Delete when Selected is { Readable: false } => new(365, 238, 120, 26),
            Act.Delete or Act.Cancel => new(501, 366, 101, 23),
            Act.Close => new(520, 412, 94, 23),
            Act.Yes => popup == Popup.Unsaved ? new(152, 272, 100, 32) : new(208, 272, 100, 32),
            Act.Discard => new(270, 272, 100, 32),
            Act.Back => popup == Popup.Unsaved ? new(388, 272, 100, 32) : new(332, 272, 100, 32),
            _ => new(270, 272, 100, 32)
        };

        private string Caption(Act act) => act switch
        {
            Act.AddNew => "Add New",
            Act.Yes => popup == Popup.Unsaved ? "Save" : "Delete",
            Act.Back => "Cancel",
            _ => act.ToString()
        };

        private static UIRect Tab(int index) => new(26 + index * 154, 44, 150, 25);

        public override void Draw(UIRenderContext canvas)
        {
            mainMenu.Draw(canvas);
            foreach (UIControl control in mainMenu.Controls)
                if (control.Visible) control.Draw(canvas, false);
            canvas.BlurBackdrop(new UIRect(0, 0, 640, 448));
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 108);
            canvas.Tint(new UIRect(14, 6, 612, 436), Background, 213);
            canvas.DrawText("NETWORK CONFIGURATION", new UIRect(26, 9, 400, 23), 16, true, MainText, true);
            canvas.DrawLine(24, 37, 616, 37, Divider);
            for (int i = 0; i < Slots; i++)
            {
                UIRect tab = Tab(i);
                canvas.Tint(tab, i == slot ? SelectedPanel : Panel, i == slot ? (byte)190 : (byte)90);
                canvas.DrawText($"Memory Card Slot {i + 1}", tab, 12, i == slot, i == slot ? MainText : SecondaryText);
            }
            canvas.DrawLine(24, 69, 616, 69, Divider);

            if (found == null)
                canvas.DrawText(problem.Length != 0 ? problem : $"No memory card in slot {slot + 1}", new UIRect(40, 215, 560, 44), 15, false, SecondaryText);
            else
            {
                DrawList(canvas);
                canvas.Tint(Editor, Panel, 115);
                if (Editing) DrawEditor(canvas);
                else canvas.DrawText(Selected == null ? "There are no network configurations on this memory card." : "This was created with a different bios.",
                    new UIRect(Editor.X + 10, 200, Editor.Width - 20, 26), Selected == null ? 13 : 15, false, Selected == null ? SecondaryText : MainText);
            }

            canvas.DrawLine(24, 406, 616, 406, Divider);
            canvas.DrawText(status, new UIRect(26, 413, 480, 21), 11, false, Accent, true);
            foreach (Act act in PageActs) DrawAct(canvas, act);

            if (popup == Popup.None) return;
            canvas.Tint(new UIRect(0, 0, 640, 448), 0x00000000, 140);
            canvas.Fill(new UIRect(130, 141, 380, 182), SelectedPanel, 6);
            canvas.DrawText(popup == Popup.Delete ? "DELETE" : popup == Popup.Unsaved ? "SAVE CHANGES?" : "NETWORK CONFIGURATION", new UIRect(150, 152, 340, 28), 16, true, MainText);
            canvas.DrawLine(150, 184, 490, 184, Divider);
            canvas.DrawParagraph(popupText, new UIRect(152, 194, 336, 70), 14, MainText);
            foreach (Act act in Acts) DrawAct(canvas, act);
        }

        private void DrawAct(UIRenderContext canvas, Act act)
        {
            canvas.Fill(ActBounds(act), 0x00342A22u, 8);
            canvas.DrawText(Caption(act), ActBounds(act), 12, false, Enabled(act) ? MainText : DisabledText);
        }

        private void DrawList(UIRenderContext canvas)
        {
            canvas.DrawText("Configurations", new UIRect(28, 76, 196, 20), 12, true, SecondaryText, true);
            list.Draw(canvas);
            int clip = canvas.PushClip(list.Bounds);
            for (int i = list.Top; i < list.End; i++)
            {
                UIRect row = list.Row(i);
                bool made = i < found!.Count;
                canvas.DrawText(made ? found[i].Name : "New Configuration", new UIRect(row.X + 6, row.Y, row.Width - 10, row.Height), 12, false, !made ? Accent : found[i].Readable ? MainText : MutedText, true);
            }
            canvas.PopClip(clip);
        }

        private void DrawEditor(UIRenderContext canvas)
        {
            for (int group = 0; group < 2; group++)
            {
                UIRect check = Checks[group];
                canvas.DrawLine(248, check.Y - 7, 602, check.Y - 7, Divider);
                canvas.DrawText(group == 0 ? "Address" : "DNS Servers", new UIRect(248, check.Y, 200, 20), 12, true, SecondaryText, true);
                UIRect box = new(check.X + 4, check.Y + 4, 12, 12);
                canvas.Fill(box, 0x00806C5Au, 3);
                canvas.Fill(new UIRect(box.X + 1, box.Y + 1, 10, 10), automatic[group] ? Accent : 0x00251C16u, 2);
                if (automatic[group]) canvas.DrawText("✓", box, 10, true, 0x00251C16);
                canvas.DrawText("Automatic", new UIRect(check.X + 22, check.Y, 74, 20), 12, false, MainText, true);
            }
            for (int i = 0; i < boxes.Length; i++)
            {
                bool enabled = FieldEnabled(i);
                canvas.DrawText(Labels[i], new UIRect(248, FieldTops[i], 102, 23), 12, false, enabled ? MainText : DisabledText, true);
                if (enabled) boxes[i].Draw(canvas, typing == boxes[i]);
                else canvas.Tint(boxes[i].Bounds, Panel, 60);
            }
        }

        private bool PageActive => popup == Popup.None;
        private IEnumerable<UITextBox> Fields => PageActive && Editing ? boxes.Where((_, i) => FieldEnabled(i)) : [];

        public override bool OnPointerDown(UIRenderContext canvas, int x, int y)
        {
            foreach (Act act in Acts)
                if (canvas.HitTest(ActBounds(act), x, y))
                {
                    Run(act);
                    return true;
                }
            if (!PageActive) return true;
            for (int i = 0; i < Slots; i++)
                if (canvas.HitTest(Tab(i), x, y))
                {
                    int chosen = i;
                    if (i != slot) Guard(() => ShowSlot(chosen));
                    return true;
                }
            typing = Fields.FirstOrDefault(box => canvas.HitTest(box.Bounds, x, y));
            if (typing != null)
            {
                typing.PointerDown(canvas, x, y, Input.HostKeyboard.IsDown(0x10));
                return true;
            }
            for (int i = 0; Editing && i < Checks.Length; i++)
                if (canvas.HitTest(Checks[i], x, y))
                {
                    SetAutomatic(i, !automatic[i]);
                    return true;
                }
            if (found == null || list.PressBar(canvas, x, y)) return true;
            int row = list.RowAt(canvas, x, y);
            if (row >= 0 && row != list.Selected) Guard(() => SelectRow(row));
            return true;
        }

        public override bool OnPointerMove(UIRenderContext canvas, int x, int y) => typing?.PointerMove(canvas, x, y) == true | list.Drag(canvas, y);

        public override bool OnPointerUp(UIRenderContext canvas, int x, int y)
        {
            EndDrags();
            return true;
        }

        public override void OnPointerCancel() => EndDrags();

        private void EndDrags()
        {
            list.EndDrag();
            foreach (UITextBox box in boxes) box.EndDrag();
        }

        public override bool IsInteractiveAt(UIRenderContext canvas, int x, int y) =>
            Acts.Any(act => Enabled(act) && canvas.HitTest(ActBounds(act), x, y)) || Fields.Any(box => canvas.HitTest(box.Bounds, x, y)) ||
            PageActive && (Enumerable.Range(0, Slots).Any(i => canvas.HitTest(Tab(i), x, y)) || Editing && Checks.Any(check => canvas.HitTest(check, x, y)) ||
                found != null && list.RowAt(canvas, x, y) >= 0);

        public override bool OnMouseWheel(UIRenderContext canvas, int x, int y, int steps)
        {
            if (PageActive && found != null && canvas.HitTest(list.Bounds, x, y)) list.Scroll(-steps * 3);
            return true;
        }

        internal override bool HasTextFocus => PageActive && typing != null;
        public override bool CapturesHostKeyboard() => true;
        public override bool WantsAnimation() => true;

        public override bool OnHostKeyDown(int key, bool control)
        {
            if (key == 0x1B) // Escape leaves a field first.
            {
                if (HasTextFocus) typing = null;
                else if (popup != Popup.None) popup = Popup.None;
                else Run(Act.Close);
                return true;
            }
            if (!PageActive) return true;
            if (control && key == 0x53) // Ctrl+S
            {
                if (Editing) Run(Act.Save);
                return true;
            }
            if (typing == null) return true;
            if (key is 0x09 or 0x0D)
            {
                UITextBox[] fields = [.. Fields];
                int step = key == 0x09 && Input.HostKeyboard.IsDown(0x10) ? fields.Length - 1 : 1;
                typing = fields[(Array.IndexOf(fields, typing) + step) % fields.Length];
            }
            else typing.KeyDown(key, control, Input.HostKeyboard.IsDown(0x10));
            return true;
        }

        public override bool OnHostKeyUp(int key) => true;

        public override bool OnHostCharacter(char character)
        {
            if (HasTextFocus && !char.IsControl(character) && (typing == boxes[0] || character is >= '0' and <= '9' or '.')) typing!.Insert(character.ToString());
            return true;
        }

        internal override int NavigationLayer => (int)popup;
        internal override bool NavigationModal => true;

        internal override (object Owner, int Part)? DefaultFocus => popup == Popup.Message ? (ActTarget, (int)Act.OK) : popup != Popup.None ? (ActTarget, (int)Act.Back) :
            found == null ? (TabTarget, slot) : list.Count > 0 ? (RowTarget, Math.Max(0, list.Selected)) : (ActTarget, (int)Act.AddNew);

        internal override void CollectTargets(List<UITarget> targets)
        {
            if (PageActive)
            {
                for (int i = 0; i < Slots; i++) targets.Add(new UITarget(TabTarget, i, Tab(i)));
                if (found != null)
                    for (int i = 0; i < list.Count; i++) targets.Add(new UITarget(RowTarget, i, list.Row(i), clip: list.Bounds));
                if (Editing)
                {
                    for (int i = 0; i < boxes.Length; i++)
                        if (FieldEnabled(i)) targets.Add(new UITarget(FieldTarget, i, boxes[i].Bounds, UITargetUse.Navigation));
                    for (int i = 0; i < Checks.Length; i++) targets.Add(new UITarget(CheckTarget, i, Checks[i]));
                }
            }
            foreach (Act act in Acts)
                if (Enabled(act)) targets.Add(new UITarget(ActTarget, (int)act, ActBounds(act)));
        }

        internal override void OnNavigationFocus(object owner, int part)
        {
            if (!ReferenceEquals(owner, RowTarget) || part >= list.Count) return;
            // With unsaved changes a row is only chosen by selecting it.
            if (adding || Changed) list.Show(part);
            else SelectRow(part);
        }

        internal override void OnNavigateBack(object? owner) => OnHostKeyDown(0x1B, false);

        // A controller cannot type: Up, Down and Select leave the field.
        internal override void OnNavigateText(NavigationCommand command)
        {
            if (command is NavigationCommand.Left or NavigationCommand.Right) typing!.KeyDown(command == NavigationCommand.Left ? 0x25 : 0x27, false, false);
            else typing = null;
        }
    }
}
