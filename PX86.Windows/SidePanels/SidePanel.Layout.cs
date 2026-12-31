using System;
using System.Collections.Generic;

namespace PX86
{
    public partial class SidePanel
    {
        private void SnapshotButtons()
        {
            // Preserve already-decoded native icons when only captions, actions,
            // or another button's state changed. Decoding every PNG on each
            // model update introduces an avoidable stall on the UI thread.
            List<PanelButton> previous = new List<PanelButton>(displayedButtons);
            displayedButtons.Clear();

            foreach (PanelButton button in buttons)
            {
                PanelButton copy = button.Clone();
                copy.NativeImage = IntPtr.Zero;
                copy.NativeStream = IntPtr.Zero;
                copy.NativeIcon = IntPtr.Zero;

                PanelButton? old = previous.Find(item => string.Equals(item.Name, copy.Name, StringComparison.Ordinal));

                if (old != null && Equals(old.Icon, copy.Icon))
                {
                    copy.NativeImage = old.NativeImage;
                    copy.NativeStream = old.NativeStream;
                    copy.NativeIcon = old.NativeIcon;

                    // The new snapshot owns these handles from now on.
                    old.NativeImage = IntPtr.Zero;
                    old.NativeStream = IntPtr.Zero;
                    old.NativeIcon = IntPtr.Zero;
                }
                else
                {
                    LoadImage(copy);
                }

                displayedButtons.Add(copy);
            }

            foreach (PanelButton button in previous)
            {
                ReleaseImage(button);
            }

            // Alignment takes priority over index: Top / Center / Tools / Bottom.
            // Index sorting is independent within each group, insertion order breaks ties.
            displayedButtons.Sort((a, b) =>
            {
                int group = a.Alignment.CompareTo(b.Alignment);

                if (group != 0)
                {
                    return group;
                }

                int index = a.Position.CompareTo(b.Position);
                return index != 0 ? index : a.Order.CompareTo(b.Order);
            });

        }

        private void LayoutButtons(int panelHeight)
        {
            int topCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Top).Count;
            int centerCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Center).Count;
            int toolsCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Tools).Count;
            int bottomCount = displayedButtons.FindAll(button => button.Alignment == Alignment.Bottom).Count;
            int topStart = FullCaption ? CaptionIconTop : IconOnlyTop;
            int available = panelHeight - FooterInset - topStart;
            // Keep the capture controls accessible in a 480-line window too.
            int pitch = Math.Clamp(available / Math.Max(1, displayedButtons.Count), 28, IconPitch);
            int rowHeight = Math.Min(IconSize, pitch);
            int topEnd = topStart + topCount * pitch;
            int bottomStart = Math.Max(topEnd, panelHeight - FooterInset - bottomCount * pitch);
            // The same space above, between and below the two groups in the middle.
            int gap = Math.Max(0, (bottomStart - topEnd - (centerCount + toolsCount) * pitch) / (toolsCount == 0 ? 2 : 3));
            int centerStart = topEnd + gap;
            int toolsStart = centerStart + centerCount * pitch + gap;
            int topIndex = 0;
            int centerIndex = 0;
            int toolsIndex = 0;
            int bottomIndex = 0;

            foreach (PanelButton button in displayedButtons)
            {
                int y = button.Alignment switch
                {
                    Alignment.Top => topStart + topIndex++ * pitch,
                    Alignment.Center => centerStart + centerIndex++ * pitch,
                    Alignment.Tools => toolsStart + toolsIndex++ * pitch,
                    _ => bottomStart + bottomIndex++ * pitch
                };

                if (button.Alignment is Alignment.Center or Alignment.Tools && y + rowHeight > bottomStart)
                {
                    y = panelHeight;
                }

                // Full-caption rows are wide and left-aligned. Icon-only buttons
                // remain 32px and are centered beneath the short title.
                if (FullCaption)
                {
                    button.Bounds = new RECT { left = ButtonHorizontalPadding, top = y, right = expandedWidth - ButtonHorizontalPadding, bottom = y + rowHeight };
                }
                else
                {
                    int left = (expandedWidth - IconSize) / 2;
                    button.Bounds = new RECT { left = left, top = y, right = left + IconSize, bottom = y + rowHeight };
                }
            }
        }

        private int HitButton(int x, int y)
        {
            for (int i = 0; i < displayedButtons.Count; i++)
            {
                RECT bounds = displayedButtons[i].Bounds;

                if (x >= bounds.left && x < bounds.right && y >= bounds.top && y < bounds.bottom)
                {
                    return i;
                }
            }

            return -1;
        }
    }
}
