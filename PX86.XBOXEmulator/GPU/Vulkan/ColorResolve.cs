using PX86.XBOXEmulator.HWController;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private VkDescriptorSetLayout colorResolveSetLayout;
        private VkDescriptorPool colorResolvePool;
        private VkPipelineLayout colorResolveLayout;
        private VkPipeline colorResolvePipeline;
        private readonly VkDescriptorSet[] colorResolveSets = new VkDescriptorSet[ColorImages];
        private readonly VkImageView[] colorResolveViews = new VkImageView[ColorImages];

        private int CreateColorResolveResources()
        {
            var binding = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
            VkResult status = api.vkCreateDescriptorSetLayout(in layout, out colorResolveSetLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox color resolve descriptors: {status}."; return -2; }
            var sets = stackalloc VkDescriptorSetLayout[2] { surfaceSetLayout, colorResolveSetLayout };
            var push = new VkPushConstantRange { size = (uint)sizeof(NV2A.SurfaceTransfer), stageFlags = VkShaderStageFlags.Compute };
            var pipelineLayout = new VkPipelineLayoutCreateInfo { setLayoutCount = 2, pSetLayouts = sets, pushConstantRangeCount = 1, pPushConstantRanges = &push };
            status = api.vkCreatePipelineLayout(in pipelineLayout, out colorResolveLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox color resolve layout: {status}."; return -2; }
            var size = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = ColorImages };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = ColorImages, poolSizeCount = 1, pPoolSizes = &size };
            status = api.vkCreateDescriptorPool(in pool, out colorResolvePool);
            if (status != VkResult.Success) { ErrorContext = $"Xbox color resolve pool: {status}."; return -2; }
            VkDescriptorSetLayout setLayout = colorResolveSetLayout;
            var alloc = new VkDescriptorSetAllocateInfo { descriptorPool = colorResolvePool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            for (int i = 0; i < colorResolveSets.Length; i++)
            {
                status = api.vkAllocateDescriptorSets(in alloc, out colorResolveSets[i]);
                if (status != VkResult.Success) { ErrorContext = $"Xbox color resolve set: {status}."; return -2; }
            }
            if (SurfaceShader.Load("ColorResolve.comp.spv", out byte[] spirv, out string error) < 0) { ErrorContext = error; return -2; }
            fixed (byte* code = spirv)
            fixed (byte* entry = "main\0"u8)
            {
                var info = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)code };
                status = api.vkCreateShaderModule(in info, out VkShaderModule module);
                if (status != VkResult.Success) { ErrorContext = $"Xbox color resolve shader: {status}."; return -2; }
                var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = colorResolveLayout };
                status = api.vkCreateComputePipeline(kelvinPipelineCache, pipeline, out colorResolvePipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (status != VkResult.Success) { ErrorContext = $"Xbox color resolve pipeline: {status}."; return -2; }
            }
            return 0;
        }

        // Called only after allocating the physical images; old GPU uses
        // have retired. Logical target swaps do not update descriptors.
        private void BindColorResolveImages()
        {
            colorResolveViews[0] = kelvinColorView;
            for (int i = 0; i < enhancedColors.Length; i++) colorResolveViews[i + 1] = enhancedColors[i].View;
            for (int i = 0; i < colorResolveViews.Length; i++)
            {
                var image = new VkDescriptorImageInfo { sampler = attachmentSampler, imageView = colorResolveViews[i], imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
                var write = new VkWriteDescriptorSet { dstSet = colorResolveSets[i], dstBinding = 0, descriptorCount = 1,
                    descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &image };
                api.vkUpdateDescriptorSets(1, &write, 0, null);
            }
        }

        private bool ResolveSampledColor()
        {
            if (!Enhanced) return false;
            NV2A.SurfaceTransfer p = retainedColor;
            // A nearest-sample tie exists only if the reduced numerator is
            // even. A 9:4 mapping (1080p from 480p) is unambiguous, as is 3:1.
            // Retain the existing Vulkan blit for actual tie cases.
            uint sw = Scaled(p.Width), sh = Scaled(p.Height);
            if (((sw / ResolveGcd(p.Width, sw)) & 1u) == 0 ||
                ((sh / ResolveGcd(p.Height, sh)) & 1u) == 0) return false;
            // The direct DMA path for full native BGRA words remains cheaper.
            if (kelvinColorFormat == VkFormat.B8G8R8A8Unorm && (p.Value is 5 or 8) &&
                p.Destination.Pitch != 0 && (p.Destination.Pitch & 3) == 0 && retainedColorMask == uint.MaxValue) return false;
            int physical = 0;
            while (physical < colorResolveViews.Length && colorResolveViews[physical] != kelvinColorView) physical++;
            if (physical == colorResolveViews.Length) return false;
            ResolveRect rect = colorDirty.Empty ? new ResolveRect { Right = p.Width, Bottom = p.Height } : colorDirty;
            p.Source = new NV2A.Surface { Bytes = Scaled(p.Width), Pitch = Scaled(p.Height), LogWidth = p.Width, LogHeight = p.Height, X = rect.X, Y = rect.Y };
            p.Width = rect.Width; p.Height = rect.Height;
            p.Destination.X += rect.X; p.Destination.Y += rect.Y;
            p.Mask = retainedColorMask;
            KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.ShaderReadOnlyOptimal);
            // No native intermediate image, scratch copy or separate conversion.
            // The compute shader writes the same masked native bytes to UMA.
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            uint scratchCopies = PrepareResolveScratch(ref p.Destination, p.Width, p.Height, p.Mask);
            api.vkCmdBindPipeline(surfaceCommand, VkPipelineBindPoint.Compute, colorResolvePipeline);
            var sets = stackalloc VkDescriptorSet[2] { (scratchCopies != 0 ? resolveScratchSet : surfaceSlots[surfaceProducer].Descriptor), colorResolveSets[physical] };
            api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Compute, colorResolveLayout, 0, 2, sets, 0, null);
            api.vkCmdPushConstants(surfaceCommand, colorResolveLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(NV2A.SurfaceTransfer), &p);
            api.vkCmdDispatch(surfaceCommand, (p.Width + 7) / 8, (p.Height + 7) / 8, 1);
            FinishResolveScratch(scratchCopies);
            surfaceComputeBound = false;
            return true;
        }

        private void ReleaseColorResolveResources()
        {
            if (colorResolvePipeline != VkPipeline.Null) api.vkDestroyPipeline(colorResolvePipeline);
            if (colorResolveLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(colorResolveLayout);
            if (colorResolvePool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(colorResolvePool);
            if (colorResolveSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(colorResolveSetLayout);
        }
    }
}
