using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;

namespace PX86
{
    // A page records a small ordered list of GPU primitives. The page itself
    // never sees Vulkan resources or an emulator-specific graphics device.
    internal enum UIShape : int
    {
        Rectangle,
        Ring,
        Line,
        Glow,
        Texture,
        Blur,
        Fog,
    }

    internal sealed class UIBitmap
    {
        public readonly int[] Pixels;
        public int Width { get; set; }
        public int Height { get; set; }
        public readonly bool ForceOpaque;
        public readonly bool Mutable;
        public int Revision;
        public readonly int OffsetX;
        public readonly int OffsetY;

        public UIBitmap(int[] pixels, int width, int height, bool forceOpaque = false, int offsetX = 0, int offsetY = 0, bool mutable = false)
        {
            Pixels = pixels;
            Width = width;
            Height = height;
            ForceOpaque = forceOpaque;
            Mutable = mutable;
            OffsetX = offsetX;
            OffsetY = offsetY;
        }
    }

    internal struct UIDrawCommand
    {
        public UIShape Shape;
        public float X, Y, Width, Height;
        public float U, V, UWidth, VHeight;
        public float Radius, Opacity;
        public float Time;
        public uint Color;
        public int Texture;
        public int ClipLeft, ClipTop, ClipRight, ClipBottom;
    }

    internal sealed class UIVulkanCanvas
    {
        private const int AtlasWidth = 2048;
        private const int AtlasHeight = 2048;
        private readonly Dictionary<int[], int> textureIndices = new(4096, ReferenceEqualityComparer.Instance);
        private readonly Stack<(int Left, int Top, int Right, int Bottom)> clips = new(16);
        private readonly (float X, float Y, float W, float H)[] atlasSlots = new (float, float, float, float)[4096];
        private readonly bool[] atlasPacked = new bool[4096];
        private readonly int[] atlasOrder = new int[4096];
        private int atlasLastUsedRows = 1;
        private (int Left, int Top, int Right, int Bottom) currentClip;

        public readonly List<UIDrawCommand> Commands = new(4096);
        public readonly List<UIBitmap> Textures = new(4096);
        public int Width { get; private set; }
        public int Height { get; private set; }
        // Overlay-only presentation palette. It never changes cached image pixels.
        internal bool NeutralColors { get; set; }

        public UIVulkanCanvas(int width, int height)
        {
            Width = width;
            Height = height;
            currentClip = (0, 0, width, height);
        }

        public void Reset(int width, int height)
        {
            Width = width;
            Height = height;
            currentClip = (0, 0, width, height);
            clips.Clear();
            textureIndices.Clear();
            Commands.Clear();
            Textures.Clear();
        }

        internal bool IsVisible(int x, int y, int width, int height) =>
            width > 0 && height > 0 && x + width > currentClip.Left && x < currentClip.Right &&
            y + height > currentClip.Top && y < currentClip.Bottom;

        public int PushClip(int left, int top, int right, int bottom)
        {
            int depth = clips.Count;
            clips.Push(currentClip);
            currentClip = (Math.Max(currentClip.Left, left), Math.Max(currentClip.Top, top),
                Math.Min(currentClip.Right, right), Math.Min(currentClip.Bottom, bottom));
            return depth + 1;
        }

        public void PopClip(int saved)
        {
            if (saved != clips.Count || clips.Count == 0) return;
            currentClip = clips.Pop();
        }

        public void Add(UIShape shape, float x, float y, float width, float height,
            uint color, float radius = 0, float opacity = 1)
        {
            if (width <= 0 || height <= 0 || opacity <= 0) return;
            if (x + width <= currentClip.Left || x >= currentClip.Right ||
                y + height <= currentClip.Top || y >= currentClip.Bottom) return;
            Commands.Add(new UIDrawCommand
            {
                Shape = shape, X = x, Y = y, Width = width, Height = height,
                Color = color, Radius = radius, Opacity = opacity, Texture = -1,
                ClipLeft = currentClip.Left, ClipTop = currentClip.Top,
                ClipRight = currentClip.Right, ClipBottom = currentClip.Bottom,
            });
        }

