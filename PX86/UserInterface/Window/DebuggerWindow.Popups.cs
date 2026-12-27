using System;
using System.Collections.Generic;
using V1 = ConsoleDebug.V1;

namespace PX86
{
    // Popups over the window. While one is open nothing else takes a click or a key; its own button or Esc closes it.
    internal sealed partial class DebuggerWindow
    {
        private enum Popup { None, States, Goto, Find, Breakpoint }
        private Popup popup;
        private RECT popupAt;
        private readonly List<int> popupLines = new();
        private readonly List<Control> popupControls = new();
        private List<Control> Active => popup != Popup.None ? popupControls : controls;

        private void OpenPopup(Popup next, Box box = Box.None)
        {
            LeaveEdit();
            menu = new();
            (popup, status, statesAsked) = (next, "", -1);
            Refresh(true);
            if (box == Box.None) return;
            FocusBox(box);
            editAnchor = 0; // what was there is replaced by typing
        }

        private void ClosePopup()
        {
            popup = Popup.None;
            edit = Edit.None;
            menu = new();
            popupControls.Clear();
            Refresh(true);
        }

        private void LayoutPopup()
        {
            popupControls.Clear();
            popupLines.Clear();
            if (popup == Popup.States) LayoutStates();
            else if (popup == Popup.Goto) LayoutGoto();
            else if (popup == Popup.Find) LayoutFind();
            else if (popup == Popup.Breakpoint) LayoutPoint();
        }

        private void PlacePopup(int width, int height, int top, string title)
        {
            popupAt = Rect(Math.Max(8, (paintedWidth - width) / 2), top, width, height);
            popupControls.Add(new(Look.Text, Rect(popupAt.left + 14, top + 6, width - 28, 28), title, true, null));
        }

        // Places are counted from the popup's corner.
        private void PopupButton(int x, int y, int width, string text, Action? act) =>
            popupControls.Add(new(Look.Button, Rect(popupAt.left + x, popupAt.top + y, width, 30), text, false, act));

        private void PopupLabel(int y, string text, int x = 14, bool off = false) =>
            popupControls.Add(new(Look.Text, Rect(popupAt.left + x, popupAt.top + y, TextWidth(text, uiFont) + 8, 30), text, false, null, Off: off));

        private void PopupField(Box box, int x, int y, int width, bool off = false, string hint = "")
        {
            RECT at = Rect(popupAt.left + x, popupAt.top + y, width, 30);
            popupControls.Add(new(Look.Field, at, boxes[(int)box], false, null, Box: box, Off: off, Hint: hint));
            if (edit != Edit.Box || editBox != box) return;
            if (off) edit = Edit.None;
            else (editX, editY, editW, editH) = (at.left, at.top, width, 30);
        }

        private int PopupChoice(Look look, int x, int y, string text, bool on, Action? act)
        {
            int width = TextWidth(text, uiFont) + 34;
            popupControls.Add(new(look, Rect(popupAt.left + x, popupAt.top + y, width, 30), text, on, act));
            return x + width + 6;
        }

        private void PaintPopup(IntPtr dc)
        {
            if (popup == Popup.None) return;
            Shade(dc);
            int w = popupAt.right - popupAt.left, h = popupAt.bottom - popupAt.top;
            Fill(dc, popupAt.left - 1, popupAt.top - 1, w + 2, h + 2, accent);
            Fill(dc, popupAt.left, popupAt.top, w, h, background);
            if (popup == Popup.States) PaintStateLines(dc);
            foreach (int line in popupLines) Fill(dc, popupAt.left + 14, popupAt.top + line, w - 28, 1, divider);
            PaintControls(dc, popupControls, true);
            if (status.Length != 0) DrawTextLine(dc, status, popupAt.left + 14, popupAt.bottom - 32, w - 28, 28, ColorChanged, uiFont);
        }

        private void PopupKey(int key, bool ctrl, bool shift)
        {
            if (key == 0x1B) ClosePopup();
            else if (key == 0x0D && popup == Popup.Goto) GoNow();
            else if (key == 0x0D && popup == Popup.Breakpoint) ApplyPoint();
            else if (popup == Popup.Find && (key == 0x0D || key == 0x72)) QuickFind(shift);
            else if (edit != Edit.None) EditKey(key, ctrl, shift);
        }

