using System;
using System.Collections.Generic;

namespace PX86
{
    // Keys for the toolbar. None is set until the user picks one under Settings.
    internal sealed partial class DebuggerWindow
    {
        private const int WithCtrl = 0x100, WithShift = 0x200;
        private static readonly Icon[] HotkeyIcons =
        [
            Icon.Pause, Icon.Restart, Icon.Stop, Icon.Step, Icon.StepOver, Icon.StepOut, Icon.NextFrame,
            Icon.SaveStates, Icon.DumpMemory, Icon.DumpSelection, Icon.CaptureFrame, Icon.RecordFrame, Icon.Settings
        ];
        private readonly Dictionary<Icon, int> hotkeys = new();
        private Icon hotkeyAsked;
        private bool keyRepeats;

        // Pause and Resume are one button.
        private static Icon HotkeyOf(Icon icon) => icon == Icon.Play ? Icon.Pause : icon;
        private static string HotkeySetting(Icon icon) => "debugger_key_" + icon.ToString().ToLowerInvariant();

        private void LoadHotkeys()
        {
            hotkeys.Clear();
            foreach (Icon icon in HotkeyIcons)
                if (Settings.GetU32(HotkeySetting(icon)) is uint stored and not 0 && Refusal((int)stored) == null) hotkeys[icon] = (int)stored;
        }

        private void SetHotkey(Icon icon, int keys)
        {
            if (keys == 0) hotkeys.Remove(icon);
            else hotkeys[icon] = keys;
            Settings.SetValue(HotkeySetting(icon), (uint)keys);
        }

        private static string HotkeyName(int keys)
        {
            int key = keys & 0xff;
            return ((keys & WithCtrl) != 0 ? "Ctrl+" : "") + ((keys & WithShift) != 0 ? "Shift+" : "") +
                (key == 0x13 ? "Pause" : key >= 0x70 ? "F" + (key - 0x6F) : ((char)key).ToString());
        }

        // Why a key cannot be one: it has a use in this window already, or typing needs it.
        private static string? Refusal(int keys)
        {
            int key = keys & 0xff;
            if (key is 0x71 or 0x72 or 0x73 or 0x78) return $"F{key - 0x6F} already has a use in this window.";
            if (key == 0x13 || key is >= 0x70 and <= 0x87) return null;
            if (key is not (>= 0x30 and <= 0x39 or >= 0x41 and <= 0x5A) || (keys & WithCtrl) == 0) return "Use a function key, or Ctrl with a letter or digit.";
            return (char)key is 'A' or 'C' or 'F' or 'G' or 'V' or 'X' or 'Z' ? $"Ctrl+{(char)key} already has a use in this window." : null;
        }

        private string TipOf(Icon icon, string tip)
        {
            if (!hotkeys.TryGetValue(HotkeyOf(icon), out int keys)) return tip;
            int name = tip.IndexOf(':');
            return name < 0 ? $"{tip} ({HotkeyName(keys)})" : tip.Insert(name, $" ({HotkeyName(keys)})");
        }

        private void LayoutHotkeys()
        {
            AddText("Hotkeys", true);
            AddText("Click a field, then press the key. Esc cancels.");
            NextLine();
            List<(Icon Icon, string Name)> rows = new();
            int name = 0, field = TextWidth("Ctrl+Shift+F12", uiFont) + 22;
            foreach (var tool in Tools())
            {
                Icon icon = HotkeyOf(tool.Icon);
                if (icon == Icon.None) continue;
                string text = icon == Icon.Pause ? "Pause / Resume" : tool.Name;
                rows.Add((icon, text));
                name = Math.Max(name, TextWidth(text, uiFont) + 12);
            }
            foreach (var (icon, text) in rows)
            {
                bool set = hotkeys.TryGetValue(icon, out int keys), asked = hotkeyAsked == icon;
                int x = Flow(name + field + 52);
                controls.Add(new(Look.Text, Rect(x, flowY, name, 30), text, false, null));
                controls.Add(new(Look.Button, Rect(x + name, flowY, field, 30), asked ? "Press a key" : set ? HotkeyName(keys) : "None", asked, () => { hotkeyAsked = icon; Refresh(true); }));
                controls.Add(new(Look.Button, Rect(x + name + field + 4, flowY, 30, 30), "×", false, set ? () => { SetHotkey(icon, 0); Refresh(true); } : null));
            }
        }

        private void AnswerHotkey(int key, bool ctrl, bool shift)
        {
            if (key is 0x10 or 0x11 or 0x12 || keyRepeats) return; // held for the key that follows
            suppressChar = true;
            status = "";
            if (key != 0x1B)
            {
                int keys = key | (ctrl ? WithCtrl : 0) | (shift ? WithShift : 0);
                if (Refusal(keys) is { } reason) { status = reason; Refresh(true); return; }
                foreach (Icon other in HotkeyIcons)
                    if (other != hotkeyAsked && hotkeys.TryGetValue(other, out int used) && used == keys) SetHotkey(other, 0);
                SetHotkey(hotkeyAsked, keys);
            }
            hotkeyAsked = Icon.None;
            Refresh(true);
        }

        private bool PressHotkey(int key, bool ctrl, bool shift)
        {
            if (hotkeys.Count == 0) return false;
            int keys = key | (ctrl ? WithCtrl : 0) | (shift ? WithShift : 0);
            foreach (var tool in Tools())
            {
                if (tool.Icon == Icon.None || !hotkeys.TryGetValue(HotkeyOf(tool.Icon), out int set) || set != keys) continue;
                // Held down, only the steps go on.
                if (!tool.Can || keyRepeats && tool.Icon is not (Icon.Step or Icon.StepOver or Icon.StepOut or Icon.NextFrame)) return true;
                status = "";
                if (edit != Edit.None) LeaveEdit();
                tool.Act();
                return true;
            }
            return false;
        }
    }
}
