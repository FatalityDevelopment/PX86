using System;
using System.Collections.Generic;

namespace PX86.Menus.ConsoleSettings
{
    // The selectable parts of each row: one list for the mouse cursor, the soft
    // highlight and keyboard/controller movement.
    public abstract partial class SettingsPage
    {
        private static readonly object DropdownOptions = new(), PickerDevices = new(), ScrollBarOwner = new();
        private const int SliderPart = 0x100;
        private readonly List<(int Part, UIRect Bounds)> rowParts = new();
        private (object Owner, int Part)? focusRequest;

        private const float SectionPitch = 29, SmallestSectionPitch = 23;
        private float sectionScroll, sectionBarGrab;
        private bool sectionBarDragging;
        private int chosenSection = -1, chosenScroll, shownSection = -1;

        // Where the list of sections ends: above the buttons of the menu.
        protected virtual float SectionsBottom => 361;
        private UIRect SectionsBounds => new(493, 52, 122, SectionsBottom - 52);
        // The list gets a little smaller when it is full, and scrolls when that is not enough.
        private float SectionStep => Math.Clamp((SectionsBounds.Height + 3) / Math.Max(1, SectionCount), SmallestSectionPitch, SectionPitch);
        private float SectionScrollRange => Math.Max(0, SectionCount * SectionStep - 3 - SectionsBounds.Height);
        private bool SectionsScroll => SectionScrollRange > 0.5f;
        private UIRect SectionBounds(int index) => new(493, 52 + index * SectionStep - sectionScroll, 122, SectionStep - 3);
        private UIRect SectionBarBounds => new(615, 52, 11, SectionsBounds.Height);
        private float SectionThumbHeight => Math.Max(20, SectionsBounds.Height * SectionsBounds.Height / (SectionsBounds.Height + SectionScrollRange));

        private int SectionAt(float x, float y)
        {
            if (!Contains(SectionsBounds, x, y)) return -1;
            for (int i = 0; i < SectionCount; i++)
                if (Contains(SectionBounds(i), x, y)) return i;
            return -1;
        }

        private void ScrollSectionsTo(float value) => sectionScroll = Math.Clamp(value, 0, SectionScrollRange);

        private void ShowSection(int index)
        {
            if (index < 0) return;
            float top = index * SectionStep;
            if (sectionScroll > top) ScrollSectionsTo(top);
            else if (sectionScroll < top + SectionStep - 3 - SectionsBounds.Height) ScrollSectionsTo(top + SectionStep - 3 - SectionsBounds.Height);
        }

        private void ScrollSectionsToPointer(float y) =>
            ScrollSectionsTo((y - SectionsBounds.Y - sectionBarGrab) * SectionScrollRange / (SectionsBounds.Height - SectionThumbHeight));

        private float SectionThumbY => SectionsBounds.Y + sectionScroll * (SectionsBounds.Height - SectionThumbHeight) / SectionScrollRange;

        private void BeginSectionBarDrag(float y)
        {
            sectionBarDragging = true;
            sectionBarGrab = y >= SectionThumbY && y < SectionThumbY + SectionThumbHeight ? y - SectionThumbY : SectionThumbHeight * 0.5f;
            ScrollSectionsToPointer(y);
        }

        // The section that is read. The last ones cannot reach the top of the page,
        // so the line that decides moves down to its end with the last part of the way.
        private int ActiveSection()
        {
            if (sectionTabs) return selectedSection;
            if (chosenSection >= 0 && chosenSection < SectionCount && scroll == chosenScroll) return chosenSection;
            float height = ContentBounds.Height, maximum = contentHeight - height, line = displayedScroll + 30;
            if (maximum > 0)
            {
                float last = Math.Min(maximum, height / 2);
                line += (height - 30) * Math.Clamp((displayedScroll - maximum + last) / last, 0, 1);
            }
            int active = -1;
            for (int i = 0; i < SectionCount; i++)
                if (sections[i].Top >= 0 && sections[i].Top <= line) active = i;
            return active;
        }
        private UIRect ScrollBarBounds => new(472, ContentBounds.Y, 12, ContentBounds.Height);

