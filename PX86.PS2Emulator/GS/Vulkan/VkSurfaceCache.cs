using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Vortice.Vulkan;

namespace PX86.PS2Emulator.GS.Vulkan
{
    internal struct DirtyRect
    {
        public int X0, Y0, X1, Y1;
        // The pitch (GS pixel units) the ORIGINAL WRITE used. The read-back MUST use
        // this, not the target's own Fbw: at the same base address, target-pixel
        // (X0,Y0) only retrieves the bytes the write actually produced if read via the
        // SAME pitch that computed their VRAM address in the first place. Reading via
        // a different pitch (the target's own, if it differs) fetches unrelated bytes
        // — this was the source of the "shifted/scrambled/white-striped" corruption:
        // an earlier version of this cache tried to remap an absolute GS-page index
        // through the target's own pages-per-row count, which only equals the write's
        // own row/column decomposition when the two pitches match.
        public uint SrcBaseBytes;
        public uint SrcWidthPixels;
        public uint SrcPsm;
        public int SrcX0, SrcY0;
        public bool Rgb;
        public bool Alpha;
        public bool GpuDraw; // runtime-only provenance: written by another live color attachment
        public byte GpuChannels; // CT32 channels actually written, bits RGBA; zero means VRAM fallback
        public byte ImportChannels; // optional exact channel mask when importing native VRAM
        public VkColorTarget GpuSource; // exact producer, not a similarly addressed older cached view
    }

    // Exact drawn rectangles awaiting a GPU->GS local-memory resolve. A single union
    // bounding box can contain untouched pages (or another view's newer pixels).
    // RGB/alpha ownership also differs between FRAME-mask and AFAIL passes.
    internal struct ResolveRegion
    {
        public int X0, Y0, X1, Y1;
        public byte Channels; // CT32: one bit per RGBA byte; 16-bit depth/color: all

        public static void Add(List<ResolveRegion> regions, int x0, int y0, int x1, int y1, byte channels)
        {
            if (x1 <= x0 || y1 <= y0 || channels == 0)
                return;

            var region = new ResolveRegion { X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Channels = channels };
            for (int i = 0; i < regions.Count; i++)
            {
                ResolveRegion old = regions[i];
                // Inside a region that writes at least the same bytes: nothing to add. The
                // other way round the old region goes. A target nothing reads back otherwise
                // kept every alpha-only draw beside the full-screen region holding them all,
                // and each later draw was compared with thousands of them.
                if (region.X0 >= old.X0 && region.Y0 >= old.Y0 && region.X1 <= old.X1 && region.Y1 <= old.Y1 &&
                    (region.Channels & ~old.Channels) == 0)
                    return;
                if (old.X0 >= region.X0 && old.Y0 >= region.Y0 && old.X1 <= region.X1 && old.Y1 <= region.Y1 &&
                    (old.Channels & ~region.Channels) == 0)
                {
                    regions.RemoveAt(i--);
                    continue;
                }
                // Same pixels: both byte masks can be materialized together.
                if (old.X0 == region.X0 && old.Y0 == region.Y0 &&
                    old.X1 == region.X1 && old.Y1 == region.Y1)
                    region.Channels |= old.Channels;
                else if (old.Channels != region.Channels)
                    continue;
                else
                {
                    bool sameRows = old.Y0 == region.Y0 && old.Y1 == region.Y1 &&
                        old.X0 <= region.X1 && region.X0 <= old.X1;
                    bool sameColumns = old.X0 == region.X0 && old.X1 == region.X1 &&
                        old.Y0 <= region.Y1 && region.Y0 <= old.Y1;
                    if (!sameRows && !sameColumns)
                        continue;
                }
                region.X0 = Math.Min(region.X0, old.X0);
                region.Y0 = Math.Min(region.Y0, old.Y0);
                region.X1 = Math.Max(region.X1, old.X1);
                region.Y1 = Math.Max(region.Y1, old.Y1);
                regions.RemoveAt(i);
                i = -1; // Expanded rectangles may now join earlier neighbors.
            }
            regions.Add(region);
        }
    }

    // The writer rectangles a pending alias view has already taken into its dirty list
    // (DeferDrawAliases), valid while nothing else touched that list (DirtyVersion): a
    // draw inside one of them adds blocks already marked, in the same order, so it is
    // skipped. A scene pass re-marked four views over its Z buffer per draw.
    internal sealed class AliasSkipState
    {
        public int Version = -1;
        public ulong Key;
        public object Source;
        public int Count;
        public readonly int[] Rects = new int[16];

        public bool Covers(int version, ulong key, object source, int x0, int y0, int x1, int y1)
        {
            if (version != Version || !ReferenceEquals(source, Source) || (key != Key && !KeyCoveredBy(key, Key)))
                return false;
            for (int i = 0; i < Count; i++)
            {
                int o = i * 4;
                if (x0 >= Rects[o] && y0 >= Rects[o + 1] && x1 <= Rects[o + 2] && y1 <= Rects[o + 3])
                    return true;
            }
            return false;
        }

        // The same writer (base, pitch, PSM, kind, import channels) recorded with every
        // channel the new write would bring, and more: the recorded rectangles import those
        // channels from the same source at the same reconcile, so the narrower write adds
        // nothing (RGBA and RGB-only passes alternating over the same views). Key layout:
        // AliasSkipKey.
        private static bool KeyCoveredBy(ulong key, ulong recorded)
        {
            const ulong writer = (1UL << 45) - 1UL;
            if ((key & writer) != (recorded & writer) || (key >> 55) != (recorded >> 55))
                return false;
            uint rgbAlpha = (uint)(key >> 45) & 3u, recordedRgbAlpha = (uint)(recorded >> 45) & 3u;
            if ((rgbAlpha & ~recordedRgbAlpha) != 0u)
                return false;
            uint gc = (uint)(key >> 47) & 0xFFu, recordedGc = (uint)(recorded >> 47) & 0xFFu;
            uint channels = gc != 0u ? gc : ((rgbAlpha & 1u) != 0u ? 7u : 0u) | ((rgbAlpha & 2u) != 0u ? 8u : 0u);
            uint recordedChannels = recordedGc != 0u ? recordedGc :
                ((recordedRgbAlpha & 1u) != 0u ? 7u : 0u) | ((recordedRgbAlpha & 2u) != 0u ? 8u : 0u);
            return gc != 0u && recordedGc != 0u && (channels & ~recordedChannels) == 0u;
        }

        public void Record(int versionBefore, int versionAfter, ulong key, object source, int x0, int y0, int x1, int y1)
        {
            if (versionBefore != Version || key != Key || !ReferenceEquals(source, Source))
                Count = 0;
            // A rectangle the new one contains is no longer needed.
            for (int i = 0; i < Count; i++)
            {
                int o = i * 4;
                if (Rects[o] >= x0 && Rects[o + 1] >= y0 && Rects[o + 2] <= x1 && Rects[o + 3] <= y1)
                {
                    int last = (Count - 1) * 4;
                    Rects[o] = Rects[last]; Rects[o + 1] = Rects[last + 1];
                    Rects[o + 2] = Rects[last + 2]; Rects[o + 3] = Rects[last + 3];
                    Count--;
                    i--;
                }
            }
            if (Count == 4)
            {
                // Keep the larger ones: they cover more of what follows.
                int smallest = 0;
                long smallestArea = long.MaxValue;
                for (int i = 0; i < 4; i++)
                {
                    int o = i * 4;
                    long area = (long)(Rects[o + 2] - Rects[o]) * (Rects[o + 3] - Rects[o + 1]);
                    if (area < smallestArea) { smallestArea = area; smallest = i; }
                }
                if ((long)(x1 - x0) * (y1 - y0) <= smallestArea)
                {
                    Version = versionAfter; Key = key; Source = source;
                    return;
                }
                int so = smallest * 4;
                Rects[so] = x0; Rects[so + 1] = y0; Rects[so + 2] = x1; Rects[so + 3] = y1;
            }
            else
            {
                int o = Count * 4;
                Rects[o] = x0; Rects[o + 1] = y0; Rects[o + 2] = x1; Rects[o + 3] = y1;
                Count++;
            }
            Version = versionAfter; Key = key; Source = source;
        }
    }

    // What the renderer's page index needs of a view.
    internal abstract class VkPagedSurface
    {
        public uint BaseBytes;         // FRAME or ZBUF base (the cache key)
        public uint Fbw;
        public uint Psm;
        public int Height;
        public int PageOrder;          // place in the surface list
    }

    internal sealed class VkColorTarget : VkPagedSurface
    {
        // Bumped on every change to Dirty (AddDirtyRect, ClearDirty).
        public int DirtyVersion;
        public readonly AliasSkipState AliasSkip = new();
        public void ClearDirty() { Dirty.Clear(); DirtyVersion++; }
        // The image's own size: Width/Height (GS pixels) at the renderer's scale.
        public int PhysWidth, PhysHeight;
        // When the image last entered the pool (VkSurfaceCache.poolClock): a full pool
        // gives up the image that has waited longest.
        public ulong PooledAt;
        public VkImage Image;
        public VkDeviceMemory Memory;
        public VkImageView View;
        // Resolve-to-VRAM descriptor set naming View. Owned by the target: it survives
        // pooling with the image and is freed when the image is destroyed.
        public VkDescriptorSet ResolveSet;
        public int Width;
        public bool Initialized;       // false until first clear/draw/preload
        // Another surface's draw wrote GS pages this target holds; the writers still own
        // those pixels (resolved on the next use). The blocks they wrote are in Dirty
        // (translated into this target), unless a write could not be translated:
        // AliasWhole, and the whole target is re-read.
        public bool AliasPending;
        public bool AliasWhole;

        public int ValidX0, ValidY0, ValidX1, ValidY1;
        public bool HasValid;

        // Exact per-channel coverage of GS pixels, compressed as four 64-bit masks
        // for each 8x8 tile. A rectangular bounding union cannot prove ownership
        // of the holes between draws or of RGB bytes written in separate passes.
        // This is CPU-side metadata, not a copy of GS VRAM or Vulkan image pixels.
        //
        // A pixel's channel is current when its mask holds it and no pending Dirty rect
        // covers it: a write another view made over these pages is recorded once, as the
        // Dirty rect, not also by clearing the masks -- the import that follows re-marks
        // what it brings in, so clearing them only for that import to set them again was
        // pure churn on every draw through overlapping views. Whatever reads pixels
        // imports the pending rects first (UpdateTargetIfDirty), and a page-copy source
        // is refused while a pending rect reaches the page (DirtyRectsReach). Dropping
        // pending rects without importing them must clear their masks first
        // (InvalidateDirtyRects).
        //
        // Summaries keep the queries off the per-tile masks: validTileFull holds, per
        // tile, the channels set at every in-image pixel of the tile, and
        // incompleteTiles[c] counts the tiles where channel c is not. A fully owned
        // rect (the common case: a drawn framebuffer sampled or presented) then
        // answers from the counters, and a partly owned one skips its full tiles.
        private ulong[] validPixelChannels;
        private byte[] validTileFull;
        private readonly int[] incompleteTiles = new int[4];
        // The masks that hold any pixel, per channel: in each tile row (rowNonzeroMasks[ty * 4 + c])
        // and in the whole image. Invalidation skips the rows -- and images -- with none in the
        // channels it clears (most of its tiles: a draw's rect re-marked in the other views of
        // the same pages, which hold nothing valid there).
        private int[] rowNonzeroMasks;
        private readonly int[] nonzeroMasks = new int[4];
        // Per channel, one bit per tile, set at least wherever that channel's mask of the tile
        // holds a pixel (plane c at c * tilePlaneWords, tileWordsX words per tile row):
        // invalidation visits only the tiles holding a channel it clears -- not those with
        // only other channels valid (42% of the tiles a single "any channel" map led to).
        private ulong[] tileChannelBits;
        private int tileWordsX, tilePlaneWords;
        private int validTilesX, validTilesY;
        private const int ValidTileSize = 8;

