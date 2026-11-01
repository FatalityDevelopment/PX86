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
    }

    internal sealed class VkColorTarget
    {
        public VkImage Image;
        public VkDeviceMemory Memory;
        public VkImageView View;
        // Resolve-to-VRAM descriptor set naming View. Owned by the target: it survives
        // pooling with the image and is freed when the image is destroyed.
        public VkDescriptorSet ResolveSet;
        public int Width;
        public int Height;
        public uint BaseBytes;         // FRAME base (the cache key)
        public uint Fbw;
        public uint Psm;
        public bool Initialized;       // false until first clear/draw/preload
        public bool AliasPending;

        public int ValidX0, ValidY0, ValidX1, ValidY1;
        public bool HasValid;

        public readonly List<DirtyRect> Dirty = new(128);

        public void AddDirtyRect(DirtyRect rect)
        {
            rect.X0 = Math.Max(0, rect.X0);
            rect.Y0 = Math.Max(0, rect.Y0);
            rect.X1 = Math.Min(Width, rect.X1);
            rect.Y1 = Math.Min(Height, rect.Y1);
            if (rect.X1 <= rect.X0 || rect.Y1 <= rect.Y0)
                return;

            // Every producer supplies the original GS source base, PSM, pitch and
            // source origin explicitly. Zero is a valid source address, PSMCT32 and
            // coordinate; interpreting it as "not initialized" silently redirects
            // imports to the destination target and changes the source format.

            int rectSourceDx = rect.SrcX0 - rect.X0;
            int rectSourceDy = rect.SrcY0 - rect.Y0;
            for (int i = 0; i < Dirty.Count; i++)
            {
                DirtyRect d = Dirty[i];
                if (d.SrcBaseBytes != rect.SrcBaseBytes ||
                    d.SrcWidthPixels != rect.SrcWidthPixels ||
                    d.SrcPsm != rect.SrcPsm ||
                    d.SrcX0 - d.X0 != rectSourceDx ||
                    d.SrcY0 - d.Y0 != rectSourceDy ||
                    d.Rgb != rect.Rgb ||
                    d.Alpha != rect.Alpha ||
                    rect.X0 > d.X1 || d.X0 > rect.X1 ||
                    rect.Y0 > d.Y1 || d.Y0 > rect.Y1)
                {
                    continue;
                }

                bool sameX = rect.X0 == d.X0 && rect.X1 == d.X1;
                bool sameY = rect.Y0 == d.Y0 && rect.Y1 == d.Y1;
                bool rectContainsD = rect.X0 <= d.X0 && rect.Y0 <= d.Y0 &&
                                     rect.X1 >= d.X1 && rect.Y1 >= d.Y1;
                bool dContainsRect = d.X0 <= rect.X0 && d.Y0 <= rect.Y0 &&
                                     d.X1 >= rect.X1 && d.Y1 >= rect.Y1;
                if (!sameX && !sameY && !rectContainsD && !dContainsRect)
                    continue;

                rect.X0 = Math.Min(rect.X0, d.X0);
                rect.Y0 = Math.Min(rect.Y0, d.Y0);
                rect.X1 = Math.Max(rect.X1, d.X1);
                rect.Y1 = Math.Max(rect.Y1, d.Y1);
                Dirty.RemoveAt(i--);
            }

            rect.SrcX0 = rect.X0 + rectSourceDx;
            rect.SrcY0 = rect.Y0 + rectSourceDy;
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
        public int ResolveX0, ResolveY0, ResolveX1, ResolveY1;

        public void MarkDrawnRect(int x0, int y0, int x1, int y1)
        {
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

    internal sealed class VkDepthTarget
    {
        public VkImage Image;
        public VkDeviceMemory Memory;
        public VkImageView View;          // depth+stencil aspects (attachment)
        public VkImageView DepthReadView; // depth aspect only (depth-as-texture, Phase 3+)
        public VkDescriptorSet ResolveSet; // resolve-to-VRAM set naming DepthReadView; dies with the image
        public int Width;
        public int Height;
        public uint BaseBytes;
        public uint Fbw;
        public uint Psm;
        public int MaxDrawnY;
        public int Age;
        public uint CandidateStamp;          // renderer page-index dedupe without HashSet
        public bool Initialized;
        public bool AliasPending;
        // Local-memory writes which overlap this resident depth image are reconciled
        // lazily on the GPU before the depth attachment is used again.
        public readonly List<DirtyRect> Dirty = new(128);

        // GPU-written Z remains resident in the depth image until a GS-local-memory
        // consumer actually needs the overlapping pages. Track the exact union written
        // since the last resolve so depth-as-texture/local-copy reads stay regional.
        public bool DrawnSinceResolve;
        public int ResolveX0, ResolveY0, ResolveX1, ResolveY1;

        public void AddDirtyRect(DirtyRect rect)
        {
            if (rect.X1 <= rect.X0 || rect.Y1 <= rect.Y0)
                return;

            Dirty.Add(rect);
        }

        public void MarkDrawnRect(int x0, int y0, int x1, int y1)
        {
            if (x1 <= x0 || y1 <= y0)
                return;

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
        public const VkFormat ColorFormat = VkFormat.R16G16B16A16Sfloat;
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
        public void RemoveColor(uint key, [CallerLineNumber] int line = 0)
        {
            bool changed = false;
            if (colorTargets.TryGetValue(key, out VkColorTarget active))
            {
                DestroyColor(active, line);
                colorTargets.Remove(key);
                changed = true;
            }

            for (int i = alternateColorTargets.Count - 1; i >= 0; i--)
            {
                if (alternateColorTargets[i].BaseBytes == key)
                {
                    DestroyColor(alternateColorTargets[i], line);
                    alternateColorTargets.RemoveAt(i);
                    changed = true;
                }
            }

            if (changed)
                Generation++;
        }

        public void RemoveDepth(uint key, [CallerLineNumber] int line = 0)
        {
            bool changed = false;
            if (depthTargets.TryGetValue(key, out VkDepthTarget active))
            {
                DestroyDepth(active, line);
                depthTargets.Remove(key);
                changed = true;
            }

            for (int i = alternateDepthTargets.Count - 1; i >= 0; i--)
            {
                if (alternateDepthTargets[i].BaseBytes == key)
                {
                    DestroyDepth(alternateDepthTargets[i], line);
                    alternateDepthTargets.RemoveAt(i);
                    changed = true;
                }
            }

            if (changed)
                Generation++;
        }

        private void DrainRetiredTargets()
        {
            ulong completedBoundary = device.SubmittedFrameCount;

            while (retiredColors.Count != 0 &&
                   retiredColors.Peek().SafeAfterFrame <= completedBoundary)
            {
                VkColorTarget target = retiredColors.Dequeue().Target;
                if (pooledColors >= ColorPoolCap)
                {
                    Diagnostics.SurfaceEvent(7, target.BaseBytes, target.Width, target.Height, target.Fbw, target.Psm, 0); // DIAG
                    DestroyColorImmediate(target);
                    continue;
                }

                colorPool[pooledColors++] = target;
            }

            while (retiredDepths.Count != 0 &&
                   retiredDepths.Peek().SafeAfterFrame <= completedBoundary)
            {
                VkDepthTarget target = retiredDepths.Dequeue().Target;
                if (pooledDepths >= DepthPoolCap)
                {
                    Diagnostics.SurfaceEvent(8, target.BaseBytes, target.Width, target.Height, target.Fbw, target.Psm, 0); // DIAG
                    DestroyDepthImmediate(target);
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
                if (target.Width != width || target.Height != height)
                    continue;

                colorPool[i] = colorPool[--pooledColors];
                colorPool[pooledColors] = null;
                target.BaseBytes = 0;
                target.Fbw = 0;
                target.Psm = 0;
                target.Initialized = false;
                target.AliasPending = false;
                target.HasValid = false;
                target.ValidX0 = target.ValidY0 = target.ValidX1 = target.ValidY1 = 0;
                target.Dirty.Clear();
                target.ValidRgb = false;
                target.ValidAlpha = false;
                target.MaxDrawnY = 0;
                target.DisplayHeight = 0;
                target.Age = 0;
                target.PendingSampleBarrier = false;
                target.ShadowValid = false;
                target.ShadowStaleAny = false;
                target.ClearShadowDirtyTiles();
                target.DrawnSinceResolve = false;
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
                if (target.Width != width || target.Height != height)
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
                target.Dirty.Clear();
                target.DrawnSinceResolve = false;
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
            if (target.Image != VkImage.Null) device.Api.vkDestroyImage(target.Image);
            if (target.Memory != VkDeviceMemory.Null) device.Api.vkFreeMemory(target.Memory);
            if (target.ShadowView != VkImageView.Null) device.Api.vkDestroyImageView(target.ShadowView);
            if (target.ShadowImage != VkImage.Null) device.Api.vkDestroyImage(target.ShadowImage);
            if (target.ShadowMemory != VkDeviceMemory.Null) device.Api.vkFreeMemory(target.ShadowMemory);
        }

        private void DestroyDepthImmediate(VkDepthTarget target)
        {
            FreeResolveSet(ref target.ResolveSet);
            if (target.View != VkImageView.Null) device.Api.vkDestroyImageView(target.View);
            if (target.DepthReadView != VkImageView.Null) device.Api.vkDestroyImageView(target.DepthReadView);
            if (target.Image != VkImage.Null) device.Api.vkDestroyImage(target.Image);
            if (target.Memory != VkDeviceMemory.Null) device.Api.vkFreeMemory(target.Memory);
        }

        // Returns the color target for the FRAME base, creating or growing it so the
        // host extent covers the actual GS draw/display region. Do not force native
        // 640x448-class targets into a 1024x512 power-of-two backing: Vulkan images do
        // not require power-of-two extents, and draw coordinates are scaled against
        // this extent by the vertex shader.
        public VkColorTarget GetOrCreateColor(uint key, int width, int height, uint fbw, uint psm, VkCommandBuffer cmd)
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

                    if (replacement == null)
                    {
                        replacement = CreateColor(w, h, fbw, psm, cmd);
                        replacement.BaseBytes = key;
                    }

                    // The previously active same-base view may have resolved newer pixels
                    // to GS local memory while this view was inactive. Re-import the full
                    // requested extent before the promoted view is used again.
                    replacement.AddDirtyRect(new DirtyRect
                    {
                        X0 = 0, Y0 = 0, X1 = Math.Min(replacement.Width, w), Y1 = Math.Min(replacement.Height, h),
                        SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = psm,
                        SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                    });

                    colorTargets[key] = replacement;
                    existing = replacement;
                    Generation++;
                }
                else
                {
                    existing.Psm = psm;
                }
            }
            else
            {
                existing = TakeAlternateColor(key, fbw, psm);
                if (existing == null)
                {
                    existing = CreateColor(w, h, fbw, psm, cmd);
                    existing.BaseBytes = key;
                }

                existing.AddDirtyRect(new DirtyRect
                {
                    X0 = 0, Y0 = 0, X1 = Math.Min(existing.Width, w), Y1 = Math.Min(existing.Height, h),
                    SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = psm,
                    SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                });
                colorTargets[key] = existing;
                Generation++;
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
            grown.HasValid = existing.HasValid;
            grown.ValidX0 = existing.ValidX0; grown.ValidY0 = existing.ValidY0;
            grown.ValidX1 = existing.ValidX1; grown.ValidY1 = existing.ValidY1;
            grown.MaxDrawnY = existing.MaxDrawnY;
            grown.DisplayHeight = existing.DisplayHeight;
            grown.Age = existing.Age;
            grown.PendingSampleBarrier = existing.PendingSampleBarrier;
            grown.ValidRgb = existing.ValidRgb;
            grown.ValidAlpha = existing.ValidAlpha;
            grown.DrawnSinceResolve = existing.DrawnSinceResolve;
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
            Generation++;
            return grown;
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

                    if (replacement == null)
                        replacement = CreateDepth(key, w, h, fbw, zpsm, cmd);

                    replacement.AddDirtyRect(new DirtyRect
                    {
                        X0 = 0, Y0 = 0, X1 = Math.Min(replacement.Width, w), Y1 = Math.Min(replacement.Height, h),
                        SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = zpsm,
                        SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                    });

                    depthTargets[key] = replacement;
                    existing = replacement;
                    Generation++;
                }
            }
            else
            {
                existing = TakeAlternateDepth(key, fbw, zpsm);
                if (existing == null)
                    existing = CreateDepth(key, w, h, fbw, zpsm, cmd);

                existing.AddDirtyRect(new DirtyRect
                {
                    X0 = 0, Y0 = 0, X1 = Math.Min(existing.Width, w), Y1 = Math.Min(existing.Height, h),
                    SrcBaseBytes = key, SrcWidthPixels = pitch, SrcPsm = zpsm,
                    SrcX0 = 0, SrcY0 = 0, Rgb = true, Alpha = true
                });
                depthTargets[key] = existing;
                Generation++;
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
            grown.DrawnSinceResolve = existing.DrawnSinceResolve;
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
            Generation++;
            return grown;
        }

        private VkColorTarget CreateColor(int w, int h, uint fbw, uint psm, VkCommandBuffer cmd, [CallerLineNumber] int line = 0)
        {
            VkColorTarget t = RentColorTarget(w, h);
            Diagnostics.SurfaceEvent(t != null ? 2 : 1, 0, w, h, fbw, psm, line); // DIAG
            if (t != null)
            {
                t.Fbw = fbw;
                t.Psm = psm;
                return t;
            }

            t = new VkColorTarget { Width = w, Height = h, Fbw = fbw, Psm = psm };
            VkImageUsageFlags colorUsage = ColorTargetUsage(device);

            t.Image = device.CreateImage2D(ColorFormat, w, h, colorUsage, out t.Memory);
            t.View = device.CreateImageView(t.Image, ColorFormat, VkImageAspectFlags.Color);
            
            // One-time Undefined -> General; the image stays in GENERAL for life.
            device.ImageBarrier(t.Image, VkImageLayout.Undefined, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            
            return t;
        }

        private VkDepthTarget CreateDepth(uint key, int w, int h, uint fbw, uint zpsm, VkCommandBuffer cmd, [CallerLineNumber] int line = 0)
        {
            VkDepthTarget t = RentDepthTarget(w, h);
            Diagnostics.SurfaceEvent(t != null ? 4 : 3, key, w, h, fbw, zpsm, line); // DIAG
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
                BaseBytes = key,
                Fbw = fbw,
                Psm = zpsm,
                MaxDrawnY = 0,
            };
            t.Image = device.CreateImage2D(DepthFormat, w, h, DepthTargetUsage, out t.Memory);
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
            device.ImageCopy(src.Image, dst.Image, Math.Min(src.Width, dst.Width), Math.Min(src.Height, dst.Height));
        }

        private void CopyDepth(VkDepthTarget src, VkDepthTarget dst)
        {
            device.ImageCopyDepthStencil(src.Image, dst.Image,
                Math.Min(src.Width, dst.Width), Math.Min(src.Height, dst.Height));
        }

        private void DestroyColor(VkColorTarget t, [CallerLineNumber] int line = 0)
        {
            if (t != null) // DIAG
                Diagnostics.SurfaceEvent(5, t.BaseBytes, t.Width, t.Height, t.Fbw, t.Psm, line); // DIAG
            RetireColor(t);
        }

        private void DestroyDepth(VkDepthTarget t, [CallerLineNumber] int line = 0)
        {
            if (t != null) // DIAG
                Diagnostics.SurfaceEvent(6, t.BaseBytes, t.Width, t.Height, t.Fbw, t.Psm, line); // DIAG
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

            Generation++;
        }

        // CSR RESET retains alternate GPU target views. A new game cannot:
        // those views still contain the previous game's frame/depth pixels.
        public void ClearForColdBoot()
        {
            ClearDeferred();

            foreach (VkColorTarget target in alternateColorTargets)
                RetireColor(target);
            alternateColorTargets.Clear();

            foreach (VkDepthTarget target in alternateDepthTargets)
                RetireDepth(target);
            alternateDepthTargets.Clear();
        }

        public void Dispose()
        {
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