        private List<(int Part, UIRect Bounds)> PartsOf(Row row, float y)
        {
            List<(int, UIRect)> parts = rowParts;
            parts.Clear();
            switch (row.Type)
            {
                case Kind.ControllerPort:
                    parts.Add((0, PortSetButton(y)));
                    if (PortDevice(row.DefaultNumber).Length > 0) parts.Add((1, PortRemoveButton(y)));
                    break;
                case Kind.Toggle:
                    parts.Add((0, CheckBounds(164, 186, y + 4, 25, "Enabled", 11)));
                    break;
                case Kind.HexOverride:
                    parts.Add((0, new UIRect(InputX, y + 4, 215, 25)));
                    parts.Add((1, CheckBounds(384, 404, y + 4, 25, "Enabled", 10)));
                    break;
                case Kind.ScreenLayout:
                    for (int i = 0; i < row.Options.Length; i++) parts.Add((i, ScreenLayoutBounds(y, i)));
                    break;
                case Kind.ScreenPosition:
                    parts.Add((0, CheckBounds(164, 186, y + 4, 25, "Enabled", 11)));
                    if (!IsOn(row.Key)) break;
                    for (int i = 0; i < row.Options.Length; i++) parts.Add((i + 1, ScreenPositionBounds(y, i)));
                    break;
                case Kind.Choice:
                    for (int i = 0; i < row.Options.Length; i++)
                        if (Array.IndexOf(row.DisabledOptions, row.Options[i]) < 0) parts.Add((i, ChoiceBounds(row, y, i)));
                    break;
                case Kind.Path:
                    parts.Add((0, new UIRect(433, y + 4, 30, 25)));
                    break;
                case Kind.Slider:
                    parts.Add((SliderPart, new UIRect(InputX, y + 4, 249, 25)));
                    break;
                case Kind.Number:
                    parts.Add((0, new UIRect(InputX, y + 4, 129, 25)));
                    break;
                case Kind.NumberPair:
                    parts.Add((0, new UIRect(InputX, y + 4, 102, 25)));
                    parts.Add((1, new UIRect(286, y + 4, 102, 25)));
                    break;
                case Kind.IPv4Override:
                    for (int i = 0; i < 4; i++) parts.Add((i, new UIRect(160 + i * 51, y + 4, 39, 25)));
                    parts.Add((4, CheckBounds(371, 392, y + 4, 25, "Enabled", 10)));
                    break;
                case Kind.TextField:
                    parts.Add((0, new UIRect(InputX, y + 4, 303, 25)));
                    break;
                case Kind.NumberToggle:
                    parts.Add((0, new UIRect(InputX, y + 4, 115, 25)));
                    parts.Add((1, CheckBounds(293, 316, y + 4, 25, "Enabled", 11)));
                    break;
                case Kind.ActionToggle:
                    parts.Add((0, CheckBounds(287, 310, y + 4, 25, "Enabled", 11)));
                    break;
                case Kind.Dropdown:
                    parts.Add((0, DropdownFieldBounds(row, y)));
                    if (row.Callback != null) parts.Add((1, new UIRect(393, y + 4, 70, 25)));
                    break;
                case Kind.Key:
                    parts.Add((0, new UIRect(InputX, y + 4, 112, 25)));
                    break;
                case Kind.Turbo:
                    parts.Add((SliderPart, TurboSliderBounds(y)));
                    parts.Add((0, TurboKeyBounds(y)));
                    break;
                case Kind.PartialStick:
                    parts.Add((0, new UIRect(InputX, y + 4, 112, 25)));
                    parts.Add((SliderPart, new UIRect(279, y + 4, 133, 25)));
                    break;
                case Kind.DualStickLevels:
                    for (int side = 0; side < 2; side++) parts.Add((SliderPart + side, StickLevelBounds(y, side)));
                    break;
                case Kind.DualStickPartials:
                    for (int side = 0; side < 2; side++)
                    {
                        parts.Add((side, StickPartialKeyBounds(y, side)));
                        parts.Add((SliderPart + side, StickPartialLevelBounds(y, side)));
                    }
                    break;
                case Kind.Bindings:
                    for (int i = 0; i < row.Bindings.Length; i++) parts.Add((i, BindingField(row, y, i)));
                    break;
                case Kind.PositionedBindings:
                    for (int i = 0; i < row.Positions.Length; i++) parts.Add((i, PositionField(row, y, i)));
                    break;
                case Kind.EntryList:
                    int items = row.ListItems?.Invoke().Length ?? 0;
                    for (int i = 0; i < items; i++) parts.Add((i, new UIRect(54, y + 28 + i * 24, 406, 23)));
                    break;
                case Kind.CheckList:
                    for (int i = 0; i < row.Bindings.Length; i++)
                    {
                        var (itemX, itemY) = CheckItem(row, y, i);
                        parts.Add((i, CheckBounds(itemX, itemX + 25, itemY, 25, row.Bindings[i].Label, 11)));
                    }
                    break;
                case Kind.ButtonList:
                    for (int i = 0; i < row.Bindings.Length; i++)
                        if (row.ItemEnabled!(i)) parts.Add((i, ItemButtonBounds(row, y, i)));
                    break;
                case Kind.ActionButtons:
                    for (int i = 0; i < row.Options.Length; i++)
                        if (i >= row.ActionEnabled.Length || row.ActionEnabled[i]()) parts.Add((i, ActionButtonBounds(row, y, i)));
                    break;
                case Kind.Button:
                    parts.Add((0, new UIRect(InputX, y + 4, 120, 25)));
                    break;
            }
            return parts;
        }

