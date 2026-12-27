using System;

namespace PX86
{
    // Layout coordinates are independent of the client dimensions. Geometry,
    // textures, fog, blur and blending are rendered by the Vulkan UI painter.
    public sealed class UIRenderContext
    {
        private const float LayoutWidth = 640.0f;
        private const float LayoutHeight = 448.0f;
        private readonly UIVulkanCanvas? gpu;
        private readonly float scaleX;
        private readonly float scaleY;
        private readonly float offsetX;
        private readonly float offsetY;

        // Input-only context. No rasterization or device context is created.
        internal UIRenderContext(IntPtr unused, int width, int height) : this(null, width, height) { }
        internal UIRenderContext(UIVulkanCanvas? gpu, int width, int height)
        {
            this.gpu = gpu;
            scaleX = Math.Max(1, width) / LayoutWidth;
            scaleY = Math.Max(1, height) / LayoutHeight;
            offsetX = 0;
            offsetY = 0;
        }

        private UIRenderContext(UIVulkanCanvas? gpu, float sx, float sy, float ox, float oy)
        {
            this.gpu = gpu;
            scaleX = sx;
            scaleY = sy;
            offsetX = ox;
            offsetY = oy;
        }

        public bool GpuEnabled => gpu != null;
        internal bool NeutralColors => gpu?.NeutralColors == true;
        internal float Opacity { set { if (gpu != null) gpu.Opacity = value; } }

        // Grey presentation for the in-game settings overlay only. The same
        // settings controls retain their normal palette in the launcher.
        private uint DisplayColor(uint color)
        {
            if (gpu == null || !gpu.NeutralColors) return color;
            uint red = (color >> 16) & 255;
            uint green = (color >> 8) & 255;
            uint blue = color & 255;
            uint grey = (77 * red + 150 * green + 29 * blue) >> 8;
            return (grey << 16) | (grey << 8) | grey;
        }

        // The launcher's field and button colors come out as the grey of the in-game panel itself.
        internal const uint OverlayList = 0x00303030, OverlayTrack = 0x00606060;
        private const uint OverlayField = 0x003C3C3C, OverlayEdge = 0x00787878;

        internal void DrawOverlayFrame(UIRect bounds, uint face, uint edge = OverlayEdge)
        {
            Fill(bounds, edge);
            Fill(new UIRect(bounds.X + 1, bounds.Y + 1, bounds.Width - 2, bounds.Height - 2), face);
        }

        internal void DrawOverlayField(UIRect bounds, bool focused, bool enabled = true) =>
            DrawOverlayFrame(bounds, focused ? 0x00525252u : enabled ? OverlayField : OverlayList, focused ? 0x00F2F2F2u : enabled ? OverlayEdge : OverlayField);

        internal void DrawOverlayButton(UIRect bounds, bool enabled) =>
            DrawOverlayFrame(bounds, enabled ? 0x004C4C4Cu : OverlayList, enabled ? OverlayEdge : OverlayField);

        internal int PixelWidth => Math.Max(1, (int)Math.Round(scaleX * LayoutWidth));
        internal int PixelHeight => Math.Max(1, (int)Math.Round(scaleY * LayoutHeight));
        public UIRenderContext Offset(float x, float y) => new(gpu, scaleX, scaleY, offsetX + x * scaleX, offsetY + y * scaleY);
        public float ToVirtualX(int x) => (x - offsetX) / scaleX;
        public float ToVirtualY(int y) => (y - offsetY) / scaleY;

        internal (int Left, int Top, int Right, int Bottom) GetBounds(UIRect bounds)
        {
            return ((int)Math.Round(offsetX + bounds.X * scaleX), (int)Math.Round(offsetY + bounds.Y * scaleY),
                (int)Math.Round(offsetX + (bounds.X + bounds.Width) * scaleX), (int)Math.Round(offsetY + (bounds.Y + bounds.Height) * scaleY));
        }

        internal bool HitTest(UIRect bounds, int x, int y)
        {
            var r = GetBounds(bounds);
            return x >= r.Left && x < r.Right && y >= r.Top && y < r.Bottom;
        }

        public int PushClip(UIRect bounds)
        {
            if (gpu == null) return 0;
            var r = GetBounds(bounds);
            return gpu.PushClip(r.Left, r.Top, r.Right, r.Bottom);
        }

        public void PopClip(int saved)
        {
            if (gpu != null) gpu.PopClip(saved);
        }

        public void Fill(UIRect bounds, uint color, int radius = 0)
        {
            if (gpu == null) return;
            var r = GetBounds(bounds);
            gpu.Add(UIShape.Rectangle, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top,
                DisplayColor(color), Math.Max(0, radius * Math.Min(scaleX, scaleY) * 0.5f));
        }