        private void EnsureValidPixels()
        {
            int tilesX = (Width + ValidTileSize - 1) / ValidTileSize;
            int tilesY = (Height + ValidTileSize - 1) / ValidTileSize;
            int count = tilesX * tilesY * 4;
            if (validPixelChannels == null || validPixelChannels.Length != count)
            {
                validPixelChannels = new ulong[count];
                validTileFull = new byte[tilesX * tilesY];
                for (int c = 0; c < 4; c++)
                    incompleteTiles[c] = tilesX * tilesY;
                validTilesX = tilesX;
                validTilesY = tilesY;
                CountNonzeroMasks();
                return;
            }
            bool relaid = tilesX != validTilesX || tilesY != validTilesY;
            validTilesX = tilesX;
            validTilesY = tilesY;
            // The same masks read in another tile layout: their rows are counted again.
            if (relaid || rowNonzeroMasks == null)
                CountNonzeroMasks();
        }

        private void CountNonzeroMasks()
        {
            if (rowNonzeroMasks == null || rowNonzeroMasks.Length != validTilesY * 4)
                rowNonzeroMasks = new int[validTilesY * 4];
            else
                Array.Clear(rowNonzeroMasks);
            Array.Clear(nonzeroMasks);
            tileWordsX = (validTilesX + 63) >> 6;
            tilePlaneWords = tileWordsX * validTilesY;
            if (tileChannelBits == null || tileChannelBits.Length != tilePlaneWords * 4)
                tileChannelBits = new ulong[tilePlaneWords * 4];
            else
                Array.Clear(tileChannelBits);
            for (int ty = 0; ty < validTilesY; ty++)
                for (int tx = 0; tx < validTilesX; tx++)
                {
                    int index = (ty * validTilesX + tx) * 4;
                    for (int c = 0; c < 4; c++)
                        if (validPixelChannels[index + c] != 0)
                        {
                            rowNonzeroMasks[ty * 4 + c]++;
                            nonzeroMasks[c]++;
                            tileChannelBits[c * tilePlaneWords + ty * tileWordsX + (tx >> 6)] |= 1UL << (tx & 63);
                        }
                }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static ulong ValidBits(int x0, int y0, int x1, int y1, int tileX, int tileY)
        {
            int left = Math.Max(0, x0 - tileX * ValidTileSize);
            int right = Math.Min(ValidTileSize, x1 - tileX * ValidTileSize);
            int top = Math.Max(0, y0 - tileY * ValidTileSize);
            int bottom = Math.Min(ValidTileSize, y1 - tileY * ValidTileSize);
            if (left >= right || top >= bottom)
                return 0;
            if (left == 0 && right == ValidTileSize && top == 0 && bottom == ValidTileSize)
                return ulong.MaxValue;
            ulong row = ((1UL << (right - left)) - 1UL) << left;
            ulong bits = 0;
            for (int y = top; y < bottom; y++)
                bits |= row << (y * ValidTileSize);
            return bits;
        }

        // Recompute one tile's summary after its masks changed.
        private void UpdateTileSummary(int tile)
        {
            int ty = tile / validTilesX, tx = tile - ty * validTilesX;
            UpdateTileSummary(tile, tx, ty);
        }

        // The same, for a caller that has the tile's column and row.
        private void UpdateTileSummary(int tile, int tx, int ty)
        {
            ulong need = ValidBits(0, 0, Width, Height, tx, ty); // its in-image pixels
            int index = tile * 4;
            byte full = 0;
            for (int c = 0; c < 4; c++)
                if ((validPixelChannels[index + c] & need) == need)
                    full |= (byte)(1 << c);
            byte old = validTileFull[tile];
            if (old == full)
                return;
            byte changed = (byte)(old ^ full);
            for (int c = 0; c < 4; c++)
                if ((changed & (1 << c)) != 0)
                    incompleteTiles[c] += (full & (1 << c)) != 0 ? -1 : 1;
            validTileFull[tile] = full;
        }

        private void RebuildTileSummaries()
        {
            int tiles = validTilesX * validTilesY;
            for (int c = 0; c < 4; c++)
                incompleteTiles[c] = tiles;
            Array.Clear(validTileFull, 0, validTileFull.Length);
            for (int t = 0; t < tiles; t++)
                UpdateTileSummary(t);
            CountNonzeroMasks();
        }

        public void MarkValidRect(int x0, int y0, int x1, int y1, byte channels)
        {
            if (channels == 0)
                return;
            x0 = Math.Clamp(x0, 0, Width); x1 = Math.Clamp(x1, x0, Width);
            y0 = Math.Clamp(y0, 0, Height); y1 = Math.Clamp(y1, y0, Height);
            if (x0 == x1 || y0 == y1)
                return;
            EnsureValidPixels();
            // Every requested channel already full in every tile: nothing to add anywhere.
            bool anyIncomplete = false;
            for (int c = 0; c < 4; c++)
                if ((channels & (1 << c)) != 0 && incompleteTiles[c] != 0)
                    anyIncomplete = true;
            if (!anyIncomplete)
                return;
            for (int ty = y0 / ValidTileSize; ty <= (y1 - 1) / ValidTileSize; ty++)
                for (int tx = x0 / ValidTileSize; tx <= (x1 - 1) / ValidTileSize; tx++)
                {
                    int tile = ty * validTilesX + tx;
                    // Nothing to add to channels already full here.
                    byte add = (byte)(channels & ~validTileFull[tile]);
                    if (add == 0)
                        continue;
                    int index = tile * 4;
                    int tileX0 = tx * ValidTileSize, tileY0 = ty * ValidTileSize;
                    if (x0 <= tileX0 && tileX0 + ValidTileSize <= x1 && y0 <= tileY0 && tileY0 + ValidTileSize <= y1)
                    {
                        // The rect covers the whole tile (inside the image): every added
                        // channel becomes full and the others keep their state -- what
                        // UpdateTileSummary would recompute from the masks.
                        for (int channel = 0; channel < 4; channel++)
                            if ((add & (1 << channel)) != 0)
                            {
                                if (validPixelChannels[index + channel] == 0)
                                {
                                    rowNonzeroMasks[ty * 4 + channel]++;
                                    nonzeroMasks[channel]++;
                                }
                                validPixelChannels[index + channel] = ulong.MaxValue;
                                tileChannelBits[channel * tilePlaneWords + ty * tileWordsX + (tx >> 6)] |= 1UL << (tx & 63);
                                incompleteTiles[channel]--;
                            }
                        validTileFull[tile] |= add;
                        continue;
                    }
                    ulong bits = ValidBits(x0, y0, x1, y1, tx, ty);
                    for (int channel = 0; channel < 4; channel++)
                        if ((add & (1 << channel)) != 0)
                        {
                            ulong old = validPixelChannels[index + channel];
                            if (old == 0 && bits != 0)
                            {
                                rowNonzeroMasks[ty * 4 + channel]++;
                                nonzeroMasks[channel]++;
                            }
                            validPixelChannels[index + channel] = old | bits;
                            tileChannelBits[channel * tilePlaneWords + ty * tileWordsX + (tx >> 6)] |= 1UL << (tx & 63);
                        }
                    UpdateTileSummary(tile, tx, ty);
                }
        }

        // Pending rects about to be dropped without an import: their pixels are not current.
        public void InvalidateDirtyRects()
        {
            for (int i = 0; i < Dirty.Count; i++)
            {
                DirtyRect rect = Dirty[i];
                InvalidateValidRect(rect.X0, rect.Y0, rect.X1, rect.Y1, DirtyChannels(in rect));
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static byte DirtyChannels(in DirtyRect rect) =>
            rect.GpuDraw && rect.GpuChannels != 0 ? rect.GpuChannels :
            rect.ImportChannels != 0 ? rect.ImportChannels :
            (byte)((rect.Rgb ? 7 : 0) | (rect.Alpha ? 8 : 0));

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        public void InvalidateValidRect(int x0, int y0, int x1, int y1, byte channels)
        {
            if (channels == 0 || validPixelChannels == null)
                return;
            x0 = Math.Clamp(x0, 0, Width); x1 = Math.Clamp(x1, x0, Width);
            y0 = Math.Clamp(y0, 0, Height); y1 = Math.Clamp(y1, y0, Height);
            if (x0 == x1 || y0 == y1)
                return;
            // No mask of these channels holds a pixel anywhere: nothing to clear.
            bool anyHeld = false;
            for (int c = 0; c < 4; c++)
                if ((channels & (1 << c)) != 0 && nonzeroMasks[c] != 0)
                    anyHeld = true;
            if (!anyHeld)
                return;
            for (int ty = y0 / ValidTileSize; ty <= (y1 - 1) / ValidTileSize; ty++)
            {
                if (ty < validTilesY)
                {
                    int rowAt = ty * 4;
                    bool rowHeld = false;
                    for (int c = 0; c < 4; c++)
                        if ((channels & (1 << c)) != 0 && rowNonzeroMasks[rowAt + c] != 0)
                            rowHeld = true;
                    if (!rowHeld)
                        continue;
                }
                int txFirst = x0 / ValidTileSize, txLast = (x1 - 1) / ValidTileSize;
                if (ty < validTilesY && txLast < validTilesX)
                {
                    // Only the tiles holding a channel this clears: the others have nothing to clear.
                    int rowWord = ty * tileWordsX;
                    for (int w = txFirst >> 6; w <= txLast >> 6; w++)
                    {
                        int lo = w << 6;
                        ulong word = 0;
                        for (int c = 0; c < 4; c++)
                            if ((channels & (1 << c)) != 0)
                                word |= tileChannelBits[c * tilePlaneWords + rowWord + w];
                        if (txFirst > lo)
                            word &= ~0UL << (txFirst - lo);
                        if (txLast - lo < 63)
                            word &= (2UL << (txLast - lo)) - 1UL;
                        while (word != 0)
                        {
                            int tx = lo + System.Numerics.BitOperations.TrailingZeroCount(word);
                            word &= word - 1UL;
                            InvalidateTile(x0, y0, x1, y1, tx, ty, channels);
                        }
                    }
                    continue;
                }
                for (int tx = txFirst; tx <= txLast; tx++)
                    InvalidateTile(x0, y0, x1, y1, tx, ty, channels);
            }
        }

        private void InvalidateTile(int x0, int y0, int x1, int y1, int tx, int ty, byte channels)
        {
                {
                    int tile = ty * validTilesX + tx;
                    int index = tile * 4;
                    // Nothing valid left in these channels here: nothing to clear (a draw
                    // re-marking pages an earlier draw already left stale).
                    ulong any = 0;
                    for (int channel = 0; channel < 4; channel++)
                        if ((channels & (1 << channel)) != 0)
                            any |= validPixelChannels[index + channel];
                    if (any == 0)
                        return;
                    ulong bits = ~ValidBits(x0, y0, x1, y1, tx, ty);
                    for (int channel = 0; channel < 4; channel++)
                        if ((channels & (1 << channel)) != 0)
                        {
                            ulong old = validPixelChannels[index + channel];
                            ulong kept = old & bits;
                            if (old != 0 && kept == 0 && ty < validTilesY)
                            {
                                rowNonzeroMasks[ty * 4 + channel]--;
                                nonzeroMasks[channel]--;
                            }
                            validPixelChannels[index + channel] = kept;
                            if (kept == 0 && ty < validTilesY && tx < validTilesX)
                                tileChannelBits[channel * tilePlaneWords + ty * tileWordsX + (tx >> 6)] &= ~(1UL << (tx & 63));
                        }
                    // Clearing can only end "full" for these channels.
                    byte wasFull = validTileFull[tile];
                    if ((wasFull & channels) != 0)
                    {
                        int tileX0 = tx * ValidTileSize, tileY0 = ty * ValidTileSize;
                        if (ty < validTilesY && tx < validTilesX &&
                            x0 <= tileX0 && tileX0 + ValidTileSize <= x1 && y0 <= tileY0 && tileY0 + ValidTileSize <= y1)
                        {
                            // The whole tile (inside the image) cleared in these channels: each
                            // that was full no longer is; the rest keep their state -- what
                            // UpdateTileSummary would recompute from the masks.
                            byte lost = (byte)(wasFull & channels);
                            for (int channel = 0; channel < 4; channel++)
                                if ((lost & (1 << channel)) != 0)
                                    incompleteTiles[channel]++;
                            validTileFull[tile] = (byte)(wasFull & ~channels);
                        }
                        else
                            UpdateTileSummary(tile, tx, ty);
                    }
                }
        }

        // Which requested channels are missing in at least one pixel of the rect?
        public byte MissingValidChannels(int x0, int y0, int x1, int y1, byte channels = 15)
        {
            if (x0 < 0 || y0 < 0 || x1 > Width || y1 > Height || x0 >= x1 || y0 >= y1)
                return channels;
            if (validPixelChannels == null)
                return channels;
            // Channels complete in every tile of the image are complete in the rect.
            byte check = 0;
            for (int c = 0; c < 4; c++)
                if ((channels & (1 << c)) != 0 && incompleteTiles[c] != 0)
                    check |= (byte)(1 << c);
            if (check == 0)
                return 0;
            byte missing = 0;
            for (int ty = y0 / ValidTileSize; ty <= (y1 - 1) / ValidTileSize; ty++)
            {
                int rowTile = ty * validTilesX;
                for (int tx = x0 / ValidTileSize; tx <= (x1 - 1) / ValidTileSize; tx++)
                {
                    int tile = rowTile + tx;
                    byte open = (byte)(check & ~validTileFull[tile] & ~missing);
                    if (open == 0)
                        continue;
                    ulong bits = ValidBits(x0, y0, x1, y1, tx, ty);
                    int index = tile * 4;
                    for (int channel = 0; channel < 4; channel++)
                        if ((open & (1 << channel)) != 0 &&
                            (validPixelChannels[index + channel] & bits) != bits)
                            missing |= (byte)(1 << channel);
                    if (missing == check)
                        return missing;
                }
            }
            return missing;
        }

        // The requested channels missing at one GS pixel inside the image.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public byte MissingValidChannelsAt(int x, int y, byte channels)
        {
            if (validPixelChannels == null)
                return channels;
            int tile = (y >> 3) * validTilesX + (x >> 3);
            byte open = (byte)(channels & ~validTileFull[tile]);
            if (open == 0)
                return 0;
            int bit = ((y & 7) << 3) | (x & 7);
            int index = tile * 4;
            byte missing = 0;
            for (int channel = 0; channel < 4; channel++)
                if ((open & (1 << channel)) != 0 && ((validPixelChannels[index + channel] >> bit) & 1UL) == 0)
                    missing |= (byte)(1 << channel);
            return missing;
        }

        // True when the 8x8 tile containing (x, y) holds the channels at every pixel.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public bool TileFullAt(int x, int y, byte channels) =>
            validPixelChannels != null && (validTileFull[(y >> 3) * validTilesX + (x >> 3)] & channels) == channels;

        public void CopyValidPixelsFrom(VkColorTarget other)
        {
            CopyGpuTilesFrom(other);
            if (other.validPixelChannels == null)
                return;
            EnsureValidPixels();
            int copyX = Math.Min(validTilesX, other.validTilesX);
            int copyY = Math.Min((Height + ValidTileSize - 1) / ValidTileSize,
                (other.Height + ValidTileSize - 1) / ValidTileSize);
            for (int y = 0; y < copyY; y++)
                Array.Copy(other.validPixelChannels, y * other.validTilesX * 4,
                    validPixelChannels, y * validTilesX * 4, copyX * 4);
            // After trimming, pixels in the last tile beyond the new extent are
            // irrelevant; after growing, the new area remains unowned until import.
            RebuildTileSummaries();
        }

        public void ClearValidPixels()
        {
            ClearGpuTiles();
            if (validPixelChannels != null)
            {
                Array.Clear(validPixelChannels, 0, validPixelChannels.Length);
                // Every mask empty: no tile full in any channel (each tile of the current
                // layout holds in-image pixels), every tile incomplete, nothing counted or
                // marked. What RebuildTileSummaries would recompute tile by tile (a pooled
                // target reused clears a whole 640x512 image's summaries this way).
                int tiles = validTilesX * validTilesY;
                if (validTilesX == (Width + ValidTileSize - 1) / ValidTileSize &&
                    validTilesY == (Height + ValidTileSize - 1) / ValidTileSize &&
                    validTileFull.Length == tiles && rowNonzeroMasks != null &&
                    rowNonzeroMasks.Length == validTilesY * 4 && tileChannelBits != null &&
                    tileChannelBits.Length == tilePlaneWords * 4 && tilePlaneWords == ((validTilesX + 63) >> 6) * validTilesY)
                {
                    Array.Clear(validTileFull);
                    for (int c = 0; c < 4; c++)
                        incompleteTiles[c] = tiles;
                    Array.Clear(rowNonzeroMasks);
                    Array.Clear(nonzeroMasks);
                    Array.Clear(tileChannelBits);
                }
                else
                    RebuildTileSummaries();
            }
        }


        public readonly List<DirtyRect> Dirty = new(128);


        public void AddDirtyRect(DirtyRect rect)
        {
            DirtyVersion++;
            int originalX0 = rect.X0, originalY0 = rect.Y0;
            rect.X0 = Math.Max(0, rect.X0);
            rect.Y0 = Math.Max(0, rect.Y0);
            rect.X1 = Math.Min(Width, rect.X1);
            rect.Y1 = Math.Min(Height, rect.Y1);
            rect.SrcX0 += rect.X0 - originalX0;
            rect.SrcY0 += rect.Y0 - originalY0;
            if (rect.X1 <= rect.X0 || rect.Y1 <= rect.Y0)
                return;

            // Every producer supplies the original GS source base, PSM, pitch and
            // source origin explicitly. Zero is a valid source address, PSMCT32 and
            // coordinate; interpreting it as "not initialized" silently redirects
            // imports to the destination target and changes the source format.

            // The rect itself marks its pixels stale (see validPixelChannels).

            // Inside the newest rectangle of the same producer: the join below would only
            // take that rectangle out and put the same one back (nothing follows it to
            // conflict with, and whatever could join it already did when it was added).
            // Every draw over a depth buffer's color views re-marks the same pages.
            if (Dirty.Count != 0)
            {
                DirtyRect last = Dirty[Dirty.Count - 1];
                if (last.X0 <= rect.X0 && last.Y0 <= rect.Y0 && last.X1 >= rect.X1 && last.Y1 >= rect.Y1 &&
                    last.SrcBaseBytes == rect.SrcBaseBytes && last.SrcWidthPixels == rect.SrcWidthPixels &&
                    last.SrcPsm == rect.SrcPsm &&
                    last.SrcX0 - last.X0 == rect.SrcX0 - rect.X0 && last.SrcY0 - last.Y0 == rect.SrcY0 - rect.Y0 &&
                    last.Rgb == rect.Rgb && last.Alpha == rect.Alpha &&
                    last.GpuDraw == rect.GpuDraw && last.GpuChannels == rect.GpuChannels &&
                    last.ImportChannels == rect.ImportChannels &&
                    ReferenceEquals(last.GpuSource, rect.GpuSource))
                    return;
            }

            // Join adjacent rectangles from the same producer when that join
            // cannot move an earlier write past an overlapping newer writer.
            // GS block traversal is not spatially ordered: restricting joins to
            // the list tail creates thousands of 8x8 dirty blocks and forces a
            // full native-memory import for otherwise enhanced framebuffers.
            int rectSourceDx = rect.SrcX0 - rect.X0;
            int rectSourceDy = rect.SrcY0 - rect.Y0;
            // What every import path is sure to write for this rect (the GPU copy its
            // GpuChannels, the GS-memory import its ImportChannels, else its Rgb/Alpha bytes);
            // none for 16-bit views and high-lane writes, whose channel bits are not whole bytes.
            int sureChannels = (Psm == GSPsm.PSMCT32 || Psm == GSPsm.PSMCT24) &&
                rect.SrcPsm != GSPsm.PSMT8H && rect.SrcPsm != GSPsm.PSMT4HL && rect.SrcPsm != GSPsm.PSMT4HH
                ? ((rect.Rgb ? 7 : 0) | (rect.Alpha ? 8 : 0)) &
                  (rect.ImportChannels != 0 ? rect.ImportChannels : 15) &
                  (rect.GpuDraw && rect.GpuChannels != 0 ? rect.GpuChannels : 15)
                : 0;
            byte mergedChannels = rect.GpuDraw && rect.GpuChannels != 0 ? rect.GpuChannels :
                (byte)(rect.ImportChannels != 0 ? rect.ImportChannels :
                    (rect.Rgb ? 7 : 0) | (rect.Alpha ? 8 : 0));
            for (int i = Dirty.Count - 1; i >= 0; i--)
            {
                // By reference: a copy of each 72-byte record per step was most of the cost
                // with long lists over many views (~65 steps per add, 400k adds/s).
                Span<DirtyRect> list = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Dirty);
                ref DirtyRect d = ref list[i];
                // The geometry first: it rejects nearly every rectangle with four compares.
                bool sameRows = d.Y0 == rect.Y0 && d.Y1 == rect.Y1 &&
                    d.X0 <= rect.X1 && rect.X0 <= d.X1;
                bool sameColumns = d.X0 == rect.X0 && d.X1 == rect.X1 &&
                    d.Y0 <= rect.Y1 && rect.Y0 <= d.Y1;
                bool contains = rect.X0 <= d.X0 && rect.Y0 <= d.Y0 &&
                    rect.X1 >= d.X1 && rect.Y1 >= d.Y1;
                bool contained = d.X0 <= rect.X0 && d.Y0 <= rect.Y0 &&
                    d.X1 >= rect.X1 && d.Y1 >= rect.Y1;
                if (!sameRows && !sameColumns && !contains && !contained)
                    continue;
                // Covered whole, at the same source mapping, in channels this rect is sure to
                // write: imports run in order, so this one overwrites everything d would write
                // and d is dead. (With two display buffers 512 rows apart, every draw at the top of one marks
                // the 513th row of the other; RGB, alpha and full marks of that same row piled
                // up to ~1000 entries, each add scanning them all.)
                if (contains && sureChannels != 0 &&
                    d.SrcBaseBytes == rect.SrcBaseBytes && d.SrcWidthPixels == rect.SrcWidthPixels &&
                    d.SrcPsm == rect.SrcPsm && d.SrcX0 - d.X0 == rectSourceDx && d.SrcY0 - d.Y0 == rectSourceDy)
                {
                    int may = (d.Rgb ? 7 : 0) | (d.Alpha ? 8 : 0) | d.ImportChannels | (d.GpuDraw ? d.GpuChannels : 0);
                    if ((may & ~sureChannels) == 0)
                    {
                        Dirty.RemoveAt(i);
                        continue;
                    }
                }
                if (d.SrcBaseBytes != rect.SrcBaseBytes ||
                    d.SrcWidthPixels != rect.SrcWidthPixels || d.SrcPsm != rect.SrcPsm ||
                    d.SrcX0 - d.X0 != rectSourceDx || d.SrcY0 - d.Y0 != rectSourceDy ||
                    d.Rgb != rect.Rgb || d.Alpha != rect.Alpha ||
                    d.GpuDraw != rect.GpuDraw || d.GpuChannels != rect.GpuChannels ||
                    d.ImportChannels != rect.ImportChannels ||
                    !ReferenceEquals(d.GpuSource, rect.GpuSource))
                    continue;

                int ux0 = Math.Min(rect.X0, d.X0), uy0 = Math.Min(rect.Y0, d.Y0);
                int ux1 = Math.Max(rect.X1, d.X1), uy1 = Math.Max(rect.Y1, d.Y1);
                bool conflicts = false;
                for (int j = i + 1; j < list.Length; j++)
                {
                    ref DirtyRect later = ref list[j];
                    if (ux0 < later.X1 && later.X0 < ux1 && uy0 < later.Y1 && later.Y0 < uy1)
                    {
                        byte laterChannels = later.GpuDraw && later.GpuChannels != 0 ? later.GpuChannels :
                            (byte)(later.ImportChannels != 0 ? later.ImportChannels :
                                (later.Rgb ? 7 : 0) | (later.Alpha ? 8 : 0));
                        if ((mergedChannels & laterChannels) != 0)
                        {
                            conflicts = true;
                            break;
                        }
                    }
                }
                if (conflicts)
                    continue;

                rect.X0 = ux0; rect.Y0 = uy0; rect.X1 = ux1; rect.Y1 = uy1;
                rect.SrcX0 = rect.X0 + rectSourceDx;
                rect.SrcY0 = rect.Y0 + rectSourceDy;
                Dirty.RemoveAt(i);
                i = Dirty.Count; // The new rectangle may join other safe neighbors.
            }
            Dirty.Add(rect);
        }


        // Per-channel validity: false means "local memory (VRAM) is authoritative for
        // this channel, not the GPU image" — drives whether Update() must pull a
        // channel in even for a rect the target otherwise considers already current.
        public bool ValidRgb;
        public bool ValidAlpha;

        public int MaxDrawnY;          // scissor-union bottom: real drawn PRIMITIVE extent
                                       // (grown pow2 height overstates the page span otherwise)
        public int DisplayHeight;      // for a target backing a PCRTC display circuit: the
        public int Age;

        public bool PendingSampleBarrier; // draw-write happened since last sample barrier
        public uint CandidateStamp;          // renderer page-index dedupe without HashSet

        public VkImage ShadowImage;
        public VkDeviceMemory ShadowMemory;
        public VkImageView ShadowView;
        public bool ShadowValid;
        public bool ShadowStaleAny;
        public int ShadowStaleX0, ShadowStaleY0, ShadowStaleX1, ShadowStaleY1;
        public const int ShadowTileW = 64;
        public const int ShadowTileH = 32;
        public bool[] ShadowDirtyTileBits;
        public int ShadowDirtyTileCount;

        private void EnsureShadowTileBits()
        {
            int tilesX = Math.Max(1, (Width + ShadowTileW - 1) / ShadowTileW);
            int tilesY = Math.Max(1, (Height + ShadowTileH - 1) / ShadowTileH);
            int count = tilesX * tilesY;
            if (ShadowDirtyTileBits == null || ShadowDirtyTileBits.Length != count)
            {
                ShadowDirtyTileBits = new bool[count];
                ShadowDirtyTileCount = 0;
            }
        }

        public void MarkAllShadowTilesDirty()
        {
            EnsureShadowTileBits();
            if (ShadowDirtyTileBits.Length != 0)
                Array.Fill(ShadowDirtyTileBits, true);
            ShadowDirtyTileCount = ShadowDirtyTileBits.Length;
            ShadowStaleAny = ShadowDirtyTileCount != 0;
            if (ShadowStaleAny)
            {
                ShadowStaleX0 = 0;
                ShadowStaleY0 = 0;
                ShadowStaleX1 = Width;
                ShadowStaleY1 = Height;
            }
        }

        public void ClearShadowDirtyTiles()
        {
            if (ShadowDirtyTileBits != null && ShadowDirtyTileCount != 0)
                Array.Clear(ShadowDirtyTileBits, 0, ShadowDirtyTileBits.Length);
            ShadowDirtyTileCount = 0;
        }

        // Does the rectangle touch pixels drawn since the shadow last copied them?
        public bool ShadowStaleIn(int x0, int y0, int x1, int y1)
        {
            x0 = Math.Max(0, x0);
            y0 = Math.Max(0, y0);
            x1 = Math.Min(Width, x1);
            y1 = Math.Min(Height, y1);
            if (ShadowDirtyTileCount == 0 || x1 <= x0 || y1 <= y0)
                return false;
            int tilesX = Math.Max(1, (Width + ShadowTileW - 1) / ShadowTileW);
            int tx0 = x0 / ShadowTileW, tx1 = (x1 - 1) / ShadowTileW;
            for (int ty = y0 / ShadowTileH; ty <= (y1 - 1) / ShadowTileH; ty++)
            {
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    if (ShadowDirtyTileBits[ty * tilesX + tx])
                        return true;
                }
            }
            return false;
        }

        public void MarkShadowStaleRect(int x0, int y0, int x1, int y1)
        {
            x0 = Math.Max(0, x0);
            y0 = Math.Max(0, y0);
            x1 = Math.Min(Width, x1);
            y1 = Math.Min(Height, y1);
            if (x1 <= x0 || y1 <= y0)
                return;

            EnsureShadowTileBits();
            int tilesX = Math.Max(1, (Width + ShadowTileW - 1) / ShadowTileW);
            int tx0 = x0 / ShadowTileW, ty0 = y0 / ShadowTileH;
            int tx1 = (x1 - 1) / ShadowTileW, ty1 = (y1 - 1) / ShadowTileH;
            for (int ty = ty0; ty <= ty1; ty++)
            {
                int row = ty * tilesX;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int tile = row + tx;
                    if (!ShadowDirtyTileBits[tile])
                    {
                        ShadowDirtyTileBits[tile] = true;
                        ShadowDirtyTileCount++;
                    }
                }
            }

            if (!ShadowStaleAny)
            {
                ShadowStaleAny = true;
                ShadowStaleX0 = x0;
                ShadowStaleY0 = y0;
                ShadowStaleX1 = x1;
                ShadowStaleY1 = y1;
                return;
            }

            if (x0 < ShadowStaleX0) ShadowStaleX0 = x0;
            if (y0 < ShadowStaleY0) ShadowStaleY0 = y0;
            if (x1 > ShadowStaleX1) ShadowStaleX1 = x1;
            if (y1 > ShadowStaleY1) ShadowStaleY1 = y1;
        }

