using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.CPU;
using PX86.XBOXEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private volatile string requestedRenderSize = "Native (No Scaling)";
        private string activeRenderSize = "Native (No Scaling)";
        private int activeDisplayHeight = 480;
        private int scaleNumerator = 1, scaleDenominator = 1;
        private bool Enhanced => scaleNumerator != scaleDenominator;
        public void SetRenderSize(string? value) => requestedRenderSize = value ?? "Native (No Scaling)";
        private uint Scaled(uint value) => !Enhanced ? value : (uint)(((ulong)value * (uint)scaleNumerator + (uint)scaleDenominator - 1) / (uint)scaleDenominator);
        private float QueryScale => (float)((double)scaleDenominator * scaleDenominator / ((double)scaleNumerator * scaleNumerator));
        private VkImage nativeColorImage;
        private VkDeviceMemory nativeColorMemory;
        private VkImageView nativeColorView;
        private VkImageLayout nativeColorLayout;
        private SurfaceInterval colorWatch, depthWatch;

        private struct EnhancedColor
        {
            internal VkImage Image;
            internal VkDeviceMemory Memory;
            internal VkImageView View;
            internal VkImageLayout Layout;
            internal NV2A.SurfaceTransfer Transfer;
            internal SurfaceInterval Watch;
            internal bool Valid, ScanoutOnly;
            internal ulong Revision;
        }
        // Scaled color images: the bound attachment and the retained targets. A
        // frame commonly keeps two or three display buffers, an offscreen scene and
        // a chain of post-processing targets live; a target evicted between its
        // draws and its use comes back from guest memory at native size.
        // Allocation follows attachment growth, not draws.
        private const int ColorImages = 8;
        private readonly EnhancedColor[] enhancedColors = new EnhancedColor[ColorImages - 1];
        private readonly NV2A.Scanout[] recentScanouts = new NV2A.Scanout[3];
        
        private ulong colorRevisionCounter, retainedColorRevision;
        private ulong presentedColorRevision, recordedColorRevision;
        private NV2A.Scanout presentedColorScanout;
        private long unchangedResidentFields;

        private void MarkResidentColor(int index = -1)
        {
            ulong revision = ++colorRevisionCounter;
            if (index < 0) retainedColorRevision = revision;
            else enhancedColors[index].Revision = revision;
        }

        // A resident attachment is immutable between tracked GPU writes and host
        // invalidations. Only skip an already-presented identical source region.
        // Never use a guest address alone as proof that a frame is unchanged.
        private bool SameResidentScanout()
        {
            if (!Enhanced || dirty || repaint || frame.Width == 0 || !kelvinColorBlitSupported ||
                requestedRenderSize != activeRenderSize || frame.Height != activeDisplayHeight || presentedColorRevision == 0 ||
                frame.Address != presentedColorScanout.Address || frame.Pitch != presentedColorScanout.Pitch ||
                frame.Width != presentedColorScanout.Width || frame.Height != presentedColorScanout.Height ||
                frame.BytesPerPixel != presentedColorScanout.BytesPerPixel) return false;
            CheckAttachmentWatches();
            var surface = new NV2A.Surface { Address = frame.Address, Pitch = (uint)frame.Pitch, Bytes = (uint)frame.BytesPerPixel };
            int index = FindEnhancedColor(in surface, (uint)frame.Width, (uint)frame.Height, out _, out _);
            return index != -2 && (index < 0 ? retainedColorRevision : enhancedColors[index].Revision) == presentedColorRevision;
        }

        private bool WatchesPage(in SurfaceInterval range, uint page) =>
            range.End > range.Start && page >= (range.Start >> 12) && page <= ((range.End - 1) >> 12);

        private void DropWatch(in SurfaceInterval old)
        {
            if (old.End <= old.Start) return;
            // A page can belong to multiple color/depth rectangles. Do not
            // disarm a live watch when evicting a neighboring rectangle.
            uint first = old.Start >> 12, last = (old.End - 1) >> 12;
            uint run = uint.MaxValue;
            for (uint page = first; page <= last; page++)
            {
                bool watched = WatchesPage(in colorWatch, page) || WatchesPage(in depthWatch, page);
                for (int i = 0; !watched && i < enhancedColors.Length; i++)
                    watched = enhancedColors[i].Valid && WatchesPage(in enhancedColors[i].Watch, page);
                for (uint format = 1; !watched && format <= 2; format++)
                    for (int i = 0; !watched && i < DepthCacheCount; i++)
                        watched = enhancedDepth[format, i].Valid && WatchesPage(in enhancedDepth[format, i].Watch, page);
                if (!watched) { if (run == uint.MaxValue) run = page; }
                else if (run != uint.MaxValue)
                {
                    JITx86_x86ia32.UnwatchSurfacePages(run << 12, page << 12, 0, 0);
                    run = uint.MaxValue;
                }
            }
            if (run != uint.MaxValue) JITx86_x86ia32.UnwatchSurfacePages(run << 12, (last + 1) << 12, 0, 0);
        }
        private void DropColorWatch()
        {
            SurfaceInterval old = colorWatch; colorWatch = default;
            if (Enhanced) DropWatch(in old);
            else JITx86_x86ia32.UnwatchSurfacePages(old.Start, old.End, depthWatch.Start, depthWatch.End);
        }
        private void DropDepthWatch()
        {
            SurfaceInterval old = depthWatch; depthWatch = default;
            if (Enhanced) DropWatch(in old);
            else JITx86_x86ia32.UnwatchSurfacePages(old.Start, old.End, colorWatch.Start, colorWatch.End);
        }
        private void WatchColor(in NV2A.SurfaceTransfer transfer)
        {
            DropColorWatch();
            colorWatch = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
            JITx86_x86ia32.WatchSurfacePages(colorWatch.Start, colorWatch.End);
        }
        private void WatchDepth(in NV2A.SurfaceTransfer transfer)
        {
            DropDepthWatch();
            depthWatch = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
            JITx86_x86ia32.WatchSurfacePages(depthWatch.Start, depthWatch.End);
        }
        private void DropEnhancedColor(int index)
        {
            ref EnhancedColor entry = ref enhancedColors[index];
            SurfaceInterval old = entry.Watch;
            entry.Valid = entry.ScanoutOnly = false; entry.Watch = default; entry.Revision = 0;
            DropWatch(in old);
        }
        private void CheckAttachmentWatches()
        {
            // Resolve publishes native bytes, but a subsequent host write
            // makes all overlapping enhanced copies stale.
            if (retainedColorValid && JITx86_x86ia32.SurfacePagesChanged(colorWatch.Start, colorWatch.End))
            { retainedColorValid = false; DropColorWatch(); }
            if (retainedDepthValid && JITx86_x86ia32.SurfacePagesChanged(depthWatch.Start, depthWatch.End))
            { retainedDepthValid = false; DropDepthWatch(); }
            if (Enhanced)
                for (int i = 0; i < enhancedColors.Length; i++)
                    if (enhancedColors[i].Valid && JITx86_x86ia32.SurfacePagesChanged(enhancedColors[i].Watch.Start, enhancedColors[i].Watch.End))
                        DropEnhancedColor(i);
            if (Enhanced) CheckEnhancedDepthWatches();
        }
        private void DiscardAttachmentCache()
        {
            retainedColorValid = retainedColorScanoutOnly = false; retainedColorMask = 0;
            retainedColorRevision = presentedColorRevision = recordedColorRevision = 0;
            retainedDepthValid = retainedDepthWrite = false; retainedStencilMask = 0;
            colorDirty = depthDirty = default;
            DropColorWatch(); DropDepthWatch();
            for (int i = 0; i < enhancedColors.Length; i++) DropEnhancedColor(i);
            for (uint format = 1; format <= 2; format++)
                for (int i = 0; i < DepthCacheCount; i++) DropEnhancedDepth(format, i);
        }
        private int CreateEnhancedColors(uint w, uint h)
        {
            for (int i = 0; i < enhancedColors.Length; i++)
            {
                ref EnhancedColor entry = ref enhancedColors[i];
                if (CreateKelvinAttachment(w, h, kelvinColorFormat, VkImageAspectFlags.Color,
                    out entry.Image, out entry.Memory, out entry.View, sampled: true) < 0) return -2;
            }
            BindColorResolveImages();
            return 0;
        }
        private void ReleaseEnhancedColors()
        {
            for (int i = 0; i < enhancedColors.Length; i++)
            {
                ref EnhancedColor entry = ref enhancedColors[i];
                if (entry.View != VkImageView.Null) api.vkDestroyImageView(entry.View);
                if (entry.Image != VkImage.Null) api.vkDestroyImage(entry.Image);
                if (entry.Memory != VkDeviceMemory.Null) api.vkFreeMemory(entry.Memory);
                entry = default;
            }
            Array.Clear(recentScanouts);
        }
        private int FreeEnhancedColor(int exclude = -1)
        {
            for (int i = 0; i < enhancedColors.Length; i++)
                if (i != exclude && !enhancedColors[i].Valid) return i;
            // Prefer evicting offscreen work, not recently displayed front/back buffers.
            // Revision orders GPU writes; scanout addresses are actual guest CRTC state.
            int index = -1;
            bool selectedDisplay = true;
            for (int i = 0; i < enhancedColors.Length; i++)
            {
                if (i == exclude) continue;
                ref EnhancedColor entry = ref enhancedColors[i];
                bool display = false;
                foreach (ref readonly NV2A.Scanout scanout in recentScanouts.AsSpan())
                {
                    if (scanout.Width == 0) continue;
                    var surface = new NV2A.Surface { Address = scanout.Address, Pitch = (uint)scanout.Pitch, Bytes = (uint)scanout.BytesPerPixel };
                    if (ColorRectangle(in entry.Transfer, in surface, (uint)scanout.Width, (uint)scanout.Height, out _, out _)) { display = true; break; }
                }
                if (index < 0 || (!display && selectedDisplay) || (display == selectedDisplay && entry.Revision < enhancedColors[index].Revision))
                { index = i; selectedDisplay = display; }
            }
            DropEnhancedColor(index);
            return index;
        }
        private void SwapEnhancedColor(int index)
        {
            ref EnhancedColor entry = ref enhancedColors[index];
            // Both images are on the same ordered queue. Swap ownership, not
            // pixels. The current attachment must already be published to UMA.
            KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.ShaderReadOnlyOptimal);
            (kelvinColorImage, entry.Image) = (entry.Image, kelvinColorImage);
            (kelvinColorMemory, entry.Memory) = (entry.Memory, kelvinColorMemory);
            (kelvinColorView, entry.View) = (entry.View, kelvinColorView);
            (kelvinColorLayout, entry.Layout) = (entry.Layout, kelvinColorLayout);
            (retainedColor, entry.Transfer) = (entry.Transfer, retainedColor);
            (colorWatch, entry.Watch) = (entry.Watch, colorWatch);
            (retainedColorValid, entry.Valid) = (entry.Valid, retainedColorValid);
            (retainedColorScanoutOnly, entry.ScanoutOnly) = (entry.ScanoutOnly, retainedColorScanoutOnly);
            (retainedColorRevision, entry.Revision) = (entry.Revision, retainedColorRevision);
        }
        private void SelectEnhancedColor(in NV2A.SurfaceTransfer transfer, uint colorMask, bool clear, bool defer565 = false)
        {
            if (!Enhanced || colorMask == 0) return;
            bool same = retainedColorValid && transfer.Width == retainedColor.Width && transfer.Height == retainedColor.Height &&
                (colorMask == 0 || (transfer.Value == retainedColor.Value && SameSurface(in transfer.Destination, in retainedColor.Destination)));
            if (same) return;
            int match = -1;
            if (colorMask != 0)
                for (int i = 0; i < enhancedColors.Length; i++)
                {
                    ref EnhancedColor entry = ref enhancedColors[i];
                    if (entry.Valid && (clear || !entry.ScanoutOnly || defer565) && entry.Transfer.Width == transfer.Width && entry.Transfer.Height == transfer.Height &&
                        entry.Transfer.Value == transfer.Value && SameSurface(in entry.Transfer.Destination, in transfer.Destination))
                    { match = i; break; }
                }
            if (!retainedColorValid && match < 0) return;
            EndKelvinRendering();
            FlushKelvinColor(keep: true);
            SwapEnhancedColor(match >= 0 ? match : FreeEnhancedColor());
        }
        private void InvalidateEnhancedColorWrites(in SurfaceInterval bounds, int except = -2)
        {
            if (!Enhanced) return;
            for (int i = 0; i < enhancedColors.Length; i++)
                if (i != except && enhancedColors[i].Valid && Overlaps(in enhancedColors[i].Watch, bounds.Start, bounds.End - bounds.Start))
                    DropEnhancedColor(i);
        }
        // A scanout can be a subrectangle of a pitched render target. Match
        // the actual first byte and row stride, not the last draw's dimensions.
        private static bool ColorRectangle(in NV2A.SurfaceTransfer target, in NV2A.Surface source, uint w, uint h, out uint x, out uint y)
        {
            x = y = 0;
            NV2A.Surface t = target.Destination;
            if (target.Value is not (3 or 4 or 5 or 8) || t.Bytes != source.Bytes || t.Bytes is not (2 or 4) || t.Pitch != source.Pitch) return false;
            if (t.Pitch == 0)
                return t.Address == source.Address && t.LogWidth == source.LogWidth && t.LogHeight == source.LogHeight &&
                    t.X == source.X && t.Y == source.Y && target.Width == w && target.Height == h;
            ulong first = (ulong)t.Address + (ulong)t.Y * t.Pitch + (ulong)t.X * t.Bytes;
            ulong start = (ulong)source.Address + (ulong)source.Y * source.Pitch + (ulong)source.X * source.Bytes;
            if (start < first || (start - first) % t.Bytes != 0) return false;
            ulong offset = start - first;
            x = (uint)((offset % t.Pitch) / t.Bytes); y = (uint)(offset / t.Pitch);
            // Prevent a start left of the target on the following row being
            // misinterpreted as a valid subrectangle.
            return (ulong)x + w <= target.Width && (ulong)y + h <= target.Height;
        }
        private int FindEnhancedColor(in NV2A.Surface source, uint w, uint h, out uint x, out uint y)
        {
            int result = -2; ulong revision = 0; x = y = 0;
            if (retainedColorValid && ColorRectangle(in retainedColor, in source, w, h, out x, out y))
            { result = -1; revision = retainedColorRevision; }
            for (int i = 0; i < enhancedColors.Length; i++)
                if (enhancedColors[i].Valid && enhancedColors[i].Revision > revision &&
                    ColorRectangle(in enhancedColors[i].Transfer, in source, w, h, out uint sx, out uint sy))
                { result = i; revision = enhancedColors[i].Revision; x = sx; y = sy; }
            return result;
        }
        // A texture that starts at a target but extends past its right or bottom
        // edge (a 512x512 swizzled texture rendered through a 512x384 clip). The
        // target serves the texels it covers; the rest exist only in guest memory.
        private static bool CoversTextureStart(in NV2A.SurfaceTransfer target, in NV2A.Surface source, uint w, uint h)
        {
            NV2A.Surface t = target.Destination;
            if (target.Value is not (3 or 4 or 5 or 8) || t.Bytes != source.Bytes || t.Bytes is not (2 or 4) || t.Pitch != source.Pitch ||
                t.Address != source.Address || t.X != 0 || t.Y != 0 || target.Width > w || target.Height > h) return false;
            return t.Pitch != 0 || (t.LogWidth == source.LogWidth && t.LogHeight == source.LogHeight);
        }
        private int FindPartialColor(in NV2A.Surface source, uint w, uint h)
        {
            int result = -2; ulong revision = 0;
            if (retainedColorValid && CoversTextureStart(in retainedColor, in source, w, h))
            { result = -1; revision = retainedColorRevision; }
            for (int i = 0; i < enhancedColors.Length; i++)
                if (enhancedColors[i].Valid && enhancedColors[i].Revision > revision &&
                    CoversTextureStart(in enhancedColors[i].Transfer, in source, w, h))
                { result = i; revision = enhancedColors[i].Revision; }
            return result;
        }

        private void RememberScanout()
        {
            if (frame.Width == 0) return;
            int match = recentScanouts.Length - 1;
            for (int i = 0; i < recentScanouts.Length; i++)
                if (recentScanouts[i].Width != 0 && recentScanouts[i].Address == frame.Address && recentScanouts[i].Pitch == frame.Pitch &&
                    recentScanouts[i].Width == frame.Width && recentScanouts[i].Height == frame.Height && recentScanouts[i].BytesPerPixel == frame.BytesPerPixel)
                { match = i; break; }
            for (int i = match; i > 0; i--) recentScanouts[i] = recentScanouts[i - 1];
            recentScanouts[0] = frame;
        }
        private VkImage EnhancedTransferSource(int index)
        {
            if (index < 0)
            {
                KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.TransferSrcOptimal);
                return kelvinColorImage;
            }
            ref EnhancedColor entry = ref enhancedColors[index];
            KelvinImageBarrier(entry.Image, VkImageAspectFlags.Color, ref entry.Layout, VkImageLayout.TransferSrcOptimal);
            return entry.Image;
        }
        // A native clear/copy does not invalidate untouched enhanced pixels.
        // Only accept exact packed layouts and unambiguous, contained rectangles.
        // The original native operation still runs, so guest memory ordering and
        // pending DMA write ranges are unchanged. No enlarged writeback is needed.
        private int EnhancedWriteTarget(in NV2A.SurfaceTransfer transfer, in SurfaceInterval destination,
            out int source, out uint dx, out uint dy, out uint sx, out uint sy)
        {
            source = -2; dx = dy = sx = sy = 0;
            if (transfer.Operation is not (0 or 1) || transfer.Width == 0 || transfer.Height == 0 ||
                (transfer.Operation == 0 && (transfer.Alpha & 0x100u) == 0)) return -2;
            int target = FindEnhancedColor(in transfer.Destination, transfer.Width, transfer.Height, out dx, out dy);
            if (target == -2) return -2;
            NV2A.SurfaceTransfer targetInfo = target < 0 ? retainedColor : enhancedColors[target].Transfer;
            if (targetInfo.Value is not (4 or 5 or 8) || transfer.Destination.Bytes != 4) return -2;
            if (transfer.Operation == 0)
            {
                // A depth clear can alias the same packed bytes. Do not treat a
                // depth/stencil write as a color clear if the depth owner is live.
                if (retainedDepthValid && Overlaps(in depthWatch, destination.Start, destination.End - destination.Start)) return -2;
                return transfer.Alpha == (0x100u | targetInfo.Value) && transfer.Mask == uint.MaxValue ? target : -2;
            }
            if (transfer.Source.Bytes != 4 || transfer.Mask != 0) return -2;
            SurfaceInterval src = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
            if (Overlaps(in src, destination.Start, destination.End - destination.Start)) return -2;
            source = FindEnhancedColor(in transfer.Source, transfer.Width, transfer.Height, out sx, out sy);
            if (source == -2 || source == target) return -2;
            NV2A.SurfaceTransfer sourceInfo = source < 0 ? retainedColor : enhancedColors[source].Transfer;
            bool sourceScanoutOnly = source < 0 ? retainedColorScanoutOnly : enhancedColors[source].ScanoutOnly;
            // Packed alpha must be identical too; do not turn a display-only
            // copy into a valid render attachment.
            if (sourceScanoutOnly || sourceInfo.Value != targetInfo.Value) return -2;
            return target;
        }

        private void UpdateEnhancedWrite(in NV2A.SurfaceTransfer transfer, int target, int source,
            uint dx, uint dy, uint sx, uint sy)
        {
            NV2A.SurfaceTransfer targetInfo = target < 0 ? retainedColor : enhancedColors[target].Transfer;
            VkImage image = target < 0 ? kelvinColorImage : enhancedColors[target].Image;
            VkImageView view = target < 0 ? kelvinColorView : enhancedColors[target].View;
            ref VkImageLayout layout = ref (target < 0 ? ref kelvinColorLayout : ref enhancedColors[target].Layout);
            uint left = ScaledBoundary(dx, targetInfo.Width), right = ScaledBoundary(dx + transfer.Width, targetInfo.Width);
            uint top = ScaledBoundary(dy, targetInfo.Height), bottom = ScaledBoundary(dy + transfer.Height, targetInfo.Height);
            if (transfer.Operation == 0)
            {
                // Use the real GPU attachment, retaining the pixels outside the
                // guest clear. No shader, pipeline variant or CPU pixel work.
                KelvinImageBarrier(image, VkImageAspectFlags.Color, ref layout, VkImageLayout.ColorAttachmentOptimal);
                var color = new VkRenderingAttachmentInfo
                {
                    imageView = view, imageLayout = layout,
                    loadOp = VkAttachmentLoadOp.Clear, storeOp = VkAttachmentStoreOp.Store,
                    clearValue = new VkClearValue(((transfer.Value >> 16) & 255) / 255f,
                        ((transfer.Value >> 8) & 255) / 255f, (transfer.Value & 255) / 255f,
                        targetInfo.Value is 4 or 5 ? 1f : (transfer.Value >> 24) / 255f)
                };
                // Dynamic rendering's load clear is confined to renderArea.
                // This scope requires neither a graphics pipeline nor a draw.
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D((int)left, (int)top, right - left, bottom - top),
                    layerCount = 1, colorAttachmentCount = 1, pColorAttachments = &color
                };
                api.vkCmdBeginRendering(surfaceCommand, &rendering);
                api.vkCmdEndRendering(surfaceCommand);
            }
            else
            {
                NV2A.SurfaceTransfer sourceInfo = source < 0 ? retainedColor : enhancedColors[source].Transfer;
                VkImage from = EnhancedTransferSource(source);
                KelvinImageBarrier(image, VkImageAspectFlags.Color, ref layout, VkImageLayout.TransferDstOptimal);
                var region = new BlitRegion
                {
                    Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    SourceStart = new VkOffset3D((int)ScaledBoundary(sx, sourceInfo.Width), (int)ScaledBoundary(sy, sourceInfo.Height), 0),
                    SourceEnd = new VkOffset3D((int)ScaledBoundary(sx + transfer.Width, sourceInfo.Width), (int)ScaledBoundary(sy + transfer.Height, sourceInfo.Height), 1),
                    DestinationStart = new VkOffset3D((int)left, (int)top, 0),
                    DestinationEnd = new VkOffset3D((int)right, (int)bottom, 1)
                };
                api.vkCmdBlitImage(surfaceCommand, from, VkImageLayout.TransferSrcOptimal, image, VkImageLayout.TransferDstOptimal,
                    1, (VkImageBlit*)&region, VkFilter.Nearest);
                if (source >= 0)
                    KelvinImageBarrier(enhancedColors[source].Image, VkImageAspectFlags.Color, ref enhancedColors[source].Layout, VkImageLayout.ShaderReadOnlyOptimal);
            }
            if (target >= 0)
                KelvinImageBarrier(image, VkImageAspectFlags.Color, ref layout, VkImageLayout.ShaderReadOnlyOptimal);
            // The packed guest operation is issued immediately after this.
            // Do not add a whole-target dirty range or replace its identity.
            MarkResidentColor(target);
        }

        private uint ScaledBoundary(uint at, uint full) => NativeRowAt(at, Scaled(full), full);
        private void PreserveEnhancedBlit(in NV2A.SurfaceTransfer transfer)
        {
            if (!Enhanced || transfer.Operation != 1 || transfer.Destination.Bytes is not (2 or 4) || transfer.Destination.Pitch == 0 ||
                (transfer.Mask & 0x00FFFFFFu) != 0 || transfer.Width > kelvinWidth || transfer.Height > kelvinHeight) return;
            SurfaceInterval src = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
            SurfaceInterval dst = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
            if (Overlaps(in src, dst.Start, dst.End - dst.Start)) return;
            int from = FindEnhancedColor(in transfer.Source, transfer.Width, transfer.Height, out uint x, out uint y);
            if (from == -2) return;
            NV2A.SurfaceTransfer fromTarget = from < 0 ? retainedColor : enhancedColors[from].Transfer;
            // Preserve RGB565 scanout copies only; native packed blending still needs quantization.
            if (transfer.Destination.Bytes == 2 && (transfer.Source.Bytes != 2 || fromTarget.Value != 3 || transfer.Mask != 0)) return;
            int to = FreeEnhancedColor(from);
            ref EnhancedColor entry = ref enhancedColors[to];
            VkImage source = EnhancedTransferSource(from);
            KelvinImageBarrier(entry.Image, VkImageAspectFlags.Color, ref entry.Layout, VkImageLayout.TransferDstOptimal);
            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D((int)ScaledBoundary(x, fromTarget.Width), (int)ScaledBoundary(y, fromTarget.Height), 0),
                SourceEnd = new VkOffset3D((int)ScaledBoundary(x + transfer.Width, fromTarget.Width), (int)ScaledBoundary(y + transfer.Height, fromTarget.Height), 1),
                DestinationStart = new VkOffset3D(0, 0, 0),
                DestinationEnd = new VkOffset3D((int)Scaled(transfer.Width), (int)Scaled(transfer.Height), 1)
            };
            api.vkCmdBlitImage(surfaceCommand, source, VkImageLayout.TransferSrcOptimal, entry.Image, VkImageLayout.TransferDstOptimal,
                1, (VkImageBlit*)&region, VkFilter.Nearest);
            KelvinImageBarrier(entry.Image, VkImageAspectFlags.Color, ref entry.Layout, VkImageLayout.ShaderReadOnlyOptimal);
            if (from >= 0)
                KelvinImageBarrier(enhancedColors[from].Image, VkImageAspectFlags.Color, ref enhancedColors[from].Layout, VkImageLayout.ShaderReadOnlyOptimal);
            // Exact copies must remain eligible for later rasterization (e.g.
            // a HUD over a copied scene). Otherwise the next draw imports the
            // native mirror and destroys every enhanced pixel in the scene.
            bool sourceOnly = from < 0 ? retainedColorScanoutOnly : enhancedColors[from].ScanoutOnly;
            uint format = fromTarget.Value;
            bool exact = !sourceOnly && format is 4 or 5 or 8 && transfer.Mask == 0;
            if (!sourceOnly && format is 4 or 5 && transfer.Mask == 0xFF000000u &&
                transfer.Value is 0 or 0xFF000000u)
            {
                // XRGB attachment alpha is always one; the packed native copy
                // can force either constant without changing the GPU image.
                format = transfer.Value == 0 ? 4u : 5u;
                exact = true;
            }
            entry.Transfer = transfer; entry.Transfer.Value = transfer.Destination.Bytes == 2 ? 3u : exact ? format : 8u;
            entry.ScanoutOnly = !exact; entry.Valid = true; entry.Watch = dst;
            MarkResidentColor(to);
            JITx86_x86ia32.WatchSurfacePages(dst.Start, dst.End);
        }
        private int UpdateRenderScale(int displayHeight = 0)
        {
            string setting = requestedRenderSize;
            int lines = PX86.Menus.ConsoleSettings.Xbox.RenderLinesOf(setting);
            if (displayHeight > 0) activeDisplayHeight = displayHeight;
            float factor = PX86.Menus.ConsoleSettings.Xbox.RenderScaleOf(setting);
            int numerator = lines != 0 ? lines : (int)Math.Round(factor * 65536.0);
            int denominator = lines != 0 ? activeDisplayHeight : 65536;
            if (numerator == scaleNumerator && denominator == scaleDenominator) { activeRenderSize = setting; return 0; }
            if ((long)numerator * scaleDenominator == (long)scaleNumerator * denominator)
            { activeRenderSize = setting; return 0; }
            // Both raster and presentation submissions can reference the images.
            if (submittedFrames != 0 && WaitSurfaceGPU(submittedFrames) < 0) return -2;
            ReleaseKelvinAttachments();
            scaleNumerator = numerator; scaleDenominator = denominator; activeRenderSize = setting;
            return 0;
        }
        private int ValidateScaleFormat(VkFormat format)
        {
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, format, out VkFormatProperties properties);
            const VkFormatFeatureFlags required = VkFormatFeatureFlags.BlitSrc | VkFormatFeatureFlags.BlitDst;
            if ((properties.optimalTilingFeatures & required) == required) return 0;
            ErrorContext = $"Xbox internal render size {activeRenderSize}: {format} does not support scaled image transfers.";
            return -2;
        }
        private void ReleaseNativeAttachments()
        {
            if (nativeColorView != VkImageView.Null) api.vkDestroyImageView(nativeColorView);
            if (nativeColorImage != VkImage.Null) api.vkDestroyImage(nativeColorImage);
            if (nativeColorMemory != VkDeviceMemory.Null) api.vkFreeMemory(nativeColorMemory);
            nativeColorView = VkImageView.Null; nativeColorImage = VkImage.Null; nativeColorMemory = VkDeviceMemory.Null;
            nativeColorLayout = VkImageLayout.Undefined;
        }
        // Native packed UMA still uses the exact guest dimensions and pitch.
        // The native-size image is only the GPU-local transfer bridge.
        private void ScaledAttachmentBlit(VkImage from, VkImage to, uint w, uint h, VkImageAspectFlags aspect, bool upload)
        {
            int sw = (int)Scaled(w), sh = (int)Scaled(h);
            var regions = stackalloc BlitRegion[2];
            uint count = 0;
            for (uint bitValue = 1; bitValue <= 4; bitValue <<= 1)
            {
                VkImageAspectFlags bit = (VkImageAspectFlags)bitValue;
                if ((aspect & bit) == 0) continue;
                regions[count++] = new BlitRegion
                {
                    Source = new VkImageSubresourceLayers(bit, 0, 0, 1),
                    Destination = new VkImageSubresourceLayers(bit, 0, 0, 1),
                    SourceStart = new VkOffset3D(0, 0, 0), DestinationStart = new VkOffset3D(0, 0, 0),
                    SourceEnd = new VkOffset3D(upload ? (int)w : sw, upload ? (int)h : sh, 1),
                    DestinationEnd = new VkOffset3D(upload ? sw : (int)w, upload ? sh : (int)h, 1)
                };
            }
            api.vkCmdBlitImage(surfaceCommand, from, VkImageLayout.TransferSrcOptimal, to,
                VkImageLayout.TransferDstOptimal, count, (VkImageBlit*)regions, VkFilter.Nearest);
        }
        private void CopyAttachmentScratch(in NV2A.SurfaceTransfer transfer, VkImage image, VkImageAspectFlags aspect,
            bool upload, uint count, VkBufferImageCopy* regions)
        {
            // Only color uses the native-image blit bridge. Enhanced depth and
            // stencil use ScaledDepthTransfer, without optional blit features.
            VkImage native = image;
            if (Enhanced)
            {
                native = nativeColorImage;
                KelvinImageBarrier(native, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferDstOptimal);
                if (!upload)
                {
                    ScaledAttachmentBlit(image, native, transfer.Width, transfer.Height, aspect, false);
                    KelvinImageBarrier(native, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferSrcOptimal);
                }
            }
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
            if (upload) api.vkCmdCopyBufferToImage(surfaceCommand, surfaceScratch, native, VkImageLayout.TransferDstOptimal, count, regions);
            else api.vkCmdCopyImageToBuffer(surfaceCommand, native, VkImageLayout.TransferSrcOptimal, surfaceScratch, count, regions);
            if (Enhanced && upload)
            {
                KelvinImageBarrier(native, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferSrcOptimal);
                ScaledAttachmentBlit(native, image, transfer.Width, transfer.Height, aspect, true);
            }
            SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
        }

        private static uint ResolveGcd(uint a, uint b)
        {
            while (b != 0) { uint r = a % b; a = b; b = r; }
            return a;
        }

        // Expand only to boundaries where the full-target affine mapping has
        // integer endpoints. Both axes preserve the exact nearest-sample phase,
        // including ties and rounded physical extents at fractional scales.
        private void BlitColorResolveRectangle(VkImage destination, uint w, uint h, in ResolveRect rect)
        {
            uint sw = Scaled(w), sh = Scaled(h);
            uint gx = ResolveGcd(w, sw), gy = ResolveGcd(h, sh);
            uint dx = w / gx, dy = h / gy, sx = sw / gx, sy = sh / gy;
            uint x0 = rect.X / dx, x1 = (rect.Right + dx - 1) / dx;
            uint y0 = rect.Y / dy, y1 = (rect.Bottom + dy - 1) / dy;
            var blit = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D((int)(x0 * sx), (int)(y0 * sy), 0),
                SourceEnd = new VkOffset3D((int)(x1 * sx), (int)(y1 * sy), 1),
                DestinationStart = new VkOffset3D((int)(x0 * dx), (int)(y0 * dy), 0),
                DestinationEnd = new VkOffset3D((int)(x1 * dx), (int)(y1 * dy), 1)
            };
            api.vkCmdBlitImage(surfaceCommand, kelvinColorImage, VkImageLayout.TransferSrcOptimal,
                destination, VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&blit, VkFilter.Nearest);
        }

        private void CopyColorResolveScratch(in NV2A.SurfaceTransfer transfer, in ResolveRect rect)
        {
            VkImage image = kelvinColorImage;
            if (Enhanced)
            {
                image = nativeColorImage;
                KelvinImageBarrier(image, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferDstOptimal);
                BlitColorResolveRectangle(image, transfer.Width, transfer.Height, in rect);
                KelvinImageBarrier(image, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferSrcOptimal);
            }
            // Scratch is tightly packed at the dirty rectangle width, just as
            // Surface.comp indexes it. Destination.X/Y locate the guest pixels.
            var region = new VkBufferImageCopy
            {
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageOffset = new VkOffset3D((int)rect.X, (int)rect.Y, 0),
                imageExtent = new VkExtent3D(rect.Width, rect.Height, 1)
            };
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
            api.vkCmdCopyImageToBuffer(surfaceCommand, image, VkImageLayout.TransferSrcOptimal, surfaceScratch, 1, &region);
            SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead);
        }

        // Inverse of nearest-centre mapping: the first native row whose
        // corresponding scaled sample is at or beyond scaledRow.
        private static uint NativeRowAt(uint scaledRow, uint nativeHeight, uint scaledHeight)
        {
            long n = (long)scaledRow * nativeHeight - scaledHeight / 2;
            return n <= 0 ? 0 : Math.Min(nativeHeight, (uint)((n + scaledHeight - 1) / scaledHeight));
        }

        private void ScaledDepthTransfer(in NV2A.SurfaceTransfer transfer, VkImage image, bool upload,
            bool depth, uint stencilMask)
        {
            // Copy depth/stencil aspects at identical extents, using the existing
            // device-local scratch. Compute expands/packs or reduces/unpacks the
            // samples. No depth image blit, sampled depth image, or CPU pixel work.
            bool stencil = transfer.Alpha == 2 && stencilMask != 0;
            uint sw = Scaled(transfer.Width), sh = Scaled(transfer.Height);
            uint depthBytes = depth ? (transfer.Alpha == 1 ? 2u : 4u) : 0u;
            uint bytes = depthBytes + (stencil ? 1u : 0u);
            if (bytes == 0 || sw == 0 || sh == 0) return;
            uint maxRows = (uint)((RAM.SIZE_RAM - 8ul) / ((ulong)sw * bytes));
            var regions = stackalloc VkBufferImageCopy[2];
            for (uint y = 0; y < sh;)
            {
                uint rows = Math.Min(sh - y, maxRows);
                uint first = upload ? 0 : NativeRowAt(y, transfer.Height, sh);
                uint end = upload ? 0 : NativeRowAt(y + rows, transfer.Height, sh);
                if (!upload && first == end) { y += rows; continue; }
                var extent = new VkExtent3D(sw, rows, 1);
                var offset = new VkOffset3D(0, (int)y, 0);
                uint count = 0;
                if (depth)
                    regions[count++] = new VkBufferImageCopy
                    {
                        imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
                        imageOffset = offset, imageExtent = extent
                    };
                if (stencil)
                    regions[count++] = new VkBufferImageCopy
                    {
                        bufferOffset = ((ulong)sw * rows * depthBytes + 3ul) & ~3ul,
                        imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Stencil, 0, 0, 1),
                        imageOffset = offset, imageExtent = extent
                    };
                NV2A.SurfaceTransfer parameters = transfer;
                parameters.Width = upload ? sw : transfer.Width;
                parameters.Height = upload ? rows : end - first;
                parameters.Value = transfer.Width;
                parameters.Mask = stencilMask;
                parameters.Destination = new NV2A.Surface
                {
                    Address = transfer.Height, Pitch = sh, Bytes = sw,
                    LogWidth = rows, LogHeight = y,
                    X = (depth ? 1u : 0u) | (stencil ? 2u : 0u) |
                        (transfer.Alpha == 2 && kelvinZ24Format == VkFormat.D32SfloatS8Uint ? 4u : 0u),
                    Y = first
                };
                if (upload) KelvinConvert(parameters, 22);
                SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
                if (upload) api.vkCmdCopyBufferToImage(surfaceCommand, surfaceScratch, image, VkImageLayout.TransferDstOptimal, count, regions);
                else api.vkCmdCopyImageToBuffer(surfaceCommand, image, VkImageLayout.TransferSrcOptimal, surfaceScratch, count, regions);
                SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
                if (!upload) KelvinConvert(parameters, 23);
                y += rows;
            }
        }
        private void RestoreEnhancedScanout(VkCommandBuffer command, VkImage image)
        {
            if (!Enhanced) return;
            for (int i = 0; i < enhancedColors.Length; i++)
            {
                ref EnhancedColor entry = ref enhancedColors[i];
                if (entry.Image != image) continue;
                Transition(command, image, entry.Layout, VkImageLayout.ShaderReadOnlyOptimal,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead);
                entry.Layout = VkImageLayout.ShaderReadOnlyOptimal;
                break;
            }
        }
        private bool RetainedScanout(VkCommandBuffer command, out VkImage image, out VkOffset3D start, out VkOffset3D end)
        {
            image = VkImage.Null; start = end = default;
            CheckAttachmentWatches();
            RememberScanout();
            if (!kelvinColorBlitSupported) return false;
            var scanout = new NV2A.Surface { Address = frame.Address, Pitch = (uint)frame.Pitch, Bytes = (uint)frame.BytesPerPixel };
            int index = FindEnhancedColor(in scanout, (uint)frame.Width, (uint)frame.Height, out uint x, out uint y);
            if (index == -2) return false;
            if (index < 0)
            {
                image = kelvinColorImage;
                Transition(command, image, kelvinColorLayout, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
                kelvinColorLayout = VkImageLayout.TransferSrcOptimal;
            }
            else
            {
                ref EnhancedColor entry = ref enhancedColors[index];
                image = entry.Image;
                Transition(command, image, entry.Layout, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
                entry.Layout = VkImageLayout.TransferSrcOptimal;
            }
            NV2A.SurfaceTransfer target = index < 0 ? retainedColor : enhancedColors[index].Transfer;
            start = new VkOffset3D((int)ScaledBoundary(x,target.Width), (int)ScaledBoundary(y,target.Height), 0);
            end = new VkOffset3D((int)ScaledBoundary(x+(uint)frame.Width,target.Width), (int)ScaledBoundary(y+(uint)frame.Height,target.Height), 1);
            RecordScanoutExtent((uint)(end.x-start.x), (uint)(end.y-start.y), true);
            recordedColorRevision = index < 0 ? retainedColorRevision : enhancedColors[index].Revision;
            return true;
        }
    }
}