        public void Image(UIBitmap image, float x, float y, float width, float height,
            uint color = 0x00FFFFFF, float alpha = 1, float u = 0, float v = 0, float uw = 1, float vh = 1)
        {
            if (width <= 0 || height <= 0 || alpha <= 0 || image.Width <= 0 || image.Height <= 0) return;
            // During a settings slide, most of one page is offscreen. Avoid
            // uploading its artwork/text to the atlas if no pixel can be seen.
            if (x + width <= currentClip.Left || x >= currentClip.Right ||
                y + height <= currentClip.Top || y >= currentClip.Bottom) return;
            if (!textureIndices.TryGetValue(image.Pixels, out int texture))
            {
                texture = Textures.Count;
                Textures.Add(image);
                textureIndices.Add(image.Pixels, texture);
            }
            Commands.Add(new UIDrawCommand
            {
                Shape = UIShape.Texture, X = x, Y = y, Width = width, Height = height,
                U = u, V = v, UWidth = uw, VHeight = vh, Texture = texture,
                Color = color, Opacity = alpha,
                ClipLeft = currentClip.Left, ClipTop = currentClip.Top,
                ClipRight = currentClip.Right, ClipBottom = currentClip.Bottom,
            });
        }

        public void Line(float x1, float y1, float x2, float y2, uint color, float thickness)
        {
            float halfWidth = Math.Max(1, thickness) * 0.5f;
            if (Math.Max(x1, x2) + halfWidth < currentClip.Left ||
                Math.Min(x1, x2) - halfWidth >= currentClip.Right ||
                Math.Max(y1, y2) + halfWidth < currentClip.Top ||
                Math.Min(y1, y2) - halfWidth >= currentClip.Bottom) return;
            Commands.Add(new UIDrawCommand
            {
                Shape = UIShape.Line, X = x1, Y = y1, Width = x2 - x1, Height = y2 - y1,
                Radius = thickness, Opacity = 1, Color = color, Texture = -1,
                ClipLeft = currentClip.Left, ClipTop = currentClip.Top,
                ClipRight = currentClip.Right, ClipBottom = currentClip.Bottom,
            });
        }

        public void Fog(UIBitmap noise, int x, int y, int width, int height, float seconds, uint tint)
        {
            int previousCount = Commands.Count;
            Image(noise, x, y, width, height);
            if (Commands.Count == previousCount) return;
            UIDrawCommand command = Commands[^1];
            command.Shape = UIShape.Fog;
            command.Color = tint;
            command.Time = seconds;
            Commands[^1] = command;
        }

        // Only used by Vulkan. All bitmap rasterization is cached or comes
        // from a page's own dynamic pixel source. GPU blending remains ordered.
        public void PackAtlas(int[] pixels, out int usedRows, bool reusePixels = false)
        {
            if (pixels.Length != AtlasWidth * AtlasHeight) throw new ArgumentException("Unexpected UI atlas size.");
            (float X, float Y, float W, float H)[] slots = atlasSlots;
            bool[] packed = atlasPacked;
            int count = Math.Min(Textures.Count, atlasSlots.Length);
            if (reusePixels)
            {
                usedRows = atlasLastUsedRows;
                RemapAtlasCommands(slots, packed);
                return;
            }
            Array.Clear(packed);
            // Pack tallest images first. Mixing tiny labels with 320-pixel
            // covers in command order wastes shelf height and silently drops
            // covers, even though the atlas has enough total free pixels.
            for (int i = 0; i < count; i++)
            {
                int position = i;
                int height = Textures[i].Height;
                while (position > 0 && Textures[atlasOrder[position - 1]].Height < height)
                {
                    atlasOrder[position] = atlasOrder[position - 1];
                    position--;
                }
                atlasOrder[position] = i;
            }
            int x = 1, y = 1, rowHeight = 0;
            for (int order = 0; order < count; order++)
            {
                int i = atlasOrder[order];
                UIBitmap texture = Textures[i];
                if (texture.Width > AtlasWidth - 2 || texture.Height > AtlasHeight - 2)
                    continue;
                if (x + texture.Width + 1 > AtlasWidth)
                {
                    x = 1;
                    y += rowHeight + 1;
                    rowHeight = 0;
                }
                if (y + texture.Height + 1 > AtlasHeight)
                    continue;
                if (!reusePixels)
                {
                    Array.Clear(pixels, (y - 1) * AtlasWidth + x - 1, texture.Width + 2);
                    Array.Clear(pixels, (y + texture.Height) * AtlasWidth + x - 1, texture.Width + 2);
                    for (int row = 0; row < texture.Height; row++)
                    {
                        int source = row * texture.Width;
                        int destination = (y + row) * AtlasWidth + x;
                        pixels[destination - 1] = 0;
                        pixels[destination + texture.Width] = 0;
                        if (!texture.ForceOpaque)
                            Array.Copy(texture.Pixels, source, pixels, destination, texture.Width);
                        else
                            for (int column = 0; column < texture.Width; column++)
                                pixels[destination + column] = texture.Pixels[source + column] | unchecked((int)0xFF000000);
                    }
                }
                slots[i] = ((float)x / AtlasWidth, (float)y / AtlasHeight,
                    (float)texture.Width / AtlasWidth, (float)texture.Height / AtlasHeight);
                packed[i] = true;
                x += texture.Width + 1;
                rowHeight = Math.Max(rowHeight, texture.Height);
            }

            usedRows = Math.Max(1, y + rowHeight + 1);
            atlasLastUsedRows = usedRows;
            RemapAtlasCommands(slots, packed);
        }