        private bool HitRowControl(Row row, float x, float y, float rowY)
        {
            foreach (var (_, bounds) in PartsOf(row, rowY))
                if (Contains(bounds, x, y)) return true;
            return false;
        }

        internal int SettingsNavigationLayer => openDropdown != null || pickerPort >= 0 ? 1 : 0;
        internal bool HasSettingsTextFocus => editing != null;
        internal bool HasSettingsInputCapture => capturing != null || padCaptureDevice != null || pickerPort >= 0;

        internal (object Owner, int Part)? SettingsDefaultFocus =>
            openDropdown == null ? null : (DropdownOptions, Array.IndexOf(DropOptions(openDropdown), Value(openDropdown.Key)));

        internal (object Owner, int Part)? TakeSettingsFocusRequest()
        {
            var request = focusRequest;
            focusRequest = null;
            return request;
        }

        internal void CollectSettingsTargets(List<UITarget> targets)
        {
            Layout();
            if (pickerPort >= 0)
            {
                // A device is picked with the mouse or by pressing a button on it.
                UIRect picker = PickerBounds();
                for (int i = 0; i < Math.Min(pickerDevices.Count, 6); i++)
                    targets.Add(new UITarget(PickerDevices, i, new UIRect(picker.X + 2, picker.Y + i * 25 + 1, picker.Width - 4, 23), UITargetUse.Pointer));
                return;
            }
            if (openDropdown != null)
            {
                if (openDropdown.Top < 0) return;
                string[] options = DropOptions(openDropdown);
                UIRect popup = DropdownPopupBounds(openDropdown, options.Length);
                float width = popup.Width - (options.Length > 7 ? 18 : 4);
                for (int i = 0; i < options.Length; i++)
                    if (Array.IndexOf(openDropdown.GroupHeaders, options[i]) < 0)
                        targets.Add(new UITarget(DropdownOptions, i, new UIRect(popup.X + 2, popup.Y + (i - dropdownFirst) * 25 + 1, width, 23), clip: popup));
                return;
            }
            foreach (Row row in rows)
            {
                if (row.Top < 0 || !Enabled(row)) continue;
                foreach (var (part, bounds) in PartsOf(row, ContentBounds.Y + row.Top - displayedScroll))
                    targets.Add(new UITarget(row, part, bounds, clip: ContentBounds, column: ContentBounds));
            }
            for (int i = 0; i < SectionCount; i++)
                targets.Add(new UITarget(sections[i], -1, SectionBounds(i), clip: SectionsBounds));
            if (SectionsScroll) targets.Add(new UITarget(ScrollBarOwner, 1, SectionBarBounds, UITargetUse.Pointer));
            if (contentHeight > ContentBounds.Height)
                targets.Add(new UITarget(ScrollBarOwner, 0, ScrollBarBounds, UITargetUse.Pointer));
        }