        public bool DrawnSinceResolve;
        // A draw since the last resolve wrote RGB (not only the alpha byte). Without one,
        // the resolve writes only the alpha byte: the image's RGB holds nothing newer
        // than GS memory, which may hold newer bits there (a Z24 buffer on the same pages).
        public bool RgbDrawnSinceResolve;
        public readonly List<ResolveRegion> ResolveRegions = new(32);
        public int ResolveX0, ResolveY0, ResolveX1, ResolveY1;

        // Every pending import is RGB only (a 24-bit write over this view's pages).
        public bool DirtyRgbOnly()
        {
            for (int i = 0; i < Dirty.Count; i++)
                if (!Dirty[i].Rgb || Dirty[i].Alpha)
                    return false;
            return true;
        }

        // Per 8x8 tile: the image holds GPU-rendered pixels there (a draw or a GPU page
        // copy) that no later native-VRAM import fully replaced. A tile without them
        // holds exactly the GS-memory bytes, so an 8/4-bit overlay read of it adds
        // nothing over the decoded texture and only samples it differently.
        private bool[] gpuTiles;
        private int gpuTilesX;
        private int gpuTileCount;

        private void EnsureGpuTiles()
        {
            int tilesX = (Width + ValidTileSize - 1) / ValidTileSize;
            int tilesY = (Height + ValidTileSize - 1) / ValidTileSize;
            if (gpuTiles == null || gpuTiles.Length != tilesX * tilesY || gpuTilesX != tilesX)
            {
                gpuTiles = new bool[tilesX * tilesY];
                gpuTilesX = tilesX;
                gpuTileCount = 0;
            }
        }

