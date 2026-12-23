using System;

namespace PX86
{
    public readonly struct UIRect
    {
        public readonly float X;
        public readonly float Y;
        public readonly float Width;
        public readonly float Height;

        public UIRect(float x, float y, float width, float height)
        {
            X = x;
            Y = y;
            Width = width;
            Height = height;
        }
    }

    /// <summary>
    /// Extend this class for new widgets. Pages do not need any window or Vulkan references.
    /// </summary>
    public abstract class UIControl
    {
        public UIRect Bounds;
        public bool Enabled = true;
        public bool Visible = true;

        protected UIControl(UIRect bounds)
        {
            Bounds = bounds;
        }

        internal abstract void Draw(UIRenderContext canvas, bool hovered);

        internal virtual void Click()
        {
        }
    }

    public sealed class UILabel : UIControl
    {
        public string Text;
        public int FontSize;

        public UILabel(string text, UIRect bounds, int fontSize = 22) : base(bounds)
        {
            Text = text;
            FontSize = fontSize;
        }

        internal override void Draw(UIRenderContext canvas, bool hovered)
        {
            canvas.DrawText(Text, Bounds, FontSize, false);
        }
    }

    /// <summary>
    /// Image loaded and drawn by the host UI only. The GS renderer never sees it.
    /// </summary>
    public sealed class UIImage : UIControl
    {
        public string FilePath;

        public UIImage(string filePath, UIRect bounds) : base(bounds)
        {
            FilePath = filePath;
        }

        internal override void Draw(UIRenderContext canvas, bool hovered)
        {
            if (!canvas.DrawImage(FilePath, Bounds))
            {
                canvas.DrawText("PX86 splash artwork missing", new UIRect(100, 185, 440, 60), 20, true);
            }
        }
    }

    // Combo-box field. The page owns and draws the option list above other controls.
    // This is never styled or painted as a menu button.
    public sealed class UIDropdown : UIControl
    {
        public string Value = string.Empty;
        public bool Open;
        public Action? Callback;

        public UIDropdown(UIRect bounds, Action? callback = null) : base(bounds)
        {
            Callback = callback;
        }

        internal override void Draw(UIRenderContext canvas, bool hovered)
        {
            // This is an inline selector alongside Quick Play, not a boxed field.
            // Keep Bounds for mouse input; paint only the selected slot and arrow.
            uint color = Enabled ? 0x00F7F2ECu : 0x00757575u;
            uint arrowColor = Enabled ? (hovered || Open ? 0x00EFB06Au : color) : color;
            canvas.DrawText(Value, new UIRect(Bounds.X, Bounds.Y, Bounds.Width - 18, Bounds.Height),
                10, false, color, true);
            canvas.DrawText("▼", new UIRect(Bounds.X + Bounds.Width - 22, Bounds.Y, 18, Bounds.Height),
                10, false, arrowColor);
        }

        internal override void Click()
        {
            if (Enabled) Callback?.Invoke();
        }
    }

    public sealed class UIButton : UIControl
    {
        public string Caption;
        public Action? Callback;
        public bool MenuStyle;
        public bool Compact;
        public uint? Light; // A status light before the caption; both are centered.
        private (string Caption, int Width, float Text) measured;

        public UIButton(string caption, UIRect bounds, Action? callback = null) : base(bounds)
        {
            Caption = caption;
            Callback = callback;
        }

        internal override void Draw(UIRenderContext canvas, bool hovered)
        {
            if (Caption == "────────")
            {
                canvas.DrawLine(Bounds.X + 19, Bounds.Y + Bounds.Height / 2,
                    Bounds.X + Bounds.Width - 19, Bounds.Y + Bounds.Height / 2, 0x00483B32, 1);
                return;
            }
            if (Light is uint light)
            {
                canvas.DrawMenuButton(string.Empty, Bounds, hovered && Enabled, Enabled, bar: false);
                if (measured.Caption != Caption || measured.Width != canvas.PixelWidth)
                    measured = (Caption, canvas.PixelWidth, canvas.TextOffsets(Caption, 13)[^1]);
                float x = Bounds.X + (Bounds.Width - measured.Text - 15) / 2, y = Bounds.Y + Bounds.Height / 2;
                uint color = Enabled ? light : 0x00746C66u;
                canvas.Fill(new UIRect(x + 1, y - 3.5f, 8, 8), color, 8);
                canvas.DrawText(Caption, new UIRect(x + 15, Bounds.Y, measured.Text + 4, Bounds.Height), 13, false,
                    !Enabled ? 0x00746C66u : hovered ? 0x00F8D5AEu : 0x00E8DED2u, true);
                return;
            }
            if (MenuStyle) canvas.DrawMenuButton(Caption, Bounds, hovered && Enabled, Enabled, Compact);
            else canvas.DrawButton(Caption, Bounds, hovered && Enabled, Enabled);
        }

        internal override void Click()
        {
            if (Enabled)
            {
                Callback?.Invoke();
            }
        }
    }
}
