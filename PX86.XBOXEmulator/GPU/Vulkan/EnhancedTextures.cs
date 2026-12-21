using System.Runtime.InteropServices;
using PX86.XBOXEmulator.HWController;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private VkPipelineLayout kelvinPipelineLayout;
        private VkDescriptorSetLayout enhancedSetLayout;
        private VkDescriptorPool enhancedPool;
        private VkSampler attachmentSampler;
        private VkImage dummyColor;
        private VkDeviceMemory dummyColorMemory;
        private VkImageView dummyColorView;
        private VkImageLayout dummyColorLayout;
        private readonly VkImageView[] enhancedPhysicalViews = new VkImageView[ColorImages];
        // One set for each possible active physical target, per retired command slot.
        // The active target is never bound as a sampled image, even when unused.
        private readonly VkDescriptorSet[,] enhancedSets = new VkDescriptorSet[NV2A.SurfaceSlots, ColorImages + 1];
        private readonly VkImageView[,] enhancedSetViews = new VkImageView[NV2A.SurfaceSlots, ColorImages];
        private int boundEnhancedSet = -1;

        [StructLayout(LayoutKind.Sequential)]
        private struct KelvinRasterPush
        {
            internal NV2A.SurfaceTransfer Transfer;
            internal fixed uint Index[4];
            internal fixed uint Origin[4];
            internal fixed uint Extent[4];
        }

        private int CreateEnhancedTextureResources()
        {
            var sampler = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Nearest, minFilter = VkFilter.Nearest,
                mipmapMode = VkSamplerMipmapMode.Nearest,
                addressModeU = VkSamplerAddressMode.ClampToEdge,
                addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge
            };
            VkResult status = api.vkCreateSampler(in sampler, out attachmentSampler);
            if (status != VkResult.Success) { ErrorContext = $"Xbox attachment sampler: {status}."; return -2; }
            var binding = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = ColorImages, stageFlags = VkShaderStageFlags.Fragment };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
            status = api.vkCreateDescriptorSetLayout(in layout, out enhancedSetLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox attachment descriptor layout: {status}."; return -2; }
            if (CreateDecodedSetLayout() < 0) return -2;
            var layouts = stackalloc VkDescriptorSetLayout[3] { surfaceSetLayout, enhancedSetLayout, decodedSetLayout };
            var push = new VkPushConstantRange { size = (uint)sizeof(KelvinRasterPush), stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment };
            var pipeline = new VkPipelineLayoutCreateInfo { setLayoutCount = 3, pSetLayouts = layouts, pushConstantRangeCount = 1, pPushConstantRanges = &push };
            status = api.vkCreatePipelineLayout(in pipeline, out kelvinPipelineLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox graphics pipeline layout: {status}."; return -2; }
            var count = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = ColorImages * (ColorImages + 1) * NV2A.SurfaceSlots };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = (ColorImages + 1) * NV2A.SurfaceSlots, poolSizeCount = 1, pPoolSizes = &count };
            status = api.vkCreateDescriptorPool(in pool, out enhancedPool);
            if (status != VkResult.Success) { ErrorContext = $"Xbox attachment descriptor pool: {status}."; return -2; }
            VkDescriptorSetLayout setLayout = enhancedSetLayout;
            var alloc = new VkDescriptorSetAllocateInfo { descriptorPool = enhancedPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            for (int i = 0; i < NV2A.SurfaceSlots; i++)
                for (int j = 0; j <= ColorImages; j++)
                {
                    status = api.vkAllocateDescriptorSets(in alloc, out enhancedSets[i, j]);
                    if (status != VkResult.Success) { ErrorContext = $"Xbox attachment descriptor set: {status}."; return -2; }
                }
            return CreateKelvinAttachment(1, 1, VkFormat.R8G8B8A8Unorm, VkImageAspectFlags.Color,
                out dummyColor, out dummyColorMemory, out dummyColorView, sampled: true);
        }

        private void PrepareEnhancedTextureSets()
        {
            boundEnhancedSet = -1;
            if (dummyColorLayout == VkImageLayout.Undefined)
                KelvinImageBarrier(dummyColor, VkImageAspectFlags.Color, ref dummyColorLayout, VkImageLayout.ShaderReadOnlyOptimal);
            // Keep physical image order stable during the whole submission, even
            // when SelectEnhancedColor swaps the logical attachment owners.
            if (enhancedPhysicalViews[0] == VkImageView.Null)
            {
                enhancedPhysicalViews[0] = Enhanced && kelvinColorView != VkImageView.Null ? kelvinColorView : dummyColorView;
                for (int i = 0; i < enhancedColors.Length; i++)
                    enhancedPhysicalViews[i + 1] = Enhanced && enhancedColors[i].View != VkImageView.Null ? enhancedColors[i].View : dummyColorView;
            }
            if (Enhanced && kelvinColorImage != VkImage.Null)
            {
                for (int i = 0; i < enhancedColors.Length; i++)
                    if (enhancedColors[i].Layout == VkImageLayout.Undefined)
                        KelvinImageBarrier(enhancedColors[i].Image, VkImageAspectFlags.Color, ref enhancedColors[i].Layout, VkImageLayout.ShaderReadOnlyOptimal);
            }
            int slot = surfaceProducer;
            bool changed = false;
            for (int i = 0; i < ColorImages; i++) changed |= enhancedSetViews[slot, i] != enhancedPhysicalViews[i];
            if (!changed) return;
            var images = stackalloc VkDescriptorImageInfo[ColorImages];
            for (int active = 0; active <= ColorImages; active++)
            {
                for (int i = 0; i < ColorImages; i++) images[i] = new VkDescriptorImageInfo
                { sampler = attachmentSampler, imageView = i == active ? dummyColorView : enhancedPhysicalViews[i], imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
                var write = new VkWriteDescriptorSet { dstSet = enhancedSets[slot, active], dstBinding = 0,
                    descriptorCount = ColorImages, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = images };
                api.vkUpdateDescriptorSets(1, &write, 0, null);
            }
            for (int i = 0; i < ColorImages; i++) enhancedSetViews[slot, i] = enhancedPhysicalViews[i];
        }

        private int EnhancedPhysicalIndex(VkImageView view)
        {
            for (int i = 0; i < ColorImages; i++) if (enhancedPhysicalViews[i] == view) return i;
            return 0;
        }

        private void BindEnhancedTextures(bool useColor)
        {
            int active = Enhanced ? (useColor ? EnhancedPhysicalIndex(kelvinColorView) : ColorImages) : 0;
            if (active == boundEnhancedSet) return;
            VkDescriptorSet set = enhancedSets[surfaceProducer, active];
            api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Graphics, kelvinPipelineLayout, 1, 1, &set, 0, null);
            boundEnhancedSet = active;
        }

        private void CaptureEnhancedTextures(KelvinRasterPush* push, int start, bool useColor)
        {
            if (!AnyEnhancedColor) return;
            for (int stage = 0; stage < 4; stage++)
            {
                if (!EnhancedTexture(start, stage, useColor, out uint index, out uint origin, out uint extent)) continue;
                push->Index[stage] = index;
                push->Origin[stage] = origin;
                push->Extent[stage] = extent;
            }
        }
        private bool AnyEnhancedColor
        {
            get
            {
                if (!Enhanced) return false;
                if (retainedColorValid) return true;
                foreach (ref readonly EnhancedColor entry in enhancedColors.AsSpan()) if (entry.Valid) return true;
                return false;
            }
        }
        // Index flag (KelvinFragment.glsl): the attachment covers part of the texture.
        private const uint PartialTexture = 1u << 16;
        // The scaled color attachment that serves this texture stage, if any.
        private bool EnhancedTexture(int start, int stage, bool useColor, out uint index, out uint origin, out uint extent)
        {
            index = origin = extent = 0;
            uint[] words = BatchDrawState;
            {
                int e = start + NV2A.DrawTextures + stage * 16;
                uint type = words[e + 4], w = words[e + 1], h = words[e + 2], pitch = words[e + 3];
                if (type is not (0x05 or 0x06 or 0x07 or 0x11 or 0x12 or 0x1E) || w == 0 || h == 0 ||
                    words[e + 6] != 1 || words[e + 10] != 1 || words[e + 11] != 0 || words[e + 15] != 0) return false;
                uint bytes = type is 0x05 or 0x11 ? 2u : 4u;
                if (words[e + 7] != bytes) return false;
                var texture = new NV2A.Surface { Address = words[e], Pitch = pitch, Bytes = bytes };
                if (pitch == 0)
                {
                    if (words[e + 12] != w || words[e + 13] != h || (w & (w - 1)) != 0 || (h & (h - 1)) != 0) return false;
                    texture.LogWidth = (uint)System.Numerics.BitOperations.Log2(w);
                    texture.LogHeight = (uint)System.Numerics.BitOperations.Log2(h);
                }
                // A depth-only pass binds no color attachment, so the retained color
                // can be read as a texture without creating attachment feedback.
                int match = FindEnhancedColor(in texture, w, h, out uint x, out uint y);
                bool partial = match == -2;
                if (partial) match = FindPartialColor(in texture, w, h);
                if (match == -2 || (match < 0 && useColor)) return false;
                NV2A.SurfaceTransfer target = match < 0 ? retainedColor : enhancedColors[match].Transfer;
                bool scanoutOnly = match < 0 ? retainedColorScanoutOnly : enhancedColors[match].ScanoutOnly;
                VkImageView view = match < 0 ? kelvinColorView : enhancedColors[match].View;
                if (bytes == 2 && target.Value != 3) return false;
                if (bytes == 4 && (target.Value is not (4 or 5 or 8) ||
                    ((type is 0x06 or 0x12) && scanoutOnly))) return false;
                uint mode = words[start + NV2A.DrawRasterRegisters + (0x19BC - 0x1800) / 4 + stage];
                // Border-color and stored-border addressing keep the native decoder.
                if ((mode & 7) == 4 || ((mode >> 8) & 7) == 4) return false;
                int physical = EnhancedPhysicalIndex(view);
                uint alpha = bytes == 2 ? 3u : ((type is 0x07 or 0x1E) || target.Value == 5) ? 2u : target.Value == 4 ? 1u : 0u;
                index = (uint)(physical + 1) | (alpha << 4);
                if (partial)
                {
                    // Extent is the whole texture at the target's scale and Origin
                    // the covered size (the target starts at texel zero). Samples
                    // that reach past it are filtered from guest memory.
                    uint cw = Scaled(target.Width), ch = Scaled(target.Height);
                    uint fw = (uint)(((ulong)w * cw + target.Width / 2) / target.Width);
                    uint fh = (uint)(((ulong)h * ch + target.Height / 2) / target.Height);
                    if (fw > 65535 || fh > 65535) return false;
                    index |= PartialTexture;
                    origin = cw | (ch << 16);
                    extent = fw | (fh << 16);
                    return true;
                }
                uint sx = ScaledBoundary(x,target.Width), sy = ScaledBoundary(y,target.Height);
                uint sw = ScaledBoundary(x+w,target.Width)-sx, sh = ScaledBoundary(y+h,target.Height)-sy;
                if (sw == 0 || sh == 0) return false;
                origin = sx | (sy << 16);
                extent = sw | (sh << 16);
                return true;
            }
        }

        private void ReleaseEnhancedTextureResources()
        {
            ReleaseDecodedTextureResources();
            if (kelvinPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(kelvinPipelineLayout);
            if (enhancedPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(enhancedPool);
            if (enhancedSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(enhancedSetLayout);
            if (dummyColorView != VkImageView.Null) api.vkDestroyImageView(dummyColorView);
            if (dummyColor != VkImage.Null) api.vkDestroyImage(dummyColor);
            if (dummyColorMemory != VkDeviceMemory.Null) api.vkFreeMemory(dummyColorMemory);
            if (attachmentSampler != VkSampler.Null) api.vkDestroySampler(attachmentSampler);
        }
    }
}