        public void MarkGpuRect(int x0, int y0, int x1, int y1)
        {
            x0 = Math.Clamp(x0, 0, Width); x1 = Math.Clamp(x1, x0, Width);
            y0 = Math.Clamp(y0, 0, Height); y1 = Math.Clamp(y1, y0, Height);
            if (x0 == x1 || y0 == y1)
                return;
            EnsureGpuTiles();
            // Every tile already marked: nothing below would change.
            if (gpuTileCount == gpuTiles.Length)
                return;
            int tx0 = x0 / ValidTileSize, tiles = (x1 - 1) / ValidTileSize - tx0 + 1;
            for (int ty = y0 / ValidTileSize; ty <= (y1 - 1) / ValidTileSize; ty++)
            {
                // The row's unmarked tiles found by a vector search: a drawn area is
                // mostly marked already.
                Span<bool> run = gpuTiles.AsSpan(ty * gpuTilesX + tx0, tiles);
                int at = run.IndexOf(false);
                while (at >= 0)
                {
                    run[at] = true;
                    gpuTileCount++;
                    int next = run.Slice(at + 1).IndexOf(false);
                    at = next < 0 ? -1 : at + 1 + next;
                }
            }
        }

        // A native-VRAM import replaced every channel of the rect: tiles entirely
        // inside it no longer hold GPU-rendered pixels.
        public void ClearGpuRect(int x0, int y0, int x1, int y1)
        {
            if (gpuTileCount == 0)
                return;
            x0 = Math.Clamp(x0, 0, Width); x1 = Math.Clamp(x1, x0, Width);
            y0 = Math.Clamp(y0, 0, Height); y1 = Math.Clamp(y1, y0, Height);
            // Tiles fully covered (the image edge closes a partial last tile).
            int tx0 = (x0 + ValidTileSize - 1) / ValidTileSize;
            int ty0 = (y0 + ValidTileSize - 1) / ValidTileSize;
            int tx1 = x1 == Width ? (x1 + ValidTileSize - 1) / ValidTileSize : x1 / ValidTileSize;
            int ty1 = y1 == Height ? (y1 + ValidTileSize - 1) / ValidTileSize : y1 / ValidTileSize;
            for (int ty = ty0; ty < ty1; ty++)
            {
                int row = ty * gpuTilesX;
                for (int tx = tx0; tx < tx1; tx++)
                    if (gpuTiles[row + tx])
                    {
                        gpuTiles[row + tx] = false;
                        gpuTileCount--;
                    }
            }
        }

