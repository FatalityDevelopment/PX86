using System;

namespace PX86
{
    // Rows of a scrolling list in a frame: where they are, which one is chosen and the scroll
    // bar. The page draws what the rows hold.
    internal sealed class UIListPane
    {
        private const uint Panel = 0x00302520, Accent = 0x00EFB06A;
        private const float BarWidth = 5;

        public UIRect Bounds { get; private set; }
        public readonly float RowHeight;
        public int Visible { get; private set; }
        public int Count { get; private set; }
        public int Selected = -1;
        public int Top { get; private set; }
        private bool dragging;
        private float grab;

        public UIListPane(UIRect bounds, float rowHeight)
        {
            RowHeight = rowHeight;
            Place(bounds);
        }

        public void Place(UIRect bounds)
        {
            Bounds = bounds;
            Visible = (int)(bounds.Height / RowHeight + 0.01f);
            Top = Math.Clamp(Top, 0, LastTop);
        }

        private int LastTop => Math.Max(0, Count - Visible);
        public int End => Math.Min(Count, Top + Visible);

        public void SetCount(int count)
        {
            Count = count;
            if (Selected >= count) Selected = count - 1;
            Top = Math.Clamp(Top, 0, LastTop);
        }

        public void Reset(int count, int selected = -1)
        {
            Top = 0;
            Selected = -1;
            SetCount(count);
            if (selected >= 0) Select(selected);
        }

        public void Select(int index)
        {
            Selected = index;
            if (index >= 0) Show(index);
        }

        public void Show(int index) => Top = Math.Clamp(Math.Clamp(Top, index - Visible + 1, index), 0, LastTop);
        // A block of rows, from its first one.
        public void Show(int first, int last)
        {
            Show(last);
            Show(first);
        }
        public void Scroll(int rows) => Top = Math.Clamp(Top + rows, 0, LastTop);

        public UIRect Row(int index) => new(Bounds.X + 2, Bounds.Y + (index - Top) * RowHeight, Bounds.Width - 4 - BarWidth, RowHeight);

        public int RowAt(UIRenderContext canvas, int x, int y)
        {
            if (!canvas.HitTest(Bounds, x, y) || OnBar(canvas, x)) return -1;
            int index = Top + (int)((canvas.ToVirtualY(y) - Bounds.Y) / RowHeight);
            return index < End ? index : -1;
        }

        private bool OnBar(UIRenderContext canvas, int x) => LastTop > 0 && canvas.ToVirtualX(x) >= Bounds.X + Bounds.Width - BarWidth - 3;

        private UIRect Thumb()
        {
            float height = Math.Max(14, Bounds.Height * Visible / Count);
            return new UIRect(Bounds.X + Bounds.Width - BarWidth + 1, Bounds.Y + (Bounds.Height - height) * Top / Math.Max(1, LastTop), BarWidth - 2, height);
        }

        // True when the press is on the scroll bar.
        public bool PressBar(UIRenderContext canvas, int x, int y)
        {
            if (!canvas.HitTest(Bounds, x, y) || !OnBar(canvas, x)) return false;
            UIRect thumb = Thumb();
            float py = canvas.ToVirtualY(y);
            grab = py >= thumb.Y && py < thumb.Y + thumb.Height ? py - thumb.Y : thumb.Height / 2;
            dragging = true;
            return Drag(canvas, y);
        }

        public bool Drag(UIRenderContext canvas, int y)
        {
            if (!dragging) return false;
            float travel = Bounds.Height - Thumb().Height;
            if (travel > 0) Top = Math.Clamp((int)Math.Round((canvas.ToVirtualY(y) - grab - Bounds.Y) / travel * LastTop), 0, LastTop);
            return true;
        }

        public void EndDrag() => dragging = false;

        public void Draw(UIRenderContext canvas)
        {
            if (canvas.NeutralColors) canvas.DrawOverlayFrame(Bounds, UIRenderContext.OverlayList);
            else canvas.Tint(Bounds, Panel, 115);
            if (Selected >= Top && Selected < End) canvas.Tint(Row(Selected), Accent, 46);
            if (LastTop > 0) canvas.Tint(Thumb(), Accent, 130);
        }
    }
}
