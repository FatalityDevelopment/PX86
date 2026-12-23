using PX86.XBOXEmulator.CPU;
using PX86.XBOXEmulator.HWController;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private const int DepthCacheCount = 2;
        private struct EnhancedDepth
        {
            internal VkImage Image;
            internal VkDeviceMemory Memory;
            internal VkImageView View, Sampled, Stencil;
            internal VkImageLayout Layout;
            internal VkDescriptorSet Set;
            internal NV2A.SurfaceTransfer Transfer;
            internal SurfaceInterval Watch;
            internal bool Valid, Imported;
        }
        private readonly EnhancedDepth[,] enhancedDepth = new EnhancedDepth[3, DepthCacheCount];
        private readonly int[] enhancedDepthNext = new int[3];

        private void DropEnhancedDepth(uint format, int index)
        {
            ref EnhancedDepth entry = ref enhancedDepth[format, index];
            SurfaceInterval watch = entry.Watch;
            entry.Valid = false; entry.Watch = default;
            DropWatch(in watch);
        }
        private void CheckEnhancedDepthWatches()
        {
            for (uint format = 1; format <= 2; format++)
                for (int i = 0; i < DepthCacheCount; i++)
                {
                    ref EnhancedDepth entry = ref enhancedDepth[format, i];
                    if (entry.Valid && JITx86_x86ia32.SurfacePagesChanged(entry.Watch.Start, entry.Watch.End))
                        DropEnhancedDepth(format, i);
                }
        }
        private void InvalidateEnhancedDepthWrites(in SurfaceInterval bounds)
        {
            if (!Enhanced) return;
            for (uint format = 1; format <= 2; format++)
                for (int i = 0; i < DepthCacheCount; i++)
                {
                    ref EnhancedDepth entry = ref enhancedDepth[format, i];
                    if (entry.Valid && Overlaps(in entry.Watch, bounds.Start, bounds.End - bounds.Start))
                        DropEnhancedDepth(format, i);
                }
        }
        private int AllocateEnhancedDepth(uint format, int index)
        {
            ref EnhancedDepth entry = ref enhancedDepth[format, index];
            if (entry.Image != VkImage.Null) return 0;
            if (CreateKelvinAttachment(Scaled(kelvinWidth), Scaled(kelvinHeight), DepthFormat(format), DepthAspect(format),
                out entry.Image, out entry.Memory, out entry.View, sampled: depthSampleSupported[format]) < 0) return -2;
            if (depthSampleSupported[format] && BindDepthResolveImage(format, entry.Image, entry.Set, out entry.Sampled, out entry.Stencil) < 0) return -2;
            return 0;
        }
        private int FreeEnhancedDepth(uint format)
        {
            for (int i = 0; i < DepthCacheCount; i++) if (!enhancedDepth[format, i].Valid) return i;
            int index = enhancedDepthNext[format];
            enhancedDepthNext[format] = (index + 1) % DepthCacheCount;
            DropEnhancedDepth(format, index);
            return index;
        }
        private void SwapEnhancedDepth(uint format, int index)
        {
            ref EnhancedDepth entry = ref enhancedDepth[format, index];
            // Same Vulkan queue. Move logical ownership and the immutable
            // descriptor with the physical image, never copy its pixels.
            (kelvinDepthImages[format], entry.Image) = (entry.Image, kelvinDepthImages[format]);
            (kelvinDepthMemories[format], entry.Memory) = (entry.Memory, kelvinDepthMemories[format]);
            (kelvinDepthViews[format], entry.View) = (entry.View, kelvinDepthViews[format]);
            (kelvinDepthLayouts[format], entry.Layout) = (entry.Layout, kelvinDepthLayouts[format]);
            (sampledDepthViews[format], entry.Sampled) = (entry.Sampled, sampledDepthViews[format]);
            if (format == 2) (sampledStencilView, entry.Stencil) = (entry.Stencil, sampledStencilView);
            (depthResolveSets[format], entry.Set) = (entry.Set, depthResolveSets[format]);
            (retainedDepth, entry.Transfer) = (entry.Transfer, retainedDepth);
            (depthWatch, entry.Watch) = (entry.Watch, depthWatch);
            (retainedDepthValid, entry.Valid) = (entry.Valid, retainedDepthValid);
            (retainedDepthImported, entry.Imported) = (entry.Imported, retainedDepthImported);
        }
        private static bool SameDepthTarget(in NV2A.SurfaceTransfer a, in NV2A.SurfaceTransfer b) =>
            a.Alpha == b.Alpha && a.Width == b.Width && a.Height == b.Height && SameSurface(in a.Source, in b.Source);

        private int SelectEnhancedDepth(in NV2A.SurfaceTransfer transfer)
        {
            if (!Enhanced || transfer.Alpha == 0 || (retainedDepthValid && SameDepthTarget(in retainedDepth, in transfer))) return 0;
            uint format = transfer.Alpha;
            int match = -1;
            for (int i = 0; i < DepthCacheCount; i++)
                if (enhancedDepth[format, i].Valid && SameDepthTarget(in enhancedDepth[format, i].Transfer, in transfer)) { match = i; break; }
            if (!retainedDepthValid && match < 0) return 0;
            EndKelvinRendering();
            FlushKelvinDepth(keep: true);
            if (retainedDepthValid && retainedDepth.Alpha != format)
            {
                uint oldFormat = retainedDepth.Alpha;
                int index = FreeEnhancedDepth(oldFormat);
                if (AllocateEnhancedDepth(oldFormat, index) < 0) return -2;
                SwapEnhancedDepth(oldFormat, index);
            }
            if (match >= 0) SwapEnhancedDepth(format, match);
            else if (retainedDepthValid)
            {
                int index = FreeEnhancedDepth(format);
                if (AllocateEnhancedDepth(format, index) < 0) return -2;
                SwapEnhancedDepth(format, index);
            }
            return 0;
        }
        private int SelectEnhancedDepthClear(in NV2A.SurfaceTransfer clear)
        {
            if (!Enhanced || clear.Operation != 0 || clear.Alpha is not (1 or 2)) return 0;
            uint format = clear.Alpha;
            // Only whole depth/stencil component masks can use the attachment
            // clear. All other operations use the original guest-memory path.
            uint mask = clear.Mask;
            if (format == 1 ? mask != 0xffffu : mask != 0xffffff00u && mask != 255u && mask != uint.MaxValue) return 0;
            for (int i = 0; i < DepthCacheCount; i++)
            {
                ref EnhancedDepth entry = ref enhancedDepth[format, i];
                if (!entry.Valid) continue;
                NV2A.Surface t = entry.Transfer.Source, r = clear.Destination;
                if (r.Address != t.Address || r.Pitch != t.Pitch || r.Bytes != t.Bytes || r.LogWidth != t.LogWidth || r.LogHeight != t.LogHeight || r.X < t.X || r.Y < t.Y ||
                    (ulong)(r.X-t.X)+clear.Width > entry.Transfer.Width || (ulong)(r.Y-t.Y)+clear.Height > entry.Transfer.Height) continue;
                NV2A.SurfaceTransfer target = entry.Transfer;
                return SelectEnhancedDepth(in target);
            }
            return 0;
        }
        private void ReleaseEnhancedDepth()
        {
            for (uint format = 1; format <= 2; format++)
                for (int i = 0; i < DepthCacheCount; i++)
                {
                    ref EnhancedDepth entry = ref enhancedDepth[format, i];
                    if (entry.Sampled != VkImageView.Null) api.vkDestroyImageView(entry.Sampled);
                    if (entry.Stencil != VkImageView.Null) api.vkDestroyImageView(entry.Stencil);
                    if (entry.View != VkImageView.Null) api.vkDestroyImageView(entry.View);
                    if (entry.Image != VkImage.Null) api.vkDestroyImage(entry.Image);
                    if (entry.Memory != VkDeviceMemory.Null) api.vkFreeMemory(entry.Memory);
                    VkDescriptorSet set = entry.Set; entry = default; entry.Set = set;
                }
            Array.Clear(enhancedDepthNext);
        }
    }
}
