using System;
using System.Collections.Generic;
using System.Linq;

namespace PX86
{
    // Editable text, one line or a scrolling block. A click places the cursor and keeps
    // the text; dragging or Shift selects. A block wraps long lines, so nothing is hidden
    // to the side, and scrolls when it has more rows than fit.
    internal sealed class UITextBox
    {
        private const uint Panel = 0x00302520, Ink = 0x00F7F2EC, Accent = 0x00EFB06A, Divider = 0x00483B32;
        private const float RowHeight = 16, Inset = 6, Pad = 4, BarWidth = 5;
        private const int Font = 12;

        // One drawn row: a line of the text, or the part of it that fits.
        private readonly struct Row
        {
            public readonly int Start, Length;
            private readonly float[] offsets;
            private readonly int first;

            public Row(int start, int length, float[] offsets, int first)
            {
                Start = start;
                Length = length;
                this.offsets = offsets;
                this.first = first;
            }

            public float X(int position) => offsets[first + Math.Clamp(position - Start, 0, Length)] - offsets[first];
        }

        public readonly UIRect Bounds;
        private readonly bool multiline, readOnly; // Read-only text can still be selected and copied.
        private readonly int limit;
        private readonly int visibleRows;

        private string text = string.Empty;
        private int caret, anchor; // The selection lies between them.
        private int top;           // First row shown.
        private float left;        // How far a single line is scrolled.
        private float? column;     // Where Up and Down aim for on shorter rows.
        private bool selecting, draggingBar;
        private float barGrab;

        private readonly List<Row> rows = new();
        private readonly Dictionary<string, float[]> measured = new();
        private string? laidOut;
        private int pixelWidth = 1280, pixelHeight = 896; // Of the last frame; keys arrive without one.

        public UITextBox(UIRect bounds, bool multiline, int limit, bool readOnly = false)
        {
            Bounds = bounds;
            this.multiline = multiline;
            this.limit = limit;
            this.readOnly = readOnly;
            visibleRows = multiline ? (int)((bounds.Height - 2 * Pad) / RowHeight) : 1;
        }

        public string Text => text;

        public void SetText(string value)
        {
            text = value;
            caret = anchor = multiline ? 0 : value.Length;
            top = 0;
            left = 0;
            column = null;
            EndDrag();
            Reveal();
        }

        // Puts the cursor at the start of a line of the text, numbered from 0.
        public void GoToLine(int line)
        {
            int position = 0;
            while (line-- > 0)
            {
                int end = text.IndexOf('\n', position);
                if (end < 0) break;
                position = end + 1;
            }
            MoveTo(position, false);
        }

        // ---- Layout ----

        private float TextWidth => Bounds.Width - 2 * Inset - (multiline ? BarWidth : 0);
        private int LastTop => Math.Max(0, rows.Count - visibleRows);

        private void Layout(UIRenderContext? canvas = null)
        {
            if (canvas != null && (canvas.PixelWidth != pixelWidth || canvas.PixelHeight != pixelHeight))
            {
                pixelWidth = canvas.PixelWidth;
                pixelHeight = canvas.PixelHeight;
                measured.Clear();
                laidOut = null;
            }
            if (ReferenceEquals(laidOut, text)) return;
            laidOut = text;
            rows.Clear();
            string[] lines = text.Split('\n');
            if (measured.Count > lines.Length * 2 + 256) measured.Clear();
            UIRenderContext scale = new(IntPtr.Zero, pixelWidth, pixelHeight);
            int start = 0;
            foreach (string line in lines)
            {
                if (!measured.TryGetValue(line, out float[]? offsets))
                    measured.Add(line, offsets = Measure(scale, line));
                int first = 0;
                do
                {
                    int end = line.Length;
                    if (multiline && offsets[end] - offsets[first] > TextWidth)
                    {
                        end = first + 1;
                        while (offsets[end + 1] - offsets[first] <= TextWidth) end++;
                        int space = line.LastIndexOf(' ', end - 1, end - first);
                        if (space > first) end = space + 1;
                    }
                    rows.Add(new Row(start + first, end - first, offsets, first));
                    first = end;
                }
                while (first < line.Length);
                start += line.Length + 1;
            }
            top = Math.Clamp(top, 0, LastTop);
        }

