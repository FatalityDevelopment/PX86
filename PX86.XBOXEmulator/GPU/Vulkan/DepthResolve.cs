using PX86.XBOXEmulator.HWController;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private readonly bool[] depthSampleSupported = new bool[3];
        private readonly VkImageView[] sampledDepthViews = new VkImageView[3];
        private VkImageView sampledStencilView;
        private VkDescriptorSetLayout depthResolveSetLayout;
        private VkDescriptorPool depthResolvePool;
        private VkPipelineLayout depthResolveLayout;
        private readonly VkDescriptorSet[] depthResolveSets = new VkDescriptorSet[3];
        private readonly VkPipeline[] depthResolvePipelines = new VkPipeline[3];

        private int CreateDepthResolveResources()
        {
            for (uint format = 1; format <= 2; format++)
            {
                instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, DepthFormat(format), out VkFormatProperties p);
                depthSampleSupported[format] = (p.optimalTilingFeatures & VkFormatFeatureFlags.SampledImage) != 0;
            }
            if (!depthSampleSupported[1] && !depthSampleSupported[2]) return 0;
            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (uint i = 0; i < 2; i++) bindings[i] = new VkDescriptorSetLayoutBinding
                { binding = i, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            VkResult status = api.vkCreateDescriptorSetLayout(in layout, out depthResolveSetLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox depth resolve descriptors: {status}."; return -2; }
            var sets = stackalloc VkDescriptorSetLayout[2] { surfaceSetLayout, depthResolveSetLayout };
            var push = new VkPushConstantRange { size = (uint)sizeof(NV2A.SurfaceTransfer), stageFlags = VkShaderStageFlags.Compute };
            var pipelineLayout = new VkPipelineLayoutCreateInfo { setLayoutCount = 2, pSetLayouts = sets, pushConstantRangeCount = 1, pPushConstantRanges = &push };
            status = api.vkCreatePipelineLayout(in pipelineLayout, out depthResolveLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox depth resolve layout: {status}."; return -2; }
            var size = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = 4 * (1 + DepthCacheCount) };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = 2 * (1 + DepthCacheCount), poolSizeCount = 1, pPoolSizes = &size };
            status = api.vkCreateDescriptorPool(in pool, out depthResolvePool);
            if (status != VkResult.Success) { ErrorContext = $"Xbox depth resolve pool: {status}."; return -2; }
            VkDescriptorSetLayout setLayout = depthResolveSetLayout;
            var alloc = new VkDescriptorSetAllocateInfo { descriptorPool = depthResolvePool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            for (uint format = 1; format <= 2; format++)
            {
                if (!depthSampleSupported[format]) continue;
                status = api.vkAllocateDescriptorSets(in alloc, out depthResolveSets[format]);
                if (status != VkResult.Success) { ErrorContext = $"Xbox depth resolve set: {status}."; return -2; }
                for (int i = 0; i < DepthCacheCount; i++)
                {
                    status = api.vkAllocateDescriptorSets(in alloc, out enhancedDepth[format, i].Set);
                    if (status != VkResult.Success) { ErrorContext = $"Xbox cached depth resolve set: {status}."; return -2; }
                }
                string name = format == 1 ? "DepthResolve16.comp.spv" : "DepthResolve24.comp.spv";
                if (SurfaceShader.Load(name, out byte[] spirv, out string error) < 0) { ErrorContext = error; return -2; }
                fixed (byte* code = spirv)
                fixed (byte* entry = "main\0"u8)
                {
                    var info = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)code };
                    status = api.vkCreateShaderModule(in info, out VkShaderModule module);
                    if (status != VkResult.Success) { ErrorContext = $"Xbox depth resolve shader: {status}."; return -2; }
                    var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry };
                    var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = depthResolveLayout };
                    status = api.vkCreateComputePipeline(kelvinPipelineCache, pipeline, out depthResolvePipelines[format]);
                    ShaderBuild.Step();
                    api.vkDestroyShaderModule(module);
                    if (status != VkResult.Success) { ErrorContext = $"Xbox depth resolve pipeline: {status}."; return -2; }
                }
            }
            return 0;
        }

        private int BindDepthResolveImage(uint format)
        {
            VkImageView stencil = VkImageView.Null;
            int result = BindDepthResolveImage(format, kelvinDepthImages[format], depthResolveSets[format], out sampledDepthViews[format], out stencil);
            if (format == 2) sampledStencilView = stencil;
            return result;
        }

        private int BindDepthResolveImage(uint format, VkImage image, VkDescriptorSet set, out VkImageView depth, out VkImageView stencil)
        {
            depth = stencil = VkImageView.Null;
            var view = new VkImageViewCreateInfo { image = image, viewType = VkImageViewType.Image2D, format = DepthFormat(format),
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Depth, 0, 1, 0, 1) };
            VkResult status = api.vkCreateImageView(in view, out depth);
            if (status != VkResult.Success) { ErrorContext = $"Xbox depth resolve view: {status}."; return -2; }
            if (format == 2)
            {
                view.subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Stencil, 0, 1, 0, 1);
                status = api.vkCreateImageView(in view, out stencil);
                if (status != VkResult.Success) { ErrorContext = $"Xbox stencil resolve view: {status}."; return -2; }
            }
            var images = stackalloc VkDescriptorImageInfo[2];
            images[0] = new VkDescriptorImageInfo { imageView = depth, sampler = attachmentSampler, imageLayout = VkImageLayout.DepthStencilReadOnlyOptimal };
            images[1] = new VkDescriptorImageInfo { imageView = format == 2 ? stencil : depth, sampler = attachmentSampler, imageLayout = VkImageLayout.DepthStencilReadOnlyOptimal };
            var writes = stackalloc VkWriteDescriptorSet[2];
            for (uint i = 0; i < 2; i++) writes[i] = new VkWriteDescriptorSet { dstSet = set, dstBinding = i,
                descriptorCount = 1, descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = images + i };
            api.vkUpdateDescriptorSets(2, writes, 0, null);
            return 0;
        }

        private void ResolveSampledDepth(in NV2A.SurfaceTransfer transfer, bool depth, uint stencilMask, in ResolveRect dirty)
        {
            uint format = transfer.Alpha;
            KelvinImageBarrier(kelvinDepthImages[format], DepthAspect(format), ref kelvinDepthLayouts[format], VkImageLayout.DepthStencilReadOnlyOptimal);
            NV2A.SurfaceTransfer p = transfer;
            p.Operation = depth ? 1u : 0u;
            p.Mask = stencilMask;
            p.Destination.Bytes = Scaled(transfer.Width);
            p.Destination.Pitch = Scaled(transfer.Height);
            p.Destination.LogWidth = transfer.Width;
            p.Destination.LogHeight = transfer.Height;
            p.Destination.X = p.Destination.Y = 0;
            if (!dirty.Empty)
            {
                p.Width=dirty.Width; p.Height=dirty.Height;
                p.Destination.X=dirty.X; p.Destination.Y=dirty.Y;
                p.Source.X+=dirty.X; p.Source.Y+=dirty.Y;
            }
            // The image transition only orders the depth attachment. The native
            // destination may also have been read by vertex/fragment shaders or
            // written by another transfer. Order those accesses even when the
            // resolve writes directly to UMA (PrepareResolveScratch returns 0).
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            uint scratchCopies = PrepareResolveScratch(ref p.Source, p.Width, p.Height, format == 1 ? (depth ? 0xFFFFu : 0u) : ((depth ? 0xFFFFFF00u : 0u) | (stencilMask & 255u)));
            api.vkCmdBindPipeline(surfaceCommand, VkPipelineBindPoint.Compute, depthResolvePipelines[format]);
            var sets = stackalloc VkDescriptorSet[2] { (scratchCopies != 0 ? resolveScratchSet : surfaceSlots[surfaceProducer].Descriptor), depthResolveSets[format] };
            api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Compute, depthResolveLayout, 0, 2, sets, 0, null);
            api.vkCmdPushConstants(surfaceCommand, depthResolveLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(NV2A.SurfaceTransfer), &p);
            api.vkCmdDispatch(surfaceCommand, (p.Width + 7) / 8, (p.Height + 7) / 8, 1);
            FinishResolveScratch(scratchCopies);
            surfaceComputeBound = false;
        }

        private void ReleaseDepthResolveViews()
        {
            for (int i = 1; i <= 2; i++)
            {
                if (sampledDepthViews[i] != VkImageView.Null) api.vkDestroyImageView(sampledDepthViews[i]);
                sampledDepthViews[i] = VkImageView.Null;
            }
            if (sampledStencilView != VkImageView.Null) api.vkDestroyImageView(sampledStencilView);
            sampledStencilView = VkImageView.Null;
        }
        private void ReleaseDepthResolveResources()
        {
            for (int i = 1; i <= 2; i++) if (depthResolvePipelines[i] != VkPipeline.Null) api.vkDestroyPipeline(depthResolvePipelines[i]);
            if (depthResolveLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(depthResolveLayout);
            if (depthResolvePool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(depthResolvePool);
            if (depthResolveSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(depthResolveSetLayout);
        }
    }
}