        public bool AnyGpuIn(int x0, int y0, int x1, int y1)
        {
            if (gpuTileCount == 0)
                return false;
            x0 = Math.Clamp(x0, 0, Width); x1 = Math.Clamp(x1, x0, Width);
            y0 = Math.Clamp(y0, 0, Height); y1 = Math.Clamp(y1, y0, Height);
            if (x0 == x1 || y0 == y1)
                return false;
            for (int ty = y0 / ValidTileSize; ty <= (y1 - 1) / ValidTileSize; ty++)
            {
                int row = ty * gpuTilesX;
                for (int tx = x0 / ValidTileSize; tx <= (x1 - 1) / ValidTileSize; tx++)
                    if (gpuTiles[row + tx])
                        return true;
            }
            return false;
        }

        public void CopyGpuTilesFrom(VkColorTarget other)
        {
            if (other.gpuTileCount == 0)
                return;
            int tilesY = (Math.Min(Height, other.Height) + ValidTileSize - 1) / ValidTileSize;
            int tilesX = (Math.Min(Width, other.Width) + ValidTileSize - 1) / ValidTileSize;
            EnsureGpuTiles();
            for (int ty = 0; ty < tilesY; ty++)
                for (int tx = 0; tx < tilesX; tx++)
                    if (other.gpuTiles[ty * other.gpuTilesX + tx] && !gpuTiles[ty * gpuTilesX + tx])
                    {
                        gpuTiles[ty * gpuTilesX + tx] = true;
                        gpuTileCount++;
                    }
        }

        public void ClearGpuTiles()
        {
            if (gpuTileCount != 0)
                Array.Clear(gpuTiles, 0, gpuTiles.Length);
            gpuTileCount = 0;
        }

        public void MarkDrawnRect(int x0, int y0, int x1, int y1, byte channels)
        {
            ResolveRegion.Add(ResolveRegions, x0, y0, x1, y1, channels);
            MarkValidRect(x0, y0, x1, y1, channels);
            MarkGpuRect(x0, y0, x1, y1);
            if (!HasValid)
            {
                HasValid = true;
                ValidX0 = x0; ValidY0 = y0; ValidX1 = x1; ValidY1 = y1;
            }
            else
            {
                if (x0 < ValidX0) ValidX0 = x0;
                if (y0 < ValidY0) ValidY0 = y0;
                if (x1 > ValidX1) ValidX1 = x1;
                if (y1 > ValidY1) ValidY1 = y1;
            }

            if (!DrawnSinceResolve)
            {
                DrawnSinceResolve = true;
                ResolveX0 = x0; ResolveY0 = y0; ResolveX1 = x1; ResolveY1 = y1;
            }
            else
            {
                if (x0 < ResolveX0) ResolveX0 = x0;
                if (y0 < ResolveY0) ResolveY0 = y0;
                if (x1 > ResolveX1) ResolveX1 = x1;
                if (y1 > ResolveY1) ResolveY1 = y1;
            }

            if (!ShadowStaleAny)
            {
                ShadowStaleAny = true;
                ShadowStaleX0 = x0; ShadowStaleY0 = y0; ShadowStaleX1 = x1; ShadowStaleY1 = y1;
                return;
            }
            if (x0 < ShadowStaleX0) ShadowStaleX0 = x0;
            if (y0 < ShadowStaleY0) ShadowStaleY0 = y0;
            if (x1 > ShadowStaleX1) ShadowStaleX1 = x1;
            if (y1 > ShadowStaleY1) ShadowStaleY1 = y1;
        }

        public bool FullRectDirty(int x0, int y0, int x1, int y1)
        {
            if (!HasValid)
                return true; // nothing drawn yet: any write "fully" covers an empty target
            return x0 <= ValidX0 && y0 <= ValidY0 && x1 >= ValidX1 && y1 >= ValidY1;
        }
    }

    internal sealed class VkDepthTarget : VkPagedSurface
    {
        // The image's own size: Width/Height (GS pixels) at the renderer's scale.
        public int PhysWidth, PhysHeight;
        public ulong PooledAt;
        public VkImage Image;
        public VkDeviceMemory Memory;
        public VkImageView View;          // depth+stencil aspects (attachment)
        public VkImageView DepthReadView; // depth aspect only (depth-as-texture, Phase 3+)
        public VkDescriptorSet ResolveSet; // resolve-to-VRAM set naming DepthReadView; dies with the image
        public int Width;
        public int MaxDrawnY;
        public int Age;
        public uint CandidateStamp;          // renderer page-index dedupe without HashSet
        public bool Initialized;
        public bool AliasPending;
        public bool AliasWhole;
        // Local-memory writes which overlap this resident depth image are reconciled
        // lazily on the GPU before the depth attachment is used again.
        public int DirtyVersion;
        public readonly AliasSkipState AliasSkip = new();
        public void ClearDirty() { Dirty.Clear(); DirtyVersion++; }
        public readonly List<DirtyRect> Dirty = new(128);

        // GPU-written Z remains resident in the depth image until a GS-local-memory
        // consumer actually needs the overlapping pages. Track the exact union written
        // since the last resolve so depth-as-texture/local-copy reads stay regional.
        public bool DrawnSinceResolve;
        public int ResolveX0, ResolveY0, ResolveX1, ResolveY1;
        public readonly List<ResolveRegion> ResolveRegions = new(32);
        // Bumped on every write to the image (draws, imports): what was made from it is
        // current while this stands.
        public int ContentVersion;

        public void AddDirtyRect(DirtyRect rect)
        {
            DirtyVersion++;
            if (rect.X1 <= rect.X0 || rect.Y1 <= rect.Y0)
                return;

            Dirty.Add(rect);
        }

        public void MarkDrawnRect(int x0, int y0, int x1, int y1)
        {
            if (x1 <= x0 || y1 <= y0)
                return;

            ContentVersion++;
            ResolveRegion.Add(ResolveRegions, x0, y0, x1, y1, 15);
            if (!DrawnSinceResolve)
            {
                ResolveX0 = x0;
                ResolveY0 = y0;
                ResolveX1 = x1;
                ResolveY1 = y1;
                DrawnSinceResolve = true;
                return;
            }

            if (x0 < ResolveX0) ResolveX0 = x0;
            if (y0 < ResolveY0) ResolveY0 = y0;
            if (x1 > ResolveX1) ResolveX1 = x1;
            if (y1 > ResolveY1) ResolveY1 = y1;
        }
    }

    internal sealed class VkSurfaceCache : IDisposable
    {
        public ulong Generation { get; private set; }
        // Generation without the changes that only made another view of a base the active one:
        // those are listed in ViewSwaps, in order.
        public ulong StructureGeneration { get; private set; }

        public struct ViewSwap
        {
            public VkColorTarget Color, PreviousColor;
            public VkDepthTarget Depth, PreviousDepth;
        }

        private readonly ViewSwap[] viewSwaps = new ViewSwap[16];
        private int viewSwapCount;
        public ReadOnlySpan<ViewSwap> ViewSwaps => viewSwaps.AsSpan(0, viewSwapCount);

        public void ClearViewSwaps()
        {
            viewSwaps.AsSpan(0, viewSwapCount).Clear();
            viewSwapCount = 0;
        }

        private void ChangeStructure()
        {
            Generation++;
            StructureGeneration++;
        }

        private void NoteViewSwap(ViewSwap swap)
        {
            Generation++;
            if (viewSwapCount == viewSwaps.Length)
                StructureGeneration++;
            else
                viewSwaps[viewSwapCount++] = swap;
        }

        // Color views given another format of the same storage (CT24, CT32) in place: the surface
        // list is the same, which formats share bits is not.
        public ulong RetagCount { get; private set; }
        // Every channel stored as GS byte / 255 (alpha too): the attachment clamps each blend
        // result to the GS byte range (COLCLAMP needs no extra pass) and stores a whole byte
        // per blend, as the GS does. A format every Vulkan device must render to and blend
        // (Required Format Support), so it is the default on all hardware.
        public const VkFormat ColorFormat = VkFormat.R8G8B8A8Unorm;
        public const VkFormat DepthFormat = VkFormat.D32SfloatS8Uint; // stencil reserved for DATE tier C

        // Target image usages, one definition for image creation and for the feedback
        // render pass's imageless framebuffers, which must match them exactly.
        internal static VkImageUsageFlags ColorTargetUsage(VkGsDevice device)
        {
            VkImageUsageFlags usage =
                VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.Sampled |
                VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;
            if (device.HasAttachmentFeedbackLoopLayout)
                usage |= (VkImageUsageFlags)0x00080000u; // VK_IMAGE_USAGE_ATTACHMENT_FEEDBACK_LOOP_BIT_EXT
            // Interlocked destination-reading draws read and write the target as a storage image.
            if (device.HasFragmentShaderInterlock)
                usage |= VkImageUsageFlags.Storage;
            return usage;
        }

        internal const VkImageUsageFlags DepthTargetUsage =
            VkImageUsageFlags.DepthStencilAttachment | VkImageUsageFlags.Sampled |
            VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst;

        private readonly VkGsDevice device;
        private readonly Dictionary<uint, VkColorTarget> colorTargets = new(128);
        private readonly Dictionary<uint, VkDepthTarget> depthTargets = new(64);

        // GS local memory is typeless. The same base can be revisited with a different
        // FBW/PSM interpretation. Keep old views resident and reusable instead of
        // destroying/reallocating the host image every time the active view changes.
        private readonly List<VkColorTarget> alternateColorTargets = new(64);
        private readonly List<VkDepthTarget> alternateDepthTargets = new(32);

        private struct RetiredColor
        {
            public ulong SafeAfterFrame;
            public VkColorTarget Target;
        }

        private struct RetiredDepth
        {
            public ulong SafeAfterFrame;
            public VkDepthTarget Target;
        }

        private const int ColorPoolCap = 48;
        private const int DepthPoolCap = 24;
        private readonly Queue<RetiredColor> retiredColors = new(ColorPoolCap);
        private readonly Queue<RetiredDepth> retiredDepths = new(DepthPoolCap);
        private readonly VkColorTarget[] colorPool = new VkColorTarget[ColorPoolCap];
        private readonly VkDepthTarget[] depthPool = new VkDepthTarget[DepthPoolCap];
        private int pooledColors;
        private int pooledDepths;
        private ulong poolClock;

        public VkSurfaceCache(VkGsDevice device) => this.device = device;

        public bool TryGetColor(uint key, out VkColorTarget target) => colorTargets.TryGetValue(key, out target);
        public bool TryGetDepth(uint key, out VkDepthTarget target) => depthTargets.TryGetValue(key, out target);