        // Windows measures a limited number of characters at a time.
        private static float[] Measure(UIRenderContext scale, string line)
        {
            const int chunk = 2048;
            if (line.Length <= chunk) return scale.TextOffsets(line, Font);
            float[] offsets = new float[line.Length + 1];
            for (int from = 0; from < line.Length; from += chunk)
            {
                float[] part = scale.TextOffsets(line.Substring(from, Math.Min(chunk, line.Length - from)), Font);
                for (int i = 1; i < part.Length; i++) offsets[from + i] = offsets[from] + part[i];
            }
            return offsets;
        }

        private int RowOf(int position) => Math.Max(0, rows.FindLastIndex(row => row.Start <= position));

        private int PositionAt(int row, float x)
        {
            Row target = rows[Math.Clamp(row, 0, rows.Count - 1)];
            int position = target.Start, end = target.Start + target.Length;
            // The end of a wrapped row is the start of the next one.
            if (row < rows.Count - 1 && rows[Math.Max(0, row) + 1].Start == end && end > position) end--;
            while (position < end && x > (target.X(position) + target.X(position + 1)) * 0.5f) position++;
            return position;
        }

        private void Reveal()
        {
            Layout();
            int row = RowOf(caret);
            top = Math.Clamp(Math.Clamp(top, row - visibleRows + 1, row), 0, LastTop);
            if (multiline) return;
            float x = rows[0].X(caret), end = rows[0].X(text.Length);
            left = Math.Clamp(Math.Clamp(left, x - TextWidth, x), 0, Math.Max(0, end - TextWidth));
        }

        // ---- Drawing ----

        public void Draw(UIRenderContext canvas, bool focused)
        {
            Layout(canvas);
            float bottom = Bounds.Y + Bounds.Height;
            if (canvas.NeutralColors) canvas.DrawOverlayField(Bounds, focused);
            else canvas.Tint(Bounds, Panel, focused ? (byte)150 : (byte)100);
            if (!canvas.NeutralColors) canvas.DrawLine(Bounds.X, bottom, Bounds.X + Bounds.Width, bottom, focused ? Accent : Divider);

            int clip = canvas.PushClip(new UIRect(Bounds.X + 2, Bounds.Y, Bounds.Width - 4 - (multiline ? BarWidth : 0), Bounds.Height));
            float textX = Bounds.X + Inset - left;
            float firstY = multiline ? Bounds.Y + Pad : Bounds.Y + (Bounds.Height - RowHeight) / 2;
            int from = Math.Min(caret, anchor), to = Math.Max(caret, anchor), caretRow = RowOf(caret);
            for (int i = top; i < Math.Min(rows.Count, top + visibleRows); i++)
            {
                Row row = rows[i];
                float y = firstY + (i - top) * RowHeight;
                int end = row.Start + row.Length;
                if (focused && to > from && from <= end && to > row.Start)
                {
                    // A selected line break shows as a sliver, so an empty line can be seen selected.
                    float x1 = row.X(from), x2 = row.X(to) + (to > end ? 4 : 0);
                    canvas.Tint(new UIRect(textX + x1, y, x2 - x1, RowHeight), Accent, 90);
                }
                if (row.Length > 0)
                    canvas.DrawText(text.Substring(row.Start, row.Length), new UIRect(textX, y, row.X(end) + 12, RowHeight), Font, false, Ink, true);
                if (focused && !readOnly && i == caretRow)
                    canvas.DrawLine(textX + row.X(caret), y + 1, textX + row.X(caret), y + RowHeight - 1, Ink);
            }
            canvas.PopClip(clip);

            if (LastTop > 0) canvas.Tint(BarThumb(), Accent, 130);
        }

        private UIRect BarThumb()
        {
            float height = Math.Max(14, Bounds.Height * visibleRows / rows.Count);
            float y = Bounds.Y + (Bounds.Height - height) * top / Math.Max(1, LastTop);
            return new UIRect(Bounds.X + Bounds.Width - BarWidth + 1, y, BarWidth - 2, height);
        }

        // ---- Mouse ----

        public void PointerDown(UIRenderContext canvas, int x, int y, bool extend)
        {
            Layout(canvas);
            float px = canvas.ToVirtualX(x), py = canvas.ToVirtualY(y);
            if (LastTop > 0 && px >= Bounds.X + Bounds.Width - BarWidth - 3)
            {
                UIRect thumb = BarThumb();
                barGrab = py >= thumb.Y && py < thumb.Y + thumb.Height ? py - thumb.Y : thumb.Height / 2;
                draggingBar = true;
                PointerMove(canvas, x, y);
                return;
            }
            selecting = true;
            MoveTo(PositionAt(canvas, px, py), extend);
        }