        private void LayoutGoto()
        {
            PlacePopup(340, 146, 180, "Go to address");
            PopupField(Box.Goto, 14, 40, 312);
            PopupButton(166, 78, 76, "Go", GoNow);
            PopupButton(250, 78, 76, "Cancel", ClosePopup);
        }

        private void GoNow()
        {
            string address = boxes[(int)Box.Goto];
            if (Attempt(() => GoToAddress(ParseAddress(address)))) ClosePopup();
        }

        // The quick search: in the memory on screen, from the cursor on and around.
        private enum QuickAs { Text, Decimal, Hex }
        private static readonly (string Name, V1.ScanValueType Type)[] QuickSizes =
        [
            ("Any size", V1.ScanValueType.Unspecified), ("1 byte", V1.ScanValueType.U8), ("2 bytes", V1.ScanValueType.U16),
            ("4 bytes", V1.ScanValueType.U32), ("8 bytes", V1.ScanValueType.U64), ("Float", V1.ScanValueType.F32), ("Double", V1.ScanValueType.F64)
        ];
        private QuickAs quickAs;
        private int quickSize, quickRegion = -1;
        private bool quickCase, quickBusy, quickLast;
        private uint quickFound, quickCursor;

        private void OpenFind()
        {
            if (group == 3 && !settingsVisible) { FocusBox(Box.FindValue); return; }
            settingsVisible = false;
            if (group != 0) SetGroup(0);
            if (regions.Length != 0) OpenPopup(Popup.Find, Box.Quick);
        }

        private void LayoutFind()
        {
            PlacePopup(590, 180, 48, regions.Length == 0 ? "Find" : "Find in " + regions[memoryRegion].Name);
            PopupField(Box.Quick, 14, 40, 562);
            int x = 12;
            x = PopupChoice(Look.Option, x, 76, "Text", quickAs == QuickAs.Text, () => { quickAs = QuickAs.Text; Refresh(true); });
            x = PopupChoice(Look.Option, x, 76, "Decimal", quickAs == QuickAs.Decimal, () => { quickAs = QuickAs.Decimal; Refresh(true); });
            x = PopupChoice(Look.Option, x, 76, "Hexadecimal", quickAs == QuickAs.Hex, () => { quickAs = QuickAs.Hex; Refresh(true); });
            x = PopupChoice(Look.Tick, x + 8, 76, "Match case", quickCase, quickAs != QuickAs.Text ? null : () => { quickCase = !quickCase; Refresh(true); });
            RECT size = Rect(popupAt.left + 460, popupAt.top + 76, 116, 30);
            popupControls.Add(new(Look.List, size, QuickSizes[quickSize].Name, false, quickAs != QuickAs.Decimal ? null : () =>
            {
                List<(string, Action, bool)> items = new();
                for (int i = 0; i < QuickSizes.Length; i++) { int at = i; items.Add((QuickSizes[i].Name, () => { quickSize = at; Refresh(true); }, i == quickSize)); }
                OpenMenu(items, size.left, size.bottom + 1);
            }));
            PopupButton(244, 114, 122, "Find Previous", quickBusy ? null : () => QuickFind(true));
            PopupButton(374, 114, 100, "Find Next", quickBusy ? null : () => QuickFind(false));
            PopupButton(482, 114, 94, "Close", ClosePopup);
        }

        // Its bytes in the order they lie in memory, and which of their bits count (null: all).
        private (byte[] Bytes, byte[]? Mask) QuickPattern()
        {
            string text = boxes[(int)Box.Quick];
            if (quickAs == QuickAs.Text) return ParsePattern(FindAs.Text, text, quickCase);
            if (quickAs == QuickAs.Hex) return ParsePattern(FindAs.Hex, text, true);
            byte[]? bytes = null;
            if (QuickSizes[quickSize].Type != V1.ScanValueType.Unspecified) bytes = ParseValue(QuickSizes[quickSize].Type, text, false);
            else if (ParseWhole(text, false) == null) bytes = ParseValue(V1.ScanValueType.F32, text, false);
            else
                // The fewest bytes that hold it: they are part of the number at any larger size.
                for (int i = 1; bytes == null; i++)
                    try { bytes = ParseValue(QuickSizes[i].Type, text, false); }
                    catch (FormatException) when (i < 4) { }
            if (regionBigEndian) Array.Reverse(bytes);
            return (bytes, null);
        }

