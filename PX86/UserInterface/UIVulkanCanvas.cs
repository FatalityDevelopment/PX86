using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;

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
        private WeakReference<int[]>? atlasStorage;
        private Dictionary<UIBitmap, (int X, int Y, int Width, int Height, int Revision)> previousPlacements = new();
        private Dictionary<UIBitmap, (int X, int Y, int Width, int Height, int Revision)> currentPlacements = new();
        private (int Left, int Top, int Right, int Bottom) currentClip;

        public readonly List<UIDrawCommand> Commands = new(4096);
        public readonly List<UIBitmap> Textures = new(4096);
        public int Width { get; private set; }
        public int Height { get; private set; }
        // Overlay-only presentation palette. It never changes cached image pixels.
        internal bool NeutralColors { get; set; }
        // Fades everything that is drawn while it is below 1.
        internal float Opacity { get; set; } = 1;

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
            Opacity = 1;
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
                Color = color, Radius = radius, Opacity = opacity * Opacity, Texture = -1,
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
                Color = color, Opacity = alpha * Opacity,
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
                Radius = thickness, Opacity = Opacity, Color = color, Texture = -1,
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
        public void PackAtlas(int[] pixels, long[] rowRevisions, long revision, out int usedRows, bool reusePixels = false)
        {
            if (pixels.Length != AtlasWidth * AtlasHeight) throw new ArgumentException("Unexpected UI atlas size.");
            if (atlasStorage == null || !atlasStorage.TryGetTarget(out int[]? storage) || !ReferenceEquals(storage, pixels))
            {
                // A replacement renderer owns different backing pixels.
                atlasStorage = new WeakReference<int[]>(pixels);
                previousPlacements.Clear();
                currentPlacements.Clear();
                reusePixels = false;
            }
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
            currentPlacements.Clear();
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
                var placement = (x, y, texture.Width, texture.Height, texture.Revision);
                currentPlacements[texture] = placement;
                if (texture.Mutable || !previousPlacements.TryGetValue(texture, out var previous) || previous != placement)
                {
                    // Only newly placed or modified pixels (including their
                    // transparent filtering border) need to be copied/uploaded.
                    for (int row = y - 1; row <= y + texture.Height; row++) rowRevisions[row] = revision;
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

            usedRows = Math.Clamp(y + rowHeight + 1, 1, AtlasHeight);
            atlasLastUsedRows = usedRows;
            (previousPlacements, currentPlacements) = (currentPlacements, previousPlacements);
            currentPlacements.Clear();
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
        // All cached bitmaps are immutable. Eviction never recycles a pixel
        // array still referenced by a canvas or a Vulkan atlas.
        private sealed class BitmapCache<TKey> where TKey : notnull
        {
            private readonly Dictionary<TKey, LinkedListNode<(TKey Key, UIBitmap? Bitmap)>> items;
            private readonly LinkedList<(TKey Key, UIBitmap? Bitmap)> recent = new();
            private readonly int maxCount, maxBytes;
            private long bytes;

            internal BitmapCache(int maxCount, int maxBytes, IEqualityComparer<TKey>? comparer = null)
            {
                this.maxCount = maxCount;
                this.maxBytes = maxBytes;
                items = new(comparer);
            }

            internal bool Find(TKey key, out UIBitmap? bitmap)
            {
                if (!items.TryGetValue(key, out var node))
                {
                    bitmap = null;
                    return false;
                }
                recent.Remove(node);
                recent.AddFirst(node);
                bitmap = node.Value.Bitmap;
                return true;
            }

            internal void Add(TKey key, UIBitmap? bitmap)
            {
                if (items.TryGetValue(key, out var old)) Remove(old);
                var node = recent.AddFirst((key, bitmap));
                items.Add(key, node);
                bytes += (bitmap?.Pixels.LongLength ?? 0) * sizeof(int);
                while ((items.Count > maxCount || bytes > maxBytes) && items.Count > 1)
                    Remove(recent.Last!);
            }

            private void Remove(LinkedListNode<(TKey Key, UIBitmap? Bitmap)> node)
            {
                items.Remove(node.Value.Key);
                recent.Remove(node);
                bytes -= (node.Value.Bitmap?.Pixels.LongLength ?? 0) * sizeof(int);
            }

            internal void Clear()
            {
                items.Clear();
                recent.Clear();
                bytes = 0;
            }
        }

        private static readonly BitmapCache<(string Value, int Width, int Height, int FontHeight, bool Bold, bool Left, bool Right, bool Multiline)> textCache = new(512, 8 * 1024 * 1024);
        private static int[] textPixels = new int[2048 * 128];
        private static readonly BitmapCache<string> pathCache = new(64, 16 * 1024 * 1024, StringComparer.OrdinalIgnoreCase);
        private static readonly ConditionalWeakTable<byte[], UIBitmap> staticArtwork = new();
        private static readonly BitmapCache<GameLibrary.ArtworkData> coverCache = new(96, 20 * 1024 * 1024);
        private static readonly int[] staticArtworkWorkspace = new int[320 * 320];
        private static readonly object coverLock = new();
        private static readonly LinkedList<GameLibrary.ArtworkData> coverQueue = new();
        private static readonly Dictionary<GameLibrary.ArtworkData, LinkedListNode<GameLibrary.ArtworkData>> queuedCovers = new();
        private static GameLibrary.ArtworkData? decodingCover;
        private static bool coverWorkerRunning;
        private static int coverEpoch;
        private static readonly ConditionalWeakTable<int[], UIBitmap> pixelCache = new();
        private static readonly ConditionalWeakTable<int[], UIBitmap> immutablePixelCache = new();

        public static void ClearArtwork()
        {
            lock (staticArtwork) staticArtwork.Clear();
            lock (coverLock)
            {
                coverEpoch++;
                coverCache.Clear();
                coverQueue.Clear();
                queuedCovers.Clear();
            }
        }

        // Decode visible covers on one bounded worker. Rapid scrolling moves
        // recent requests to the front and discards obsolete queued work.
        public static UIBitmap? Artwork(GameLibrary.ArtworkData artwork)
        {
            lock (coverLock)
            {
                if (coverCache.Find(artwork, out UIBitmap? cached)) return cached;
                if (ReferenceEquals(decodingCover, artwork)) return null;
                if (queuedCovers.TryGetValue(artwork, out var existing))
                {
                    coverQueue.Remove(existing);
                    coverQueue.AddFirst(existing);
                    return null;
                }
                if (coverQueue.Count >= 24)
                {
                    queuedCovers.Remove(coverQueue.Last!.Value);
                    coverQueue.RemoveLast();
                }
                queuedCovers.Add(artwork, coverQueue.AddFirst(artwork));
                if (!coverWorkerRunning)
                {
                    coverWorkerRunning = true;
                    _ = Task.Run(DecodeCovers);
                }
                return null;
            }
        }

        private static void DecodeCovers()
        {
            int[] workspace = new int[320 * 320];
            while (true)
            {
                GameLibrary.ArtworkData artwork;
                int epoch;
                lock (coverLock)
                {
                    if (coverQueue.Count == 0)
                    {
                        coverWorkerRunning = false;
                        return;
                    }
                    artwork = coverQueue.First!.Value;
                    coverQueue.RemoveFirst();
                    queuedCovers.Remove(artwork);
                    decodingCover = artwork;
                    epoch = coverEpoch;
                }
                UIBitmap? bitmap = null;
                try { bitmap = DecodeArtwork(artwork.Read(), workspace); }
                catch (Exception error) when (error is System.IO.IOException or ArgumentException or System.Runtime.InteropServices.ExternalException) { }
                lock (coverLock)
                {
                    if (epoch == coverEpoch) coverCache.Add(artwork, bitmap);
                    decodingCover = null;
                }
            }
        }

        private static UIBitmap? DecodeArtwork(byte[] artwork, int[] workspace)
        {
            if (!UIImages.DecodeArtworkInto(artwork, artwork.Length, workspace, out int width, out int height)) return null;
            int[] pixels = new int[width * height];
            Array.Copy(workspace, pixels, pixels.Length);
            return new UIBitmap(pixels, width, height);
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
                var key = (value, width, height, fontHeight, bold, left, right, multiline);
                if (textCache.Find(key, out UIBitmap? cached)) return cached;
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
                if (rightEdge < leftEdge)
                {
                    textCache.Add(key, null);
                    return null;
                }
                int croppedWidth = rightEdge - leftEdge + 1;
                int croppedHeight = bottomEdge - topEdge + 1;
                int[] cropped = new int[croppedWidth * croppedHeight];
                for (int y = 0; y < croppedHeight; y++)
                    Array.Copy(pixels, (y + topEdge) * width + leftEdge, cropped, y * croppedWidth, croppedWidth);
                cached = new UIBitmap(cropped, croppedWidth, croppedHeight, offsetX: leftEdge, offsetY: topEdge);
                textCache.Add(key, cached);
                return cached;
            }
        }

        public static UIBitmap? Path(string relativePath)
        {
            if (string.IsNullOrWhiteSpace(relativePath)) return null;
            lock (pathCache)
            {
                if (pathCache.Find(relativePath, out UIBitmap? cached)) return cached;
                if (!UIImages.TryReadPixels(relativePath, null, out int[] pixels, out int width, out int height)) return null;
                cached = new UIBitmap(pixels, width, height);
                pathCache.Add(relativePath, cached);
                return cached;
            }
        }

        public static UIBitmap? Artwork(byte[] artwork)
        {
            if (artwork == null || artwork.Length == 0) return null;
            lock (staticArtwork)
            {
                if (staticArtwork.TryGetValue(artwork, out UIBitmap? cached)) return cached;
                cached = DecodeArtwork(artwork, staticArtworkWorkspace);
                if (cached != null) staticArtwork.Add(artwork, cached);
                return cached;
            }
        }
    }
}
