using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // Everything clickable outside the data rows, one text field being edited at a time, and the
    // menu that a right click or a list button opens. Laid out by Layout, drawn by Paint.
    internal sealed partial class DebuggerWindow
    {
        private enum Look { Text, Button, Glyph, MainTab, SubTab, Mode, List, Field }
        private sealed record Control(Look Look, RECT At, string Text, bool On, Action? Act, string Tip = "", Box Box = Box.None);

        // The text fields that stay in a panel; what was typed stays in `boxes`.
        private enum Box { None, PointAddress, PointLength, PointCondition, PointHits, FindValue, FindTo }
        private readonly string[] boxes = ["", "", "4", "", "", "", ""];

        private enum Edit { None, Goto, Register, Assemble, Raw, Result, Box }
        private Edit edit;
        private Box editBox;
        private string editText = "", editOriginal = "";
        private int editCaret, editAnchor, editScroll, editX, editY, editW, editH, editLimit;
        private bool editHex, editOvertype, editMouseSelecting;

        private readonly List<Control> controls = new();
        private int flowX, flowY, panelBottom;
        private List<(string Text, Action Act, bool On)> menu = new();
        private int menuX, menuY, menuWidth;
        private const int MenuRow = 27, FlowRow = 36;

        private static bool Inside(RECT at, int x, int y) => x >= at.left && x < at.right && y >= at.top && y < at.bottom;
        private static RECT Rect(int x, int y, int width, int height) => new() { left = x, top = y, right = x + width, bottom = y + height };

        private int TextWidth(string text, IntPtr font)
        {
            SelectObject(measure, font);
            return GetTextExtentPoint32(measure, text, text.Length, out SIZE size) ? size.cx : text.Length * monoWidth;
        }

        private void Layout()
        {
            controls.Clear();
            bool paused = GameConsole.ActiveConsole?.DebuggerWindow?.Paused == true;
            (string Glyph, string Tip, Action Act, bool On)[] tools =
            [
                (paused ? "\uE768" : "\uE769", paused ? "Resume (F5)" : "Pause (F5)", PauseOrResume, false),
                ("\uE74B", "Step into (F11)", () => StepProcessor(V1.StepKind.Into), false),
                ("\uE7A6", "Step over (F10)", () => StepProcessor(V1.StepKind.Over), false),
                ("\uE74A", "Step out (Shift+F11)", () => StepProcessor(V1.StepKind.Out), false),
                ("\uE893", "Next frame (F6)", AdvanceFrame, false),
                ("\uE72C", "Restart emulator", RestartConsole, false),
                ("\uE74E", "Save states", () => GameConsole.ActiveConsole?.SidePanel.ShowStatePanel(), false),
                ("\uE896", "Dump memory", DumpMemory, false),
                ("\uE722", "Capture screenshot", () => GameConsole.ActiveConsole?.SidePanel.CaptureScreenshot(), false),
                ("\uE713", "Debugger settings", () => { settingsVisible = !settingsVisible; Refresh(true); }, settingsVisible)
            ];
            for (int i = 0; i < tools.Length; i++)
                controls.Add(new(Look.Glyph, Rect(12 + i * 44 + (i >= 5 ? 14 : 0), 8, 38, 36), tools[i].Glyph, tools[i].On, tools[i].Act, tools[i].Tip));
            panelBottom = SubTabTop;
            if (settingsVisible)
            {
                LayoutSettings();
                return;
            }
            (string Name, int Group)[] tabs = [("Memory", 0), ("Processors", 2), ("Breakpoints", 1), ("Search", 3)];
            int available = Math.Max(1, paintedWidth - 24);
            for (int i = 0; i < tabs.Length; i++)
            {
                int left = 12 + available * i / tabs.Length, right = 12 + available * (i + 1) / tabs.Length, next = tabs[i].Group;
                controls.Add(new(Look.MainTab, Rect(left, 54, right - left, 36), tabs[i].Name, group == next, () => SetGroup(next)));
            }
            string[] names = ActiveSubTabs();
            LayoutSubTabs(names);
            for (int i = 0; i < names.Length; i++)
            {
                int index = i;
                controls.Add(new(Look.SubTab, subTabRects[i], SubTabLabel(names[i]), group == 0 ? memoryTabRegions[i] == memoryRegion : processor == i, () => SelectSubTab(index)));
            }
            if (group == 0)
            {
                string[] modes = ["Assembly", "Aligned 8", "Aligned 16", "Aligned 32", "Aligned 64"];
                int width = available / modes.Length;
                for (int i = 0; i < modes.Length; i++)
                {
                    int mode = i;
                    controls.Add(new(Look.Mode, Rect(12 + i * width, ModeTop, width - 4, 31), (viewMode == i ? "●  " : "○  ") + modes[i], viewMode == i, () => SetMode(mode)));
                }
            }
            flowX = 12;
            flowY = SubTabTop + 4;
            if (group == 1) LayoutPoints();
            else if (group == 3) LayoutSearch();
            if (group is 1 or 3) panelBottom = flowY + FlowRow;
        }

        private void LayoutSettings()
        {
            flowX = 12; flowY = 64;
            AddText("Debugger settings", true);
            NextLine();
            AddText("Refresh: " + refreshInterval + " ms");
            AddButton("−", () => SetRefresh(-50));
            AddButton("+", () => SetRefresh(50));
            string[] help =
            [
                "The window reads the console only while it is open.", "",
                "F5  Pause or resume        F6  Next frame        F10  Step over        F11  Step into        Shift+F11  Step out",
                "F9  Breakpoint at the selected instruction        F4  Run to the selected instruction        G  Go to an address",
                "", "Memory: click a byte and type over it. Tab changes between bytes and text. Shift or a drag selects a range.",
                "Ctrl+C copies, Ctrl+V pastes, Ctrl+Z takes the last edit back, Delete writes zeros, Esc leaves a value as it was.",
                "Assembly: double-click an instruction to assemble another one in its place. Click beside it for a breakpoint.",
                "Right-click bytes, instructions, breakpoints and results for more."
            ];
            NextLine();
            foreach (string line in help)
            {
                // Whole sentences or key groups, on as many lines as the window needs.
                string rest = line;
                while (rest.Length != 0 && TextWidth(rest, uiFont) > paintedWidth - 44)
                {
                    int cut = rest.Length;
                    while (cut > 0 && TextWidth(rest[..cut], uiFont) > paintedWidth - 44) cut = rest.LastIndexOf(' ', cut - 1);
                    if (cut <= 0) break;
                    controls.Add(new(Look.Text, Rect(12, flowY, paintedWidth - 24, 26), rest[..cut].TrimEnd(), false, null));
                    flowY += 26;
                    rest = rest[cut..].TrimStart();
                }
                controls.Add(new(Look.Text, Rect(12, flowY, paintedWidth - 24, 26), rest, false, null));
                flowY += line.Length == 0 ? 12 : 26;
            }
        }

        private void SetRefresh(int change)
        {
            refreshInterval = Math.Clamp(refreshInterval + change, 100, 5000);
            Settings.SetValue("debugger_refresh_ms", (uint)refreshInterval);
            Refresh(true);
        }

        // Left to right, on the next line where the window ends.
        private int Flow(int width)
        {
            if (flowX > 12 && flowX + width > paintedWidth - 12) NextLine();
            int x = flowX;
            flowX += width + 6;
            return x;
        }
        private void NextLine() { flowX = 12; flowY += FlowRow; }

        private void AddText(string text, bool strong = false)
        {
            int width = TextWidth(text, uiFont) + 8;
            controls.Add(new(Look.Text, Rect(Flow(width), flowY, width, 30), text, strong, null));
        }
        private void AddButton(string text, Action? act, bool on = false)
        {
            int width = Math.Max(34, TextWidth(text, uiFont) + 22);
            controls.Add(new(Look.Button, Rect(Flow(width), flowY, width, 30), text, on, act));
        }
        // A button that opens a list under it.
        private void AddList(string text, Func<List<(string, Action, bool)>>? items)
        {
            int width = TextWidth(text, uiFont) + 42, x = Flow(width), y = flowY;
            controls.Add(new(Look.List, Rect(x, y, width, 30), text, false, items == null ? null : () => OpenMenu(items(), x, y + 31)));
        }
        private void AddField(string caption, Box box, int width)
        {
            int before = caption.Length == 0 ? 0 : TextWidth(caption, uiFont) + 8, x = Flow(before + width);
            if (before != 0) controls.Add(new(Look.Text, Rect(x, flowY, before, 30), caption, false, null));
            RECT at = Rect(x + before, flowY, width, 30);
            controls.Add(new(Look.Field, at, boxes[(int)box], false, null, Box: box));
            if (edit == Edit.Box && editBox == box) (editX, editY, editW, editH) = (at.left, at.top, width, 30);
        }

        private Control? ControlAt(int x, int y)
        {
            foreach (var control in controls) if (control.Look != Look.Text && Inside(control.At, x, y)) return control;
            return null;
        }

        private void PaintControls(IntPtr dc)
        {
            foreach (var control in controls)
            {
                RECT at = control.At;
                int w = at.right - at.left, h = at.bottom - at.top;
                bool hovered = menu.Count == 0 && control.Act != null && Inside(at, hoverX, hoverY), lit = control.On || hovered;
                switch (control.Look)
                {
                    case Look.Text:
                        DrawTextLine(dc, control.Text, at.left, at.top, w, h, control.On ? ColorAccent : ColorMuted, uiFont);
                        break;
                    case Look.Glyph:
                        Fill(dc, at.left, at.top, w, h, lit ? selected : surface);
                        DrawTextLine(dc, control.Text, at.left + 1, at.top + 1, w - 2, h - 2, lit ? ColorText : ColorAccent, glyphFont, DT_CENTER);
                        break;
                    case Look.MainTab:
                        Fill(dc, at.left, at.top + (control.On ? 0 : 3), w - 1, control.On ? 36 : 32, lit ? selected : surface);
                        DrawTextLine(dc, control.Text, at.left + 4, at.top, w - 9, 33, lit ? ColorAccent : ColorText, uiFont, DT_CENTER);
                        if (control.On) Fill(dc, at.left, at.top + 33, w - 1, 3, accent);
                        else Fill(dc, at.right - 2, at.top + 7, 1, 19, divider);
                        break;
                    case Look.SubTab:
                        Fill(dc, at.left, at.top + (control.On ? 0 : 2), w - 1, control.On ? h : h - 2, lit ? selected : surface);
                        DrawTextLine(dc, control.Text, at.left + 2, at.top, Math.Max(1, w - 5), h - 2, lit ? ColorAccent : ColorText, subTabFont, DT_CENTER);
                        if (control.On) Fill(dc, at.left, at.bottom - 3, w - 1, 3, accent);
                        else Fill(dc, at.right - 2, at.top + 6, 1, h - 12, divider);
                        break;
                    case Look.Mode:
                        if (hovered) Fill(dc, at.left, at.top, w, h, selected);
                        DrawTextLine(dc, control.Text, at.left, at.top, w, h - 1, lit ? ColorAccent : ColorText, uiFont, DT_CENTER);
                        break;
                    case Look.Button or Look.List:
                        Fill(dc, at.left, at.top, w, h, lit ? selected : surface);
                        uint ink = control.Act == null ? ColorMuted : lit ? ColorAccent : ColorText;
                        if (control.Look == Look.List)
                        {
                            DrawTextLine(dc, control.Text, at.left + 9, at.top, w - 30, h - 1, ink, uiFont);
                            DrawTextLine(dc, "\uE70D", at.right - 25, at.top, 18, h, ink, smallGlyphFont, DT_CENTER);
                        }
                        else DrawTextLine(dc, control.Text, at.left + 4, at.top, w - 8, h - 1, ink, uiFont, DT_CENTER);
                        break;
                    case Look.Field:
                        if (edit == Edit.Box && editBox == control.Box) break; // PaintEdit draws it
                        Fill(dc, at.left, at.top, w, h, surface);
                        Fill(dc, at.left, at.bottom - 1, w, 1, divider);
                        DrawTextLine(dc, control.Text, at.left + 4, at.top, w - 8, h, ColorText, monoFont);
                        break;
                }
            }
        }

        private void PaintTip(IntPtr dc)
        {
            if (menu.Count != 0 || ControlAt(hoverX, hoverY) is not { Tip.Length: > 0 } control) return;
            int width = TextWidth(control.Tip, uiFont) + 18;
            int x = Math.Clamp(control.At.left, 8, Math.Max(8, paintedWidth - width - 8));
            Fill(dc, x, 48, width, 29, selected);
            Fill(dc, x, 76, width, 2, accent);
            DrawTextLine(dc, control.Tip, x + 9, 49, width - 10, 26, ColorText, uiFont);
        }

        private void OpenMenu(List<(string Text, Action Act, bool On)> items, int x, int y)
        {
            menu = items;
            menuWidth = 0;
            foreach (var item in items) menuWidth = Math.Max(menuWidth, TextWidth(item.Text, uiFont) + 28);
            menuX = Math.Clamp(x, 2, Math.Max(2, paintedWidth - menuWidth - 2));
            menuY = Math.Clamp(y, 2, Math.Max(2, paintedHeight - items.Count * MenuRow - 4));
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private int MenuAt(int x, int y) => x >= menuX && x < menuX + menuWidth && y >= menuY + 1 && (y - menuY - 1) / MenuRow < menu.Count
            ? (y - menuY - 1) / MenuRow : -1;

        private void PaintMenu(IntPtr dc)
        {
            if (menu.Count == 0) return;
            Fill(dc, menuX - 1, menuY - 1, menuWidth + 2, menu.Count * MenuRow + 4, accent);
            Fill(dc, menuX, menuY, menuWidth, menu.Count * MenuRow + 2, surface);
            for (int i = 0; i < menu.Count; i++)
            {
                int y = menuY + 1 + i * MenuRow;
                if (MenuAt(hoverX, hoverY) == i) Fill(dc, menuX, y, menuWidth, MenuRow, selected);
                DrawTextLine(dc, menu[i].Text, menuX + 12, y, menuWidth - 14, MenuRow - 1, menu[i].On ? ColorAccent : ColorText, uiFont);
            }
        }

        // What the pointer is over, to draw again only when that changes.
        private object? HoverPlace(int x, int y) => menu.Count != 0 ? MenuAt(x, y) : ControlAt(x, y)?.At;

        // Text fields. Caret and selection count characters.
        private void BeginEdit(Edit kind, string text, int x, int y, int width, int height, bool hex, int limit, int caret = -1)
        {
            edit = kind;
            editText = editOriginal = text;
            (editX, editY, editW, editH) = (x, y, Math.Max(24, Math.Min(width, paintedWidth - x - 4)), height);
            editHex = hex; editLimit = limit;
            editOvertype = false; editScroll = 0;
            editCaret = caret < 0 ? text.Length : Math.Clamp(caret, 0, text.Length);
            editAnchor = caret < 0 ? 0 : editCaret;
            status = "";
            ShowCaret();
        }

        private void FocusBox(Box box, int clickX = -1)
        {
            LeaveEdit();
            Control? field = controls.Find(c => c.Box == box && box != Box.None);
            if (field == null) return;
            RECT at = field.At;
            editBox = box;
            string text = boxes[(int)box];
            BeginEdit(Edit.Box, text, at.left, at.top, at.right - at.left, at.bottom - at.top, false, 256);
            if (clickX >= 0) { editScroll = 0; ClickEditCaret(clickX); }
        }

        private void ShowCaret()
        {
            int shown = Math.Max(1, (editW - 9) / monoWidth);
            editScroll = Math.Clamp(editScroll, Math.Max(0, editCaret - shown), editCaret);
            if (edit == Edit.Box) boxes[(int)editBox] = editText;
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private void PaintEdit(IntPtr dc)
        {
            if (edit == Edit.None) return;
            if (edit == Edit.Goto)
            {
                (editX, editY) = (Math.Max(15, (paintedWidth - 365) / 2), 195);
                Fill(dc, editX - 9, editY - 40, 382, 82, accent);
                Fill(dc, editX - 8, editY - 39, 380, 80, surface);
                DrawTextLine(dc, "Go to address", editX, editY - 35, 345, 30, ColorAccent, uiFont);
                DrawTextLine(dc, "Enter goes there", editX + 186, editY, 170, 30, ColorMuted, uiFont);
            }
            Fill(dc, editX, editY, editW, editH, background);
            Fill(dc, editX, editY + editH - 1, editW, 1, accent);
            int shown = Math.Max(1, (editW - 9) / monoWidth), textX = editX + 4;
            int from = Math.Clamp(Math.Min(editAnchor, editCaret) - editScroll, 0, shown), to = Math.Clamp(Math.Max(editAnchor, editCaret) - editScroll, 0, shown);
            Fill(dc, textX + from * monoWidth, editY + 2, (to - from) * monoWidth, editH - 4, selected);
            DrawTextLine(dc, editText.Substring(editScroll, Math.Min(shown, editText.Length - editScroll)), textX, editY, editW - 5, editH, ColorText, monoFont);
            int caret = textX + (editCaret - editScroll) * monoWidth;
            if (editOvertype && editCaret < editText.Length) Fill(dc, caret, editY + editH - 4, monoWidth, 2, accent);
            else Fill(dc, caret, editY + 3, 2, editH - 6, accent);
        }

        private void MoveEditCaret(int next, bool extend)
        {
            editCaret = Math.Clamp(next, 0, editText.Length);
            if (!extend) editAnchor = editCaret;
            ShowCaret();
        }

        private int EditCharAt(int x) => editScroll + (x - editX - 4 + monoWidth / 2) / monoWidth;
        private void ClickEditCaret(int x)
        {
            MoveEditCaret(EditCharAt(x), (GetKeyState(0x10) & 0x8000) != 0);
            editMouseSelecting = true;
            SetCapture(hwnd);
        }

        private void EraseEditSelection()
        {
            int from = Math.Min(editAnchor, editCaret), to = Math.Max(editAnchor, editCaret);
            editText = editText.Remove(from, to - from);
            editCaret = editAnchor = from;
        }

        private void EditErase(bool back)
        {
            if (editAnchor != editCaret) EraseEditSelection();
            else if (back && editCaret > 0) { editText = editText.Remove(--editCaret, 1); editAnchor = editCaret; }
            else if (!back && editCaret < editText.Length) editText = editText.Remove(editCaret, 1);
            ShowCaret();
        }

        private void EditInsert(string value)
        {
            value = value.ReplaceLineEndings(" ");
            if (editHex)
            {
                value = value.Trim();
                if (value.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) value = value[2..];
                foreach (char c in value) if (!Uri.IsHexDigit(c)) return;
                value = value.ToUpperInvariant();
            }
            int replaced = Math.Abs(editCaret - editAnchor);
            if (replaced == 0 && editOvertype) replaced = Math.Min(value.Length, editText.Length - editCaret);
            if (value.Length == 0 || editText.Length - replaced + value.Length > editLimit) return;
            if (editCaret != editAnchor) EraseEditSelection();
            else editText = editText.Remove(editCaret, replaced);
            editText = editText.Insert(editCaret, value);
            editCaret = editAnchor = editCaret + value.Length;
            ShowCaret();
        }

        private bool EditHit(int x, int y) => edit != Edit.None && x >= editX && x < editX + editW && y >= editY && y < editY + editH;

        private void CancelEdit()
        {
            edit = Edit.None;
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        // Clicking elsewhere keeps what was typed, as Enter does. Esc is what drops it.
        private void LeaveEdit()
        {
            if (edit is Edit.None or Edit.Goto or Edit.Box || editText == editOriginal) { CancelEdit(); return; }
            ApplyEdit();
            edit = Edit.None;
        }

        // Enter. An edit that failed stays open with the reason below.
        private void ApplyEdit()
        {
            switch (edit)
            {
                case Edit.Box: if (editBox is Box.FindValue or Box.FindTo) Scan(); else SavePoint(); return;
                case Edit.Goto: if (Attempt(() => GoToAddress(ParseAddress(editText)))) CancelEdit(); return;
                case Edit.Register: if (editText != editOriginal && !Attempt(WriteRegister)) return; break;
                case Edit.Assemble: if (editText != editOriginal && !Attempt(WriteInstruction)) return; break;
                case Edit.Raw: if (editText != editOriginal && !Attempt(WriteRaw)) return; break;
                case Edit.Result: if (editText != editOriginal && !Attempt(WriteResult)) return; break;
            }
            edit = Edit.None;
            Refresh(true);
        }

        // The services report what they cannot do; the status line says it.
        private bool Attempt(Action work)
        {
            try { work(); status = ""; return true; }
            catch (Exception error) when (error is Grpc.RpcError or FormatException or OverflowException or InvalidOperationException) { status = error.Message; }
            InvalidateRect(hwnd, IntPtr.Zero, false);
            return false;
        }

        private static ulong ParseAddress(string text)
        {
            text = text.Trim().TrimStart('$');
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) text = text[2..];
            return ulong.TryParse(text, System.Globalization.NumberStyles.AllowHexSpecifier, null, out ulong value) ? value
                : throw new FormatException(text.Length == 0 ? "Type an address." : $"'{text}' is not a hexadecimal address.");
        }

        private void EditKey(int key, bool ctrl, bool shift)
        {
            switch (key)
            {
                case 0x1B: status = ""; CancelEdit(); break;
                case 0x0D: ApplyEdit(); break;
                case 0x09 when edit == Edit.Box:
                    List<Control> fields = controls.FindAll(c => c.Look == Look.Field);
                    int at = fields.FindIndex(c => c.Box == editBox);
                    if (fields.Count != 0) FocusBox(fields[(at + (shift ? fields.Count - 1 : 1)) % fields.Count].Box);
                    break;
                case 0x25: MoveEditCaret(!shift && editAnchor != editCaret ? Math.Min(editAnchor, editCaret) : editCaret - 1, shift); break;
                case 0x27: MoveEditCaret(!shift && editAnchor != editCaret ? Math.Max(editAnchor, editCaret) : editCaret + 1, shift); break;
                case 0x24: MoveEditCaret(0, shift); break;
                case 0x23: MoveEditCaret(editText.Length, shift); break;
                case 0x08: EditErase(back: true); break;
                case 0x2E: EditErase(back: false); break;
                case 0x2D: editOvertype = !editOvertype; InvalidateRect(hwnd, IntPtr.Zero, false); break;
                case 0x41 when ctrl: editAnchor = 0; editCaret = editText.Length; ShowCaret(); break;
                case 0x43 or 0x58 when ctrl && editAnchor != editCaret:
                    CopyText(editText.Substring(Math.Min(editCaret, editAnchor), Math.Abs(editCaret - editAnchor)));
                    if (key == 0x58) EditErase(back: true);
                    break;
                case 0x56 when ctrl: EditInsert(PasteText()); break;
            }
        }

        private string PasteText()
        {
            if (!OpenClipboard(hwnd)) return "";
            try
            {
                IntPtr data = GetClipboardData(13), text = data == IntPtr.Zero ? IntPtr.Zero : GlobalLock(data);
                if (text == IntPtr.Zero) return "";
                try { return Marshal.PtrToStringUni(text) ?? ""; }
                finally { GlobalUnlock(data); }
            }
            finally { CloseClipboard(); }
        }

        // From another thread to the window's.
        private readonly System.Collections.Concurrent.ConcurrentQueue<Action> posted = new();
        private void Post(Action work) { posted.Enqueue(work); PostMessage(hwnd, WM_POSTED, IntPtr.Zero, IntPtr.Zero); }

        // What waits for the console, away from the window's thread.
        private void Background(Func<System.Threading.Tasks.Task> work, Action? done = null) => System.Threading.Tasks.Task.Run(async () =>
        {
            string failed = "";
            try { await work(); }
            catch (Exception error) when (error is Grpc.RpcError or FormatException or InvalidOperationException) { failed = error.Message; }
            Post(() => { status = failed; done?.Invoke(); Refresh(true); });
        });
    }
}