        public bool TryGetColorExact(uint key, uint fbw, uint psm, out VkColorTarget target)
        {
            uint pitch = Math.Max(64u, fbw);
            if (colorTargets.TryGetValue(key, out target) &&
                Math.Max(64u, target.Fbw) == pitch &&
                ColorStorageCompatible(target.Psm, psm))
                return true;

            for (int i = 0; i < alternateColorTargets.Count; i++)
            {
                VkColorTarget candidate = alternateColorTargets[i];
                if (candidate.BaseBytes == key &&
                    Math.Max(64u, candidate.Fbw) == pitch &&
                    ColorStorageCompatible(candidate.Psm, psm))
                {
                    target = candidate;
                    return true;
                }
            }

            target = null;
            return false;
        }

        public bool TryGetDepthExact(uint key, uint fbw, uint psm, out VkDepthTarget target)
        {
            uint pitch = Math.Max(64u, fbw);
            if (depthTargets.TryGetValue(key, out target) &&
                Math.Max(64u, target.Fbw) == pitch &&
                target.Psm == psm)
                return true;

            for (int i = 0; i < alternateDepthTargets.Count; i++)
            {
                VkDepthTarget candidate = alternateDepthTargets[i];
                if (candidate.BaseBytes == key &&
                    Math.Max(64u, candidate.Fbw) == pitch &&
                    candidate.Psm == psm)
                {
                    target = candidate;
                    return true;
                }
            }

            target = null;
            return false;
        }

        // Every resident target: the primary per base, then the alternate views. Struct
        // enumerators -- these are walked several times per draw, and a yield iterator
        // allocated a heap enumerator on every walk.
        public TargetSet<VkColorTarget> ColorTargets => new(colorTargets, alternateColorTargets);
        public TargetSet<VkDepthTarget> DepthTargets => new(depthTargets, alternateDepthTargets);

        public readonly struct TargetSet<T> where T : class
        {
            private readonly Dictionary<uint, T> primary;
            private readonly List<T> alternates;

            public TargetSet(Dictionary<uint, T> primary, List<T> alternates)
            {
                this.primary = primary;
                this.alternates = alternates;
            }

            public Enumerator GetEnumerator() => new(primary, alternates);

            public struct Enumerator
            {
                private Dictionary<uint, T>.ValueCollection.Enumerator primary;
                private readonly List<T> alternates;
                private int alternate;
                private bool inPrimary;
                private T current;

                public Enumerator(Dictionary<uint, T> primary, List<T> alternates)
                {
                    this.primary = primary.Values.GetEnumerator();
                    this.alternates = alternates;
                    alternate = 0;
                    inPrimary = true;
                    current = null;
                }

                public readonly T Current => current;

                public bool MoveNext()
                {
                    if (inPrimary)
                    {
                        if (primary.MoveNext())
                        {
                            current = primary.Current;
                            return true;
                        }
                        inPrimary = false;
                    }
                    if (alternate < alternates.Count)
                    {
                        current = alternates[alternate++];
                        return true;
                    }
                    return false;
                }
            }
        }

        private VkColorTarget TakeAlternateColor(uint key, uint fbw, uint psm)
        {
            uint pitch = Math.Max(64u, fbw);
            for (int i = 0; i < alternateColorTargets.Count; i++)
            {
                VkColorTarget candidate = alternateColorTargets[i];
                if (candidate.BaseBytes == key &&
                    Math.Max(64u, candidate.Fbw) == pitch &&
                    ColorStorageCompatible(candidate.Psm, psm))
                {
                    alternateColorTargets.RemoveAt(i);
                    return candidate;
                }
            }
            return null;
        }

        private VkDepthTarget TakeAlternateDepth(uint key, uint fbw, uint psm)
        {
            uint pitch = Math.Max(64u, fbw);
            for (int i = 0; i < alternateDepthTargets.Count; i++)
            {
                VkDepthTarget candidate = alternateDepthTargets[i];
                if (candidate.BaseBytes == key &&
                    Math.Max(64u, candidate.Fbw) == pitch &&
                    candidate.Psm == psm)
                {
                    alternateDepthTargets.RemoveAt(i);
                    return candidate;
                }
            }
            return null;
        }

        // PCRTC may need two simultaneous interpretations of the same GS base with
        // incompatible FBW/storage views. Detached presentation views are not keyed by
        // FBP and therefore do not evict or retag render targets in the main cache.
        public VkColorTarget CreateDetachedColor(uint baseBytes, int width, int height,
            uint fbw, uint psm, VkCommandBuffer cmd)
        {
            VkColorTarget target = CreateColor(Math.Clamp(width, 1, 2048),
                Math.Clamp(height, 1, 2048), fbw, psm, cmd);
            target.BaseBytes = baseBytes;
            target.Initialized = true;
            target.DisplayHeight = Math.Clamp(height, 1, 2048);
            return target;
        }

        public void RetireDetachedColor(VkColorTarget target)
        {
            if (target != null)
                DestroyColor(target);
        }

        private static int GrowPow2(int value, int min, int max)
        {
            int v = min;
            while (v < value && v < max)
                v <<= 1;
            return Math.Min(v, max);
        }