        private void RemapAtlasCommands((float X, float Y, float W, float H)[] slots, bool[] packed)
        {
            for (int i = Commands.Count - 1; i >= 0; i--)
            {
                UIDrawCommand command = Commands[i];
                if (command.Texture < 0) continue;
                // A corrupt/oversized image or an unusually dense page must not
                // crash the Vulkan UI. Omit only the texture that cannot fit.
                if (command.Texture >= packed.Length || !packed[command.Texture])
                {
                    Commands.RemoveAt(i);
                    continue;
                }
                var slot = slots[command.Texture];
                command.U = slot.X + command.U * slot.W;
                command.V = slot.Y + command.V * slot.H;
                command.UWidth *= slot.W;
                command.VHeight *= slot.H;
                Commands[i] = command;
            }
        }

        public const int TextureAtlasWidth = AtlasWidth;
        public const int TextureAtlasHeight = AtlasHeight;
    }

    internal static class UIRasterCache
    {
        private static readonly Dictionary<string, UIBitmap> textCache = new();
        // Shared GDI text workspace: only cropped glyph masks enter the cache.
        // Reusing this buffer avoids allocating a temporary full text rectangle
        // for every different game title encountered while scrolling.
        private static int[] textPixels = new int[2048 * 128];
        private static readonly Dictionary<string, UIBitmap> pathCache = new(StringComparer.OrdinalIgnoreCase);
        // Every GDB stays in RAM in its original encoded form. Only artwork
        // used by the current/previous UI frame has a decoded CPU bitmap.
        // Pixel arrays are reused after the Vulkan atlas has consumed the frame.
        private static Dictionary<byte[], UIBitmap> visibleArtwork = new(ReferenceEqualityComparer.Instance);
        private static Dictionary<byte[], UIBitmap> frameArtwork = new(ReferenceEqualityComparer.Instance);
        private static readonly Stack<int[]> spareArtworkPixels = new();
        private static readonly ConditionalWeakTable<int[], UIBitmap> pixelCache = new();
        private static readonly ConditionalWeakTable<int[], UIBitmap> immutablePixelCache = new();

        public static void BeginArtworkFrame()
        {
            frameArtwork.Clear();
        }

        public static void EndArtworkFrame()
        {
            // Bitmaps that are no longer visible may now relinquish their
            // buffers. Preserve objects used in both consecutive frames so
            // the renderer can reuse its unchanged Vulkan atlas.
            foreach (KeyValuePair<byte[], UIBitmap> item in visibleArtwork)
                if (!frameArtwork.ContainsKey(item.Key))
                    spareArtworkPixels.Push(item.Value.Pixels);

            visibleArtwork.Clear();
            (visibleArtwork, frameArtwork) = (frameArtwork, visibleArtwork);
        }