        public bool PointerMove(UIRenderContext canvas, int x, int y)
        {
            if (!selecting && !draggingBar) return false;
            Layout(canvas);
            float py = canvas.ToVirtualY(y);
            if (draggingBar)
            {
                float travel = Bounds.Height - BarThumb().Height;
                if (travel > 0) top = Math.Clamp((int)Math.Round((py - barGrab - Bounds.Y) / travel * LastTop), 0, LastTop);
            }
            else MoveTo(PositionAt(canvas, canvas.ToVirtualX(x), py), true);
            return true;
        }

        private int PositionAt(UIRenderContext canvas, float px, float py)
        {
            // Beyond an edge is the next row that way: dragging out of the box scrolls it.
            int row = multiline ? Math.Clamp((int)MathF.Floor((py - Bounds.Y - Pad) / RowHeight), -1, visibleRows) : 0;
            return PositionAt(Math.Clamp(top + row, 0, rows.Count - 1), px - Bounds.X - Inset + left);
        }

        public void EndDrag() => selecting = draggingBar = false;

        public void Scroll(int count)
        {
            Layout();
            top = Math.Clamp(top + count, 0, LastTop);
        }

        // ---- Keyboard ----

        private void MoveTo(int position, bool extend)
        {
            caret = Math.Clamp(position, 0, text.Length);
            if (!extend) anchor = caret;
            column = null;
            Reveal();
        }

        private void MoveRows(int count, bool extend)
        {
            Layout();
            int row = RowOf(caret), next = Math.Clamp(row + count, 0, rows.Count - 1);
            float x = column ?? rows[row].X(caret);
            MoveTo(next == row ? (count < 0 ? 0 : text.Length) : PositionAt(next, x), extend);
            column = x;
        }

        private void Replace(int from, int to, string with)
        {
            if (readOnly) return;
            text = string.Concat(text.AsSpan(0, from), with, text.AsSpan(to));
            MoveTo(from + with.Length, false);
        }

        public void Insert(string added)
        {
            added = added.Replace("\r\n", "\n").Replace('\r', '\n').Replace('\t', ' ');
            if (!multiline) added = added.Replace('\n', ' ');
            added = new string(added.Where(c => c == '\n' || !char.IsControl(c)).ToArray());
            int from = Math.Min(caret, anchor), to = Math.Max(caret, anchor);
            int available = limit - text.Length + to - from;
            if (added.Length > available) added = added[..Math.Max(0, available)];
            if (added.Length != 0) Replace(from, to, added);
        }

        public void KeyDown(int key, bool control, bool shift)
        {
            int from = Math.Min(caret, anchor), to = Math.Max(caret, anchor);
            bool selected = to > from;
            if (control)
            {
                switch (key)
                {
                    case 0x41: // A
                        anchor = 0;
                        caret = text.Length;
                        column = null;
                        return;
                    case 0x43 or 0x58: // C, X
                        if (!selected) return;
                        if (UserInterface.WriteClipboardText(text[from..to].Replace("\n", "\r\n")) && key == 0x58) Replace(from, to, string.Empty);
                        return;
                    case 0x56: // V
                        if (UserInterface.ReadClipboardText() is string pasted) Insert(pasted);
                        return;
                    case 0x24:
                        MoveTo(0, shift);
                        return;
                    case 0x23:
                        MoveTo(text.Length, shift);
                        return;
                }
            }
            switch (key)
            {
                case 0x08: // Backspace
                    if (selected) Replace(from, to, string.Empty);
                    else if (caret > 0) Replace(caret - 1, caret, string.Empty);
                    break;
                case 0x2E: // Delete
                    if (selected) Replace(from, to, string.Empty);
                    else if (caret < text.Length) Replace(caret, caret + 1, string.Empty);
                    break;
                case 0x0D:
                    if (multiline) Insert("\n");
                    break;
                case 0x25:
                    MoveTo(selected && !shift ? from : caret - 1, shift);
                    break;
                case 0x27:
                    MoveTo(selected && !shift ? to : caret + 1, shift);
                    break;
                case 0x24: // Home
                    Layout();
                    MoveTo(rows[RowOf(caret)].Start, shift);
                    break;
                case 0x23: // End
                    Layout();
                    MoveTo(PositionAt(RowOf(caret), float.MaxValue), shift);
                    break;
                case 0x26 when multiline: MoveRows(-1, shift); break;
                case 0x28 when multiline: MoveRows(1, shift); break;
                case 0x21 when multiline: MoveRows(-visibleRows, shift); break;
                case 0x22 when multiline: MoveRows(visibleRows, shift); break;
            }
        }
    }
}
