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
        private enum Look { Text, Button, Tool, Separator, MainTab, SubTab, List, Field, Option, Tick }
        private sealed record Control(Look Look, RECT At, string Text, bool On, Action? Act, string Tip = "", Box Box = Box.None, Icon Icon = Icon.None, bool Off = false, string Hint = "");

        // The text fields that stay in a panel; what was typed stays in `boxes`.
        private enum Box { None, PointAddress, PointLength, PointCondition, PointHits, FindValue, FindTo, FindFrom, FindEnd, Goto, Quick }
        private readonly string[] boxes = ["", "", "4", "", "", "", "", "", "", "", ""];

        private enum Edit { None, Register, Assemble, Raw, Result, Value, Box }
        private Edit edit;
        private Box editBox;
        private string editText = "", editOriginal = "";
        private int editCaret, editAnchor, editScroll, editX, editY, editW, editH, editLimit;
        private bool editHex, editOvertype, editMouseSelecting;

        private readonly List<Control> controls = new();
        private int flowX, flowY, panelBottom;
        private List<(string Text, Action Act, bool On)> menu = new();
        private int menuX, menuY, menuWidth;
        private const int MenuRow = 27, FlowRow = 36, MainTabBottom = 90;
        // Between the sections of a menu.
        private static readonly (string, Action, bool) MenuDivider = ("", () => { }, false);
        private int MenuTop(int index)
        {
            int y = menuY + 1;
            for (int i = 0; i < index; i++) y += menu[i].Text.Length == 0 ? 9 : MenuRow;
            return y;
        }

        private static bool Inside(RECT at, int x, int y) => x >= at.left && x < at.right && y >= at.top && y < at.bottom;
        private static RECT Rect(int x, int y, int width, int height) => new() { left = x, top = y, right = x + width, bottom = y + height };

        private int TextWidth(string text, IntPtr font)
        {
            SelectObject(measure, font);
            return GetTextExtentPoint32(measure, text, text.Length, out SIZE size) ? size.cx : text.Length * monoWidth;
        }

        private void Layout()
        {
            LayoutPage();
            LayoutPopup();
        }

        private void LayoutPage()
        {
            controls.Clear();
            LayoutTools();
            panelBottom = SubTabTop;
            if (settingsVisible)
            {
                LayoutSettings();
                return;
            }
            (string Name, int Group)[] tabs = [("Memory", 0), ("Processors", 2), ("Breakpoints", 1), ("Search", 3)];
            int available = Math.Max(1, paintedWidth - 24), tabLeft = 12;
            foreach (var (name, next) in tabs)
            {
                int width = TextWidth(name, uiFont) + 40;
                controls.Add(new(Look.MainTab, Rect(tabLeft, 54, width, MainTabBottom - 54), name, group == next, () => SetGroup(next)));
                tabLeft += width + 3;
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
                    controls.Add(new(Look.Option, Rect(16 + i * width, ModeTop, TextWidth(modes[i], uiFont) + 34, 31), modes[i], viewMode == i, () => SetMode(mode)));
                }
            }
            else if (group == 2)
                controls.Add(new(Look.Tick, Rect(16, SubTabBottom + 3, TextWidth("Track CPU", uiFont) + 34, 30), "Track CPU", trackCpu, () =>
                {
                    trackCpu = processorAssemblyFollowPC = !trackCpu;
                    Refresh(true);
                }));
            flowX = 12;
            flowY = SubTabTop + 4;
            if (group == 1) LayoutPoints();
            else if (group == 3) LayoutSearch();
            if (group is 1 or 3) panelBottom = flowY + FlowRow;
        }

        // Names stand beside the step icons where the window has the room.
        private (Icon Icon, string Name, string Tip, Action Act, bool Can)[] Tools()
        {
            bool paused = pause != null;
            return
            [
                (paused ? Icon.Play : Icon.Pause, paused ? "Resume" : "Pause", paused ? "Resume" : "Pause", PauseOrResume, loaded),
                (Icon.Restart, "Restart", "Restart: starts the game from the beginning", RestartConsole, loaded),
                (Icon.Stop, "Stop", "Stop: ends the game", () => Background(Grpc.Cdp.StopGame), loaded),
                (Icon.None, "", "", () => { }, false),
                (Icon.Step, "Step", "Step: runs one instruction", () => StepProcessor(V1.StepKind.Into), loaded),
                (Icon.StepOver, "Step Over", "Step Over: runs one instruction, or a whole function if it calls one", () => StepProcessor(V1.StepKind.Over), loaded),
                (Icon.StepOut, "Step Out", "Step Out: runs to the end of this function, back to its caller", () => StepProcessor(V1.StepKind.Out), loaded),
                (Icon.NextFrame, "Next Frame", "Next Frame: runs until the next picture, then pauses", AdvanceFrame, loaded),
                (Icon.None, "", "", () => { }, false),
                (Icon.SaveStates, "Save States", "Save States: loads, saves or deletes a state of this game", () => OpenPopup(Popup.States), loaded),
                (Icon.DumpMemory, "Dump Memory", "Dump Memory: saves the console's memories to files", DumpMemory, loaded),
                (Icon.DumpSelection, "Dump Selection", "Dump Selection: saves the bytes selected under Memory to a file", DumpSelection, loaded && CanDumpSelection),
                (Icon.None, "", "", () => { }, false),
                (Icon.CaptureFrame, "Capture Frame", "Capture Frame: saves the picture on screen", CaptureFrame, loaded),
                (Icon.RecordFrame, "Record Frame", "Record Frame: adds the picture on screen to a recording (not available yet)", RecordFrame, loaded),
                (Icon.None, "", "", () => { }, false),
                (Icon.Settings, "Settings", "Settings and hotkeys", () => { settingsVisible = !settingsVisible; Refresh(true); }, true)
            ];
        }

        private void LayoutTools()
        {
            var tools = Tools();
            int named = 0;
            foreach (var tool in tools) if (HasName(tool.Icon)) named += TextWidth(tool.Name, uiFont) + 10;
            bool names = 12 + (tools.Length - 4) * 42 + 4 * 15 + named <= paintedWidth - 8;
            int x = 12;
            foreach (var tool in tools)
            {
                if (tool.Icon == Icon.None) { controls.Add(new(Look.Separator, Rect(x + 5, 12, 1, 28), "", false, null)); x += 15; continue; }
                int width = 38 + (names && HasName(tool.Icon) ? TextWidth(tool.Name, uiFont) + 10 : 0);
                bool on = tool.Icon == Icon.Settings && settingsVisible;
                controls.Add(new(Look.Tool, Rect(x, 8, width, 36), tool.Name, on, tool.Can ? tool.Act : null, TipOf(tool.Icon, tool.Tip), Icon: tool.Icon));
                x += width + 4;
            }

            static bool HasName(Icon icon) => icon is Icon.Step or Icon.StepOver or Icon.StepOut;
        }

        private void LayoutSettings()
        {
            flowX = 12; flowY = 64;
            AddText("Debugger settings", true);
            NextLine();
            AddText("Refresh: " + refreshInterval + " ms");
            AddButton("−", () => SetRefresh(-50));
            AddButton("+", () => SetRefresh(50));
            NextLine();
            LayoutHotkeys();
            string[] help =
            [
                "The window reads the console only while it is open.", "",
                "Ctrl+F  Find in memory        G  Go to an address        F9  Breakpoint at the selected instruction        F4  Run to the selected instruction",
                "", "Memory: click a byte and type over it. Tab changes between bytes and text. Shift or a drag selects a range.",
                "Ctrl+C copies, Ctrl+V pastes, Ctrl+Z takes the last edit back, Delete writes zeros, Esc leaves a value as it was.",
                "Aligned views: double-click a decimal or float to type another; 0x in front takes hexadecimal. F2 changes the value at the cursor.",
                "Search: tick the memories to look in. Unknown value finds everything, to narrow by what changes.",
                "F3 and Shift+F3 go to the next and previous one found in memory, by Ctrl+F or by a search.",
                "Search: double-click a result's value or hex to change it.",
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
        private void AddList(string text, Func<List<(string, Action, bool)>>? items, int least = 0)
        {
            int width = Math.Max(least, TextWidth(text, uiFont) + 42), x = Flow(width), y = flowY;
            controls.Add(new(Look.List, Rect(x, y, width, 30), text, false, items == null ? null : () => OpenMenu(items(), x, y + 31)));
        }
        // One of several, and one that is on or off. No action: greyed out.
        private void AddOption(string text, Action? act, bool on) => AddChoice(Look.Option, text, act, on);
        private void AddTick(string text, Action? act, bool on) => AddChoice(Look.Tick, text, act, on);
        private void AddChoice(Look look, string text, Action? act, bool on)
        {
            int width = TextWidth(text, uiFont) + 34;
            controls.Add(new(look, Rect(Flow(width), flowY, width, 30), text, on, act));
        }
        private void AddField(string caption, Box box, int width, bool enabled = true)
        {
            int before = caption.Length == 0 ? 0 : TextWidth(caption, uiFont) + 8, x = Flow(before + width);
            if (before != 0) controls.Add(new(Look.Text, Rect(x, flowY, before, 30), caption, false, null, Off: !enabled));
            RECT at = Rect(x + before, flowY, width, 30);
            controls.Add(new(Look.Field, at, boxes[(int)box], false, null, Box: box, Off: !enabled));
            if (edit != Edit.Box || editBox != box) return;
            if (!enabled) edit = Edit.None;
            else (editX, editY, editW, editH) = (at.left, at.top, width, 30);
        }

        private Control? ControlAt(int x, int y)
        {
            foreach (var control in Active) if (control.Look is not (Look.Text or Look.Separator) && !control.Off && Inside(control.At, x, y)) return control;
            return null;
        }

        private void PaintControls(IntPtr dc, List<Control> list, bool active)
        {
            foreach (var control in list)
            {
                RECT at = control.At;
                int w = at.right - at.left, h = at.bottom - at.top;
                bool hovered = active && menu.Count == 0 && control.Act != null && Inside(at, hoverX, hoverY), lit = control.On || hovered;
                switch (control.Look)
                {
                    case Look.Text:
                        DrawTextLine(dc, control.Text, at.left, at.top, w, h, control.On ? ColorAccent : control.Off ? ColorOff : ColorMuted, uiFont);
                        break;
                    case Look.Tool:
                        if (lit) Fill(dc, at.left, at.top, w, h, selected);
                        PaintIcon(dc, control.Icon, at.left + 7, at.top + 6, 24, control.Act == null);
                        if (w > 38) DrawTextLine(dc, control.Text, at.left + 37, at.top, w - 38, h - 1, control.Act == null ? ColorMuted : lit ? ColorAccent : ColorText, uiFont);
                        break;
                    case Look.Separator:
                        Fill(dc, at.left, at.top, w, h, separator);
                        break;
                    case Look.Option or Look.Tick:
                        PaintChoice(dc, at.left + 2, at.top + 7, control.Look == Look.Option, control.On, control.Act == null);
                        DrawTextLine(dc, control.Text, at.left + 25, at.top, w - 25, h - 1, control.Act == null ? ColorOff : hovered ? ColorAccent : ColorText, uiFont);
                        break;
                    case Look.MainTab:
                        // The one on screen is open to the page below it, the others stand behind its edge.
                        int top = at.top + (control.On ? 0 : 4);
                        Fill(dc, at.left, top, w, at.bottom - top - (control.On ? 0 : 1), separator);
                        Fill(dc, at.left + 1, top + 1, w - 2, at.bottom - top - (control.On ? 1 : 2), control.On ? background : hovered ? selected : surface);
                        if (control.On) Fill(dc, at.left, top, w, 3, accent);
                        DrawTextLine(dc, control.Text, at.left + 4, top, w - 8, at.bottom - top - 1, lit ? ColorAccent : ColorMuted, uiFont, DT_CENTER);
                        break;
                    case Look.SubTab:
                        if (hovered) Fill(dc, at.left, at.top, w - 1, h - 1, surface);
                        DrawTextLine(dc, control.Text, at.left + 2, at.top, Math.Max(1, w - 5), h - 2, lit ? ColorAccent : ColorText, subTabFont, DT_CENTER);
                        Fill(dc, at.left, at.bottom - 1, w, 1, divider);
                        if (control.On) Fill(dc, at.left + 4, at.bottom - 3, w - 9, 3, accent);
                        break;
                    case Look.Button or Look.List:
                        Fill(dc, at.left, at.top, w, h, lit ? selected : surface);
                        uint ink = control.Act == null ? ColorOff : lit ? ColorAccent : ColorText;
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
                        Fill(dc, at.left, at.bottom - 1, w, 1, control.Off ? divider : separator);
                        DrawTextLine(dc, control.Text.Length != 0 ? control.Text : control.Hint, at.left + 4, at.top, w - 8, h, control.Off || control.Text.Length == 0 ? ColorOff : ColorText, monoFont);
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
            menuY = Math.Clamp(y, 2, Math.Max(2, paintedHeight - (MenuTop(items.Count) - menuY) - 4));
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private int MenuAt(int x, int y)
        {
            if (x >= menuX && x < menuX + menuWidth)
                for (int i = 0; i < menu.Count; i++) if (menu[i].Text.Length != 0 && y >= MenuTop(i) && y < MenuTop(i) + MenuRow) return i;
            return -1;
        }

        private void PaintMenu(IntPtr dc)
        {
            if (menu.Count == 0) return;
            int height = MenuTop(menu.Count) - menuY + 1;
            Fill(dc, menuX - 1, menuY - 1, menuWidth + 2, height + 2, accent);
            Fill(dc, menuX, menuY, menuWidth, height, surface);
            for (int i = 0; i < menu.Count; i++)
            {
                int y = MenuTop(i);
                if (menu[i].Text.Length == 0) { Fill(dc, menuX + 8, y + 4, menuWidth - 16, 1, separator); continue; }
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
            Control? field = Active.Find(c => c.Box == box && box != Box.None && !c.Off);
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
            if (edit == Edit.Box)
            {
                boxes[(int)editBox] = editText;
                if (group == 3 && popup == Popup.None) Layout(); // the hint beside the field
            }
            InvalidateRect(hwnd, IntPtr.Zero, false);
        }

        private void PaintEdit(IntPtr dc)
        {
            if (edit == Edit.None) return;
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
            if (edit is Edit.None or Edit.Box || editText == editOriginal) { CancelEdit(); return; }
            ApplyEdit();
            edit = Edit.None;
        }

        // Enter. An edit that failed stays open with the reason below.
        private void ApplyEdit()
        {
            switch (edit)
            {
                case Edit.Box: Scan(); return;
                case Edit.Register: if (editText != editOriginal && !Attempt(WriteRegister)) return; break;
                case Edit.Assemble: if (editText != editOriginal && !Attempt(WriteInstruction)) return; break;
                case Edit.Raw: if (editText != editOriginal && !Attempt(WriteRaw)) return; break;
                case Edit.Value: if (editText != editOriginal && !Attempt(WriteValue)) return; break;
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
                    List<Control> fields = Active.FindAll(c => c.Look == Look.Field && !c.Off);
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