        public static void ClearArtwork()
        {
            foreach (UIBitmap bitmap in visibleArtwork.Values)
                spareArtworkPixels.Push(bitmap.Pixels);
            foreach (KeyValuePair<byte[], UIBitmap> item in frameArtwork)
                if (!visibleArtwork.ContainsKey(item.Key))
                    spareArtworkPixels.Push(item.Value.Pixels);
            visibleArtwork.Clear();
            frameArtwork.Clear();
        }

        public static UIBitmap Pixels(int[] pixels, int width, int height, bool opaque = false, bool immutable = false)
        {
            if (immutable)
                return immutablePixelCache.GetValue(pixels, source => new UIBitmap(source, width, height, opaque));
            return pixelCache.GetValue(pixels, source => new UIBitmap(source, width, height, opaque, mutable: true));
        }

        public static UIBitmap? Text(string value, int width, int height, int fontHeight, bool bold,
            bool left, bool right, bool multiline)
        {
            lock (textCache)
            {
                if (string.IsNullOrEmpty(value) || width <= 0 || height <= 0) return null;
                width = Math.Min(2044, width);
                height = Math.Min(2044, height);
                string key = fontHeight + ":" + bold + ":" + left + ":" + right + ":" + multiline
                    + ":" + width + ":" + height + ":" + value;
                if (textCache.TryGetValue(key, out UIBitmap? cached)) return cached;
                int required = checked(width * height);
                if (textPixels.Length < required)
                    Array.Resize(ref textPixels, required);
                int[] pixels = textPixels;
                UserInterface.RasterizeHostText(value, width, height, fontHeight, bold, left, right, multiline, pixels);
                int leftEdge = width, topEdge = height, rightEdge = -1, bottomEdge = -1;
                for (int y = 0; y < height; y++)
                    for (int x = 0; x < width; x++)
                        if ((uint)pixels[y * width + x] >> 24 != 0)
                        {
                            leftEdge = Math.Min(leftEdge, x);
                            topEdge = Math.Min(topEdge, y);
                            rightEdge = Math.Max(rightEdge, x);
                            bottomEdge = Math.Max(bottomEdge, y);
                        }
                if (rightEdge < leftEdge) return null;
                int croppedWidth = rightEdge - leftEdge + 1;
                int croppedHeight = bottomEdge - topEdge + 1;
                int[] cropped = new int[croppedWidth * croppedHeight];
                for (int y = 0; y < croppedHeight; y++)
                    Array.Copy(pixels, (y + topEdge) * width + leftEdge, cropped, y * croppedWidth, croppedWidth);
                cached = new UIBitmap(cropped, croppedWidth, croppedHeight, offsetX: leftEdge, offsetY: topEdge);
                if (textCache.Count >= 256) textCache.Clear();
                textCache.Add(key, cached);
                return cached;
            }
        }

        public static UIBitmap? Path(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return null;
            if (pathCache.TryGetValue(relativePath, out UIBitmap? cached)) return cached;
            if (!UIImages.TryReadPixels(relativePath, null, out int[] pixels, out int width, out int height)) return null;
            cached = new UIBitmap(pixels, width, height);
            if (pathCache.Count >= 64) pathCache.Clear();
            pathCache.Add(relativePath, cached);
            return cached;
        }

        public static UIBitmap? Artwork(byte[] artwork)
        {
            if (artwork == null || artwork.Length == 0) return null;
            if (frameArtwork.TryGetValue(artwork, out UIBitmap? cached)) return cached;
            if (visibleArtwork.TryGetValue(artwork, out cached))
            {
                frameArtwork.Add(artwork, cached);
                return cached;
            }

            int[] pixels = spareArtworkPixels.Count > 0
                ? spareArtworkPixels.Pop() : new int[320 * 320];
            if (!UIImages.DecodeArtworkInto(artwork, artwork.Length, pixels, out int width, out int height))
            {
                spareArtworkPixels.Push(pixels);
                return null;
            }

            cached = new UIBitmap(pixels, width, height);
            frameArtwork.Add(artwork, cached);
            return cached;
        }
    }
}
