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
        private readonly VkImageView[] enhancedPhysicalViews = new VkImageView[4];
        // One set for each possible active physical target, per retired command slot.
        // The active target is never bound as a sampled image, even when unused.
        private readonly VkDescriptorSet[,] enhancedSets = new VkDescriptorSet[NV2A.SurfaceSlots, 5];
        private readonly VkImageView[,] enhancedSetViews = new VkImageView[NV2A.SurfaceSlots, 4];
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
                descriptorCount = 4, stageFlags = VkShaderStageFlags.Fragment };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
            status = api.vkCreateDescriptorSetLayout(in layout, out enhancedSetLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox attachment descriptor layout: {status}."; return -2; }
            if (CreateDecodedSetLayout() < 0) return -2;
            var layouts = stackalloc VkDescriptorSetLayout[3] { surfaceSetLayout, enhancedSetLayout, decodedSetLayout };
            var push = new VkPushConstantRange { size = (uint)sizeof(KelvinRasterPush), stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment };
            var pipeline = new VkPipelineLayoutCreateInfo { setLayoutCount = 3, pSetLayouts = layouts, pushConstantRangeCount = 1, pPushConstantRanges = &push };
            status = api.vkCreatePipelineLayout(in pipeline, out kelvinPipelineLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox graphics pipeline layout: {status}."; return -2; }
            var count = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = 20 * NV2A.SurfaceSlots };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = 5 * NV2A.SurfaceSlots, poolSizeCount = 1, pPoolSizes = &count };
            status = api.vkCreateDescriptorPool(in pool, out enhancedPool);
            if (status != VkResult.Success) { ErrorContext = $"Xbox attachment descriptor pool: {status}."; return -2; }
            VkDescriptorSetLayout setLayout = enhancedSetLayout;
            var alloc = new VkDescriptorSetAllocateInfo { descriptorPool = enhancedPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            for (int i = 0; i < NV2A.SurfaceSlots; i++)
                for (int j = 0; j < 5; j++)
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
            for (int i = 0; i < 4; i++) changed |= enhancedSetViews[slot, i] != enhancedPhysicalViews[i];
            if (!changed) return;
            var images = stackalloc VkDescriptorImageInfo[4];
            for (int active = 0; active < 5; active++)
            {
                for (int i = 0; i < 4; i++) images[i] = new VkDescriptorImageInfo
                { sampler = attachmentSampler, imageView = i == active ? dummyColorView : enhancedPhysicalViews[i], imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
                var write = new VkWriteDescriptorSet { dstSet = enhancedSets[slot, active], dstBinding = 0,
                    descriptorCount = 4, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = images };
                api.vkUpdateDescriptorSets(1, &write, 0, null);
            }
            for (int i = 0; i < 4; i++) enhancedSetViews[slot, i] = enhancedPhysicalViews[i];
        }

        private int EnhancedPhysicalIndex(VkImageView view)
        {
            for (int i = 0; i < 4; i++) if (enhancedPhysicalViews[i] == view) return i;
            return 0;
        }

        private void BindEnhancedTextures(bool useColor)
        {
            int active = Enhanced ? (useColor ? EnhancedPhysicalIndex(kelvinColorView) : 4) : 0;
            if (active == boundEnhancedSet) return;
            VkDescriptorSet set = enhancedSets[surfaceProducer, active];
            api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Graphics, kelvinPipelineLayout, 1, 1, &set, 0, null);
            boundEnhancedSet = active;
        }

        private void CaptureEnhancedTextures(KelvinRasterPush* push, int start, bool useColor)
        {
            if (!Enhanced || (!retainedColorValid && !enhancedColors[0].Valid && !enhancedColors[1].Valid && !enhancedColors[2].Valid)) return;
            uint[] words = BatchDrawState;
            for (int stage = 0; stage < 4; stage++)
            {
                int e = start + NV2A.DrawTextures + stage * 16;
                uint type = words[e + 4], w = words[e + 1], h = words[e + 2], pitch = words[e + 3];
                if (type is not (0x05 or 0x06 or 0x07 or 0x11 or 0x12 or 0x1E) || w == 0 || h == 0 ||
                    words[e + 6] != 1 || words[e + 10] != 1 || words[e + 11] != 0 || words[e + 15] != 0) continue;
                uint bytes = type is 0x05 or 0x11 ? 2u : 4u;
                if (words[e + 7] != bytes) continue;
                var texture = new NV2A.Surface { Address = words[e], Pitch = pitch, Bytes = bytes };
                if (pitch == 0)
                {
                    if (words[e + 12] != w || words[e + 13] != h || (w & (w - 1)) != 0 || (h & (h - 1)) != 0) continue;
                    texture.LogWidth = (uint)System.Numerics.BitOperations.Log2(w);
                    texture.LogHeight = (uint)System.Numerics.BitOperations.Log2(h);
                }
                // A depth-only pass binds no color attachment, so the retained color
                // can be read as a texture without creating attachment feedback.
                int match = FindEnhancedColor(in texture, w, h, out uint x, out uint y);
                if (match == -2 || (match < 0 && useColor)) continue;
                NV2A.SurfaceTransfer target = match < 0 ? retainedColor : enhancedColors[match].Transfer;
                bool scanoutOnly = match < 0 ? retainedColorScanoutOnly : enhancedColors[match].ScanoutOnly;
                VkImageView view = match < 0 ? kelvinColorView : enhancedColors[match].View;
                if (bytes == 2 && target.Value != 3) continue;
                if (bytes == 4 && (target.Value is not (4 or 5 or 8) ||
                    ((type is 0x06 or 0x12) && scanoutOnly))) continue;
                uint mode = words[start + NV2A.DrawRasterRegisters + (0x19BC - 0x1800) / 4 + stage];
                // Border-color and stored-border addressing keep the native decoder.
                if ((mode & 7) == 4 || ((mode >> 8) & 7) == 4) continue;
                uint sx = ScaledBoundary(x,target.Width), sy = ScaledBoundary(y,target.Height);
                uint sw = ScaledBoundary(x+w,target.Width)-sx, sh = ScaledBoundary(y+h,target.Height)-sy;
                if (sw == 0 || sh == 0) continue;
                int physical = EnhancedPhysicalIndex(view);
                uint alpha = bytes == 2 ? 3u : ((type is 0x07 or 0x1E) || target.Value == 5) ? 2u : target.Value == 4 ? 1u : 0u;
                push->Index[stage] = (uint)(physical + 1) | (alpha << 4);
                push->Origin[stage] = sx | (sy << 16);
                push->Extent[stage] = sw | (sh << 16);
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
