using System;
using System.Linq;
using System.Text;

namespace PX86.Menus.ConsoleSettings
{
    // One line of editable text for every settings field. A click places the cursor and
    // keeps the text; only typing, deleting or pasting changes it.
    public abstract partial class SettingsPage
    {
        private int editCaret;
        private int editFirst; // First character shown when the text is wider than its field.

        private static UIRect EditBounds(Row row, string key, float y) => row.Type switch
        {
            Kind.HexOverride => new(InputX, y + 4, 215, 25),
            Kind.Number => new(InputX, y + 4, 129, 25),
            Kind.NumberPair => new(key == row.Key ? InputX : 286, y + 4, 102, 25),
            Kind.IPv4Override => new(160 + (key[^1] - '0') * 51, y + 4, 39, 25),
            Kind.NumberToggle => new(InputX, y + 4, 115, 25),
            _ => new(InputX, y + 4, 303, 25)
        };

        private static int EditFont(Row row) => row.Type is Kind.HexOverride or Kind.IPv4Override or Kind.TextField ? 10 : 11;

        private string EditText(Row row, string key) => row.Masked ? new string('•', Value(key).Length) : Value(key);

        private void DrawEditField(UIRenderContext canvas, Row row, string key, float y, bool enabled)
        {
            UIRect bounds = EditBounds(row, key, y);
            int font = EditFont(row);
            bool centered = row.Type == Kind.IPv4Override;
            if (editing != row || editingValueKey != key)
            {
                string text = EditText(row, key);
                if (row.Type == Kind.HexOverride && text.Length == 0) text = "XX-XX-XX-XX-XX-XX-XX-XX";
                DrawField(canvas, bounds, text, false, enabled, font, centered);
                return;
            }
            DrawField(canvas, bounds, "", true, enabled, font, centered);
            var (shown, left, offsets) = VisibleEdit(canvas, row, key, bounds);
            if (selectAll && shown.Length != 0)
                canvas.Tint(new UIRect(left, bounds.Y + 4, offsets[^1], bounds.Height - 8), Accent, 90);
            canvas.DrawText(shown, new UIRect(left, bounds.Y + 2, bounds.X + bounds.Width - left, bounds.Height - 4), font, false, MainText, true);
            float caret = left + offsets[editCaret - editFirst];
            if (!selectAll) canvas.DrawLine(caret, bounds.Y + 5, caret, bounds.Y + bounds.Height - 6, MainText);
        }

        // The part of the text that fits around the cursor, where it starts, and where each character begins.
        private (string Text, float Left, float[] Offsets) VisibleEdit(UIRenderContext canvas, Row row, string key, UIRect bounds)
        {
            string text = EditText(row, key);
            float[] all = canvas.TextOffsets(text, EditFont(row));
            float width = bounds.Width - 13;
            editCaret = Math.Clamp(editCaret, 0, text.Length);
            editFirst = Math.Clamp(editFirst, 0, editCaret);
            while (all[editCaret] - all[editFirst] > width) editFirst++;
            // Show more of the start again once text was removed.
            while (editFirst > 0 && all[^1] - all[editFirst - 1] <= width) editFirst--;
            int end = editFirst;
            while (end < text.Length && all[end + 1] - all[editFirst] <= width) end++;
            float[] offsets = new float[end - editFirst + 1];
            for (int i = 0; i < offsets.Length; i++) offsets[i] = all[editFirst + i] - all[editFirst];
            float left = row.Type == Kind.IPv4Override ? bounds.X + (bounds.Width - offsets[^1]) * 0.5f : bounds.X + 6;
            return (text[editFirst..end], left, offsets);
        }

        private void BeginEdit(UIRenderContext canvas, Row row, float px, float rowY, string? key = null)
        {
            key ??= row.Key;
            if (editingValueKey != key) editFirst = 0;
            editing = row;
            editingValueKey = key;
            editOriginal = Value(key);
            selectAll = false;
            capturing = null;
            captureKeys.Clear();
            editCaret = Math.Min(editFirst, editOriginal.Length);
            var (shown, left, offsets) = VisibleEdit(canvas, row, key, EditBounds(row, key, rowY));
            int nearest = 0;
            while (nearest < shown.Length && px > left + (offsets[nearest] + offsets[nearest + 1]) * 0.5f) nearest++;
            editCaret = editFirst + nearest;
        }

        private void EditKey(int key, bool controlDown)
        {
            string value = Value(editingValueKey);
            editCaret = Math.Clamp(editCaret, 0, value.Length);
            if (controlDown && key == 65) { selectAll = value.Length != 0; return; }
            if (controlDown && key == 86)
            {
                if (UserInterface.ReadClipboardText() is string text) InsertEdit(text);
                return;
            }
            switch (key)
            {
                case 8 or 46 when selectAll:
                    ReplaceEdit("", "");
                    break;
                case 8 when editCaret > 0:
                    // The dash between bytes belongs to the digit before it.
                    int from = editCaret - (editing!.Type == Kind.HexOverride && value[editCaret - 1] == '-' && editCaret > 1 ? 2 : 1);
                    ReplaceEdit(value[..from], value[editCaret..]);
                    break;
                case 46 when editCaret < value.Length:
                    int to = editCaret + (editing!.Type == Kind.HexOverride && value[editCaret] == '-' && editCaret + 1 < value.Length ? 2 : 1);
                    ReplaceEdit(value[..editCaret], value[to..]);
                    break;
                case 37: editCaret = selectAll ? 0 : Math.Max(0, editCaret - 1); break;
                case 39: editCaret = selectAll ? value.Length : Math.Min(value.Length, editCaret + 1); break;
                case 36: editCaret = 0; break;
                case 35: editCaret = value.Length; break;
                default: return;
            }
            selectAll = false;
        }

        private void InsertEdit(string input)
        {
            string value = Value(editingValueKey);
            int caret = Math.Clamp(editCaret, 0, value.Length);
            string before = selectAll ? "" : value[..caret], after = selectAll ? "" : value[caret..];
            (int limit, Func<char, bool> allowed) = editing!.Type switch
            {
                Kind.IPv4Override => (3, char.IsAsciiDigit),
                Kind.TextField => (editing.TextLimit, c => !char.IsControl(c) && c != '"'),
                Kind.HexOverride => (23, Uri.IsHexDigit),
                _ => (20, (Func<char, bool>)char.IsAsciiDigit)
            };
            string added = new(input.Where(allowed).Take(Math.Max(0, limit - before.Length - after.Length)).ToArray());
            if (added.Length == 0) return; // Nothing usable was typed: a selection stays as it is.
            ReplaceEdit(before + added, after);
            selectAll = false;
        }

        // The cursor ends up between the two parts.
        private void ReplaceEdit(string before, string after)
        {
            editCaret = before.Length;
            if (editing!.Type == Kind.HexOverride)
            {
                int digits = Math.Min(16, before.Count(Uri.IsHexDigit));
                string hex = new((before + after).Where(Uri.IsHexDigit).Take(16).Select(char.ToUpperInvariant).ToArray());
                StringBuilder formatted = new();
                for (int i = 0; i < hex.Length; i++)
                {
                    if (i > 0 && (i & 1) == 0) formatted.Append('-');
                    formatted.Append(hex[i]);
                }
                editCaret = digits == 0 ? 0 : digits + (digits - 1) / 2;
                Set(editingValueKey, formatted.ToString(), false);
            }
            else Set(editingValueKey, before + after, false);
        }
    }
}