        public void Tint(UIRect bounds, uint color, byte opacity)
        {
            if (gpu == null) return;
            var r = GetBounds(bounds);
            gpu.Add(UIShape.Rectangle, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, DisplayColor(color), 0, opacity / 255.0f);
        }

        public void BlurBackdrop(UIRect bounds)
        {
            if (gpu == null) return;
            var r = GetBounds(bounds);
            gpu.Add(UIShape.Blur, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, 0);
        }

        public void Glow(UIRect bounds, uint color, float strength = 1.0f)
        {
            if (gpu == null) return;
            var r = GetBounds(bounds);
            gpu.Add(UIShape.Glow, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, DisplayColor(color), 0, strength);
        }

        private void DrawTextInternal(string text, UIRect bounds, int fontSize, bool bold, uint color,
            bool left, bool right, bool multiline)
        {
            if (gpu == null) return;
            var r = GetBounds(bounds);
            int height = Math.Max(10, (int)Math.Round(fontSize * scaleY));
            UIBitmap? bitmap = UIRasterCache.Text(text, r.Right - r.Left, r.Bottom - r.Top, height, bold, left, right, multiline);
            if (bitmap != null) gpu.Image(bitmap, r.Left + bitmap.OffsetX, r.Top + bitmap.OffsetY, bitmap.Width, bitmap.Height, DisplayColor(color));
        }

        // Where each character starts when drawn left-aligned, plus the end of the text.
        internal float[] TextOffsets(string text, int fontSize)
        {
            int[] pixels = UserInterface.MeasureHostText(text, Math.Max(10, (int)Math.Round(fontSize * scaleY)));
            return Array.ConvertAll(pixels, x => x / scaleX);
        }

        public void DrawText(string text, UIRect bounds, int fontSize = 22, bool bold = false, uint color = 0x00F5F5F5, bool alignLeft = false)
            => DrawTextInternal(text, bounds, fontSize, bold, color, alignLeft, false, false);
        public void DrawTextRight(string text, UIRect bounds, int fontSize = 13, bool bold = false, uint color = 0x00F5F5F5)
            => DrawTextInternal(text, bounds, fontSize, bold, color, false, true, false);
        public void DrawParagraph(string text, UIRect bounds, int fontSize = 15, uint color = 0x00F5F5F5, bool bold = false)
            => DrawTextInternal(text, bounds, fontSize, bold, color, true, false, true);

        private bool DrawBitmap(UIBitmap? image, UIRect bounds, float alpha)
        {
            if (gpu == null || image == null || alpha <= 0) return false;
            var r = GetBounds(bounds);
            if (r.Right <= r.Left || r.Bottom <= r.Top) return false;
            double factor = Math.Min((double)(r.Right - r.Left) / image.Width, (double)(r.Bottom - r.Top) / image.Height);
            float w = Math.Max(1, (int)Math.Round(image.Width * factor));
            float h = Math.Max(1, (int)Math.Round(image.Height * factor));
            gpu.Image(image, r.Left + (r.Right - r.Left - w) * 0.5f, r.Top + (r.Bottom - r.Top - h) * 0.5f, w, h, alpha: alpha);
            return true;
        }

        public bool DrawImage(string path, UIRect bounds, float alpha = 1.0f) => DrawBitmap(UIRasterCache.Path(path), bounds, alpha);
        public bool DrawArtwork(string key, byte[] artwork, UIRect bounds, float alpha = 1.0f)
        {
            if (gpu == null || artwork == null || artwork.Length == 0 || alpha <= 0) return false;
            var r = GetBounds(bounds);
            if (!gpu.IsVisible(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)) return false;
            return DrawBitmap(UIRasterCache.Artwork(artwork), bounds, alpha);
        }
        internal bool DrawLibraryArtwork(GameLibrary.ArtworkData artwork, UIRect bounds, float alpha = 1.0f)
        {
            if (gpu == null || alpha <= 0) return false;
            var r = GetBounds(bounds);
            if (!gpu.IsVisible(r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top)) return false;
            return DrawBitmap(UIRasterCache.Artwork(artwork), bounds, alpha);
        }
        internal bool DrawArtworkSlot(UIBitmap bitmap, UIRect bounds, float alpha = 1.0f) => DrawBitmap(bitmap, bounds, alpha);

        public bool DrawPixels(int[] pixels, int width, int height, UIRect bounds)
        {
            if (gpu == null || pixels == null || width < 1 || height < 1 || pixels.Length != width * height) return false;
            var r = GetBounds(bounds);
            gpu.Image(UIRasterCache.Pixels(pixels, width, height, true), r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top);
            return true;
        }

