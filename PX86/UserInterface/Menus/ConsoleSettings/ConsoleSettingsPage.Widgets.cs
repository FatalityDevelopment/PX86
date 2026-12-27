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
        private enum Kind { Section, Spacer, Subsection, Heading, Note, LongText, Toggle, Choice, Path, HexOverride, Slider, Turbo, Number, Bindings, PositionedBindings, PartialStick, DualStickLevels, DualStickPartials, Key, Button, Dropdown, NumberPair, NumberToggle, ActionToggle, IPv4Override, TextField, EntryList, CheckList, ButtonList, ActionButtons, ScreenLayout, ScreenPosition, ControllerPort }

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
            public bool FolderOnly;
            public bool StoreVirtualKeys;
            public bool Masked;
            public int TextLimit = 180;
            public string ModeKey = string.Empty;
            public string DefaultFolder = string.Empty;
            public bool ExpansionPack;
            public int DefaultNumber;
            public int DropdownWidth = 303;
            public int PadPort = -1;
            public bool PickOnly;
            public bool SetupOnly;
            public bool Wide;
            public int Maximum = 100;
            public int Top = -1;
            public int Height = 33;
            public int Columns = 1;
            public Func<int, string>? ItemCaption;
            public Func<int, bool>? ItemOn, ItemEnabled;
            // The text its line count was measured for, at which size, and the count.
            public (string Text, int Width, int Font, int Lines) Wrapped = (string.Empty, 0, 0, 1);
            // A long text: each of its own lines, and how many it takes when wrapped.
            public (string Text, int Lines)[] LongLines = [];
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
        private const float ContentX = 20;
        private UIRect ContentBounds => new(ContentX, 46, 456, setup ? SetupHeight : ContentHeight);
        // A page in a smaller panel shows fewer rows at once.
        protected virtual int ContentHeight => 373;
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
        protected void Spacer(int height, Func<bool>? visible = null) => AddRow(new Row { Type = Kind.Spacer, Height = Math.Max(0, height), VisibleWhen = visible });
        protected void UseSectionTabs() => sectionTabs = true;
        protected void Subsection(string title, Func<bool>? visible = null) => AddRow(new Row { Type = Kind.Subsection, Label = title, Height = 40, VisibleWhen = visible });
        protected void Heading(string title, Func<bool>? visible = null, string hint = "") => AddRow(new Row { Type = Kind.Heading, Label = title, Hint = hint, Height = 28, VisibleWhen = visible });
        protected void Note(string text, Func<bool>? visible = null) => AddRow(new Row { Type = Kind.Note, Label = text, Height = 24, VisibleWhen = visible });
        // Text of any length: only the lines in view are drawn.
        protected void LongText(Func<string> text, Func<bool>? visible = null) => AddRow(new Row { Type = Kind.LongText, Caption = text, Height = 24, VisibleWhen = visible });
        // Text that changes while the page is open.
        protected void Note(Func<string> text, Func<bool>? visible = null) => AddRow(new Row { Type = Kind.Note, Caption = text, Height = 24, VisibleWhen = visible });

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

        // One small screen with a place to click for each option, in reading order without the centre.
        // The check box on its left turns the row's feature on; the positions follow it.
        protected void ScreenPosition(string enabledKey, string enabledLabel, string key, string label, string initial, string[] options)
        {
            Register(enabledKey, "0");
            Register(key, initial);
            AddRow(new Row { Type = Kind.ScreenPosition, Key = enabledKey, Label = enabledLabel, AuxKey = key, Hint = label,
                Options = options, Height = 86 });
        }

        // Collapsed selector. Section headers are display-only; no value is written for them.
        protected void Dropdown(string key, string label, string initial, string[] options, string[]? headers = null, Func<bool>? enabled = null, int width = 303, Func<bool>? visible = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Dropdown, DropdownWidth = width, Key = key, Label = label, Options = options, GroupHeaders = headers ?? [], EnabledWhen = enabled, VisibleWhen = visible });
        }

        protected void Dropdown(string key, string label, string initial, Func<string[]> options, string[]? headers = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Dropdown, Key = key, Label = label, OptionsProvider = options, GroupHeaders = headers ?? [] });
        }

        protected void Dropdown(string key, string label, string initial, Func<string[]> options, Func<bool> enabled, Func<bool> visible)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Dropdown, Key = key, Label = label, OptionsProvider = options, EnabledWhen = enabled, VisibleWhen = visible });
        }

        protected void Dropdown(string key, string label, string initial, Func<string[]> options, Action add, string addLabel, string listKey)
        {
            Register(key, initial);
            Register(listKey, string.Empty);
            AddRow(new Row { Type = Kind.Dropdown, Key = key, Label = label, OptionsProvider = options, DropdownWidth = 225, Callback = add, Hint = addLabel });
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

        protected void TextField(string key, string label, string initial = "", Func<bool>? visible = null, bool masked = false, int limit = 180)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.TextField, Key = key, Label = label, VisibleWhen = visible, Masked = masked, TextLimit = masked ? 2048 : limit });
        }

        // Shared selectable two-column list, using the same settings layout and scrolling.
        protected void EntryList(string firstColumn, string secondColumn, Func<(string First, string Second)[]> items,
            Func<int> selectedIndex, Action<int> selectItem, Func<bool>? visible = null)
        {
            AddRow(new Row { Type = Kind.EntryList, Label = firstColumn, Hint = secondColumn,
                ListItems = items, SelectedIndex = selectedIndex, SelectItem = selectItem, VisibleWhen = visible });
        }

        // Native PX86-rendered checked list; the keys are stable console IDs.
        protected void CheckList(string label, (string Label, string Key)[] items, Func<bool>? enabled = null, string[]? initial = null, int columns = 1)
        {
            foreach (var (_, key) in items) Register(key, initial != null && initial.Contains(key) ? "1" : "0");
            AddRow(new Row { Type = Kind.CheckList, Label = label, Bindings = items, EnabledWhen = enabled,
                Columns = columns, Height = 33 + CheckLines(items.Length, columns) * 28 });
        }

        // A check list fills its first column, then the next.
        private static int CheckLines(int items, int columns) => (items + columns - 1) / columns;
        private static (float X, float Y) CheckItem(Row row, float y, int index)
        {
            int lines = CheckLines(row.Bindings.Length, row.Columns);
            return (66 + index / lines * (390f / row.Columns), y + 33 + index % lines * 28);
        }

        // Names in two columns, each with its own button. One that is not on has a dimmed name.
        protected void ButtonList(string label, string[] items, Func<int, bool> on, Func<int, string> caption, Func<int, bool> enabled,
            Action<int> pressed, Func<bool>? visible = null)
        {
            AddRow(new Row { Type = Kind.ButtonList, Label = label, Bindings = items.Select(item => (item, string.Empty)).ToArray(), ItemOn = on,
                ItemCaption = caption, ItemEnabled = enabled, SelectItem = pressed, VisibleWhen = visible,
                Columns = 2, Height = 33 + CheckLines(items.Length, 2) * 28 });
        }

        private static UIRect ItemButtonBounds(Row row, float y, int index)
        {
            var (x, top) = CheckItem(row, y, index);
            return new UIRect(x + 116, top, 62, 23);
        }

        protected void SetCheckList(string label, (string Label, string Key)[] items)
        {
            Row? row = rows.Find(item => item.Type == Kind.CheckList && item.Label == label);
            if (row == null) return;
            foreach (var (_, key) in items)
                if (!defaults.ContainsKey(key)) Register(key, "0");
            row.Bindings = items;
            row.Height = 33 + CheckLines(items.Length, row.Columns) * 28;
            Layout();
        }

        protected void ActionButtons(string[] captions, Action[] actions, Func<bool>[] enabled, Func<bool>? visible = null, bool wide = false)
        {
            AddRow(new Row { Type = Kind.ActionButtons, Options = captions, Actions = actions,
                ActionEnabled = enabled, VisibleWhen = visible, Wide = wide, Height = wide ? 30 : 33 });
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
            padLayout = null;
            ResetControllerUI();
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

        // A folder picker. initial is the default folder, relative to the application.
        protected void FolderChoice(string key, string label, string initial, Func<bool>? enabled = null, Func<bool>? visible = null)
        {
            Register(key, initial);
            AddRow(new Row { Type = Kind.Path, Key = key, Label = label, FolderOnly = true, EnabledWhen = enabled, VisibleWhen = visible, DefaultFolder = initial });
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

        // maximum 0: any value.
        protected void Number(string key, string label, ulong initial = 0, int maximum = 0, Func<bool>? enabled = null, string hint = "")
        {
            Register(key, initial.ToString());
            AddRow(new Row { Type = Kind.Number, Key = key, Label = label, Maximum = maximum, EnabledWhen = enabled, Hint = hint });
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

        // The same layout with the keys stored as virtual-key codes, one key per binding.
        private protected void VirtualKeyBindings(Func<bool> visible, int height, params (string Label, string Key, int X, int Y)[] bindings)
        {
            PositionedBindings(visible, height, bindings);
            rows[^1].StoreVirtualKeys = true;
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

        protected void Shortcut(string key, string label, int virtualKey, Func<bool>? enabled = null)
        {
            Register(key, Input.HostKeyboard.NameOf(virtualKey));
            AddRow(new Row { Type = Kind.Key, Key = key, Label = label, StoreVirtualKeys = true, EnabledWhen = enabled });
        }

        protected void Button(string label, string caption, Action callback, Func<bool>? enabled = null, Func<string>? captionWhen = null, Func<bool>? visible = null)
        {
            AddRow(new Row { Type = Kind.Button, Label = label, Options = [caption], Callback = callback, EnabledWhen = enabled, Caption = captionWhen, VisibleWhen = visible });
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
                if (key == SystemKey) UseOwnSystem(OwnSystemChosen);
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

        private string defaultText = string.Empty;
        public virtual void OnSelected() => LoadSettings(string.Empty);

        // The owning page supplies its configuration text; no defaults live here.
        protected void LoadSettings(string settingsText)
        {
            defaultText = settingsText;
            string[] keys = defaults.Keys.ToArray();
            string path = ConsoleName == null
                ? Path.Combine(AppContext.BaseDirectory, "Devices", "System", "Settings.cfg")
                : Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName, "Settings.cfg");
            string?[] fallback = global::PX86.Settings.GetValuesFromString(keys, settingsText);
            string?[] stored = File.Exists(path) ? global::PX86.Settings.GetValues(keys, ConsoleName) : fallback;
            pending.Clear();
            for (int i = 0; i < keys.Length; i++)
                values[keys[i]] = stored[i] ?? fallback[i] ?? defaults[keys[i]];
            NormalizeInputMode();
            ResetControllerUI();

            openDropdown = null;
            scroll = 0;
            displayedScroll = 0;
            selectedSection = 0;
            chosenSection = shownSection = -1;
            sectionScroll = 0;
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

        // Ends an edit and closes whatever is open over the rows.
        private protected void ClosePopups()
        {
            FinishEdit(true);
            openDropdown = null;
            capturing = dragging = null;
            captureKeys.Clear();
            scrollbarDragging = false;
            ClosePicker();
            CancelPadCapture();
        }

        public virtual void OnDeselected()
        {
            ClosePopups();
            if (pending.Count == 0) return;
            Dictionary<string, string> updates = new(StringComparer.Ordinal);
            foreach (string key in pending) updates.Add(key, values[key]);
            if (global::PX86.Settings.SetValues(updates, ConsoleName)) { pending.Clear(); notice = string.Empty; }
            else notice = ConsoleName == null ? "Unable to save system settings." : "Unable to save console settings.";
        }

        private bool Visible(Row row) => InSelection(row) && (row.VisibleWhen?.Invoke() ?? true);
        private bool Enabled(Row row) => row.EnabledWhen?.Invoke() ?? true;

        private void Layout()
        {
            int top = 1;
            int section = -1;
            foreach (Row row in rows)
            {
                if (row.Type == Kind.Section) section++;
                if (!Visible(row) || (sectionTabs && !setup && section != selectedSection)) { row.Top = -1; continue; }
                if (row.Type == Kind.EntryList)
                    row.Height = 33 + (row.ListItems?.Invoke().Length ?? 0) * 24;
                else if (row.Type == Kind.Note)
                    row.Height = 24 + (WrappedLines(row, NoteText(row), NoteWidth, NoteFont) - 1) * NoteLine;
                else if (row.Type == Kind.LongText)
                    row.Height = 10 + WrapLongText(row) * NoteLine;
                else if (row.Type == Kind.Toggle && row.Hint.Length > 0)
                    row.Height = 33 + (WrappedLines(row, row.Hint, HintWidth, HintFont) - 1) * HintLine;
                row.Top = top;
                top += row.Height;
            }
            contentHeight = top + 8;
            int maximum = Math.Max(0, contentHeight - (int)ContentBounds.Height);
            scroll = Math.Clamp(scroll, 0, maximum);
            displayedScroll = Math.Clamp(displayedScroll, 0, maximum);
        }

        // Notes and hints take as many lines as they need; the row grows with them.
        private const int NoteWidth = 403, NoteFont = 10, NoteLine = 14, HintWidth = 215, HintFont = 9, HintLine = 13;
        private float textScaleX = 2, textScaleY = 2;
        private static string NoteText(Row row) => row.Caption?.Invoke() ?? row.Label;

        // A check box with its caption, for the highlight and the pointer: no wider than what is drawn.
        private UIRect CheckBounds(float box, float text, float y, float height, string caption, int font)
        {
            int size = Math.Max(10, (int)Math.Round(font * textScaleY));
            if (!captionWidths.TryGetValue((caption, size), out int width))
                captionWidths[(caption, size)] = width = UserInterface.MeasureHostText(caption, size)[^1];
            return new UIRect(box - 5, y, text + width / textScaleX + 6 - (box - 5), height);
        }
        private readonly Dictionary<(string Caption, int Size), int> captionWidths = new();

        private int WrappedLines(Row row, string text, int width, int font)
        {
            int pixelWidth = (int)(width * textScaleX), pixelFont = Math.Max(10, (int)Math.Round(font * textScaleY));
            if (row.Wrapped.Text != text || row.Wrapped.Width != pixelWidth || row.Wrapped.Font != pixelFont)
                row.Wrapped = (text, pixelWidth, pixelFont, UserInterface.CountHostTextLines(text, pixelWidth, pixelFont));
            return row.Wrapped.Lines;
        }

        private int WrapLongText(Row row)
        {
            string text = NoteText(row);
            int pixelWidth = (int)(NoteWidth * textScaleX), pixelFont = Math.Max(10, (int)Math.Round(NoteFont * textScaleY));
            if (row.Wrapped.Text != text || row.Wrapped.Width != pixelWidth || row.Wrapped.Font != pixelFont)
            {
                row.LongLines = Array.ConvertAll(text.Split('\n'), line => (line, UserInterface.CountHostTextLines(line, pixelWidth, pixelFont)));
                row.Wrapped = (text, pixelWidth, pixelFont, row.LongLines.Sum(line => line.Lines));
            }
            return row.Wrapped.Lines;
        }

        private void DrawLongText(UIRenderContext canvas, Row row, float y)
        {
            y += 5;
            foreach (var (text, lines) in row.LongLines)
            {
                float height = lines * NoteLine;
                if (y > ContentBounds.Y + ContentBounds.Height) return;
                if (text.Length != 0 && y + height >= ContentBounds.Y)
                    canvas.DrawParagraph(text, new UIRect(51, y, NoteWidth, height + 2), NoteFont, MutedText);
                y += height;
            }
        }

        // The target changes on wheel/section input; only the rendered position
        // eases toward it. Scrollbar drags update both positions immediately.
        public virtual void OnSettingsAnimationFrame(double deltaSeconds)
        {
            PollControllerUI();
            float distance = scroll - displayedScroll;
            if (Math.Abs(distance) < 0.1f) { displayedScroll = scroll; return; }
            float blend = (float)(1.0 - Math.Exp(-Math.Clamp(deltaSeconds, 0.0, 0.1) * 22.0));
            displayedScroll += distance * blend;
            if (Math.Abs(scroll - displayedScroll) < 0.1f) displayedScroll = scroll;
        }

        public virtual void DrawSettings(UIRenderContext canvas)
        {
            CompleteCaptureIfExpired();
            (textScaleX, textScaleY) = (canvas.PixelWidth / 640f, canvas.PixelHeight / 448f);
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
            if (pickerPort >= 0) { DrawPicker(canvas); return; }
            if (openDropdown == null) return;
            Row row = openDropdown;
            string[] options = DropOptions(row);
            if (row.Top < 0 || options.Length == 0) { openDropdown = null; return; }
            UIRect bounds = DropdownPopupBounds(row, options.Length);
            DrawPanel(canvas, bounds, 5);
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
                canvas.Fill(new UIRect(bounds.X + bounds.Width - 13, bounds.Y + 2, 11, bounds.Height - 4), Track(canvas), 2);
                canvas.Fill(new UIRect(bounds.X + bounds.Width - 12, bounds.Y + 4 + pos, 9, thumb), Accent, 2);
            }
        }

        private static string DropdownCaption(string value) =>
            value == "Default" || !Path.IsPathRooted(value) ? value : Path.GetFileName(value);

        private static string[] DropOptions(Row row) => row.OptionsProvider?.Invoke() ?? row.Options;

        private static UIRect DropdownFieldBounds(Row row, float y) =>
            new(InputX, y + 4, row.DropdownWidth, 25);

        private UIRect DropdownPopupBounds(Row row, int count)
        {
            float y = ContentBounds.Y + row.Top - displayedScroll;
            float height = Math.Min(count, 7) * 25;
            float top = y + 31;
            if (top + height > ContentBounds.Y + ContentBounds.Height) top = y - height - 2;
            top = Math.Clamp(top, ContentBounds.Y, ContentBounds.Y + ContentBounds.Height - height);
            return new UIRect(InputX, top, row.DropdownWidth, height);
        }

        private void OpenDropdown(Row row)
        {
            openDropdown = row;
            dropdownScrollbarDragging = false;
            string[] options = DropOptions(row);
            int selected = Array.IndexOf(options, Value(row.Key));
            dropdownFirst = Math.Clamp(selected - 4, 0, Math.Max(0, options.Length - 7));
        }

        // Tall enough for a long label to take two lines.
        private static UIRect LabelBounds(float y) => new(28, y + 2, 124, 31);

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
                    if (row.Wrapped.Lines > 1)
                        canvas.DrawParagraph(NoteText(row), new UIRect(51, y + 5, NoteWidth, row.Wrapped.Lines * NoteLine + 2), NoteFont, MutedText);
                    else
                        canvas.DrawText(NoteText(row), new UIRect(51, y + 3, NoteWidth, 18), NoteFont, false, MutedText, true);
                    return;
                case Kind.LongText:
                    DrawLongText(canvas, row, y);
                    return;
                case Kind.EntryList:
                    DrawEntryList(canvas, row, y);
                    return;
                case Kind.CheckList:
                    canvas.DrawText(row.Label, new UIRect(51, y + 6, 390, 20), 11, false, SecondaryText, true);
                    for (int i = 0; i < row.Bindings.Length; i++)
                    {
                        var (itemX, itemY) = CheckItem(row, y, i);
                        DrawCheck(canvas, new UIRect(itemX, itemY + 4, 16, 16), IsOn(row.Bindings[i].Key), enabled);
                        canvas.DrawText(row.Bindings[i].Label, new UIRect(itemX + 25, itemY + 2, 390f / row.Columns - 40, 22), 11, false,
                            enabled ? SecondaryText : MutedText, true);
                    }
                    return;
                case Kind.ScreenLayout:
                    DrawScreenLayouts(canvas, row, y, enabled);
                    return;
                case Kind.ScreenPosition:
                    DrawScreenPositions(canvas, row, y);
                    return;
                case Kind.ButtonList:
                    canvas.DrawText(row.Label, new UIRect(51, y + 6, 390, 20), 11, false, SecondaryText, true);
                    for (int i = 0; i < row.Bindings.Length; i++)
                    {
                        var (itemX, itemY) = CheckItem(row, y, i);
                        canvas.DrawText(row.Bindings[i].Label, new UIRect(itemX, itemY + 1, 112, 22), 11, false,
                            row.ItemOn!(i) ? SecondaryText : MutedText, true);
                        DrawSmallButton(canvas, ItemButtonBounds(row, y, i), row.ItemCaption!(i), row.ItemEnabled!(i));
                    }
                    return;
                case Kind.ActionButtons:
                    DrawActionButtons(canvas, row, y, enabled);
                    return;
                case Kind.Bindings:
                    DrawBindings(canvas, row, y, ink);
                    return;
                case Kind.PositionedBindings:
                    DrawPositionedBindings(canvas, row, y, SecondaryText); // Also readable while it is only shown.
                    return;
                case Kind.Turbo:
                    DrawTurbo(canvas, row, y, enabled);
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
                case Kind.ControllerPort:
                    DrawControllerPort(canvas, row, y, enabled);
                    return;
            }

            if (row.Type == Kind.HexOverride)
            {
                canvas.DrawTextRight(row.Label + ":", LabelBounds(y), 11, false, ink);
                DrawEditField(canvas, row, row.Key, y, enabled);
                DrawCheck(canvas, new UIRect(384, y + 9, 16, 16), IsOn(row.AuxKey), enabled);
                canvas.DrawText("Enabled", new UIRect(404, y + 6, 51, 22), 10, false, ink, true);
                return;
            }
            int labelFont = row.Label.Length >= 20 ? 9 : row.Label.Length >= 17 ? 10 : 11;
            if (row.Label.Length > 0)
                canvas.DrawTextRight(row.Label + ":", LabelBounds(y), labelFont, false, ink);
            switch (row.Type)
            {
                case Kind.Toggle:
                    DrawCheck(canvas, new UIRect(164, y + 9, 16, 16), IsOn(row.Key), enabled);
                    canvas.DrawText("Enabled", new UIRect(186, y + 6, 68, 22), 11, false, ink, true);
                    if (row.Wrapped.Lines > 1)
                        canvas.DrawParagraph(row.Hint, new UIRect(249, y + 10, HintWidth, row.Wrapped.Lines * HintLine + 2), HintFont, MutedText);
                    else if (row.Hint.Length > 0)
                        canvas.DrawText(row.Hint, new UIRect(249, y + 6, HintWidth, 22), HintFont, false, MutedText, true);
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
                    DrawEditField(canvas, row, row.Key, y, enabled);
                    if (row.Hint.Length > 0)
                        canvas.DrawText(row.Hint, new UIRect(InputX + 137, y + 6, 170, 22), 9, false, MutedText, true);
                    break;
                case Kind.NumberPair:
                    DrawEditField(canvas, row, row.Key, y, enabled);
                    canvas.DrawText("x", new UIRect(267, y + 6, 15, 20), 11, false, ink);
                    DrawEditField(canvas, row, row.AuxKey, y, enabled);
                    break;
                case Kind.IPv4Override:
                    for (int i = 0; i < 4; i++)
                    {
                        string octet = $"{row.Key}.{i}";
                        float x = 160 + i * 51;
                        DrawEditField(canvas, row, octet, y, enabled);
                        if (i != 3) canvas.DrawText(".", new UIRect(x + 42, y + 6, 9, 22), 12, true, ink);
                    }
                    DrawCheck(canvas, new UIRect(371, y + 9, 16, 16), IsOn(row.AuxKey), enabled);
                    canvas.DrawText("Enabled", new UIRect(392, y + 6, 72, 22), 10, false, ink, true);
                    break;
                case Kind.TextField:
                    DrawEditField(canvas, row, row.Key, y, enabled);
                    break;
                case Kind.NumberToggle:
                    DrawEditField(canvas, row, row.Key, y, enabled);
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
            DrawPanel(canvas, new UIRect(51, y + 1, 412, row.Height - 4), 3);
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

        private static UIRect ActionButtonBounds(Row row, float y, int index)
        {
            int count = row.Options.Length;
            float width = ((row.Wide ? 412f : 303f) - (count - 1) * 8) / count;
            return new UIRect((row.Wide ? 51 : InputX) + index * (width + 8), y + 4, width, 25);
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
                uint edge = selected && enabled ? Accent : Track(canvas);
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

        private static UIRect PositionScreen(float y) => new(302, y + 7, 128, 72);

        private static UIRect ScreenPositionBounds(float y, int index)
        {
            UIRect screen = PositionScreen(y);
            const float width = 32, height = 14, edge = 6;
            int cell = index + (index >= 4 ? 1 : 0);
            return new(screen.X + edge + (cell % 3) * (screen.Width - 2 * edge - width) / 2,
                screen.Y + edge + (cell / 3) * (screen.Height - 2 * edge - height) / 2, width, height);
        }

        private void DrawScreenPositions(UIRenderContext canvas, Row row, float y)
        {
            bool enabled = IsOn(row.Key);
            canvas.DrawTextRight(row.Label + ":", LabelBounds(y), 11, false, SecondaryText);
            DrawCheck(canvas, new UIRect(164, y + 9, 16, 16), enabled, true);
            canvas.DrawText("Enabled", new UIRect(186, y + 6, 50, 22), 11, false, SecondaryText, true);
            canvas.DrawTextRight(row.Hint + ":", new UIRect(236, y + 2, 58, 31), 11, false, enabled ? SecondaryText : MutedText);
            UIRect screen = PositionScreen(y);
            canvas.Fill(screen, ButtonEdge, 4);
            canvas.Fill(new UIRect(screen.X + 1.5f, screen.Y + 1.5f, screen.Width - 3, screen.Height - 3), Field, 3);
            for (int i = 0; i < row.Options.Length; i++)
                canvas.Fill(ScreenPositionBounds(y, i), Value(row.AuxKey) != row.Options[i] ? Track(canvas) : enabled ? Accent : ButtonEdge, 2);
        }

        private static void DrawActionButtons(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            for (int index = 0; index < row.Options.Length; index++)
                if (row.Options[index].Length != 0) DrawSmallButton(canvas, ActionButtonBounds(row, y, index), row.Options[index],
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
            new(ContentX + row.Positions[index].X, y + row.Positions[index].Y + 14, 64, 23);

        private void DrawPositionedBindings(UIRenderContext canvas, Row row, float y, uint ink)
        {
            for (int i = 0; i < row.Positions.Length; i++)
            {
                var (label, key, x, offsetY) = row.Positions[i];
                canvas.DrawText(label, new UIRect(ContentBounds.X + x, y + offsetY, 64, 14), 10, false, ink);
                UIRect field = PositionField(row, y, i);
                string caption = row.PadPort >= 0 ? PadBindingCaption(row.PadPort, key) : CaptureCaption(row, key);
                bool focused = row.PadPort >= 0 ? PadCapturing(row.PadPort, key) : capturing == row && captureKey == key;
                DrawField(canvas, field, caption, focused, true, caption.Length > 9 ? 8 : 10, centerText: true);
            }
        }

        private void DrawPartialStick(UIRenderContext canvas, Row row, float y, bool enabled)
        {
            uint ink = enabled ? SecondaryText : MutedText;
            canvas.DrawText("Partial Input (hold):", new UIRect(29, y + 6, 125, 23), 10, false, ink, true);
            DrawField(canvas, new UIRect(InputX, y + 4, 112, 25), CaptureCaption(row, row.Key), capturing == row, enabled, 10, centerText: true);
            int level = int.TryParse(Value(row.AuxKey), out int n) ? Math.Clamp(n, 0, 100) : 50;
            canvas.Fill(new UIRect(288, y + 15, 118, 4), Track(canvas), 2);
            canvas.Fill(new UIRect(288, y + 15, 118f * level / 100, 4), enabled ? Accent : MutedText, 2);
            canvas.Fill(new UIRect(283 + 118f * level / 100, y + 10, 12, 14), enabled ? Accent : MutedText, 5);
            canvas.DrawTextRight($"{level}%", new UIRect(414, y + 5, 48, 23), 10, false, ink);
        }

        private static float StickGroupX(int side) => ContentX + 10 + side * 228;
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
            canvas.Fill(new UIRect(bounds.X + 5, y - 2, trackLength, 4), Track(canvas), 2);
            canvas.Fill(new UIRect(bounds.X + 5, y - 2, progress, 4), enabled ? Accent : MutedText, 2);
            canvas.Fill(new UIRect(bounds.X + progress, y - 7, 10, 14), enabled ? Accent : MutedText, 5);
        }

        private static uint Track(UIRenderContext canvas) => canvas.NeutralColors ? UIRenderContext.OverlayTrack : Divider;

        private static void DrawPanel(UIRenderContext canvas, UIRect bounds, int radius)
        {
            if (canvas.NeutralColors) canvas.DrawOverlayFrame(bounds, UIRenderContext.OverlayList);
            else canvas.Fill(bounds, Field, radius);
        }

        private static void DrawField(UIRenderContext canvas, UIRect bounds, string caption, bool focused, bool enabled, int fontSize = 11, bool centerText = false)
        {
            if (canvas.NeutralColors)
                canvas.DrawOverlayField(bounds, focused, enabled);
            else
            {
                canvas.Fill(bounds, focused ? Selected : Field, 5);
                canvas.DrawLine(bounds.X + 3, bounds.Y + bounds.Height - 2, bounds.X + bounds.Width - 3, bounds.Y + bounds.Height - 2,
                    focused ? Accent : Divider);
            }
            canvas.DrawText(caption, new UIRect(bounds.X + 6, bounds.Y + 2, bounds.Width - 12, bounds.Height - 4), fontSize, false,
                enabled ? MainText : MutedText, !centerText);
        }

        private static void DrawSmallButton(UIRenderContext canvas, UIRect bounds, string caption, bool enabled)
        {
            if (canvas.NeutralColors)
                canvas.DrawOverlayButton(bounds, enabled);
            else
            {
                canvas.Fill(bounds, enabled ? ButtonFace : Field, 4);
                uint edge = enabled ? ButtonEdge : Divider;
                canvas.DrawLine(bounds.X + 1, bounds.Y + 1, bounds.X + bounds.Width - 2, bounds.Y + 1, edge);
                canvas.DrawLine(bounds.X + 1, bounds.Y + 1, bounds.X + 1, bounds.Y + bounds.Height - 2, edge);
                canvas.DrawLine(bounds.X + 1, bounds.Y + bounds.Height - 2, bounds.X + bounds.Width - 2, bounds.Y + bounds.Height - 2, Divider);
                canvas.DrawLine(bounds.X + bounds.Width - 2, bounds.Y + 1, bounds.X + bounds.Width - 2, bounds.Y + bounds.Height - 2, Divider);
            }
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
            canvas.Fill(new UIRect(166, y + 15, 235, 4), Track(canvas), 2);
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
                // A path inside PX86's own folder is shown relative to it; the saved path stays as it is.
                string basePath = Path.GetFullPath(ConsoleName == null
                    ? Path.Combine(AppContext.BaseDirectory, "Devices", "System")
                    : Path.Combine(AppContext.BaseDirectory, "Devices", "Consoles", ConsoleName));
                string chosenPath = Path.GetFullPath(Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path));
                string relative = Path.GetRelativePath(basePath, chosenPath);
                if (relative != "." && relative != ".." && !Path.IsPathRooted(relative) && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    display = "\\" + relative.Replace('/', '\\');
            }
            return display;
        }

        private void DrawScrollBar(UIRenderContext canvas)
        {
            if (contentHeight <= ContentBounds.Height) return;
            float top = ContentBounds.Y;
            float height = ContentBounds.Height;
            float thumbHeight = ScrollThumbHeight();
            float thumbY = top + displayedScroll * (height - thumbHeight) / (contentHeight - height);
            canvas.Fill(new UIRect(477, top, 3, height), Track(canvas), 1);
            canvas.Fill(new UIRect(476, thumbY, 5, thumbHeight), Accent, 3);
        }

        private float ScrollThumbHeight() => Math.Max(27, ContentBounds.Height * ContentBounds.Height / contentHeight);

        private void DrawSections(UIRenderContext canvas)
        {
            int shown = ActiveSection();
            if (shown != shownSection) ShowSection(shownSection = shown);
            ScrollSectionsTo(sectionScroll);
            int font = (int)Math.Round(11 * SectionStep / SectionPitch);
            int clip = canvas.PushClip(SectionsBounds);
            for (int i = 0; i < SectionCount; i++)
            {
                UIRect bounds = SectionBounds(i);
                if (bounds.Y + bounds.Height < SectionsBounds.Y || bounds.Y > SectionsBottom) continue;
                bool active = i == shown;
                if (active) canvas.Tint(bounds, Accent, 43);
                string sidebarLabel = sections[i].Label;
                canvas.DrawText(sidebarLabel, new UIRect(500, bounds.Y + 1, 112, bounds.Height - 2), sidebarLabel.Length > 18 ? Math.Min(9, font) : font, active, active ? MainText : SecondaryText, true);
            }
            canvas.PopClip(clip);
            if (!SectionsScroll) return;
            canvas.Fill(new UIRect(619, SectionsBounds.Y, 3, SectionsBounds.Height), Track(canvas), 1);
            canvas.Fill(new UIRect(618, SectionThumbY, 5, SectionThumbHeight), Accent, 3);
        }

        public virtual bool OnSettingsPointerDown(UIRenderContext canvas, int x, int y)
        {
            if (pickerPort >= 0) return PickerPointerDown(canvas.ToVirtualX(x), canvas.ToVirtualY(y));
            CancelPadCapture();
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
            if (SectionAt(canvas.ToVirtualX(x), canvas.ToVirtualY(y)) is >= 0 and int section)
            {
                SelectSection(section);
                return true;
            }
            if (SectionsScroll && canvas.HitTest(SectionBarBounds, x, y))
            {
                BeginSectionBarDrag(canvas.ToVirtualY(y));
                return true;
            }
            if (canvas.HitTest(ScrollBarBounds, x, y) && contentHeight > ContentBounds.Height)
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
                        if (px >= 379) Set(row.AuxKey, IsOn(row.AuxKey) ? "0" : "1");
                        else BeginEdit(canvas, row, px, rowY);
                        return true;
                    case Kind.ScreenLayout:
                        for (int option = 0; option < row.Options.Length; option++)
                        {
                            if (!Contains(ScreenLayoutBounds(rowY, option), px, py)) continue;
                            Set(row.Key, row.Options[option]);
                            break;
                        }
                        return true;
                    case Kind.ScreenPosition:
                        if (px < PositionScreen(rowY).X)
                        {
                            Set(row.Key, IsOn(row.Key) ? "0" : "1");
                            return true;
                        }
                        for (int option = 0; option < row.Options.Length; option++)
                        {
                            if (!Contains(ScreenPositionBounds(rowY, option), px, py)) continue;
                            Set(row.AuxKey, row.Options[option]);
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
                        bool folder = row.FolderOnly || row.ModeKey.Length > 0 && Is(row.ModeKey, "Folder Mode");
                        string current = Value(row.Key);
                        // The picker starts in the nearest existing folder of a relative or missing path.
                        string initialDirectory = string.IsNullOrWhiteSpace(current) ? row.DefaultFolder :
                            (row.FolderOnly || folder && Directory.Exists(current) ? current : Path.GetDirectoryName(current) ?? row.DefaultFolder);
                        string? path = folder ? UserInterface.PickSettingsFolder(row.Label, initialDirectory) :
                            UserInterface.PickSettingsFile(row.Label, row.ExpansionPack, initialDirectory);
                        if (!string.IsNullOrWhiteSpace(path)) Set(row.Key, path);
                        // A modal picker outlives the mouse-down event; don't capture that stale press.
                        return false;
                    case Kind.Turbo:
                        if (Contains(TurboKeyBounds(rowY), px, py)) BeginCapture(row, row.AuxKey);
                        else
                        {
                            dragging = row;
                            SetSlider(row, px, false);
                        }
                        return true;
                    case Kind.Slider:
                        dragging = row;
                        SetSlider(row, px, false);
                        return true;
                    case Kind.Number:
                        BeginEdit(canvas, row, px, rowY);
                        return true;
                    case Kind.NumberPair:
                        BeginEdit(canvas, row, px, rowY, px < 279 ? row.Key : row.AuxKey);
                        return true;
                    case Kind.IPv4Override:
                        if (px >= 366) Set(row.AuxKey, IsOn(row.AuxKey) ? "0" : "1");
                        else
                        {
                            for (int octet = 0; octet < 4; octet++)
                                if (px >= 160 + octet * 51 && px < 199 + octet * 51)
                                {
                                    BeginEdit(canvas, row, px, rowY, $"{row.Key}.{octet}");
                                    break;
                                }
                        }
                        return true;
                    case Kind.TextField:
                        BeginEdit(canvas, row, px, rowY);
                        return true;
                    case Kind.NumberToggle:
                        if (px >= 284) Set(row.AuxKey, IsOn(row.AuxKey) ? "0" : "1");
                        else BeginEdit(canvas, row, px, rowY);
                        return true;
                    case Kind.ActionToggle:
                        if (px >= 282) Set(row.Key, IsOn(row.Key) ? "0" : "1");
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
                            if (row.PadPort >= 0) BeginPadCapture(row.PadPort, row.Positions[index].Key);
                            else BeginCapture(row, row.Positions[index].Key);
                            break;
                        }
                        return true;
                    case Kind.CheckList:
                        foreach (var (item, bounds) in PartsOf(row, rowY))
                        {
                            if (!Contains(bounds, px, py)) continue;
                            string checkKey = row.Bindings[item].Key;
                            Set(checkKey, IsOn(checkKey) ? "0" : "1");
                            break;
                        }
                        return true;
                    case Kind.EntryList:
                        int chosen = (int)((py - rowY - 28) / 24);
                        int length = row.ListItems?.Invoke().Length ?? 0;
                        if (py >= rowY + 28 && chosen >= 0 && chosen < length)
                            row.SelectItem?.Invoke(chosen);
                        return true;
                    case Kind.ButtonList:
                        foreach (var (item, bounds) in PartsOf(row, rowY))
                        {
                            if (!Contains(bounds, px, py)) continue;
                            row.SelectItem!(item);
                            Layout();
                            break;
                        }
                        return true;
                    case Kind.ActionButtons:
                        for (int index = 0; index < row.Options.Length; index++)
                        {
                            if (!Contains(ActionButtonBounds(row, rowY, index), px, py)) continue;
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
                    case Kind.ControllerPort:
                        ControllerPortPressed(row, px, py, rowY);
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
            chosenSection = -1;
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
            if (sectionBarDragging) { ScrollSectionsToPointer(canvas.ToVirtualY(y)); return true; }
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
            if (sectionBarDragging) { sectionBarDragging = false; return true; }
            if (dragging == null) return false;
            if (dragging.Type == Kind.DualStickLevels || dragging.Type == Kind.DualStickPartials)
                SetCompactStickSlider(dragging, draggingSide, canvas.ToVirtualX(x), true);
            else SetSlider(dragging, canvas.ToVirtualX(x), true);
            dragging = null;
            return true;
        }

        public virtual void OnSettingsPointerCancel()
        {
            sectionBarDragging = false;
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
            if (row.Type == Kind.Turbo) { SetTurbo(row, x, save); return; }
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

        // Over the list of sections the wheel moves the list, when it has more than fits.
        internal bool OnSettingsWheel(UIRenderContext canvas, int x, int y, int steps)
        {
            if (openDropdown != null || pickerPort >= 0 || !SectionsScroll ||
                !canvas.HitTest(SectionsBounds, x, y) && !canvas.HitTest(SectionBarBounds, x, y)) return OnSettingsWheel(steps);
            float previous = sectionScroll;
            ScrollSectionsTo(sectionScroll - steps * SectionStep * 2);
            return previous != sectionScroll;
        }

        public virtual bool OnSettingsWheel(int steps)
        {
            if (pickerPort >= 0) return true;
            CancelPadCapture();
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
            if (previous != scroll) chosenSection = -1;
            return previous != scroll;
        }

        public virtual bool IsSettingsInteractiveAt(UIRenderContext canvas, int x, int y)
        {
            if (openDropdown != null || pickerPort >= 0) return true;
            Layout();
            if (SectionAt(canvas.ToVirtualX(x), canvas.ToVirtualY(y)) >= 0 || SectionsScroll && canvas.HitTest(SectionBarBounds, x, y)) return true;
            if (canvas.HitTest(ScrollBarBounds, x, y)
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
                else if (row.Type == Kind.Number && row.Maximum > 0 && number > row.Maximum) accept = false;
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
            if (row.Type is Kind.PositionedBindings or Kind.DualStickPartials or Kind.Turbo)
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
            if (captureKeys.Count > 0)
            {
                Func<int, string> format = capturing?.StoreVirtualKeys == true ? Input.HostKeyboard.NameOf : KeyName;
                if (capturing is { Type: Kind.PositionedBindings, StoreVirtualKeys: true }) captureKeys.RemoveRange(0, captureKeys.Count - 1);
                Set(captureKey, string.Join("+", captureKeys.Select(format)));
            }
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

        public virtual bool CapturesSettingsKeyboard() => editing != null || capturing != null || openDropdown != null ||
            pickerPort >= 0 || padCaptureDevice != null;

        public virtual bool OnSettingsKeyDown(int key, bool controlDown)
        {
            if (pickerPort >= 0)
            {
                if (key == 27) ClosePicker();
                return true;
            }
            if (PadCaptureKey(key)) return true;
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
            EditKey(key, controlDown);
            return true;
        }

        public virtual bool OnSettingsCharacter(char ch)
        {
            if (editing == null) return false;
            if (!char.IsControl(ch)) InsertEdit(ch.ToString());
            return true;
        }

        protected static string KeyCaption(string value)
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
