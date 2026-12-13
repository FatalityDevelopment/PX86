using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace PX86.Menus.ConsoleSettings
{
    // Shared, scrollable option controls. Console pages only declare their rows.
    public abstract partial class SettingsPage
    {
        private enum Kind { Section, Spacer, Subsection, Heading, Note, Toggle, Choice, Path, HexOverride, Slider, Number, Bindings, PositionedBindings, PartialStick, DualStickLevels, DualStickPartials, Key, Button, Dropdown, NumberPair, NumberToggle, ActionToggle, IPv4Override, TextField, EntryList, CheckList, ActionButtons, ScreenLayout }

        private sealed class Row
        {
            public Kind Type;
            public string Label = string.Empty;
            public string Key = string.Empty;
            public string AuxKey = string.Empty;
            public string RightKey = string.Empty;
            public string RightAuxKey = string.Empty;
            public string Hint = string.Empty;
            public string[] Options = [];
            public string[] DisabledOptions = [];
            public (bool Horizontal, bool Reversed)[] ScreenLayouts = [];
            public string[] GroupHeaders = [];
            public Func<string[]>? OptionsProvider;
            public (string Label, string Key)[] Bindings = [];
            public (string Label, string Key, int X, int Y)[] Positions = [];
            public Func<bool>? EnabledWhen;
            public Func<bool>? VisibleWhen;
            public Func<string>? Caption;
            public Action? Callback;
            public Action[] Actions = [];
            public Func<bool>[] ActionEnabled = [];
            public Func<(string First, string Second)[]>? ListItems;
            public Func<int>? SelectedIndex;
            public Action<int>? SelectItem;
            public bool FileNameOnly;
            public string ModeKey = string.Empty;
            public string DefaultFolder = string.Empty;
            public bool ExpansionPack;
            public int DefaultNumber;
            public int Maximum = 100;
            public int Top = -1;
            public int Height = 33;
        }

        private const uint MainText = 0x00F7F2EC;
        private const uint SecondaryText = 0x00CEBEAE;
        private const uint MutedText = 0x00938176;
        private const uint Accent = 0x00EFB06A;
        private const uint Divider = 0x00483B32;
        private const uint Field = 0x00302520;
        private const uint Selected = 0x00443931;
        private const uint ButtonFace = 0x004D3D2C;
        private const uint ButtonEdge = 0x007B6853;
        private const float InputX = 160;
        private static readonly UIRect ContentBounds = new(20, 46, 456, 373);
        private readonly List<Row> rows = new();
        private readonly List<Row> sections = new();
        private readonly Dictionary<string, string> defaults = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> values = new(StringComparer.Ordinal);
        private readonly HashSet<string> pending = new(StringComparer.Ordinal);
        private bool sectionTabs;
        private int selectedSection;
        private int scroll;
        private float displayedScroll;
        private int contentHeight;
        private Row? editing;
        private string editOriginal = string.Empty;
        private string editingValueKey = string.Empty;
        private Row? openDropdown;
        private int dropdownFirst;
        private bool dropdownScrollbarDragging;
        private float dropdownScrollbarGrab;
        private bool selectAll;
        private Row? capturing;
        private string captureKey = string.Empty;
        private readonly List<int> captureKeys = new();
        private long captureDeadline;
        private Row? dragging;
        private int draggingSide;
        private bool scrollbarDragging;
        private float scrollbarGrabOffset;
        private string notice = string.Empty;

        protected void Section(string title) => AddRow(new Row { Type = Kind.Section, Label = title, Height = 45 });
        protected void Spacer(int height) => AddRow(new Row { Type = Kind.Spacer, Height = Math.Max(0, height) });
        protected void UseSectionTabs() => sectionTabs = true;
        protected void Subsection(string title, Func<bool>? visible = null) => AddRow(new Row { Type = Kind.Subsection, Label = title, Height = 40, VisibleWhen = visible });
        protected void Heading(string title, Func<bool>? visible = null, string hint = "") => AddRow(new Row { Type = Kind.Heading, Label = title, Hint = hint, Height = 28, VisibleWhen = visible });
        protected void Note(string text, Func<bool>? visible = null) => AddRow(new Row { Type = Kind.Note, Label = text, Height = 24, VisibleWhen = visible });

        protected void Toggle(string key, string label, bool initial = false, Func<bool>? enabled = null, Func<bool>? visible = null, string hint = "")
        {
            Register(key, initial ? "1" : "0");
            AddRow(new Row { Type = Kind.Toggle, Key = key, Label = label, EnabledWhen = enabled, VisibleWhen = visible, Hint = hint });
        }

        protected void Choice(string key, string label, string initial, string[] options, Func<bool>? enabled = null, Func<bool>? visible = null, string[]? disabledOptions = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Choice, Key = key, Label = label, Options = options, DisabledOptions = disabledOptions ?? [], Height = StackChoices(options) ? 58 : 33, EnabledWhen = enabled, VisibleWhen = visible });
        }

        protected void ScreenLayout(string key, string label, string initial, string[] options,
            (bool Horizontal, bool Reversed)[] layouts)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.ScreenLayout, Key = key, Label = label,
                Options = options, ScreenLayouts = layouts, Height = 245 });
        }

        // Collapsed selector. Section headers are display-only; no value is written for them.
        protected void Dropdown(string key, string label, string initial, string[] options, string[]? headers = null, Func<bool>? enabled = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Dropdown, Key = key, Label = label, Options = options, GroupHeaders = headers ?? [], EnabledWhen = enabled });
        }

        protected void Dropdown(string key, string label, string initial, Func<string[]> options, string[]? headers = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Dropdown, Key = key, Label = label, OptionsProvider = options, GroupHeaders = headers ?? [] });
        }

        protected void Dropdown(string key, string label, string initial, Func<string[]> options, Action add, string addLabel, string listKey)
        {
            Register(key, initial);
            Register(listKey, string.Empty);
            AddRow(new Row { Type = Kind.Dropdown, Key = key, Label = label, OptionsProvider = options, Callback = add, Hint = addLabel });
        }

        protected void NumberPair(string leftKey, string rightKey, string label, int leftDefault, int rightDefault, Func<bool>? enabled = null)
        {
            Register(leftKey, leftDefault.ToString());
            Register(rightKey, rightDefault.ToString());
            AddRow(new Row { Type = Kind.NumberPair, Key = leftKey, AuxKey = rightKey, Label = label, EnabledWhen = enabled });
        }

        protected void NumberToggle(string numberKey, string enabledKey, string label, bool initial = false, string initialNumber = "")
        {
            Register(numberKey, initialNumber);
            Register(enabledKey, initial ? "1" : "0");
            AddRow(new Row { Type = Kind.NumberToggle, Key = numberKey, AuxKey = enabledKey, Label = label });
        }

        // Configure buttons are intentionally inactive until network configuration is implemented.
        protected void ActionToggle(string key, string label, bool initial, string button)
        {
            Register(key, initial ? "1" : "0");
            AddRow(new Row { Type = Kind.ActionToggle, Key = key, Label = label, Hint = button });
        }

        protected void IPv4Override(string key, string enabledKey, string label, Func<bool>? visible = null)
        {
            for (int i = 0; i < 4; i++) Register($"{key}.{i}", "0");
            Register(enabledKey, "0");
            AddRow(new Row { Type = Kind.IPv4Override, Key = key, AuxKey = enabledKey, Label = label, VisibleWhen = visible });
        }

        protected void TextField(string key, string label, string initial = "", Func<bool>? visible = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.TextField, Key = key, Label = label, VisibleWhen = visible });
        }

        // Shared selectable two-column list, using the same settings layout and scrolling.
        protected void EntryList(string firstColumn, string secondColumn, Func<(string First, string Second)[]> items,
            Func<int> selectedIndex, Action<int> selectItem)
        {
            AddRow(new Row { Type = Kind.EntryList, Label = firstColumn, Hint = secondColumn,
                ListItems = items, SelectedIndex = selectedIndex, SelectItem = selectItem });
        }

        // Native PX86-rendered checked list; the keys are stable console IDs.
        protected void CheckList(string label, (string Label, string Key)[] items)
        {
            foreach (var (_, key) in items) Register(key, "0");
            AddRow(new Row { Type = Kind.CheckList, Label = label, Bindings = items,
                Height = 33 + items.Length * 28 });
        }

        protected void SetCheckList(string label, (string Label, string Key)[] items)
        {
            Row? row = rows.Find(item => item.Type == Kind.CheckList && item.Label == label);
            if (row == null) return;
            foreach (var (_, key) in items) Register(key, "0");
            row.Bindings = items;
            row.Height = 33 + items.Length * 28;
            Layout();
        }

        protected void ActionButtons(string[] captions, Action[] actions, Func<bool>[] enabled, Func<bool>? visible = null)
        {
            AddRow(new Row { Type = Kind.ActionButtons, Options = captions, Actions = actions,
                ActionEnabled = enabled, VisibleWhen = visible });
        }

        protected void ClearSettingRows()
        {
            rows.Clear();
            sections.Clear();
            defaults.Clear();
            values.Clear();
            pending.Clear();
            editing = openDropdown = capturing = dragging = null;
            scroll = 0;
            displayedScroll = 0;
        }

        protected void FinishSettingsEdit() => FinishEdit(true);
        protected void DiscardPendingChanges() => pending.Clear();

        protected void ShowNotice(string message) => notice = message;

        protected void PathChoice(string key, string label, string modeKey = "", bool fileNameOnly = false, Func<bool>? enabled = null, Func<bool>? visible = null, bool expansionPack = false, string defaultFolder = "")
        {
            Register(key, string.Empty);
            AddRow(new Row { Type = Kind.Path, Key = key, Label = label, ModeKey = modeKey, FileNameOnly = fileNameOnly, EnabledWhen = enabled, VisibleWhen = visible, ExpansionPack = expansionPack,
                DefaultFolder = defaultFolder.Length == 0 ? string.Empty : ConsoleName == null
                    ? Path.Combine("Devices", "System", defaultFolder) : Path.Combine("Devices", "Consoles", ConsoleName, defaultFolder) });
        }

        protected void HexOverride(string key, string enabledKey, string label)
        {
            Register(key, string.Empty);
            Register(enabledKey, "0");
            AddRow(new Row { Type = Kind.HexOverride, Key = key, AuxKey = enabledKey, Label = label });
        }

        protected void Slider(string key, string label, int initial, int maximum = 100, Func<bool>? enabled = null, Func<bool>? visible = null)
        {
            Register(key, initial.ToString());
            AddRow(new Row { Type = Kind.Slider, Key = key, Label = label, DefaultNumber = initial, Maximum = maximum, EnabledWhen = enabled, VisibleWhen = visible });
        }

        protected void Number(string key, string label, ulong initial = 0)
        {
            Register(key, initial.ToString());
            AddRow(new Row { Type = Kind.Number, Key = key, Label = label });
        }

        protected void Bindings(Func<bool> visible, params (string Label, string Key)[] bindings)
        {
            foreach (var binding in bindings) Register(binding.Key, string.Empty);
            AddRow(new Row { Type = Kind.Bindings, Bindings = bindings, VisibleWhen = visible, Height = 34 });
        }

        // Positions are relative to the content pane; each key has a compact caption and field.
        protected void PositionedBindings(Func<bool> visible, int height, params (string Label, string Key, int X, int Y)[] bindings)
        {
            foreach (var binding in bindings) Register(binding.Key, string.Empty);
            AddRow(new Row { Type = Kind.PositionedBindings, Positions = bindings, VisibleWhen = visible, Height = height });
        }

        protected void PartialStick(string key, string levelKey, Func<bool> visible)
        {
            Register(key, string.Empty);
            Register(levelKey, "50");
            AddRow(new Row { Type = Kind.PartialStick, Label = "Partial Input (hold)", Key = key, AuxKey = levelKey, Maximum = 100, DefaultNumber = 50, VisibleWhen = visible });
        }

        protected void DualStickLevels(string leftKey, string rightKey, Func<bool> visible)
        {
            Register(leftKey, "100");
            Register(rightKey, "100");
            AddRow(new Row { Type = Kind.DualStickLevels, Key = leftKey, RightKey = rightKey, VisibleWhen = visible, Maximum = 100, Height = 61 });
        }

        protected void DualStickPartials(string leftKey, string leftLevelKey, string rightKey, string rightLevelKey, Func<bool> visible)
        {
            Register(leftKey, string.Empty);
            Register(rightKey, string.Empty);
            Register(leftLevelKey, "50");
            Register(rightLevelKey, "50");
            AddRow(new Row { Type = Kind.DualStickPartials, Key = leftKey, AuxKey = leftLevelKey, RightKey = rightKey,
                RightAuxKey = rightLevelKey, VisibleWhen = visible, Maximum = 100, Height = 69 });
        }

        protected void Key(string key, string label, string initial, Func<bool>? enabled = null, Func<bool>? visible = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Key, Key = key, Label = label, EnabledWhen = enabled, VisibleWhen = visible });
        }

        protected void Button(string label, string caption, Action callback, Func<bool>? enabled = null, Func<string>? captionWhen = null)
        {
            AddRow(new Row { Type = Kind.Button, Label = label, Options = [caption], Callback = callback, EnabledWhen = enabled, Caption = captionWhen });
        }

        protected bool IsOn(string key) => Value(key) == "1";
        protected bool Is(string key, string value) => string.Equals(Value(key), value, StringComparison.Ordinal);
        protected string Value(string key) => values.TryGetValue(key, out string? result) ? result : defaults.GetValueOrDefault(key, string.Empty);

        protected void Set(string key, string value, bool save = true)
        {
            values[key] = value;
            if (save)
            {
                pending.Add(key);
                AfterChange(key);
            }
        }

        protected virtual void AfterChange(string key) { }

        private void Register(string key, string initial)
        {
            if (!defaults.TryAdd(key, initial)) throw new ArgumentException($"Duplicate console setting key '{key}'.");
            values[key] = initial;
        }

        private void AddRow(Row row)
        {
            rows.Add(row);
            if (row.Type == Kind.Section) sections.Add(row);
        }

        public virtual void OnSelected() => LoadSettings(string.Empty);

        // The owning page supplies its configuration text; no defaults live here.
        protected void LoadSettings(string settingsText)
        {
            string[] keys = defaults.Keys.ToArray();
            string path = ConsoleName == null
                ? Path.Combine(AppContext.BaseDirectory, "Devices", "System", "Settings.cfg")
                : Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, "Settings.cfg");
            string?[] fallback = global::PX86.Settings.GetValuesFromString(keys, settingsText);
            string?[] stored = File.Exists(path) ? global::PX86.Settings.GetValues(keys, ConsoleName) : fallback;
            pending.Clear();
            for (int i = 0; i < keys.Length; i++)
                values[keys[i]] = stored[i] ?? fallback[i] ?? defaults[keys[i]];

            openDropdown = null;
            scroll = 0;
            displayedScroll = 0;
            selectedSection = 0;
            editing = capturing = dragging = null;
            captureKeys.Clear();
            scrollbarDragging = false;
            notice = string.Empty;
            Layout();
        }

        // Overlay buttons explicitly commit or discard, whereas the normal menu
        // retains its original save-on-deselection behavior.
        internal bool FpsLimiterEnabled => Value("fps_limiter_enabled") != "0";

        internal bool ApplyOverlaySettings()
        {
            OnDeselected();
            return pending.Count == 0;
        }
        internal void CancelOverlaySettings() => OnSelected();

        public virtual void OnDeselected()
        {
            FinishEdit(true);
            openDropdown = null;
            capturing = dragging = null;
            captureKeys.Clear();
            scrollbarDragging = false;
            if (pending.Count == 0) return;
            Dictionary<string, string> updates = new(StringComparer.Ordinal);
            foreach (string key in pending) updates.Add(key, values[key]);
            if (global::PX86.Settings.SetValues(updates, ConsoleName)) { pending.Clear(); notice = string.Empty; }
            else notice = ConsoleName == null ? "Unable to save system settings." : "Unable to save console settings.";
        }

        private bool Visible(Row row) => row.VisibleWhen?.Invoke() ?? true;
        private bool Enabled(Row row) => row.EnabledWhen?.Invoke() ?? true;

        private void Layout()
        {
            int top = 1;
            int section = -1;
            foreach (Row row in rows)
            {
                if (row.Type == Kind.Section) section++;
                if (!Visible(row) || (sectionTabs && section != selectedSection)) { row.Top = -1; continue; }
                if (row.Type == Kind.EntryList)
                    row.Height = 33 + (row.ListItems?.Invoke().Length ?? 0) * 24;
                row.Top = top;
                top += row.Height;
            }
            contentHeight = top + 8;
            int maximum = Math.Max(0, contentHeight - (int)ContentBounds.Height);
            scroll = Math.Clamp(scroll, 0, maximum);
            displayedScroll = Math.Clamp(displayedScroll, 0, maximum);
        }

        // The target changes on wheel/section input; only the rendered position
        // eases toward it. Scrollbar drags update both positions immediately.
        public virtual void OnSettingsAnimationFrame(double deltaSeconds)
        {
            float distance = scroll - displayedScroll;
            if (Math.Abs(distance) < 0.1f) { displayedScroll = scroll; return; }
            float blend = (float)(1.0 - Math.Exp(-Math.Clamp(deltaSeconds, 0.0, 0.1) * 22.0));
            displayedScroll += distance * blend;
            if (Math.Abs(scroll - displayedScroll) < 0.1f) displayedScroll = scroll;
        }

        public virtual void DrawSettings(UIRenderContext canvas)
        {
            CompleteCaptureIfExpired();
            Layout();
            int clip = canvas.PushClip(ContentBounds);
            foreach (Row row in rows)
            {
                if (row.Top < 0) continue;
                float y = ContentBounds.Y + row.Top - displayedScroll;
                if (y + row.Height < ContentBounds.Y || y > ContentBounds.Y + ContentBounds.Height) continue;
                DrawRow(canvas, row, y, Enabled(row));
            }
            canvas.PopClip(clip);
            DrawScrollBar(canvas);
            DrawSections(canvas);
            if (notice.Length > 0) canvas.DrawText(notice, new UIRect(494, 363, 123, 19), 9, false, Accent, true);
        }

        // Drawn after the settings frame so a selector is not clipped to its source row.
        public void DrawSettingsOverlay(UIRenderContext canvas)
        {
            if (openDropdown == null) return;
            Row row = openDropdown;
            string[] options = DropOptions(row);
            if (row.Top < 0 || options.Length == 0) { openDropdown = null; return; }
            UIRect bounds = DropdownPopupBounds(row, options.Length);
            canvas.Fill(bounds, Field, 5);
            canvas.DrawLine(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y, Accent);
            canvas.DrawLine(bounds.X, bounds.Y + bounds.Height - 1, bounds.X + bounds.Width, bounds.Y + bounds.Height - 1, Divider);
            int clip = canvas.PushClip(bounds);
            for (int index = dropdownFirst; index < Math.Min(options.Length, dropdownFirst + 7); index++)
            {
                float y = bounds.Y + (index - dropdownFirst) * 25;
                bool header = Array.IndexOf(row.GroupHeaders, options[index]) >= 0;
                bool selected = !header && Is(row.Key, options[index]);
                if (selected) canvas.Tint(new UIRect(bounds.X + 2, y + 1, bounds.Width - 4, 23), Accent, 63);
                string name = DropdownCaption(options[index]);
                canvas.DrawText(header ? name : "  " + name, new UIRect(bounds.X + 7, y + 3, bounds.Width - 14, 20), header ? 11 : 10, header,
                    header ? Accent : selected ? MainText : SecondaryText, true);
            }
            canvas.PopClip(clip);
            if (options.Length > 7)
            {
                float track = bounds.Height - 8;
                float thumb = Math.Max(15, track * 7 / options.Length);
                float pos = dropdownFirst * (track - thumb) / (options.Length - 7);
                canvas.Fill(new UIRect(bounds.X + bounds.Width - 13, bounds.Y + 2, 11, bounds.Height - 4), Divider, 2);
                canvas.Fill(new UIRect(bounds.X + bounds.Width - 12, bounds.Y + 4 + pos, 9, thumb), Accent, 2);
            }
        }

        private static string DropdownCaption(string value) =>
            value == "Default" || !Path.IsPathRooted(value) ? value : Path.GetFileName(value);

        private static string[] DropOptions(Row row) => row.OptionsProvider?.Invoke() ?? row.Options;

        private static UIRect DropdownFieldBounds(Row row, float y) =>
            new(InputX, y + 4, row.Callback == null ? 303 : 225, 25);

        private UIRect DropdownPopupBounds(Row row, int count)
        {
            float y = ContentBounds.Y + row.Top - displayedScroll;
            float height = Math.Min(count, 7) * 25;
            float top = y + 31;
            if (top + height > ContentBounds.Y + ContentBounds.Height) top = y - height - 2;
            top = Math.Clamp(top, ContentBounds.Y, ContentBounds.Y + ContentBounds.Height - height);
            return new UIRect(InputX, top, row.Callback == null ? 303 : 225, height);
        }

        private void OpenDropdown(Row row)
        {
            openDropdown = row;
            dropdownScrollbarDragging = false;
            string[] options = DropOptions(row);
            int selected = Array.IndexOf(options, Value(row.Key));
            dropdownFirst = Math.Clamp(selected - 4, 0, Math.Max(0, options.Length - 7));
        }

        private void DrawRow(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            uint ink = enabled ? SecondaryText : MutedText;
            switch (row.Type)
            {
                case Kind.Spacer:
                    return;
                case Kind.Section:
                    // Main dividers separate sections; the first section has nothing above it to separate.
                    if (!sectionTabs && row != sections[0]) canvas.DrawLine(31, y + 8, 459, y + 8, Divider);
                    canvas.DrawText(row.Label.ToUpperInvariant(), new UIRect(36, y + 12, 419, 23), 14, true, MainText, true);
                    return;
                case Kind.Subsection:
                    // Subsections are headings within a section, not section boundaries.
                    canvas.DrawText(row.Label, new UIRect(42, y + 9, 415, 22), 12, false, MainText, true);
                    return;
                case Kind.Heading:
                    canvas.DrawText(row.Label, new UIRect(51, y + 5, 403, 19), 11, false, SecondaryText, true);
                    if (row.Hint.Length > 0)
                        canvas.DrawText(row.Hint, new UIRect(159, y + 5, 295, 19), 9, false, MutedText, true);
                    return;
                case Kind.Note:
                    canvas.DrawText(row.Label, new UIRect(51, y + 3, 403, 18), 10, false, MutedText, true);
                    return;
                case Kind.EntryList:
                    DrawEntryList(canvas, row, y);
                    return;
                case Kind.CheckList:
                    canvas.DrawText(row.Label, new UIRect(51, y + 6, 390, 20), 11, false, SecondaryText, true);
                    for (int i = 0; i < row.Bindings.Length; i++)
                    {
                        float itemY = y + 33 + i * 28;
                        DrawCheck(canvas, new UIRect(66, itemY + 4, 16, 16), IsOn(row.Bindings[i].Key), enabled);
                        canvas.DrawText(row.Bindings[i].Label, new UIRect(91, itemY + 2, 346, 22), 11, false,
                            enabled ? SecondaryText : MutedText, true);
                    }
                    return;
                case Kind.ScreenLayout:
                    DrawScreenLayouts(canvas, row, y, enabled);
                    return;
                case Kind.ActionButtons:
                    DrawActionButtons(canvas, row, y, enabled);
                    return;
                case Kind.Bindings:
                    DrawBindings(canvas, row, y, ink);
                    return;
                case Kind.PositionedBindings:
                    DrawPositionedBindings(canvas, row, y, ink);
                    return;
                case Kind.PartialStick:
                    DrawPartialStick(canvas, row, y, enabled);
                    return;
                case Kind.DualStickLevels:
                    DrawDualStickLevels(canvas, row, y, enabled);
                    return;
                case Kind.DualStickPartials:
                    DrawDualStickPartials(canvas, row, y, enabled);
                    return;
            }

            if (row.Type == Kind.HexOverride)
            {
                canvas.DrawTextRight(row.Label + ":", new UIRect(28, y + 6, 124, 23), 11, false, ink);
                string hex = Value(row.Key);
                if (hex.Length == 0 && editing != row) hex = "XX-XX-XX-XX-XX-XX-XX-XX";
                DrawField(canvas, new UIRect(InputX, y + 4, 215, 25), editing == row && selectAll ? "" : hex, editing == row, enabled, 10);
                DrawCheck(canvas, new UIRect(384, y + 9, 16, 16), IsOn(row.AuxKey), enabled);
                canvas.DrawText("Enabled", new UIRect(404, y + 6, 51, 22), 10, false, ink, true);
                return;
            }
            int labelFont = row.Label.Length >= 20 ? 9 : row.Label.Length >= 17 ? 10 : 11;
            if (row.Label.Length > 0)
                canvas.DrawTextRight(row.Label + ":", new UIRect(28, y + 6, 124, 23), labelFont, false, ink);
            switch (row.Type)
            {
                case Kind.Toggle:
                    DrawCheck(canvas, new UIRect(164, y + 9, 16, 16), IsOn(row.Key), enabled);
                    canvas.DrawText("Enabled", new UIRect(186, y + 6, 68, 22), 11, false, ink, true);
                    if (row.Hint.Length > 0)
                        canvas.DrawText(row.Hint, new UIRect(249, y + 6, 215, 22), 9, false, MutedText, true);
                    break;
                case Kind.Choice:
                    DrawChoices(canvas, row, y, enabled);
                    break;
                case Kind.Path:
                    DrawField(canvas, new UIRect(InputX, y + 4, 268, 25), PathCaption(row), false, enabled);
                    DrawSmallButton(canvas, new UIRect(433, y + 4, 30, 25), "...", enabled);
                    break;
                case Kind.Slider:
                    DrawSlider(canvas, row, y, enabled);
                    break;
                case Kind.Number:
                    DrawField(canvas, new UIRect(InputX, y + 4, 129, 25), editing == row && selectAll ? "" : Value(row.Key), editing == row, enabled);
                    break;
                case Kind.NumberPair:
                    DrawField(canvas, new UIRect(InputX, y + 4, 102, 25), editing == row && editingValueKey == row.Key && selectAll ? "" : Value(row.Key), editing == row && editingValueKey == row.Key, enabled);
                    canvas.DrawText("x", new UIRect(267, y + 6, 15, 20), 11, false, ink);
                    DrawField(canvas, new UIRect(286, y + 4, 102, 25), editing == row && editingValueKey == row.AuxKey && selectAll ? "" : Value(row.AuxKey), editing == row && editingValueKey == row.AuxKey, enabled);
                    break;
                case Kind.IPv4Override:
                    for (int i = 0; i < 4; i++)
                    {
                        string octet = $"{row.Key}.{i}";
                        float x = 160 + i * 51;
                        DrawField(canvas, new UIRect(x, y + 4, 39, 25), editing == row && editingValueKey == octet && selectAll ? "" : Value(octet), editing == row && editingValueKey == octet, enabled, 10, centerText: true);
                        if (i != 3) canvas.DrawText(".", new UIRect(x + 42, y + 6, 9, 22), 12, true, ink);
                    }
                    DrawCheck(canvas, new UIRect(371, y + 9, 16, 16), IsOn(row.AuxKey), enabled);
                    canvas.DrawText("Enabled", new UIRect(392, y + 6, 72, 22), 10, false, ink, true);
                    break;
                case Kind.TextField:
                    DrawField(canvas, new UIRect(InputX, y + 4, 303, 25), editing == row && selectAll ? "" : Value(row.Key), editing == row, enabled, 10);
                    break;
                case Kind.NumberToggle:
                    DrawField(canvas, new UIRect(InputX, y + 4, 115, 25), editing == row && selectAll ? "" : Value(row.Key), editing == row, enabled);
                    DrawCheck(canvas, new UIRect(293, y + 9, 16, 16), IsOn(row.AuxKey), enabled);
                    canvas.DrawText("Enabled", new UIRect(316, y + 6, 71, 22), 11, false, ink, true);
                    break;
                case Kind.ActionToggle:
                    DrawSmallButton(canvas, new UIRect(InputX, y + 4, 113, 25), row.Hint, false);
                    DrawCheck(canvas, new UIRect(287, y + 9, 16, 16), IsOn(row.Key), enabled);
                    canvas.DrawText("Enabled", new UIRect(310, y + 6, 71, 22), 11, false, ink, true);
                    break;
                case Kind.Dropdown:
                    DrawField(canvas, DropdownFieldBounds(row, y), DropdownCaption(Value(row.Key)), openDropdown == row, enabled);
                    UIRect field = DropdownFieldBounds(row, y);
                    canvas.DrawText("▼", new UIRect(field.X + field.Width - 23, y + 7, 18, 19), 9, false, enabled ? Accent : MutedText);
                    if (row.Callback != null) DrawSmallButton(canvas, new UIRect(393, y + 4, 70, 25), row.Hint, enabled);
                    break;
                case Kind.Key:
                    DrawField(canvas, new UIRect(InputX, y + 4, 112, 25), CaptureCaption(row, row.Key), capturing == row, enabled, 10, centerText: true);
                    break;
                case Kind.Button:
                    DrawSmallButton(canvas, new UIRect(InputX, y + 4, 120, 25), row.Caption?.Invoke() ?? row.Options[0], enabled);
                    break;
            }
        }

        private static void DrawEntryList(UIRenderContext canvas, Row row, float y)
        {
            (string First, string Second)[] items = row.ListItems?.Invoke() ?? [];
            canvas.Fill(new UIRect(51, y + 1, 412, row.Height - 4), Field, 3);
            canvas.DrawText(row.Label, new UIRect(58, y + 5, 242, 19), 10, true, Accent, true);
            canvas.DrawText(row.Hint, new UIRect(301, y + 5, 155, 19), 10, true, Accent, true);
            canvas.DrawLine(55, y + 26, 458, y + 26, Divider);
            for (int index = 0; index < items.Length; index++)
            {
                float itemY = y + 28 + index * 24;
                bool selected = row.SelectedIndex?.Invoke() == index;
                if (selected) canvas.Tint(new UIRect(54, itemY, 406, 23), Accent, 68);
                canvas.DrawText(items[index].First, new UIRect(58, itemY + 2, 239, 20), 10, false,
                    selected ? MainText : SecondaryText, true);
                canvas.DrawText(items[index].Second, new UIRect(301, itemY + 2, 157, 20), 10, false,
                    selected ? MainText : SecondaryText, true);
            }
        }

        private static UIRect ActionButtonBounds(float y, int count, int index)
        {
            float width = (303f - (count - 1) * 8) / count;
            return new UIRect(InputX + index * (width + 8), y + 4, width, 25);
        }

        private static UIRect ScreenLayoutBounds(float y, int index) =>
            new(51 + (index % 2) * 207, y + 29 + (index / 2) * 106, 199, 100);

        private void DrawScreenLayouts(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            canvas.DrawText(row.Label, new UIRect(51, y + 3, 403, 23), 11, false,
                enabled ? SecondaryText : MutedText, true);

            for (int i = 0; i < row.Options.Length; i++)
            {
                UIRect tile = ScreenLayoutBounds(y, i);
                bool selected = Value(row.Key) == row.Options[i];
                uint edge = selected && enabled ? Accent : Divider;
                canvas.Fill(tile, selected ? Selected : Field, 5);
                canvas.DrawLine(tile.X + 2, tile.Y + 2, tile.X + tile.Width - 2, tile.Y + 2, edge, 2);
                canvas.DrawLine(tile.X + 2, tile.Y + tile.Height - 2, tile.X + tile.Width - 2, tile.Y + tile.Height - 2, edge, 2);
                canvas.DrawLine(tile.X + 2, tile.Y + 2, tile.X + 2, tile.Y + tile.Height - 2, edge, 2);
                canvas.DrawLine(tile.X + tile.Width - 2, tile.Y + 2, tile.X + tile.Width - 2, tile.Y + tile.Height - 2, edge, 2);

                var (horizontal, reversed) = row.ScreenLayouts[i];
                // Each screen keeps its native 4:3 proportions in every preview.
                const float width = 44, height = 33, gap = 4;
                float totalWidth = horizontal ? width * 2 + gap : width;
                float totalHeight = horizontal ? height : height * 2 + gap;
                float x = tile.X + (tile.Width - totalWidth) * 0.5f;
                float top = tile.Y + (tile.Height - totalHeight) * 0.5f;
                for (int screen = 0; screen < 2; screen++)
                {
                    UIRect monitor = new(x + (horizontal ? screen * (width + gap) : 0),
                        top + (horizontal ? 0 : screen * (height + gap)), width, height);
                    canvas.Fill(monitor, selected && enabled ? Accent : ButtonEdge, 3);
                    UIRect display = new(monitor.X + 2, monitor.Y + 2, monitor.Width - 4, monitor.Height - 4);
                    canvas.Fill(display, selected ? Selected : Field, 2);
                    canvas.DrawText((reversed ? 2 - screen : screen + 1).ToString(), display, 15, true,
                        enabled ? MainText : MutedText);
                }
            }
        }

        private static void DrawActionButtons(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            for (int index = 0; index < row.Options.Length; index++)
                DrawSmallButton(canvas, ActionButtonBounds(y, row.Options.Length, index), row.Options[index],
                    enabled && (index >= row.ActionEnabled.Length || row.ActionEnabled[index]()));
        }

        private void DrawBindings(UIRenderContext canvas, Row row, float y, uint ink)
        {
            int count = row.Bindings.Length;
            if (count == 0) return;
            float width = 432f / count;
            for (int i = 0; i < count; i++)
            {
                var binding = row.Bindings[i];
                float x = 29 + i * width;
                canvas.DrawTextRight(binding.Label + ":", new UIRect(x, y + 6, width * 0.49f - 5, 22), 10, false, ink);
                UIRect keyRect = BindingField(row, y, i);
                DrawField(canvas, keyRect, CaptureCaption(row, binding.Key), capturing == row && captureKey == binding.Key, true, centerText: true);
            }
        }

        private static UIRect PositionField(Row row, float y, int index) =>
            new(ContentBounds.X + row.Positions[index].X, y + row.Positions[index].Y + 14, 64, 23);

        private void DrawPositionedBindings(UIRenderContext canvas, Row row, float y, uint ink)
        {
            for (int i = 0; i < row.Positions.Length; i++)
            {
                var (label, key, x, offsetY) = row.Positions[i];
                canvas.DrawText(label, new UIRect(ContentBounds.X + x, y + offsetY, 64, 14), 10, false, ink);
                UIRect field = PositionField(row, y, i);
                string caption = CaptureCaption(row, key);
                DrawField(canvas, field, caption, capturing == row && captureKey == key, true, caption.Length > 9 ? 8 : 10, centerText: true);
            }
        }

        private void DrawPartialStick(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            uint ink = enabled ? SecondaryText : MutedText;
            canvas.DrawText("Partial Input (hold):", new UIRect(29, y + 6, 125, 23), 10, false, ink, true);
            DrawField(canvas, new UIRect(InputX, y + 4, 112, 25), CaptureCaption(row, row.Key), capturing == row, enabled, 10, centerText: true);
            int level = int.TryParse(Value(row.AuxKey), out int n) ? Math.Clamp(n, 0, 100) : 50;
            canvas.Fill(new UIRect(288, y + 15, 118, 4), Divider, 2);
            canvas.Fill(new UIRect(288, y + 15, 118f * level / 100, 4), enabled ? Accent : MutedText, 2);
            canvas.Fill(new UIRect(283 + 118f * level / 100, y + 10, 12, 14), enabled ? Accent : MutedText, 5);
            canvas.DrawTextRight($"{level}%", new UIRect(414, y + 5, 48, 23), 10, false, ink);
        }

        private static float StickGroupX(int side) => ContentBounds.X + 10 + side * 228;
        private static UIRect StickLevelBounds(float y, int side) => new(StickGroupX(side) + 73, y + 30, 93, 21);
        private static UIRect StickPartialKeyBounds(float y, int side) => new(StickGroupX(side) + 1, y + 31, 64, 23);
        private static UIRect StickPartialLevelBounds(float y, int side) => new(StickGroupX(side) + 79, y + 31, 83, 23);

        private void DrawDualStickLevels(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            uint ink = enabled ? SecondaryText : MutedText;
            for (int side = 0; side < 2; side++)
            {
                float x = StickGroupX(side);
                canvas.DrawText(side == 0 ? "Left Analog Stick" : "Right Analog Stick", new UIRect(x, y + 2, 208, 21), 12, false, ink);
                canvas.DrawText("Input Level:", new UIRect(x, y + 29, 73, 22), 10, false, ink, true);
                int value = StickValue(side == 0 ? row.Key : row.RightKey, 100);
                DrawCompactStickSlider(canvas, StickLevelBounds(y, side), value, enabled);
                canvas.DrawTextRight($"{value}%", new UIRect(x + 169, y + 29, 39, 22), 10, false, ink);
            }
        }

        private void DrawDualStickPartials(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            uint ink = enabled ? SecondaryText : MutedText;
            for (int side = 0; side < 2; side++)
            {
                float x = StickGroupX(side);
                string key = side == 0 ? row.Key : row.RightKey;
                string levelKey = side == 0 ? row.AuxKey : row.RightAuxKey;
                canvas.DrawText("Partial Input (hold)", new UIRect(x, y + 3, 208, 21), 10, false, ink);
                string caption = CaptureCaption(row, key);
                DrawField(canvas, StickPartialKeyBounds(y, side), caption, capturing == row && captureKey == key, enabled,
                    caption.Length > 9 ? 8 : 10, centerText: true);
                int value = StickValue(levelKey, 50);
                DrawCompactStickSlider(canvas, StickPartialLevelBounds(y, side), value, enabled);
                canvas.DrawTextRight($"{value}%", new UIRect(x + 169, y + 31, 39, 23), 10, false, ink);
            }
        }

        private int StickValue(string key, int initial) => int.TryParse(Value(key), out int value) ? Math.Clamp(value, 0, 100) : initial;

        private static void DrawCompactStickSlider(UIRenderContext canvas, UIRect bounds, int value, bool enabled)
        {
            float trackLength = bounds.Width - 10;
            float progress = trackLength * value / 100;
            float y = bounds.Y + bounds.Height * 0.5f;
            canvas.Fill(new UIRect(bounds.X + 5, y - 2, trackLength, 4), Divider, 2);
            canvas.Fill(new UIRect(bounds.X + 5, y - 2, progress, 4), enabled ? Accent : MutedText, 2);
            canvas.Fill(new UIRect(bounds.X + progress, y - 7, 10, 14), enabled ? Accent : MutedText, 5);
        }

        private static void DrawField(UIRenderContext canvas, UIRect bounds, string caption, bool focused, bool enabled, int fontSize = 11, bool centerText = false)
        {
            canvas.Fill(bounds, focused ? Selected : Field, 5);
            canvas.DrawLine(bounds.X + 3, bounds.Y + bounds.Height - 2, bounds.X + bounds.Width - 3, bounds.Y + bounds.Height - 2,
                focused ? Accent : Divider);
            canvas.DrawText(caption, new UIRect(bounds.X + 6, bounds.Y + 2, bounds.Width - 12, bounds.Height - 4), fontSize, false,
                enabled ? MainText : MutedText, !centerText);
        }

        private static void DrawSmallButton(UIRenderContext canvas, UIRect bounds, string caption, bool enabled)
        {
            canvas.Fill(bounds, enabled ? ButtonFace : Field, 4);
            uint edge = enabled ? ButtonEdge : Divider;
            canvas.DrawLine(bounds.X + 1, bounds.Y + 1, bounds.X + bounds.Width - 2, bounds.Y + 1, edge);
            canvas.DrawLine(bounds.X + 1, bounds.Y + 1, bounds.X + 1, bounds.Y + bounds.Height - 2, edge);
            canvas.DrawLine(bounds.X + 1, bounds.Y + bounds.Height - 2, bounds.X + bounds.Width - 2, bounds.Y + bounds.Height - 2, Divider);
            canvas.DrawLine(bounds.X + bounds.Width - 2, bounds.Y + 1, bounds.X + bounds.Width - 2, bounds.Y + bounds.Height - 2, Divider);
            canvas.DrawText(caption, bounds, 11, false, enabled ? MainText : MutedText);
        }

        private static void DrawCheck(UIRenderContext canvas, UIRect bounds, bool value, bool enabled)
        {
            if (canvas.NeutralColors)
            {
                uint border = enabled ? 0x00D8D8D8u : 0x00777777u;
                canvas.Fill(bounds, value && enabled ? 0x00B8B8B8u : 0x00242424u, 3);
                canvas.DrawLine(bounds.X, bounds.Y, bounds.X + bounds.Width, bounds.Y, border, 1.5f);
                canvas.DrawLine(bounds.X, bounds.Y + bounds.Height, bounds.X + bounds.Width, bounds.Y + bounds.Height, border, 1.5f);
                canvas.DrawLine(bounds.X, bounds.Y, bounds.X, bounds.Y + bounds.Height, border, 1.5f);
                canvas.DrawLine(bounds.X + bounds.Width, bounds.Y, bounds.X + bounds.Width, bounds.Y + bounds.Height, border, 1.5f);
                if (value) canvas.DrawText("✓", bounds, 11, true, enabled ? 0x00151515u : 0x00B8B8B8u);
                return;
            }
            canvas.Fill(bounds, value && enabled ? Accent : Field, 4);
            if (value) canvas.DrawText("✓", bounds, 11, true, enabled ? 0x001F140Du : MutedText);
        }

        private static bool StackChoices(string[] options) =>
            options.Length > 0 && (options.Any(option => option.Length > 17) || options.Sum(option => option.Length) > 29);

        private static UIRect ChoiceBounds(Row row, float y, int index)
        {
            if (StackChoices(row.Options)) return new UIRect(InputX, y + 4 + index * 27, 303, 24);
            float width = 303f / row.Options.Length;
            return new UIRect(InputX + index * width, y + 4, width, 25);
        }

        private static UIRect BindingField(Row row, float y, int index)
        {
            float width = 432f / row.Bindings.Length;
            return new UIRect(29 + index * width + width * 0.49f, y + 4, width * 0.49f - 3, 25);
        }

        private void DrawChoices(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            if (row.Options.Length == 0) return;
            for (int i = 0; i < row.Options.Length; i++)
            {
                UIRect rect = ChoiceBounds(row, y, i);
                bool chosen = Is(row.Key, row.Options[i]);
                bool selectable = enabled && Array.IndexOf(row.DisabledOptions, row.Options[i]) < 0;
                uint color = !selectable ? MutedText : chosen ? Accent : SecondaryText;
                canvas.DrawRing(rect.X + 8, rect.Y + 12, 5.5f, color, 1);
                if (chosen) canvas.Fill(new UIRect(rect.X + 5, rect.Y + 9, 6, 6), color, 3);
                canvas.DrawText(row.Options[i], new UIRect(rect.X + 20, rect.Y + 1, rect.Width - 21, 22), 11, false,
                    !selectable ? MutedText : chosen ? MainText : SecondaryText, true);
            }
        }

        private void DrawSlider(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            int val = int.TryParse(Value(row.Key), out int n) ? Math.Clamp(n, 0, row.Maximum) : row.DefaultNumber;
            canvas.Fill(new UIRect(166, y + 15, 235, 4), Divider, 2);
            canvas.Fill(new UIRect(166, y + 15, 235f * val / row.Maximum, 4), enabled ? Accent : MutedText, 2);
            canvas.Fill(new UIRect(161 + 235f * val / row.Maximum, y + 10, 12, 14), enabled ? Accent : MutedText, 5);
            canvas.DrawTextRight($"{val}%", new UIRect(412, y + 5, 50, 23), 11, false, enabled ? MainText : MutedText);
        }

        private string PathCaption(Row row)
        {
            string path = Value(row.Key);
            if (string.IsNullOrWhiteSpace(path)) return "(not set)";

            string display = path;
            if (row.FileNameOnly)
                display = Path.GetFileNameWithoutExtension(path);
            else
            {
                // Keep the saved path intact; shorten only its on-screen caption.
                string basePath = Path.GetFullPath(ConsoleName == null
                    ? Path.Combine(AppContext.BaseDirectory, "Devices", "System")
                    : Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName));
                string chosenPath = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path));
                string relative = Path.GetRelativePath(basePath, chosenPath);
                if (relative != "." && relative != ".." && !Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    display = "\\" + relative.Replace('/', '\\');
            }
            return display.Length > 36 ? "…" + display[^35..] : display;
        }

        private void DrawScrollBar(UIRenderContext canvas)
        {
            if (contentHeight <= ContentBounds.Height) return;
            float top = ContentBounds.Y;
            float height = ContentBounds.Height;
            float thumbHeight = ScrollThumbHeight();
            float thumbY = top + displayedScroll * (height - thumbHeight) / (contentHeight - height);
            canvas.Fill(new UIRect(477, top, 3, height), Divider, 1);
            canvas.Fill(new UIRect(476, thumbY, 5, thumbHeight), Accent, 3);
        }

        private float ScrollThumbHeight() => Math.Max(27, ContentBounds.Height * ContentBounds.Height / contentHeight);

        private void DrawSections(UIRenderContext canvas)
        {
            for (int i = 0; i < sections.Count; i++)
            {
                Row section = sections[i];
                float top = 52 + i * 29;
                bool active = sectionTabs ? i == selectedSection :
                    section.Top >= 0 && section.Top <= displayedScroll + 30 && (i + 1 == sections.Count || sections[i + 1].Top > displayedScroll + 30);
                if (active) canvas.Tint(new UIRect(493, top, 122, 26), Accent, 43);
                string sidebarLabel = section.Label == "Advanced Settings" ? "Advanced" : section.Label;
                canvas.DrawText(sidebarLabel, new UIRect(500, top + 2, 112, 22), 11, active, active ? MainText : SecondaryText, true);
            }
        }

        public virtual bool OnSettingsPointerDown(UIRenderContext canvas, int x, int y)
        {
            if (openDropdown != null)
            {
                Row active = openDropdown;
                UIRect popup = DropdownPopupBounds(active, DropOptions(active).Length);
                float dx = canvas.ToVirtualX(x);
                float dy = canvas.ToVirtualY(y);
                if (Contains(popup, dx, dy))
                {
                    string[] options = DropOptions(active);
                    if (options.Length > 7 && dx >= popup.X + popup.Width - 15)
                    {
                        float track = popup.Height - 8;
                        float thumb = Math.Max(15, track * 7 / options.Length);
                        float top = popup.Y + 4 + dropdownFirst * (track - thumb) / (options.Length - 7);
                        dropdownScrollbarGrab = dy >= top && dy < top + thumb ? dy - top : thumb * 0.5f;
                        dropdownScrollbarDragging = true;
                        ScrollDropdownTo(dy, popup, options.Length);
                        return true;
                    }
                    int index = dropdownFirst + (int)((dy - popup.Y) / 25);
                    if (index >= 0 && index < options.Length && Array.IndexOf(active.GroupHeaders, options[index]) < 0)
                    {
                        Set(active.Key, options[index]);
                        openDropdown = null;
                    }
                    return true;
                }
                openDropdown = null;
                return true;
            }
            FinishEdit(true);
            capturing = null;
            captureKeys.Clear();
            Layout();
            for (int i = 0; i < sections.Count; i++)
            {
                if (!canvas.HitTest(new UIRect(493, 52 + i * 29, 122, 26), x, y)) continue;
                if (sectionTabs)
                {
                    selectedSection = i;
                    scroll = 0;
                    displayedScroll = 0;
                    Layout();
                }
                else scroll = Math.Clamp(sections[i].Top, 0, Math.Max(0, contentHeight - (int)ContentBounds.Height));
                return true;
            }
            if (canvas.HitTest(new UIRect(472, ContentBounds.Y, 12, ContentBounds.Height), x, y) && contentHeight > ContentBounds.Height)
            {
                scrollbarDragging = true;
                float pointerY = canvas.ToVirtualY(y);
                float thumbHeight = ScrollThumbHeight();
                float thumbY = ContentBounds.Y + displayedScroll * (ContentBounds.Height - thumbHeight) / (contentHeight - ContentBounds.Height);
                scrollbarGrabOffset = pointerY >= thumbY && pointerY < thumbY + thumbHeight ? pointerY - thumbY : thumbHeight * 0.5f;
                ScrollToPointer(canvas.ToVirtualY(y));
                return true;
            }
            if (!canvas.HitTest(ContentBounds, x, y)) return false;

            float px = canvas.ToVirtualX(x);
            float py = canvas.ToVirtualY(y);
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                Row row = rows[i];
                if (row.Top < 0 || !Enabled(row)) continue;
                float rowY = ContentBounds.Y + row.Top - displayedScroll;
                if (py < rowY || py >= rowY + row.Height) continue;
                if (!HitRowControl(row, px, py, rowY)) return true;
                switch (row.Type)
                {
                    case Kind.Toggle:
                        Set(row.Key, IsOn(row.Key) ? "0" : "1");
                        return true;
                    case Kind.HexOverride:
                        if (px >= 381) Set(row.AuxKey, IsOn(row.AuxKey) ? "0" : "1");
                        else BeginEdit(row);
                        return true;
                    case Kind.ScreenLayout:
                        for (int option = 0; option < row.Options.Length; option++)
                        {
                            if (!Contains(ScreenLayoutBounds(rowY, option), px, py)) continue;
                            Set(row.Key, row.Options[option]);
                            break;
                        }
                        return true;
                    case Kind.Choice:
                        for (int option = 0; option < row.Options.Length; option++)
                        {
                            if (!Contains(ChoiceBounds(row, rowY, option), px, py)) continue;
                            if (Array.IndexOf(row.DisabledOptions, row.Options[option]) >= 0) break;
                            Set(row.Key, row.Options[option]);
                            break;
                        }
                        return true;
                    case Kind.Path:
                        bool folder = row.ModeKey.Length > 0 && Is(row.ModeKey, "Folder Mode");
                        string current = Value(row.Key);
                        string initialDirectory = string.IsNullOrWhiteSpace(current) ? row.DefaultFolder :
                            (folder && Directory.Exists(current) ? current : Path.GetDirectoryName(current) ?? row.DefaultFolder);
                        string? path = folder ? UserInterface.PickSettingsFolder(row.Label, initialDirectory) :
                            UserInterface.PickSettingsFile(row.Label, row.ExpansionPack, initialDirectory);
                        if (!string.IsNullOrWhiteSpace(path)) Set(row.Key, path);
                        // A modal picker outlives the mouse-down event; don't capture that stale press.
                        return false;
                    case Kind.Slider:
                        dragging = row;
                        SetSlider(row, px, false);
                        return true;
                    case Kind.Number:
                        BeginEdit(row);
                        return true;
                    case Kind.NumberPair:
                        BeginEdit(row, px < 279 ? row.Key : row.AuxKey);
                        return true;
                    case Kind.IPv4Override:
                        if (px >= 370) Set(row.AuxKey, IsOn(row.AuxKey) ? "0" : "1");
                        else
                        {
                            for (int octet = 0; octet < 4; octet++)
                                if (px >= 160 + octet * 51 && px < 199 + octet * 51)
                                {
                                    BeginEdit(row, $"{row.Key}.{octet}");
                                    break;
                                }
                        }
                        return true;
                    case Kind.TextField:
                        BeginEdit(row);
                        return true;
                    case Kind.NumberToggle:
                        if (px >= 284) Set(row.AuxKey, IsOn(row.AuxKey) ? "0" : "1");
                        else BeginEdit(row);
                        return true;
                    case Kind.ActionToggle:
                        if (px >= 283) Set(row.Key, IsOn(row.Key) ? "0" : "1");
                        return true;
                    case Kind.Dropdown:
                        if (row.Callback != null && px >= 392) { row.Callback(); return false; }
                        OpenDropdown(row);
                        return true;
                    case Kind.Key:
                        BeginCapture(row, row.Key);
                        return true;
                    case Kind.PartialStick:
                        if (px >= 279)
                        {
                            dragging = row;
                            SetSlider(row, px, false);
                        }
                        else BeginCapture(row, row.Key);
                        return true;
                    case Kind.DualStickLevels:
                        for (int side = 0; side < 2; side++)
                        {
                            if (!Contains(StickLevelBounds(rowY, side), px, py)) continue;
                            dragging = row;
                            draggingSide = side;
                            SetCompactStickSlider(row, side, px, false);
                            break;
                        }
                        return true;
                    case Kind.DualStickPartials:
                        for (int side = 0; side < 2; side++)
                        {
                            if (Contains(StickPartialKeyBounds(rowY, side), px, py))
                                BeginCapture(row, side == 0 ? row.Key : row.RightKey);
                            else if (Contains(StickPartialLevelBounds(rowY, side), px, py))
                            {
                                dragging = row;
                                draggingSide = side;
                                SetCompactStickSlider(row, side, px, false);
                            }
                        }
                        return true;
                    case Kind.Bindings:
                        for (int index = 0; index < row.Bindings.Length; index++)
                        {
                            if (!Contains(BindingField(row, rowY, index), px, py)) continue;
                            BeginCapture(row, row.Bindings[index].Key);
                            break;
                        }
                        return true;
                    case Kind.PositionedBindings:
                        for (int index = 0; index < row.Positions.Length; index++)
                        {
                            if (!Contains(PositionField(row, rowY, index), px, py)) continue;
                            BeginCapture(row, row.Positions[index].Key);
                            break;
                        }
                        return true;
                    case Kind.CheckList:
                        int checkIndex = (int)((py - rowY - 33) / 28);
                        if (py >= rowY + 33 && checkIndex >= 0 && checkIndex < row.Bindings.Length)
                        {
                            string checkKey = row.Bindings[checkIndex].Key;
                            Set(checkKey, IsOn(checkKey) ? "0" : "1");
                        }
                        return true;
                    case Kind.EntryList:
                        int chosen = (int)((py - rowY - 28) / 24);
                        int length = row.ListItems?.Invoke().Length ?? 0;
                        if (py >= rowY + 28 && chosen >= 0 && chosen < length)
                            row.SelectItem?.Invoke(chosen);
                        return true;
                    case Kind.ActionButtons:
                        for (int index = 0; index < row.Options.Length; index++)
                        {
                            if (!Contains(ActionButtonBounds(rowY, row.Options.Length, index), px, py)) continue;
                            if (index < row.ActionEnabled.Length && !row.ActionEnabled[index]()) break;
                            if (index < row.Actions.Length) row.Actions[index]();
                            Layout();
                            break;
                        }
                        return true;
                    case Kind.Button:
                        row.Callback?.Invoke();
                        Layout();
                        return true;
                }
                return false;
            }
            return true;
        }

        private void ScrollToPointer(float y)
        {
            int maximum = Math.Max(0, contentHeight - (int)ContentBounds.Height);
            if (maximum == 0) { scroll = 0; displayedScroll = 0; return; }
            float travel = ContentBounds.Height - ScrollThumbHeight();
            scroll = Math.Clamp((int)Math.Round((y - ContentBounds.Y - scrollbarGrabOffset) * maximum / travel), 0, maximum);
            displayedScroll = scroll;
        }

        private void ScrollDropdownTo(float y, UIRect bounds, int count)
        {
            float track = bounds.Height - 8;
            float thumb = Math.Max(15, track * 7 / count);
            float travel = track - thumb;
            if (travel <= 0) return;
            dropdownFirst = Math.Clamp((int)Math.Round((y - bounds.Y - 4 - dropdownScrollbarGrab) * (count - 7) / travel), 0, count - 7);
        }

        public virtual bool OnSettingsPointerMove(UIRenderContext canvas, int x, int y)
        {
            if (dropdownScrollbarDragging && openDropdown != null)
            {
                int count = DropOptions(openDropdown).Length;
                if (count > 7) ScrollDropdownTo(canvas.ToVirtualY(y), DropdownPopupBounds(openDropdown, count), count);
                return true;
            }
            if (scrollbarDragging) { ScrollToPointer(canvas.ToVirtualY(y)); return true; }
            if (dragging == null) return false;
            if (dragging.Type == Kind.DualStickLevels || dragging.Type == Kind.DualStickPartials)
                SetCompactStickSlider(dragging, draggingSide, canvas.ToVirtualX(x), false);
            else SetSlider(dragging, canvas.ToVirtualX(x), false);
            return true;
        }

        public virtual bool OnSettingsPointerUp(UIRenderContext canvas, int x, int y)
        {
            if (dropdownScrollbarDragging) { dropdownScrollbarDragging = false; return true; }
            if (scrollbarDragging) { scrollbarDragging = false; return true; }
            if (dragging == null) return false;
            if (dragging.Type == Kind.DualStickLevels || dragging.Type == Kind.DualStickPartials)
                SetCompactStickSlider(dragging, draggingSide, canvas.ToVirtualX(x), true);
            else SetSlider(dragging, canvas.ToVirtualX(x), true);
            dragging = null;
            return true;
        }

        public virtual void OnSettingsPointerCancel()
        {
            if (dragging != null)
            {
                string key = dragging.Type switch
                {
                    Kind.PartialStick => dragging.AuxKey,
                    Kind.DualStickLevels => draggingSide == 0 ? dragging.Key : dragging.RightKey,
                    Kind.DualStickPartials => draggingSide == 0 ? dragging.AuxKey : dragging.RightAuxKey,
                    _ => dragging.Key
                };
                Set(key, Value(key));
            }
            dragging = null;
            scrollbarDragging = false;
            dropdownScrollbarDragging = false;
            openDropdown = null;
        }

        private void SetSlider(Row row, float x, bool save)
        {
            bool partial = row.Type == Kind.PartialStick;
            float start = partial ? 288 : 166;
            float length = partial ? 118 : 235;
            int value = Math.Clamp((int)Math.Round((x - start) * row.Maximum / length), 0, row.Maximum);
            Set(partial ? row.AuxKey : row.Key, value.ToString(), save);
        }

        private void SetCompactStickSlider(Row row, int side, float x, bool save)
        {
            UIRect bounds = row.Type == Kind.DualStickLevels ? StickLevelBounds(0, side) : StickPartialLevelBounds(0, side);
            float trackLength = bounds.Width - 10;
            int value = Math.Clamp((int)Math.Round((x - bounds.X - 5) * 100 / trackLength), 0, 100);
            string key = row.Type == Kind.DualStickLevels ? (side == 0 ? row.Key : row.RightKey) : (side == 0 ? row.AuxKey : row.RightAuxKey);
            Set(key, value.ToString(), save);
        }

        public virtual bool OnSettingsWheel(int steps)
        {
            if (openDropdown != null)
            {
                int max = Math.Max(0, DropOptions(openDropdown).Length - 7);
                dropdownFirst = Math.Clamp(dropdownFirst - steps * 2, 0, max);
                return true;
            }
            FinishEdit(true);
            capturing = null;
            captureKeys.Clear();
            Layout();
            int previous = scroll;
            scroll = Math.Clamp(scroll - steps * 53, 0, Math.Max(0, contentHeight - (int)ContentBounds.Height));
            return previous != scroll;
        }

        public virtual bool IsSettingsInteractiveAt(UIRenderContext canvas, int x, int y)
        {
            if (openDropdown != null) return true;
            Layout();
            for (int i = 0; i < sections.Count; i++)
                if (canvas.HitTest(new UIRect(493, 52 + i * 29, 122, 26), x, y)) return true;
            if (canvas.HitTest(new UIRect(472, ContentBounds.Y, 12, ContentBounds.Height), x, y)
                && contentHeight > ContentBounds.Height) return true;
            if (!canvas.HitTest(ContentBounds, x, y)) return false;
            float px = canvas.ToVirtualX(x);
            float py = canvas.ToVirtualY(y);
            foreach (Row row in rows)
            {
                if (row.Top < 0 || !Enabled(row)) continue;
                float rowY = ContentBounds.Y + row.Top - displayedScroll;
                if (py >= rowY && py < rowY + row.Height && HitRowControl(row, px, py, rowY))
                    return true;
            }
            return false;
        }

        private static bool Contains(UIRect bounds, float x, float y) =>
            x >= bounds.X && x < bounds.X + bounds.Width && y >= bounds.Y && y < bounds.Y + bounds.Height;

        private static bool HitRowControl(Row row, float x, float y, float rowY)
        {
            switch (row.Type)
            {
                case Kind.Toggle:
                    return Contains(new UIRect(InputX, rowY + 4, 106, 25), x, y);
                case Kind.HexOverride:
                    return Contains(new UIRect(InputX, rowY + 4, 215, 25), x, y)
                        || Contains(new UIRect(381, rowY + 4, 74, 25), x, y);
                case Kind.ScreenLayout:
                    for (int i = 0; i < row.Options.Length; i++)
                        if (Contains(ScreenLayoutBounds(y: rowY, index: i), x, y)) return true;
                    return false;
                case Kind.Choice:
                    for (int i = 0; i < row.Options.Length; i++)
                        if (Array.IndexOf(row.DisabledOptions, row.Options[i]) < 0 && Contains(ChoiceBounds(row, rowY, i), x, y)) return true;
                    return false;
                case Kind.Path:
                    return Contains(new UIRect(433, rowY + 4, 30, 25), x, y);
                case Kind.Slider:
                    return Contains(new UIRect(InputX, rowY + 4, 249, 25), x, y);
                case Kind.Number:
                    return Contains(new UIRect(InputX, rowY + 4, 129, 25), x, y);
                case Kind.NumberPair:
                    return Contains(new UIRect(InputX, rowY + 4, 230, 25), x, y);
                case Kind.IPv4Override:
                    return Contains(new UIRect(InputX, rowY + 4, 207, 25), x, y) || Contains(new UIRect(370, rowY + 4, 95, 25), x, y);
                case Kind.TextField:
                    return Contains(new UIRect(InputX, rowY + 4, 303, 25), x, y);
                case Kind.NumberToggle:
                    return Contains(new UIRect(InputX, rowY + 4, 230, 25), x, y);
                case Kind.ActionToggle:
                    return Contains(new UIRect(284, rowY + 4, 101, 25), x, y);
                case Kind.Dropdown:
                    return Contains(new UIRect(InputX, rowY + 4, 303, 25), x, y);
                case Kind.Key:
                    return Contains(new UIRect(InputX, rowY + 4, 112, 25), x, y);
                case Kind.PartialStick:
                    return Contains(new UIRect(InputX, rowY + 4, 112, 25), x, y)
                        || Contains(new UIRect(279, rowY + 4, 133, 25), x, y);
                case Kind.DualStickLevels:
                    return Contains(StickLevelBounds(rowY, 0), x, y) || Contains(StickLevelBounds(rowY, 1), x, y);
                case Kind.DualStickPartials:
                    return Contains(StickPartialKeyBounds(rowY, 0), x, y) || Contains(StickPartialKeyBounds(rowY, 1), x, y)
                        || Contains(StickPartialLevelBounds(rowY, 0), x, y) || Contains(StickPartialLevelBounds(rowY, 1), x, y);
                case Kind.Bindings:
                    for (int i = 0; i < row.Bindings.Length; i++)
                        if (Contains(BindingField(row, rowY, i), x, y)) return true;
                    return false;
                case Kind.PositionedBindings:
                    for (int i = 0; i < row.Positions.Length; i++)
                        if (Contains(PositionField(row, rowY, i), x, y)) return true;
                    return false;
                case Kind.EntryList:
                    return Contains(new UIRect(51, rowY + 27, 412, row.Height - 30), x, y);
                case Kind.CheckList:
                    return Contains(new UIRect(57, rowY + 33, 400, row.Height - 33), x, y);
                case Kind.ActionButtons:
                    for (int index = 0; index < row.Options.Length; index++)
                        if (Contains(ActionButtonBounds(rowY, row.Options.Length, index), x, y) &&
                            (index >= row.ActionEnabled.Length || row.ActionEnabled[index]())) return true;
                    return false;
                case Kind.Button:
                    return Contains(new UIRect(InputX, rowY + 4, 120, 25), x, y);
                default:
                    return false;
            }
        }

        private void BeginEdit(Row row, string? key = null)
        {
            editing = row;
            editingValueKey = key ?? row.Key;
            editOriginal = Value(editingValueKey);
            selectAll = true;
            capturing = null;
            captureKeys.Clear();
        }

        private void FinishEdit(bool accept)
        {
            if (editing == null) return;
            Row row = editing;
            string proposed = Value(editingValueKey);
            if (accept && row.Type == Kind.HexOverride)
            {
                string hex = new(proposed.Where(Uri.IsHexDigit).ToArray());
                if (hex.Length != 0 && hex.Length != 16) accept = false;
            }
            if (accept && row.Type == Kind.IPv4Override && !byte.TryParse(proposed, out _)) accept = false;
            if (accept && (row.Type == Kind.Number || row.Type == Kind.NumberPair || row.Type == Kind.NumberToggle))
            {
                if (row.Type == Kind.NumberToggle && proposed.Length == 0) { }
                else if (!uint.TryParse(proposed, out uint number)) accept = false;
                else if (row.Type == Kind.NumberPair && (number < (editingValueKey == row.Key ? 320 : 200) || number > 16384)) accept = false;
                else if (row.Type == Kind.NumberToggle && (number < 1 || number > 65535)) accept = false;
            }
            Set(editingValueKey, accept ? proposed : editOriginal);
            editing = null;
            selectAll = false;
        }

        private void BeginCapture(Row row, string key)
        {
            editing = null;
            capturing = row;
            captureKey = key;
            captureKeys.Clear();
            captureDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency * 3;
        }

        private string CaptureCaption(Row row, string key)
        {
            if (capturing != row || captureKey != key) return KeyCaption(Value(key));
            long remaining = Math.Max(0, captureDeadline - Stopwatch.GetTimestamp());
            int seconds = Math.Max(1, (int)Math.Ceiling(remaining / (double)Stopwatch.Frequency));
            if (row.Type == Kind.PositionedBindings || row.Type == Kind.DualStickPartials)
                return captureKeys.Count == 0 ? $"{seconds}s" : $"{seconds}s ({captureKeys.Count})";
            return captureKeys.Count == 0 ? $"Press keys ({seconds})" : $"{seconds}s: {string.Join("+", captureKeys.Select(KeyName))}";
        }

        private void CompleteCaptureIfExpired()
        {
            if (capturing == null || Stopwatch.GetTimestamp() < captureDeadline) return;
            CommitCapture();
        }

        private void CommitCapture()
        {
            if (captureKeys.Count > 0) Set(captureKey, string.Join("+", captureKeys.Select(KeyName)));
            capturing = null;
            captureKey = string.Empty;
            captureKeys.Clear();
        }

        public virtual bool OnSettingsKeyUp(int key)
        {
            if (capturing == null) return false;
            // First key release commits the entire combination accumulated by key-downs.
            if (captureKeys.Count > 0) CommitCapture();
            return true;
        }

        public virtual bool CapturesSettingsKeyboard() => editing != null || capturing != null || openDropdown != null;

        public virtual bool OnSettingsKeyDown(int key, bool controlDown)
        {
            if (openDropdown != null)
            {
                if (key == 27 || key == 13) { openDropdown = null; return true; }
                if (key == 38 || key == 40)
                {
                    int max = Math.Max(0, DropOptions(openDropdown).Length - 7);
                    dropdownFirst = Math.Clamp(dropdownFirst + (key == 38 ? -1 : 1), 0, max);
                }
                return true;
            }
            if (capturing != null)
            {
                if (key == 27) { capturing = null; captureKeys.Clear(); return true; }
                if (Stopwatch.GetTimestamp() >= captureDeadline) { CompleteCaptureIfExpired(); return true; }
                if (controlDown && key != 17 && !captureKeys.Contains(17)) captureKeys.Insert(0, 17);
                if (!captureKeys.Contains(key)) captureKeys.Add(key);
                return true;
            }
            if (editing == null) return false;
            if (key == 27) { FinishEdit(false); return true; }
            if (key == 13) { FinishEdit(true); return true; }
            if (controlDown && key == 65) { selectAll = true; return true; }
            if (controlDown && key == 86)
            {
                string? text = UserInterface.ReadClipboardText();
                if (text != null) AppendEdit(text);
                return true;
            }
            if (key == 8)
            {
                string value = Value(editingValueKey);
                Set(editingValueKey, selectAll ? string.Empty : value.Length > 0 ? value[..^1] : string.Empty, false);
                selectAll = false;
                return true;
            }
            if (key == 46) { Set(editingValueKey, string.Empty, false); selectAll = false; return true; }
            return true;
        }

        public virtual bool OnSettingsCharacter(char ch)
        {
            if (editing == null) return false;
            if (!char.IsControl(ch)) AppendEdit(ch.ToString());
            return true;
        }

        private void AppendEdit(string input)
        {
            if (editing == null) return;
            Row row = editing;
            string previous = selectAll ? string.Empty : Value(editingValueKey);
            selectAll = false;
            if (row.Type == Kind.IPv4Override)
            {
                string digits = new((previous + input).Where(c => c >= '0' && c <= '9').Take(3).ToArray());
                Set(editingValueKey, digits, false);
            }
            else if (row.Type == Kind.TextField)
            {
                string text = new((previous + input).Where(c => !char.IsControl(c) && c != '"' && c != '\r' && c != '\n').Take(180).ToArray());
                Set(editingValueKey, text, false);
            }
            else if (row.Type == Kind.Number || row.Type == Kind.NumberPair || row.Type == Kind.NumberToggle)
            {
                string digits = new((previous + input).Where(c => c >= '0' && c <= '9').Take(20).ToArray());
                Set(editingValueKey, digits, false);
            }
            else if (row.Type == Kind.HexOverride)
            {
                string hex = new((previous + input).Where(Uri.IsHexDigit).Take(16).ToArray());
                hex = hex.ToUpperInvariant();
                StringBuilder formatted = new();
                for (int i = 0; i < hex.Length; i++)
                {
                    if (i > 0 && (i & 1) == 0) formatted.Append('-');
                    formatted.Append(hex[i]);
                }
                Set(row.Key, formatted.ToString(), false);
            }
        }

        private static string KeyCaption(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return "[none]";
            // Humanize legacy saved bindings such as VKDC without changing their stored values.
            if (!value.Contains("VK", StringComparison.OrdinalIgnoreCase)) return value;
            return Regex.Replace(value, @"VK([0-9A-Fa-f]{2})", match =>
                KeyName(Convert.ToInt32(match.Groups[1].Value, 16)), RegexOptions.IgnoreCase);
        }

        private static string KeyName(int key)
        {
            if (key >= 112 && key <= 135) return "F" + (key - 111);
            if ((key >= 65 && key <= 90) || (key >= 48 && key <= 57)) return ((char)key).ToString();
            return key switch
            {
                16 => "Shift", 17 => "Ctrl", 18 => "Alt",
                8 => "Backspace", 9 => "Tab", 13 => "Enter", 19 => "Pause", 20 => "CapsLock",
                27 => "Esc", 32 => "Space", 33 => "PageUp", 34 => "PageDown", 35 => "End", 36 => "Home",
                37 => "Left", 38 => "Up", 39 => "Right", 40 => "Down", 45 => "Insert", 46 => "Delete",
                91 => "Left Win", 92 => "Right Win", 93 => "Menu",
                96 => "Num0", 97 => "Num1", 98 => "Num2", 99 => "Num3", 100 => "Num4",
                101 => "Num5", 102 => "Num6", 103 => "Num7", 104 => "Num8", 105 => "Num9",
                106 => "Num*", 107 => "Num+", 108 => "Num Enter", 109 => "Num-", 110 => "Num.", 111 => "Num/",
                144 => "NumLock", 145 => "ScrollLock",
                160 or 161 => "Shift", 162 or 163 => "Ctrl", 164 or 165 => "Alt",
                186 => ";", 187 => "=", 188 => ",", 189 => "-", 190 => ".", 191 => "/",
                192 => "`", 219 => "[", 220 => "\\", 221 => "]", 222 => "'", 226 => "\\",
                173 => "Mute", 174 => "Volume Down", 175 => "Volume Up",
                176 => "Next Track", 177 => "Previous Track", 178 => "Stop Media", 179 => "Play/Pause",
                44 => "Print Screen", 47 => "Help",
                _ => NativeKeyName(key)
            };
        }

        private static string NativeKeyName(int virtualKey)
        {
            uint scanCode = MapVirtualKey((uint)virtualKey, 0);
            if (scanCode != 0)
            {
                StringBuilder name = new(64);
                if (GetKeyNameText((int)(scanCode << 16), name, name.Capacity) > 0)
                    return name.ToString();
            }
            return "Key 0x" + virtualKey.ToString("X2");
        }

        [DllImport("user32.dll", EntryPoint = "MapVirtualKeyW")]
        private static extern uint MapVirtualKey(uint code, uint mapType);

        [DllImport("user32.dll", EntryPoint = "GetKeyNameTextW", CharSet = CharSet.Unicode)]
        private static extern int GetKeyNameText(int keyData, StringBuilder name, int capacity);
    }
}