        private static uint PsmBitsPerPixel(uint psm) => psm switch
        {
            0x02u or 0x0Au or 0x32u or 0x3Au => 16u,
            0x13u => 8u,
            0x14u => 4u,
            _ => 32u,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool ColorStorageCompatible(uint a, uint b)
        {
            if (a == b)
                return true;
            // PSMCT32/24 share the 32-bit page/block layout. Other equal-BPP formats
            // are not automatically aliases (CT16 vs CT16S uses a different block map).
            return (a == GSPsm.PSMCT32 && b == GSPsm.PSMCT24) ||
                   (a == GSPsm.PSMCT24 && b == GSPsm.PSMCT32);
        }

        // Removes a target immediately (no deferred lifetime tracking beyond the
        // usual DeferDestroyImage — a delete here means "this key's content changed
        // identity," not "the GPU is done reading the old image").
        public void RemoveColor(uint key)
        {
            bool changed = false;
            if (colorTargets.TryGetValue(key, out VkColorTarget active))
            {
                DestroyColor(active);
                colorTargets.Remove(key);
                changed = true;
            }

            for (int i = alternateColorTargets.Count - 1; i >= 0; i--)
            {
                if (alternateColorTargets[i].BaseBytes == key)
                {
                    DestroyColor(alternateColorTargets[i]);
                    alternateColorTargets.RemoveAt(i);
                    changed = true;
                }
            }

            if (changed)
                ChangeStructure();
        }

        // Remove exactly this view. Views of other pitches/formats at the same base (the
        // displayed frame buffer, say) stay.
        public void RemoveColorTarget(VkColorTarget target)
        {
            bool changed = false;
            if (colorTargets.TryGetValue(target.BaseBytes, out VkColorTarget active) && ReferenceEquals(active, target))
            {
                DestroyColor(active);
                colorTargets.Remove(target.BaseBytes);
                changed = true;
                // Another view of the same base becomes the active one.
                for (int i = alternateColorTargets.Count - 1; i >= 0; i--)
                {
                    if (alternateColorTargets[i].BaseBytes == target.BaseBytes)
                    {
                        colorTargets[target.BaseBytes] = alternateColorTargets[i];
                        alternateColorTargets.RemoveAt(i);
                        break;
                    }
                }
            }
            else
            {
                for (int i = alternateColorTargets.Count - 1; i >= 0; i--)
                {
                    if (ReferenceEquals(alternateColorTargets[i], target))
                    {
                        DestroyColor(target);
                        alternateColorTargets.RemoveAt(i);
                        changed = true;
                        break;
                    }
                }
            }
            if (changed)
                ChangeStructure();
        }

        public void RemoveDepth(uint key)
        {
            bool changed = false;
            if (depthTargets.TryGetValue(key, out VkDepthTarget active))
            {
                DestroyDepth(active);
                depthTargets.Remove(key);
                changed = true;
            }

            for (int i = alternateDepthTargets.Count - 1; i >= 0; i--)
            {
                if (alternateDepthTargets[i].BaseBytes == key)
                {
                    DestroyDepth(alternateDepthTargets[i]);
                    alternateDepthTargets.RemoveAt(i);
                    changed = true;
                }
            }

            if (changed)
                ChangeStructure();
        }

        private void DrainRetiredTargets()
        {
            ulong completedBoundary = device.SubmittedFrameCount;

            while (retiredColors.Count != 0 &&
                   retiredColors.Peek().SafeAfterFrame <= completedBoundary)
            {
                VkColorTarget target = retiredColors.Dequeue().Target;
                target.PooledAt = ++poolClock;
                if (pooledColors >= ColorPoolCap)
                {
                    // Full: the image that has waited longest goes, so the sizes being
                    // retired and rented now stay pooled. Dropping the arriving one kept
                    // sizes nothing asks for anymore and made every new one a fresh
                    // allocation (and every drop a free).
                    int oldest = 0;
                    for (int i = 1; i < pooledColors; i++)
                        if (colorPool[i].PooledAt < colorPool[oldest].PooledAt)
                            oldest = i;
                    VkColorTarget evicted = colorPool[oldest];
                    DestroyColorImmediate(evicted);
                    colorPool[oldest] = target;
                    continue;
                }

                colorPool[pooledColors++] = target;
            }

            while (retiredDepths.Count != 0 &&
                   retiredDepths.Peek().SafeAfterFrame <= completedBoundary)
            {
                VkDepthTarget target = retiredDepths.Dequeue().Target;
                target.PooledAt = ++poolClock;
                if (pooledDepths >= DepthPoolCap)
                {
                    int oldest = 0;
                    for (int i = 1; i < pooledDepths; i++)
                        if (depthPool[i].PooledAt < depthPool[oldest].PooledAt)
                            oldest = i;
                    VkDepthTarget evicted = depthPool[oldest];
                    DestroyDepthImmediate(evicted);
                    depthPool[oldest] = target;
                    continue;
                }

                depthPool[pooledDepths++] = target;
            }
        }

        private VkColorTarget RentColorTarget(int width, int height)
        {
            DrainRetiredTargets();
            for (int i = pooledColors - 1; i >= 0; i--)
            {
                VkColorTarget target = colorPool[i];
                // Its image must also be this size at the current scale (one pooled before a
                // scale change is not; the pool's eviction disposes of it).
                if (target.Width != width || target.Height != height ||
                    target.PhysWidth != Phys(width) || target.PhysHeight != Phys(height))
                    continue;

                colorPool[i] = colorPool[--pooledColors];
                colorPool[pooledColors] = null;
                target.BaseBytes = 0;
                target.Fbw = 0;
                target.Psm = 0;
                target.Initialized = false;
                target.AliasPending = false;
                target.AliasWhole = false;
                target.HasValid = false;
                target.ValidX0 = target.ValidY0 = target.ValidX1 = target.ValidY1 = 0;
                target.ClearDirty();
                target.ValidRgb = false;
                target.ValidAlpha = false;
                target.ClearValidPixels();
                target.MaxDrawnY = 0;
                target.DisplayHeight = 0;
                target.Age = 0;
                target.PendingSampleBarrier = false;
                target.ShadowValid = false;
                target.RgbDrawnSinceResolve = false;
                target.ShadowStaleAny = false;
                target.ClearShadowDirtyTiles();
                target.DrawnSinceResolve = false;
                target.ResolveRegions.Clear();
                target.ResolveX0 = target.ResolveY0 = target.ResolveX1 = target.ResolveY1 = 0;
                return target;
            }

            return null;
        }

        private VkDepthTarget RentDepthTarget(int width, int height)
        {
            DrainRetiredTargets();
            for (int i = pooledDepths - 1; i >= 0; i--)
            {
                VkDepthTarget target = depthPool[i];
                // Its image must also be this size at the current scale (one pooled before a
                // scale change is not; the pool's eviction disposes of it).
                if (target.Width != width || target.Height != height ||
                    target.PhysWidth != Phys(width) || target.PhysHeight != Phys(height))
                    continue;

                depthPool[i] = depthPool[--pooledDepths];
                depthPool[pooledDepths] = null;
                target.BaseBytes = 0;
                target.Fbw = 0;
                target.Psm = 0;
                target.MaxDrawnY = 0;
                target.Age = 0;
                target.Initialized = false;
                target.AliasPending = false;
                target.AliasWhole = false;
                target.ClearDirty();
                target.DrawnSinceResolve = false;
                target.ResolveRegions.Clear();
                target.ResolveX0 = target.ResolveY0 = target.ResolveX1 = target.ResolveY1 = 0;
                return target;
            }

            return null;
        }

        private void RetireColor(VkColorTarget target)
        {
            if (target == null)
                return;

            retiredColors.Enqueue(new RetiredColor
            {
                SafeAfterFrame = device.SubmittedFrameCount + 1 + VkGsDevice.FramesInFlight,
                Target = target,
            });
        }

        private void RetireDepth(VkDepthTarget target)
        {
            if (target == null)
                return;

            retiredDepths.Enqueue(new RetiredDepth
            {
                SafeAfterFrame = device.SubmittedFrameCount + 1 + VkGsDevice.FramesInFlight,
                Target = target,
            });
        }

        // Pool the targets' resolve sets come from (set by the renderer once created;
        // cleared before the renderer destroys it, which frees every set in it).
        internal VkDescriptorPool ResolveSetPool;

        private unsafe void FreeResolveSet(ref VkDescriptorSet set)
        {
            if (set == VkDescriptorSet.Null)
                return;
            if (ResolveSetPool != VkDescriptorPool.Null)
            {
                VkDescriptorSet s = set;
                device.Api.vkFreeDescriptorSets(ResolveSetPool, 1, &s);
            }
            set = VkDescriptorSet.Null;
        }

        private void DestroyColorImmediate(VkColorTarget target)
        {
            FreeResolveSet(ref target.ResolveSet);
            if (target.View != VkImageView.Null) device.Api.vkDestroyImageView(target.View);
            if (target.Image != VkImage.Null) device.DestroyImage(target.Image);
            if (target.Memory != VkDeviceMemory.Null) device.Api.vkFreeMemory(target.Memory);
            if (target.ShadowView != VkImageView.Null) device.Api.vkDestroyImageView(target.ShadowView);
            if (target.ShadowImage != VkImage.Null) device.DestroyImage(target.ShadowImage);
            if (target.ShadowMemory != VkDeviceMemory.Null) device.Api.vkFreeMemory(target.ShadowMemory);
        }

        private void DestroyDepthImmediate(VkDepthTarget target)
        {
            FreeResolveSet(ref target.ResolveSet);
            if (target.View != VkImageView.Null) device.Api.vkDestroyImageView(target.View);
            if (target.DepthReadView != VkImageView.Null) device.Api.vkDestroyImageView(target.DepthReadView);
            if (target.Image != VkImage.Null) device.DestroyImage(target.Image);
            if (target.Memory != VkDeviceMemory.Null) device.Api.vkFreeMemory(target.Memory);
        }

        // Returns the color target for the FRAME base, creating or growing it so the
        // host extent covers the actual GS draw/display region. Do not force native
        // 640x448-class targets into a 1024x512 power-of-two backing: Vulkan images do
        // not require power-of-two extents, and draw coordinates are scaled against
        // this extent by the vertex shader.
        public VkColorTarget GetOrCreateColor(uint key, int width, int height, uint fbw, uint psm, VkCommandBuffer cmd, int importHeight = int.MaxValue)
        {
            int w = Math.Clamp(width, 1, 2048);
            int h = Math.Clamp(height, 1, 2048);
            uint pitch = Math.Max(64u, fbw);

            VkColorTarget existing = null;
            if (colorTargets.TryGetValue(key, out existing))
            {
                if (!ColorStorageCompatible(existing.Psm, psm) ||
                    Math.Max(64u, existing.Fbw) != pitch)
                {
                    VkColorTarget replacement = TakeAlternateColor(key, fbw, psm);
                    alternateColorTargets.Add(existing);
                    bool known = replacement != null;

                    if (replacement == null)
                    {
                        replacement = CreateColor(w, h, fbw, psm, cmd);
                        replacement.BaseBytes = key;
                        // A new view has no resident contents. Import its GS memory.
                        replacement.AddDirtyRect(new DirtyRect
                        {
                            X0 = 0, Y0 = 0, X1 = Math.Min(replacement.Width, w), Y1 = Math.Min(Math.Min(replacement.Height, h), importHeight),
                            SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = psm,
                            SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                        });
                    }
                    // A promoted alternate already owns its physical pixels. Writers to
                    // overlapping GS memory mark its dirty regions while it is inactive;
                    // a full import here would erase untouched enhanced-resolution data.
                    // CT24 and CT32 share GS storage, but the active FRAME format must
                    // still match the GS register even when the cached view was reused.
                    replacement.Psm = psm;

                    colorTargets[key] = replacement;
                    if (known)
                        NoteViewSwap(new ViewSwap { Color = replacement, PreviousColor = existing });
                    else
                        ChangeStructure();
                    existing = replacement;
                }
                else if (existing.Psm != psm)
                {
                    existing.Psm = psm;
                    RetagCount++;
                }
            }
            else
            {
                existing = TakeAlternateColor(key, fbw, psm);
                if (existing == null)
                {
                    existing = CreateColor(w, h, fbw, psm, cmd);
                    existing.BaseBytes = key;
                    existing.AddDirtyRect(new DirtyRect
                    {
                        X0 = 0, Y0 = 0, X1 = Math.Min(existing.Width, w), Y1 = Math.Min(Math.Min(existing.Height, h), importHeight),
                        SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = psm,
                        SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                    });
                }
                existing.Psm = psm;
                colorTargets[key] = existing;
                ChangeStructure();
            }

            if (existing.Width >= w && existing.Height >= h)
                return existing;

            w = Math.Max(w, existing.Width);
            h = Math.Max(h, existing.Height);
            VkColorTarget grown = CreateColor(w, h, fbw, psm, cmd);
            grown.BaseBytes = key;
            CopyColor(cmd, existing, grown);
            grown.Initialized = existing.Initialized;
            grown.AliasPending = existing.AliasPending;
            grown.AliasWhole = existing.AliasWhole;
            grown.HasValid = existing.HasValid;
            grown.ValidX0 = existing.ValidX0; grown.ValidY0 = existing.ValidY0;
            grown.ValidX1 = existing.ValidX1; grown.ValidY1 = existing.ValidY1;
            grown.MaxDrawnY = existing.MaxDrawnY;
            grown.DisplayHeight = existing.DisplayHeight;
            grown.Age = existing.Age;
            grown.PendingSampleBarrier = existing.PendingSampleBarrier;
            grown.ValidRgb = existing.ValidRgb;
            grown.ValidAlpha = existing.ValidAlpha;
            grown.CopyValidPixelsFrom(existing);
            grown.DrawnSinceResolve = existing.DrawnSinceResolve;
            grown.RgbDrawnSinceResolve = existing.RgbDrawnSinceResolve;
            grown.ResolveRegions.AddRange(existing.ResolveRegions);
            grown.ResolveX0 = existing.ResolveX0; grown.ResolveY0 = existing.ResolveY0;
            grown.ResolveX1 = existing.ResolveX1; grown.ResolveY1 = existing.ResolveY1;
            grown.Dirty.AddRange(existing.Dirty);
            // CopyColor preserves only the old extent. Import the newly exposed GS
            // memory without replacing the copied, potentially unresolved GPU pixels.
            if (w > existing.Width)
                grown.AddDirtyRect(new DirtyRect
                {
                    X0 = existing.Width, Y0 = 0, X1 = w, Y1 = existing.Height,
                    SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = psm,
                    SrcX0 = existing.Width, SrcY0 = 0, Rgb = true, Alpha = true
                });
            if (h > existing.Height)
                grown.AddDirtyRect(new DirtyRect
                {
                    X0 = 0, Y0 = existing.Height, X1 = w, Y1 = h,
                    SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = psm,
                    SrcX0 = 0, SrcY0 = existing.Height, Rgb = true, Alpha = true
                });
            if (existing.ShadowStaleAny)
                grown.MarkShadowStaleRect(existing.ShadowStaleX0, existing.ShadowStaleY0,
                    existing.ShadowStaleX1, existing.ShadowStaleY1);

            DestroyColor(existing);
            colorTargets[key] = grown;
            ChangeStructure();
            return grown;
        }

        // Shrink a stale allocation only after the renderer verifies that its
        // overhang collides with a different resident GS surface. All unresolved
        // GPU draws and active display pixels must fit the smaller view; copies
        // retain the enhanced image instead of resolving it through native VRAM.
        public void TrimColorHeight(uint key, int height, VkCommandBuffer cmd)
        {
            if (!colorTargets.TryGetValue(key, out VkColorTarget old) ||
                height <= 0 || height >= old.Height || old.AliasPending ||
                old.Dirty.Count != 0 || old.MaxDrawnY > height ||
                old.DisplayHeight > height || old.ResolveY1 > height)
                return;

            VkColorTarget trimmed = CreateColor(old.Width, height, old.Fbw, old.Psm, cmd);
            trimmed.BaseBytes = key;
            CopyColor(cmd, old, trimmed);
            trimmed.Initialized = old.Initialized;
            trimmed.HasValid = old.HasValid && old.ValidY0 < height;
            trimmed.ValidX0 = old.ValidX0;
            trimmed.ValidY0 = Math.Min(old.ValidY0, height);
            trimmed.ValidX1 = old.ValidX1;
            trimmed.ValidY1 = Math.Min(old.ValidY1, height);
            trimmed.MaxDrawnY = old.MaxDrawnY;
            trimmed.DisplayHeight = old.DisplayHeight;
            trimmed.Age = old.Age;
            trimmed.PendingSampleBarrier = old.PendingSampleBarrier;
            trimmed.ValidRgb = old.ValidRgb;
            trimmed.ValidAlpha = old.ValidAlpha;
            trimmed.CopyValidPixelsFrom(old);
            trimmed.DrawnSinceResolve = old.DrawnSinceResolve;
            trimmed.RgbDrawnSinceResolve = old.RgbDrawnSinceResolve;
            trimmed.ResolveRegions.AddRange(old.ResolveRegions);
            trimmed.ResolveX0 = old.ResolveX0;
            trimmed.ResolveY0 = old.ResolveY0;
            trimmed.ResolveX1 = old.ResolveX1;
            trimmed.ResolveY1 = old.ResolveY1;
            // The overhang held no uncommitted GPU draws. If it is needed later,
            // the ordinary grow path imports its authoritative GS-memory bytes.
            if (!trimmed.HasValid)
                trimmed.ValidX0 = trimmed.ValidY0 = trimmed.ValidX1 = trimmed.ValidY1 = 0;
            DestroyColor(old);
            colorTargets[key] = trimmed;
            ChangeStructure();
        }

        public VkDepthTarget GetOrCreateDepth(uint key, int width, int height, uint fbw, uint zpsm, VkCommandBuffer cmd)
        {
            int w = Math.Clamp(width, 1, 2048);
            int h = Math.Clamp(height, 1, 2048);
            uint pitch = Math.Max(64u, fbw);

            VkDepthTarget existing = null;
            if (depthTargets.TryGetValue(key, out existing))
            {
                if (existing.Psm != zpsm || Math.Max(64u, existing.Fbw) != pitch)
                {
                    VkDepthTarget replacement = TakeAlternateDepth(key, fbw, zpsm);
                    alternateDepthTargets.Add(existing);
                    bool known = replacement != null;

                    if (replacement == null)
                    {
                        replacement = CreateDepth(key, w, h, fbw, zpsm, cmd);
                        replacement.AddDirtyRect(new DirtyRect
                        {
                            X0 = 0, Y0 = 0, X1 = Math.Min(replacement.Width, w), Y1 = Math.Min(replacement.Height, h),
                            SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = zpsm,
                            SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                        });
                    }
                    // The previous depth view keeps its resident values until a real
                    // overlapping write marks the affected pages dirty.

                    depthTargets[key] = replacement;
                    if (known)
                        NoteViewSwap(new ViewSwap { Depth = replacement, PreviousDepth = existing });
                    else
                        ChangeStructure();
                    existing = replacement;
                }
            }
            else
            {
                existing = TakeAlternateDepth(key, fbw, zpsm);
                if (existing == null)
                {
                    existing = CreateDepth(key, w, h, fbw, zpsm, cmd);
                    existing.AddDirtyRect(new DirtyRect
                    {
                        X0 = 0, Y0 = 0, X1 = Math.Min(existing.Width, w), Y1 = Math.Min(existing.Height, h),
                        SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = zpsm,
                        SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                    });
                }
                depthTargets[key] = existing;
                ChangeStructure();
            }

            if (existing.Width >= w && existing.Height >= h)
                return existing;

            w = Math.Max(w, existing.Width);
            h = Math.Max(h, existing.Height);
            VkDepthTarget grown = CreateDepth(key, w, h, fbw, zpsm, cmd);
            CopyDepth(existing, grown);
            grown.MaxDrawnY = existing.MaxDrawnY;
            grown.Age = existing.Age;
            grown.Initialized = existing.Initialized;
            grown.AliasPending = existing.AliasPending;
            grown.AliasWhole = existing.AliasWhole;
            grown.DrawnSinceResolve = existing.DrawnSinceResolve;
            grown.ResolveRegions.AddRange(existing.ResolveRegions);
            grown.ResolveX0 = existing.ResolveX0; grown.ResolveY0 = existing.ResolveY0;
            grown.ResolveX1 = existing.ResolveX1; grown.ResolveY1 = existing.ResolveY1;
            grown.Dirty.AddRange(existing.Dirty);
            // The copied depth rectangle does not initialize the enlarged border.
            if (w > existing.Width)
                grown.AddDirtyRect(new DirtyRect
                {
                    X0 = existing.Width, Y0 = 0, X1 = w, Y1 = existing.Height,
                    SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = zpsm,
                    SrcX0 = existing.Width, SrcY0 = 0, Rgb = true, Alpha = true
                });
            if (h > existing.Height)
                grown.AddDirtyRect(new DirtyRect
                {
                    X0 = 0, Y0 = existing.Height, X1 = w, Y1 = h,
                    SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = zpsm,
                    SrcX0 = 0, SrcY0 = existing.Height, Rgb = true, Alpha = true
                });
            DestroyDepth(existing);
            depthTargets[key] = grown;
            ChangeStructure();
            return grown;
        }

        // Internal resolution: every target image is its GS size times this (1 = native, and
        // then every physical size, rectangle and sample is the GS one exactly). Any value:
        // image pixel px samples GS position px/S + 0.05/16, so the image pixels of GS pixel
        // x are exactly those sampling inside [x, x+1). Changed only between frames
        // (VkHardwareRenderer.ApplyRequestedRenderScale).
        internal static float RenderScale = 1f;

        // What the settings ask for: a fixed scale, or (RequestedRenderLines != 0) the video
        // height the shown picture is rendered at, the scale following its content lines.
        // In native memory (the emitted draw-state apply compares them): [0] the scale, [4] the lines.
        internal static readonly unsafe void* RequestedNative = AllocRequested();
        private static unsafe void* AllocRequested()
        {
            byte* p = (byte*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(16);
            *(float*)p = 1f;
            return p;
        }
        internal static unsafe ref float RequestedRenderScale => ref *(float*)RequestedNative;
        internal static unsafe ref int RequestedRenderLines => ref *(int*)((byte*)RequestedNative + 4);

        // A GS size -> the image's size, rounded up so the image holds every scaled GS pixel.
        internal static int Phys(int gs) => RenderScale == 1f ? gs : (int)Math.Ceiling(gs * (double)RenderScale);

        private VkColorTarget CreateColor(int w, int h, uint fbw, uint psm, VkCommandBuffer cmd)
        {
            VkColorTarget t = RentColorTarget(w, h);
            if (t != null)
            {
                t.Fbw = fbw;
                t.Psm = psm;
                return t;
            }

            t = new VkColorTarget { Width = w, Height = h, PhysWidth = Phys(w), PhysHeight = Phys(h), Fbw = fbw, Psm = psm };
            VkImageUsageFlags colorUsage = ColorTargetUsage(device);

            t.Image = device.CreateImage2D(ColorFormat, t.PhysWidth, t.PhysHeight, colorUsage, out t.Memory);
            t.View = device.CreateImageView(t.Image, ColorFormat, VkImageAspectFlags.Color);
            
            // One-time Undefined -> General; the image stays in GENERAL for life.
            device.ImageBarrier(t.Image, VkImageLayout.Undefined, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            
            return t;
        }

        private VkDepthTarget CreateDepth(uint key, int w, int h, uint fbw, uint zpsm, VkCommandBuffer cmd)
        {
            VkDepthTarget t = RentDepthTarget(w, h);
            if (t != null)
            {
                t.BaseBytes = key;
                t.Fbw = fbw;
                t.Psm = zpsm;
                return t;
            }

            t = new VkDepthTarget
            {
                Width = w,
                Height = h,
                PhysWidth = Phys(w),
                PhysHeight = Phys(h),
                BaseBytes = key,
                Fbw = fbw,
                Psm = zpsm,
                MaxDrawnY = 0,
            };
            t.Image = device.CreateImage2D(DepthFormat, t.PhysWidth, t.PhysHeight, DepthTargetUsage, out t.Memory);
            t.View = device.CreateImageView(t.Image, DepthFormat, VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil);
            t.DepthReadView = device.CreateImageView(t.Image, DepthFormat, VkImageAspectFlags.Depth);
            
            device.ImageBarrier(t.Image, VkImageLayout.Undefined, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil);
            
            return t;
        }

        private void CopyColor(VkCommandBuffer cmd, VkColorTarget src, VkColorTarget dst)
        {
            device.ImageCopy(src.Image, dst.Image, Math.Min(src.PhysWidth, dst.PhysWidth), Math.Min(src.PhysHeight, dst.PhysHeight));
        }

        private void CopyDepth(VkDepthTarget src, VkDepthTarget dst)
        {
            device.ImageCopyDepthStencil(src.Image, dst.Image,
                Math.Min(src.PhysWidth, dst.PhysWidth), Math.Min(src.PhysHeight, dst.PhysHeight));
        }

        private void DestroyColor(VkColorTarget t)
        {
            RetireColor(t);
        }

        private void DestroyDepth(VkDepthTarget t)
        {
            RetireDepth(t);
        }

        // Dispose is called with the device idle (renderer shutdown), so destroy directly.
        public void ClearDeferred()
        {
            foreach (VkColorTarget target in colorTargets.Values)
                RetireColor(target);
            colorTargets.Clear();

            foreach (VkDepthTarget target in depthTargets.Values)
                RetireDepth(target);
            depthTargets.Clear();

            ChangeStructure();
        }

        // CSR RESET retains alternate GPU target views. A new game cannot:
        // those views still contain the previous game's frame/depth pixels.
        // The depth attachment of draws that neither read nor write Z over their own color
        // target (VkHardwareRenderer.DepthFreeOverColor): an image that is no view of GS
        // memory, never imported, resolved or aliased. Its contents are never tested.
        private VkDepthTarget detachedDepth;

        // Would GetDetachedDepth return this very attachment for that extent?
        public bool IsCurrentDetachedDepth(VkDepthTarget depth, int width, int height) =>
            ReferenceEquals(depth, detachedDepth) &&
            depth.Width >= Math.Clamp(width, 1, 2048) && depth.Height >= Math.Clamp(height, 1, 2048) &&
            depth.PhysWidth == Phys(depth.Width) && depth.PhysHeight == Phys(depth.Height);

        public VkDepthTarget GetDetachedDepth(int width, int height, uint fbw, uint zpsm, VkCommandBuffer cmd)
        {
            int w = Math.Clamp(width, 1, 2048);
            int h = Math.Clamp(height, 1, 2048);
            VkDepthTarget t = detachedDepth;
            if (t != null && (t.Width < w || t.Height < h || t.PhysWidth != Phys(t.Width) || t.PhysHeight != Phys(t.Height)))
            {
                RetireDepth(t);
                detachedDepth = t = null;
            }
            if (t == null)
            {
                t = CreateDepth(uint.MaxValue, w, h, fbw, zpsm, cmd);
                t.Initialized = false;
                t.AliasPending = false;
                t.AliasWhole = false;
                t.ClearDirty();
                detachedDepth = t;
            }
            t.Fbw = fbw;
            t.Psm = zpsm;
            return t;
        }

        public void ClearForColdBoot()
        {
            ClearDeferred();
            RetireDepth(detachedDepth);
            detachedDepth = null;

            foreach (VkColorTarget target in alternateColorTargets)
                RetireColor(target);
            alternateColorTargets.Clear();

            foreach (VkDepthTarget target in alternateDepthTargets)
                RetireDepth(target);
            alternateDepthTargets.Clear();
        }

        public void Dispose()
        {
            if (detachedDepth != null)
                DestroyDepthImmediate(detachedDepth);
            detachedDepth = null;
            foreach (VkColorTarget target in colorTargets.Values)
                DestroyColorImmediate(target);
            colorTargets.Clear();
            for (int i = 0; i < alternateColorTargets.Count; i++)
                DestroyColorImmediate(alternateColorTargets[i]);
            alternateColorTargets.Clear();

            foreach (VkDepthTarget target in depthTargets.Values)
                DestroyDepthImmediate(target);
            depthTargets.Clear();
            for (int i = 0; i < alternateDepthTargets.Count; i++)
                DestroyDepthImmediate(alternateDepthTargets[i]);
            alternateDepthTargets.Clear();

            while (retiredColors.Count != 0)
                DestroyColorImmediate(retiredColors.Dequeue().Target);
            while (retiredDepths.Count != 0)
                DestroyDepthImmediate(retiredDepths.Dequeue().Target);

            for (int i = 0; i < pooledColors; i++)
            {
                DestroyColorImmediate(colorPool[i]);
                colorPool[i] = null;
            }
            for (int i = 0; i < pooledDepths; i++)
            {
                DestroyDepthImmediate(depthPool[i]);
                depthPool[i] = null;
            }

            pooledColors = pooledDepths = 0;
        }

    }
}