        // Scrolls the focused part into view.
        internal void OnSettingsNavigationFocus(object owner, int part)
        {
            if (ReferenceEquals(owner, DropdownOptions))
            {
                if (openDropdown == null) return;
                // Keep the option above in view too: it may be the group's header.
                if (part - 1 < dropdownFirst) dropdownFirst = part - 1;
                else if (part > dropdownFirst + 6) dropdownFirst = part - 6;
                dropdownFirst = Math.Clamp(dropdownFirst, 0, Math.Max(0, DropOptions(openDropdown).Length - 7));
                return;
            }
            if (owner is Row { Type: Kind.Section } section) { ShowSection(sections.IndexOf(section)); return; }
            if (owner is not Row row || row.Top < 0) return;
            foreach (var (index, bounds) in PartsOf(row, row.Top))
            {
                if (index != part) continue;
                int top = bounds.Y < 80 ? 0 : (int)bounds.Y - 34;
                int bottom = (int)(bounds.Y + bounds.Height - ContentBounds.Height) + 12;
                if (scroll > top) scroll = top;
                else if (scroll < bottom) scroll = bottom;
                scroll = Math.Clamp(scroll, 0, Math.Max(0, contentHeight - (int)ContentBounds.Height));
                return;
            }
        }

        internal bool OnSettingsNavigate(UITarget focus, NavigationCommand command)
        {
            if (focus.Owner is not Row row) return false;
            if (command == NavigationCommand.Select)
            {
                // The part is clicked where it is drawn, so finish the scroll first.
                displayedScroll = scroll;
                if (row.Type != Kind.Section) return focus.Part >= SliderPart;
                SelectSection(sections.IndexOf(row));
                FocusFirstPart(row);
                return true;
            }
            if (focus.Part < SliderPart || command is not (NavigationCommand.Left or NavigationCommand.Right)) return false;
            bool right = focus.Part != SliderPart;
            string key = row.Type switch
            {
                Kind.PartialStick => row.AuxKey,
                Kind.DualStickLevels => right ? row.RightKey : row.Key,
                Kind.DualStickPartials => right ? row.RightAuxKey : row.AuxKey,
                _ => row.Key
            };
            if (row.Type == Kind.Turbo)
            {
                int speed = Turbo.Parse(Value(key)), stepped = NextTurbo(speed, command == NavigationCommand.Right);
                if (stepped == speed) return false;
                Set(key, stepped.ToString());
                return true;
            }
            int current = int.TryParse(Value(key), out int value) ? Math.Clamp(value, 0, row.Maximum) : row.DefaultNumber;
            int step = Math.Max(1, row.Maximum / 20);
            int next = Math.Clamp(current + (command == NavigationCommand.Left ? -step : step), 0, row.Maximum);
            if (next == current) return false;
            Set(key, next.ToString());
            return true;
        }

        private void SelectSection(int index)
        {
            if (sectionTabs)
            {
                selectedSection = index;
                scroll = 0;
                displayedScroll = 0;
                Layout();
            }
            else
            {
                scroll = Math.Clamp(sections[index].Top, 0, Math.Max(0, contentHeight - (int)ContentBounds.Height));
                (chosenSection, chosenScroll) = (index, scroll);
            }
        }

        private void FocusFirstPart(Row section)
        {
            for (int i = rows.IndexOf(section) + 1; i < rows.Count && rows[i].Type != Kind.Section; i++)
            {
                if (rows[i].Top < 0 || !Enabled(rows[i])) continue;
                var parts = PartsOf(rows[i], 0);
                if (parts.Count == 0) continue;
                focusRequest = (rows[i], parts[0].Part);
                return;
            }
        }
    }
}