        public void DrawPixelsFragment(int[] pixels, int sourceWidth, int sourceHeight, UIRect source, UIRect destination, float alpha)
        {
            if (gpu == null) return;
            var r = GetBounds(destination);
            gpu.Image(UIRasterCache.Pixels(pixels, sourceWidth, sourceHeight, immutable: true), r.Left, r.Top,
                r.Right - r.Left, r.Bottom - r.Top, alpha: alpha, u: source.X / sourceWidth,
                v: source.Y / sourceHeight, uw: source.Width / sourceWidth, vh: source.Height / sourceHeight);
        }

        // A picture over the whole page, cut at its longer side instead of stretched.
        internal void DrawBackground(UIBitmap image)
        {
            if (gpu == null) return;
            var r = GetBounds(new UIRect(0, 0, 640, 448));
            float width = r.Right - r.Left, height = r.Bottom - r.Top;
            float scale = Math.Max(width / image.Width, height / image.Height);
            gpu.Image(image, r.Left + (width - image.Width * scale) * 0.5f, r.Top + (height - image.Height * scale) * 0.5f,
                image.Width * scale, image.Height * scale);
        }

        public void DrawFog(int[] pixels, int width, int height, double seconds, uint tint)
        {
            if (gpu == null) return;
            var r = GetBounds(new UIRect(0, 0, 640, 448));
            gpu.Fog(UIRasterCache.Pixels(pixels, width, height, immutable: true), r.Left, r.Top,
                r.Right - r.Left, r.Bottom - r.Top, (float)seconds, DisplayColor(tint));
        }

        public void DrawLine(float x1, float y1, float x2, float y2, uint color, float thickness = 1.0f)
        {
            if (gpu == null) return;
            var a = GetBounds(new UIRect(x1, y1, 0, 0));
            var b = GetBounds(new UIRect(x2, y2, 0, 0));
            gpu.Line(a.Left, a.Top, b.Left, b.Top, DisplayColor(color), Math.Max(1, thickness * Math.Min(scaleX, scaleY)));
        }

        public void DrawRing(float x, float y, float radius, uint color, float thickness = 1.0f)
        {
            if (gpu == null) return;
            var r = GetBounds(new UIRect(x - radius, y - radius, radius * 2, radius * 2));
            gpu.Add(UIShape.Ring, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, DisplayColor(color),
                Math.Max(1, thickness * Math.Min(scaleX, scaleY)));
        }

        // The selected row's tint without its accent bar, and fainter: an even wash, no outline.
        internal void DrawHighlight(UIRect bounds, UIRect? clip, float strength, bool focused)
        {
            if (gpu == null || strength <= 0) return;
            int saved = clip is { } area ? PushClip(area) : 0;
            var r = GetBounds(bounds);
            gpu.Add(UIShape.Rectangle, r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top, DisplayColor(0x00EFB06A),
                2 * Math.Min(scaleX, scaleY), (focused ? 0.16f : 0.09f) * strength);
            if (clip != null) PopClip(saved);
        }

        internal const uint PanelButton = 0x004A3C2E; // Stands out from the in-game panels.
        public void DrawButton(string caption, UIRect bounds, bool hovered, bool enabled, uint face = 0x0036281Cu)
        {
            Fill(bounds, !hovered ? face : face == PanelButton ? 0x00705840u : 0x0057412Au, 12);
            DrawText(caption, bounds, 18, false, enabled ? 0x00F5F5F5u : 0x008A8A8Au);
        }

        public void DrawMenuButton(string caption, UIRect bounds, bool hovered, bool enabled, bool compact = false, bool bar = true)
        {
            uint ink = !enabled ? 0x00746C66u : hovered ? 0x00F8D5AEu : 0x00E8DED2u;
            if (NeutralColors) DrawOverlayButton(bounds, enabled);
            if (hovered && enabled)
            {
                Tint(new UIRect(bounds.X + 2, bounds.Y + 2, bounds.Width - 4, bounds.Height - 4), 0x00C97D40u, 42);
                float inset = bounds.Height < 24 ? 5 : 8;
                if (bar) Fill(new UIRect(bounds.X + 4, bounds.Y + inset, 2, bounds.Height - 2 * inset), 0x00EFB06Au, 1);
            }
            if (compact)
                DrawText(caption, new UIRect(bounds.X + 2, bounds.Y, bounds.Width - 4, bounds.Height), 13, false, ink);
            else
                DrawText(caption, new UIRect(bounds.X + 13, bounds.Y, bounds.Width - 19, bounds.Height), 13, false, ink, true);
        }
    }
}