        private void QuickFind(bool back)
        {
            if (quickBusy || group != 0 || (uint)memoryRegion >= (uint)regions.Length) return;
            CommitPending();
            (byte[] Bytes, byte[]? Mask) pattern = default;
            if (!Attempt(() => pattern = QuickPattern())) { Refresh(true); return; }
            quickLast = true;
            int region = memoryRegion;
            long end = RegionLength, start = cursorSet ? cursorOffset : memoryOffset;
            // After the last one found, unless the cursor was moved since.
            if (quickRegion == region && cursorSet && cursorOffset == quickCursor) start = back ? quickFound : quickFound + 1L;
            long found = -1;
            bool around = false;
            quickBusy = true;
            Background(() =>
            {
                found = back ? SearchRegion(pattern.Bytes, pattern.Mask, 0, start, true) : SearchRegion(pattern.Bytes, pattern.Mask, start, end, false);
                if (found >= 0) return System.Threading.Tasks.Task.CompletedTask;
                around = true;
                found = back ? SearchRegion(pattern.Bytes, pattern.Mask, start, end, true) : SearchRegion(pattern.Bytes, pattern.Mask, 0, start, false);
                return System.Threading.Tasks.Task.CompletedTask;
            }, () =>
            {
                quickBusy = false;
                if (status.Length != 0 || memoryRegion != region || group != 0) return;
                if (found < 0) { status = "Not found."; return; }
                SelectFound((uint)found, pattern.Bytes.Length);
                (quickRegion, quickFound, quickCursor) = (region, (uint)found, cursorOffset);
                status = $"Found at {unchecked(regions[region].Start + (uint)found):X8}{(around ? back ? ", continued from the end" : ", continued from the start" : "")}.";
            });
            Refresh(true);
        }

        // Selected, and in the middle of the rows: the popup covers the first ones.
        private void SelectFound(uint offset, int length)
        {
            uint cell = viewMode == 0 ? CodeStepOf(regions[memoryRegion].Processor) : (uint)CellBytes;
            uint first = offset - offset % cell, last = (uint)(offset + length - 1) / cell * cell;
            cursorText = quickAs == QuickAs.Text && viewMode == 1;
            SetCursor(viewMode == 0 ? first : last, false);
            if (viewMode != 0) anchorOffset = first;
            uint step = viewMode == 0 ? cell : (uint)RowBytes, above = (uint)(AvailableRows / 2) * step, row = first - first % step;
            memoryOffset = row - Math.Min(row, above);
            // Instructions of several sizes: only the one found is known to start a row.
            if (viewMode == 0 && cell == 1) memoryOffset = first;
        }

        private static uint CodeStepOf(int processor)
        {
            int cpu = CpuOf(processor);
            if (cpu < 0 || Target is not { } target) return 4;
            string isa = target.Isa(cpu);
            return !Grpc.CodeFlow.FixedWidth(isa) ? 1 : isa == "thumb" ? 2u : (uint)Math.Max(1, target.Processors[cpu].InstructionBytes);
        }

        // The first match that starts in [from, to), or the last. Bytes that cannot be read never match.
        private long SearchRegion(byte[] bytes, byte[]? mask, long from, long to, bool last)
        {
            const int Part = 1 << 20;
            to = Math.Min(to, (long)RegionLength - bytes.Length + 1);
            for (long done = 0, all = to - from; done < all; done += Part)
            {
                long start = last ? Math.Max(from, to - done - Part) : from + done, end = last ? to - done : Math.Min(to, start + Part);
                byte[] data = ReadRegion((uint)start, (int)(end - start) + bytes.Length - 1);
                int found = Match(data, bytes, mask, last);
                if (found >= 0) return start + found;
            }
            return -1;
        }

        private static int Match(ReadOnlySpan<byte> data, byte[] bytes, byte[]? mask, bool last)
        {
            if (mask == null) return last ? data.LastIndexOf(bytes) : data.IndexOf(bytes);
            for (int i = 0, count = data.Length - bytes.Length + 1; i < count; i++)
            {
                int at = last ? count - 1 - i : i, k = 0;
                while (k < bytes.Length && (data[at + k] & mask[k]) == bytes[k]) k++;
                if (k == bytes.Length) return at;
            }
            return -1;
        }
    }
}
