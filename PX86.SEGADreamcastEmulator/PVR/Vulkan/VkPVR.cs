using Vortice.Vulkan;
using PX86.SEGADreamcastEmulator.HWController;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // PVR ISP/TSP on the GPU. Every STARTRENDER context is drawn here at the internal
    // resolution (native when Render Size is Native) and written back into the GPU
    // copy of texture memory in the FB_W format, which the scanout and later
    // render-to-texture reads use. Nothing is rasterized on the CPU.
    public sealed unsafe partial class DreamcastVulkan
    {
        private uint activeReadAddress = uint.MaxValue, activeReadAddress2 = uint.MaxValue;

        // Renderer counters (read by the metrics on the emulation thread).
        private long rasterFrames, rasterDraws, rasterTriangles, uploadedWords, submissions, writebacks, workerTicks;
        public long WorkerTicks => Interlocked.Read(ref workerTicks);
        public long RasterFrames => Interlocked.Read(ref rasterFrames);
        public long RasterDraws => Interlocked.Read(ref rasterDraws);
        public long RasterTriangles => Interlocked.Read(ref rasterTriangles);
        public long UploadedWords => Interlocked.Read(ref uploadedWords);
        public long Submissions => Interlocked.Read(ref submissions);
        public long Writebacks => Interlocked.Read(ref writebacks);
        public int QueuedBatches { get { lock (frameSync) return videoBatches.Count; } }

        private int ProcessVideoBatch(VideoBatch batch, bool skipPresentation)
        {
            int sizeResult = ApplyRenderSize();
            if (sizeResult < 0) return sizeResult;
            if (batch.Kind == VideoBatch.KindRaster) return RecordRaster(batch);
            if (!skipPresentation) return Present(batch);
            return RecordMemoryOnly(batch);
        }

        // A V-blank that is not presented still carries memory later work reads.
        private int RecordMemoryOnly(VideoBatch batch)
        {
            if (batch.ChangedBlocks == 0)
            {
                ReleaseBatch(batch);
                return 0;
            }
            int begun = BeginCommands(out int slot, out VkCommandBuffer command);
            if (begun < 0) return begun;
            RecordMemory(command, batch);
            return SubmitCommands(slot, command, batch);
        }

        //================================================================ Resources
        private const VkFormat RasterColorFormat = VkFormat.R8G8B8A8Unorm;
        private const int RasterPipelines = 67;
        private VkFormat rasterDepthFormat = VkFormat.D32SfloatS8Uint;

        private struct RasterTarget
        {
            public VkImage Image;
            public VkImageView View;
            public VkDeviceMemory Memory;
            public VkImageLayout Layout;
            public int Width, Height;        // allocated (scaled) size
            public bool Valid;
            public uint Address;             // framebuffer the frame was written to
            public ulong Stamp;
            public RasterFrame Frame;
        }

        private readonly RasterTarget[] rasterTargets = new RasterTarget[2];
        private ulong rasterStamp;
        private VkImage rasterDepth;
        private VkImageView rasterDepthView;
        private VkDeviceMemory rasterDepthMemory;
        private int rasterDepthWidth, rasterDepthHeight;

        private VkDescriptorSetLayout rasterSetLayout;
        private VkPipelineLayout rasterPipelineLayout;
        private readonly VkPipeline[] rasterPipelines = new VkPipeline[RasterPipelines];

        // Framebuffer writeback: texture memory (read-write) and one target per set.
        private VkDescriptorSetLayout writebackSetLayout;
        private VkDescriptorPool writebackPool;
        private readonly VkDescriptorSet[] writebackSets = new VkDescriptorSet[2];
        private VkPipelineLayout writebackPipelineLayout;
        private VkPipeline writebackPipeline;

        private int RasterFailure(string operation, VkResult result)
        {
            ErrorContext = $"Vulkan PVR raster {operation} failed: {result}.";
            return -2;
        }

        private static VkBlendFactor SourceFactor(int instr) => instr switch
        {
            0 => VkBlendFactor.Zero, 1 => VkBlendFactor.One,
            2 => VkBlendFactor.DstColor, 3 => VkBlendFactor.OneMinusDstColor,
            4 => VkBlendFactor.SrcAlpha, 5 => VkBlendFactor.OneMinusSrcAlpha,
            6 => VkBlendFactor.DstAlpha, _ => VkBlendFactor.OneMinusDstAlpha
        };

        private static VkBlendFactor DestinationFactor(int instr) => instr switch
        {
            0 => VkBlendFactor.Zero, 1 => VkBlendFactor.One,
            2 => VkBlendFactor.SrcColor, 3 => VkBlendFactor.OneMinusSrcColor,
            4 => VkBlendFactor.SrcAlpha, 5 => VkBlendFactor.OneMinusSrcAlpha,
            6 => VkBlendFactor.DstAlpha, _ => VkBlendFactor.OneMinusDstAlpha
        };

        // Every pipeline the PVR can need is built here, before emulation starts.
        private int InitializeRaster()
        {
            // Depth (1/w, 23 significant bits) with stencil for the modifier volumes.
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.D32SfloatS8Uint, out VkFormatProperties depthProperties);
            rasterDepthFormat = (depthProperties.optimalTilingFeatures & VkFormatFeatureFlags.DepthStencilAttachment) != 0
                ? VkFormat.D32SfloatS8Uint : VkFormat.D24UnormS8Uint;

            var bindings = stackalloc VkDescriptorSetLayoutBinding[3];
            bindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment
            };
            bindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment
            };
            bindings[2] = new VkDescriptorSetLayoutBinding
            {
                binding = 2, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment
            };
            var layoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 3, pBindings = bindings };
            VkResult result = api.vkCreateDescriptorSetLayout(in layoutInfo, out rasterSetLayout);
            if (result != VkResult.Success) return RasterFailure("descriptor layout", result);
            VkDescriptorSetLayout setLayout = rasterSetLayout;
            var push = new VkPushConstantRange { offset = 0, size = 36, stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment };
            var pipelineLayoutInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            result = api.vkCreatePipelineLayout(in pipelineLayoutInfo, out rasterPipelineLayout);
            if (result != VkResult.Success) return RasterFailure("pipeline layout", result);
            int prepared = InitializeTextureMemory();
            if (prepared == 0) prepared = InitializeBatches();
            if (prepared < 0) return prepared;

            int compiled = DreamcastShaders.CompileShader(PVRRasterShaders.Vertex, out byte[] vertexCode, out string context, DreamcastShaders.VertexKind);
            if (compiled < 0) { ErrorContext = "PVR raster vertex shader: " + context; return compiled; }
            compiled = DreamcastShaders.CompileShader(PVRRasterShaders.Fragment, out byte[] fragmentCode, out context, DreamcastShaders.FragmentKind);
            if (compiled < 0) { ErrorContext = "PVR raster fragment shader: " + context; return compiled; }
            VkShaderModule vertexModule, fragmentModule;
            fixed (byte* code = vertexCode)
            {
                var info = new VkShaderModuleCreateInfo { codeSize = (nuint)vertexCode.Length, pCode = (uint*)code };
                result = api.vkCreateShaderModule(in info, out vertexModule);
                if (result != VkResult.Success) return RasterFailure("vertex module", result);
            }
            fixed (byte* code = fragmentCode)
            {
                var info = new VkShaderModuleCreateInfo { codeSize = (nuint)fragmentCode.Length, pCode = (uint*)code };
                result = api.vkCreateShaderModule(in info, out fragmentModule);
                if (result != VkResult.Success) { api.vkDestroyShaderModule(vertexModule); return RasterFailure("fragment module", result); }
            }

            // The two that differ in their shaders first; the rest only differ in how they blend.
            int built = BuildRasterPipelines([0, RasterFrame.PipelineOpaqueDepth], 6, vertexModule, fragmentModule);
            if (built == 0)
                built = BuildRasterPipelines([.. Enumerable.Range(1, RasterPipelines - 1).Where(p => p != RasterFrame.PipelineOpaqueDepth)], 4,
                    vertexModule, fragmentModule);
            api.vkDestroyShaderModule(vertexModule);
            api.vkDestroyShaderModule(fragmentModule);
            if (built < 0) return built;

            //------------------------------------------------------------ Writeback
            var writebackBindings = stackalloc VkDescriptorSetLayoutBinding[2];
            writebackBindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            writebackBindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1, descriptorType = VkDescriptorType.StorageImage, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            var writebackLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = writebackBindings };
            result = api.vkCreateDescriptorSetLayout(in writebackLayoutInfo, out writebackSetLayout);
            if (result != VkResult.Success) return RasterFailure("writeback descriptor layout", result);
            VkDescriptorSetLayout writebackLayout = writebackSetLayout;
            var writebackPush = new VkPushConstantRange { offset = 0, size = 48, stageFlags = VkShaderStageFlags.Compute };
            var writebackPipelineInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &writebackLayout, pushConstantRangeCount = 1, pPushConstantRanges = &writebackPush
            };
            result = api.vkCreatePipelineLayout(in writebackPipelineInfo, out writebackPipelineLayout);
            if (result != VkResult.Success) return RasterFailure("writeback pipeline layout", result);
            var writebackPoolSizes = stackalloc VkDescriptorPoolSize[2];
            writebackPoolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 2 };
            writebackPoolSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 2 };
            var writebackPoolInfo = new VkDescriptorPoolCreateInfo { maxSets = 2, poolSizeCount = 2, pPoolSizes = writebackPoolSizes };
            result = api.vkCreateDescriptorPool(in writebackPoolInfo, out writebackPool);
            if (result != VkResult.Success) return RasterFailure("writeback descriptor pool", result);
            for (int i = 0; i < 2; i++)
            {
                var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = writebackPool, descriptorSetCount = 1, pSetLayouts = &writebackLayout };
                result = api.vkAllocateDescriptorSets(in allocation, out writebackSets[i]);
                if (result != VkResult.Success) return RasterFailure("writeback descriptor set", result);
            }
            compiled = DreamcastShaders.CompileShader(PVRRasterShaders.Writeback, out byte[] writebackCode, out context);
            if (compiled < 0) { ErrorContext = "PVR writeback shader: " + context; return compiled; }
            fixed (byte* code = writebackCode)
            fixed (byte* entry = "main\0"u8)
            {
                var info = new VkShaderModuleCreateInfo { codeSize = (nuint)writebackCode.Length, pCode = (uint*)code };
                result = api.vkCreateShaderModule(in info, out VkShaderModule module);
                if (result != VkResult.Success) return RasterFailure("writeback module", result);
                var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = writebackPipelineLayout };
                result = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out writebackPipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (result != VkResult.Success) return RasterFailure("writeback pipeline", result);
            }
            return 0;
        }

        private int BuildRasterPipelines(int[] indices, double steps, VkShaderModule vertexModule, VkShaderModule fragmentModule)
        {
            int failed = 0;
            ShaderBuild.Run(indices.Length, Environment.ProcessorCount, steps, i =>
            {
                if (BuildRasterPipeline(indices[i], vertexModule, fragmentModule) < 0) Interlocked.Exchange(ref failed, 1);
            });
            return failed != 0 ? -2 : 0;
        }

        private int BuildRasterPipeline(int index, VkShaderModule vertexModule, VkShaderModule fragmentModule)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
            var input = new VkPipelineVertexInputStateCreateInfo();
            var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var rasterization = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill, lineWidth = 1, cullMode = VkCullModeFlags.None, frontFace = VkFrontFace.Clockwise
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var depthState = new VkPipelineDepthStencilStateCreateInfo
            {
                depthTestEnable = true, depthWriteEnable = true, depthCompareOp = VkCompareOp.GreaterOrEqual,
                minDepthBounds = 0, maxDepthBounds = 1
            };
            bool colorOff = index is RasterFrame.PipelineNoColor or RasterFrame.PipelineOpaqueDepth;
            bool blend = index != 0 && !colorOff;
            int src = blend ? (index - 1) >> 3 : 1, dst = blend ? (index - 1) & 7 : 0;
            var attachment = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = blend,
                srcColorBlendFactor = SourceFactor(src), dstColorBlendFactor = DestinationFactor(dst), colorBlendOp = VkBlendOp.Add,
                srcAlphaBlendFactor = SourceFactor(src), dstAlphaBlendFactor = DestinationFactor(dst), alphaBlendOp = VkBlendOp.Add,
                colorWriteMask = colorOff ? VkColorComponentFlags.None
                    : VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B | VkColorComponentFlags.A
            };
            var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &attachment };
            var states = stackalloc VkDynamicState[10]
            {
                VkDynamicState.Viewport, VkDynamicState.Scissor, VkDynamicState.DepthTestEnable,
                VkDynamicState.DepthWriteEnable, VkDynamicState.DepthCompareOp,
                VkDynamicState.StencilTestEnable, VkDynamicState.StencilOp, VkDynamicState.StencilCompareMask,
                VkDynamicState.StencilWriteMask, VkDynamicState.StencilReference
            };
            var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 10, pDynamicStates = states };
            VkFormat colorFormat = RasterColorFormat;
            var rendering = new VkPipelineRenderingCreateInfo
            {
                colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat,
                depthAttachmentFormat = rasterDepthFormat, stencilAttachmentFormat = rasterDepthFormat
            };
            // Both stages are told how depth is stored; the fragment stage, whether only opaque pixels count.
            var values = stackalloc VkBool32[2] { rasterDepthFormat == VkFormat.D32SfloatS8Uint, index == RasterFrame.PipelineOpaqueDepth };
            var constants = stackalloc VkSpecializationMapEntry[2];
            constants[0] = new VkSpecializationMapEntry { constantID = 0, offset = 0, size = 4 };
            constants[1] = new VkSpecializationMapEntry { constantID = 1, offset = 4, size = 4 };
            var specialization = new VkSpecializationInfo { mapEntryCount = 2, pMapEntries = constants, dataSize = 8, pData = values };
            fixed (byte* entry = "main\0"u8)
            {
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vertexModule, pName = entry, pSpecializationInfo = &specialization };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragmentModule, pName = entry, pSpecializationInfo = &specialization };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering, stageCount = 2, pStages = stages,
                    pVertexInputState = &input, pInputAssemblyState = &assembly, pViewportState = &viewport,
                    pRasterizationState = &rasterization, pMultisampleState = &multisample,
                    pDepthStencilState = &depthState, pColorBlendState = &colorBlend, pDynamicState = &dynamic,
                    layout = rasterPipelineLayout
                };
                VkResult result = api.vkCreateGraphicsPipeline(VkPipelineCache.Null, info, out rasterPipelines[index]);
                if (result != VkResult.Success) return RasterFailure($"graphics pipeline {index}", result);
            }
            return 0;
        }

        private int CreateRasterImage(VkFormat format, VkImageUsageFlags usage, VkImageAspectFlags aspect, int w, int h,
            out VkImage image, out VkImageView view, out VkDeviceMemory memory)
        {
            view = VkImageView.Null;
            memory = VkDeviceMemory.Null;
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = format, extent = new VkExtent3D((uint)w, (uint)h, 1),
                mipLevels = 1, arrayLayers = 1, samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                usage = usage, sharingMode = VkSharingMode.Exclusive, initialLayout = VkImageLayout.Undefined
            };
            VkResult result = api.vkCreateImage(in info, out image);
            if (result != VkResult.Success) return RasterFailure("image", result);
            api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (type < 0) return type;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            result = api.vkAllocateMemory(&allocation, out memory);
            if (result == VkResult.Success) result = api.vkBindImageMemory(image, memory, 0);
            if (result != VkResult.Success) return RasterFailure("image memory", result);
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image, viewType = VkImageViewType.Image2D, format = format,
                subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
            };
            result = api.vkCreateImageView(in viewInfo, out view);
            return result == VkResult.Success ? 0 : RasterFailure("image view", result);
        }

        private static void ReleaseImage(VkDeviceApi api, ref VkImage image, ref VkImageView view, ref VkDeviceMemory memory)
        {
            if (view != VkImageView.Null) api.vkDestroyImageView(view);
            if (image != VkImage.Null) api.vkDestroyImage(image);
            if (memory != VkDeviceMemory.Null) api.vkFreeMemory(memory);
            view = VkImageView.Null; image = VkImage.Null; memory = VkDeviceMemory.Null;
        }

        private void ReleaseRasterTargets()
        {
            if (device == VkDevice.Null) return;
            for (int i = 0; i < rasterTargets.Length; i++)
            {
                ref RasterTarget t = ref rasterTargets[i];
                ReleaseImage(api, ref t.Image, ref t.View, ref t.Memory);
                t = default;
            }
            ReleaseImage(api, ref rasterDepth, ref rasterDepthView, ref rasterDepthMemory);
            rasterDepthWidth = rasterDepthHeight = 0;
        }

        private void ReleaseRaster()
        {
            if (device == VkDevice.Null) return;
            ReleaseRasterTargets();
            foreach (VkPipeline pipeline in rasterPipelines)
                if (pipeline != VkPipeline.Null) api.vkDestroyPipeline(pipeline);
            Array.Clear(rasterPipelines);
            ReleaseBatches();
            ReleaseTextureMemory();
            if (rasterPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(rasterPipelineLayout);
            if (rasterSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(rasterSetLayout);
            rasterPipelineLayout = VkPipelineLayout.Null;
            rasterSetLayout = VkDescriptorSetLayout.Null;
            if (writebackPipeline != VkPipeline.Null) api.vkDestroyPipeline(writebackPipeline);
            if (writebackPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(writebackPool);
            if (writebackPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(writebackPipelineLayout);
            if (writebackSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(writebackSetLayout);
            writebackPipeline = VkPipeline.Null;
            writebackPool = VkDescriptorPool.Null;
            writebackPipelineLayout = VkPipelineLayout.Null;
            writebackSetLayout = VkDescriptorSetLayout.Null;
        }

        //================================================================ Recording
        private void ImageBarrier(VkCommandBuffer command, VkImage image, VkImageAspectFlags aspect, VkImageLayout before, VkImageLayout after,
            VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
        {
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = srcStage, srcAccessMask = srcAccess, dstStageMask = dstStage, dstAccessMask = dstAccess,
                oldLayout = before, newLayout = after,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = image,
                subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
        }

        private int RecordRaster(VideoBatch batch)
        {
            RasterFrame frame = batch.Frame;
            int width = Math.Max(1, (int)MathF.Ceiling(frame.Width * renderScale));
            int height = Math.Max(1, (int)MathF.Ceiling(frame.Height * renderScale));
            // Target: the one holding this framebuffer address, else the older one.
            int pick = rasterTargets[0].Valid && rasterTargets[0].Address == frame.WriteAddress ? 0
                : rasterTargets[1].Valid && rasterTargets[1].Address == frame.WriteAddress ? 1
                : rasterTargets[0].Stamp <= rasterTargets[1].Stamp ? 0 : 1;

            ref RasterTarget target = ref rasterTargets[pick];
            if (target.Width < width || target.Height < height)
            {
                VkResult idle = api.vkDeviceWaitIdle();
                if (idle != VkResult.Success) return RasterFailure("target resize", idle);
                ReleaseImage(api, ref target.Image, ref target.View, ref target.Memory);
                int created = CreateRasterImage(RasterColorFormat,
                    VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.Storage,
                    VkImageAspectFlags.Color, width, height, out target.Image, out target.View, out target.Memory);
                if (created < 0) return created;
                target.Width = width; target.Height = height; target.Layout = VkImageLayout.Undefined;
                // The writeback (and the output filter) read this target.
                var memory = new VkDescriptorBufferInfo { buffer = gpuStateBuffers[0], offset = 0, range = (ulong)GPUInputBytes };
                var image = new VkDescriptorImageInfo { imageView = target.View, imageLayout = VkImageLayout.General };
                var writes = stackalloc VkWriteDescriptorSet[2];
                writes[0] = new VkWriteDescriptorSet
                {
                    dstSet = writebackSets[pick], dstBinding = 0, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &memory
                };
                writes[1] = new VkWriteDescriptorSet
                {
                    dstSet = writebackSets[pick], dstBinding = 1, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageImage, pImageInfo = &image
                };
                api.vkUpdateDescriptorSets(2, writes, 0, null);
                if (upscaledPool != VkDescriptorPool.Null)
                {
                    var filterInput = new VkWriteDescriptorSet
                    {
                        dstSet = upscaledRasterSets[pick], dstBinding = 0, descriptorCount = 1,
                        descriptorType = VkDescriptorType.StorageImage, pImageInfo = &image
                    };
                    api.vkUpdateDescriptorSets(1, &filterInput, 0, null);
                }
            }
            if (rasterDepthWidth < width || rasterDepthHeight < height)
            {
                VkResult idle = api.vkDeviceWaitIdle();
                if (idle != VkResult.Success) return RasterFailure("depth resize", idle);
                ReleaseImage(api, ref rasterDepth, ref rasterDepthView, ref rasterDepthMemory);
                int created = CreateRasterImage(rasterDepthFormat, VkImageUsageFlags.DepthStencilAttachment,
                    VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil, width, height, out rasterDepth, out rasterDepthView, out rasterDepthMemory);
                if (created < 0) return created;
                rasterDepthWidth = width; rasterDepthHeight = height;
            }
            int begun = BeginCommands(out int slot, out VkCommandBuffer command);
            if (begun < 0) return begun;

            // Texture memory and registers up to this STARTRENDER.
            RecordMemory(command, batch);

            ImageBarrier(command, target.Image, VkImageAspectFlags.Color, VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.AllTransfer | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.TransferRead | VkAccessFlags2.ShaderStorageRead,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.ColorAttachmentRead);
            ImageBarrier(command, rasterDepth, VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil, VkImageLayout.Undefined, VkImageLayout.DepthStencilAttachmentOptimal,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentWrite,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite);

            var color = new VkRenderingAttachmentInfo
            {
                imageView = target.View, imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear, storeOp = VkAttachmentStoreOp.Store
            };
            var depth = new VkRenderingAttachmentInfo
            {
                imageView = rasterDepthView, imageLayout = VkImageLayout.DepthStencilAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear, storeOp = VkAttachmentStoreOp.DontCare
            };
            // PVR depth is 1/w, compared by its upper 24 bits (PVRRasterShaders.StoreDepth).
            uint depthBits = frame.ClearDepth > 0 ? BitConverter.SingleToUInt32Bits(frame.ClearDepth) : 0u;
            float clearDepth = rasterDepthFormat == VkFormat.D32SfloatS8Uint
                ? Math.Min(1f, BitConverter.UInt32BitsToSingle(depthBits & ~0xFFu) * PVRRasterShaders.DepthScale) : (depthBits >> 8) / 8388608f;
            depth.clearValue.depthStencil = new VkClearDepthStencilValue(clearDepth, 0);
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)width, (uint)height), layerCount = 1,
                colorAttachmentCount = 1, pColorAttachments = &color, pDepthAttachment = &depth, pStencilAttachment = &depth
            };
            api.vkCmdBeginRendering(command, &rendering);
            var viewport = new VkViewport(0, 0, frame.Width * renderScale, frame.Height * renderScale, 0, 1);
            api.vkCmdSetViewport(command, 0, 1, &viewport);
            var scissor = new VkRect2D(0, 0, (uint)width, (uint)height);
            api.vkCmdSetScissor(command, 0, 1, &scissor);
            api.vkCmdSetDepthTestEnable(command, true);
            VkDescriptorSet set = batch.RasterSet;
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Graphics, rasterPipelineLayout, 0, 1, &set, 0, null);
            uint* constants = stackalloc uint[9];
            ((float*)constants)[0] = frame.Width; ((float*)constants)[1] = frame.Height; ((float*)constants)[2] = renderScale;
            constants[3] = (uint)frame.VolumeStart; constants[4] = (uint)frame.VolumeCount;
            constants[5] = (uint)frame.FaceStart; constants[6] = (uint)frame.CornerStart;
            constants[7] = (uint)frame.PolyStart; constants[8] = (uint)frame.AlternateStart;
            api.vkCmdPushConstants(command, rasterPipelineLayout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 36, constants);
            int boundPipeline = -1, boundDepthMode = -1, boundDepthWrite = -1, boundStencil = -1;
            const VkStencilFaceFlags Faces = VkStencilFaceFlags.FrontAndBack;
            int[] draws = batch.Draws;
            for (int d = 0; d < frame.DrawCount; d++)
            {
                int o = d * RasterFrame.DrawInts;
                int first = draws[o], count = draws[o + 1], pipeline = draws[o + 2];
                int depthMode = draws[o + 3], depthWrite = draws[o + 4], stencil = draws[o + 5];
                if (pipeline != boundPipeline)
                {
                    api.vkCmdBindPipeline(command, VkPipelineBindPoint.Graphics, rasterPipelines[pipeline]);
                    boundPipeline = pipeline;
                }
                if (depthMode != boundDepthMode)
                {
                    // PVR compare modes 0-7 are Vulkan's never..always in the same order.
                    api.vkCmdSetDepthCompareOp(command, (VkCompareOp)depthMode);
                    boundDepthMode = depthMode;
                }
                if (depthWrite != boundDepthWrite)
                {
                    api.vkCmdSetDepthWriteEnable(command, depthWrite != 0);
                    boundDepthWrite = depthWrite;
                }
                if (stencil != boundStencil)
                {
                    // Bit 7: surface takes modifier volumes; bit 6: inside a volume; bit 0: face parity.
                    api.vkCmdSetStencilTestEnable(command, stencil != RasterFrame.StencilOff);
                    switch (stencil)
                    {
                        case RasterFrame.StencilAffected:
                        case RasterFrame.StencilUnaffected:
                            api.vkCmdSetStencilOp(command, Faces, VkStencilOp.Keep, VkStencilOp.Replace, VkStencilOp.Keep, VkCompareOp.Always);
                            api.vkCmdSetStencilWriteMask(command, Faces, 0xC1);
                            api.vkCmdSetStencilCompareMask(command, Faces, 0);
                            api.vkCmdSetStencilReference(command, Faces, stencil == RasterFrame.StencilAffected ? 0x80u : 0u);
                            break;
                        case RasterFrame.StencilVolumeFace:
                            api.vkCmdSetStencilOp(command, Faces, VkStencilOp.Keep, VkStencilOp.Invert, VkStencilOp.Keep, VkCompareOp.Always);
                            api.vkCmdSetStencilWriteMask(command, Faces, 0x01);
                            api.vkCmdSetStencilCompareMask(command, Faces, 0);
                            api.vkCmdSetStencilReference(command, Faces, 0);
                            break;
                        case RasterFrame.StencilInclusion:
                        case RasterFrame.StencilExclusion:
                            api.vkCmdSetStencilOp(command, Faces, VkStencilOp.Keep, VkStencilOp.Replace, VkStencilOp.Keep, VkCompareOp.Equal);
                            api.vkCmdSetStencilWriteMask(command, Faces, 0x40);
                            api.vkCmdSetStencilCompareMask(command, Faces, 0x01);
                            api.vkCmdSetStencilReference(command, Faces, stencil == RasterFrame.StencilInclusion ? 0x41u : 0x40u);
                            break;
                        case RasterFrame.StencilClearParity:
                            api.vkCmdSetStencilOp(command, Faces, VkStencilOp.Keep, VkStencilOp.Zero, VkStencilOp.Keep, VkCompareOp.Always);
                            api.vkCmdSetStencilWriteMask(command, Faces, 0x01);
                            api.vkCmdSetStencilCompareMask(command, Faces, 0);
                            api.vkCmdSetStencilReference(command, Faces, 0);
                            break;
                        case RasterFrame.StencilModified:
                            api.vkCmdSetStencilOp(command, Faces, VkStencilOp.Keep, VkStencilOp.Keep, VkStencilOp.Keep, VkCompareOp.Equal);
                            api.vkCmdSetStencilWriteMask(command, Faces, 0);
                            api.vkCmdSetStencilCompareMask(command, Faces, 0xC0);
                            api.vkCmdSetStencilReference(command, Faces, 0xC0);
                            break;
                    }
                    boundStencil = stencil;
                }
                api.vkCmdDraw(command, (uint)count, 1, (uint)first, 0);
            }
            api.vkCmdEndRendering(command);
            Interlocked.Add(ref rasterDraws, frame.DrawCount);
            Interlocked.Add(ref rasterTriangles, frame.VertexCount / 3);

            //------------------------------------------------------------ Framebuffer write
            ImageBarrier(command, target.Image, VkImageAspectFlags.Color, VkImageLayout.ColorAttachmentOptimal, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead);
            if (RecordWriteback(command, frame, pick))
                Interlocked.Increment(ref writebacks);
            ImageBarrier(command, target.Image, VkImageAspectFlags.Color, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead,
                VkPipelineStageFlags2.AllTransfer | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.TransferRead | VkAccessFlags2.ShaderStorageRead);
            target.Layout = VkImageLayout.TransferSrcOptimal;

            int submitted = SubmitCommands(slot, command, batch);
            if (submitted < 0) return submitted;
            Interlocked.Increment(ref rasterFrames);
            target.Valid = true;
            target.Address = frame.WriteAddress;
            target.Stamp = ++rasterStamp;
            target.Frame = frame;
            return 0;
        }

        // FB_W write of the finished frame into the GPU copy of texture memory, inside
        // FB_X/Y_CLIP and the render area. Later shader and transfer access waits for it.
        private bool RecordWriteback(VkCommandBuffer command, RasterFrame frame, int target)
        {
            uint ctrl = frame.WriteControl, stride = frame.WriteStride;
            int outWidth = frame.Halve ? frame.Width / 2 : frame.Width;
            int x0 = Math.Max(0, frame.ClipX0), x1 = Math.Min(outWidth - 1, frame.ClipX1);
            int y0 = Math.Max(0, frame.ClipY0), y1 = Math.Min(frame.WrittenLines - 1, frame.ClipY1);
            if (x1 < x0 || y1 < y0 || (ctrl & 7) == 7) return false;
            int bytesPerPixel = (ctrl & 7) == 4 ? 3 : (ctrl & 7) >= 5 ? 4 : 2;
            int wordsPerRow = ((x1 - x0 + 1) * bytesPerPixel + 3) / 4 + 1;
            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, writebackPipeline);
            VkDescriptorSet set = writebackSets[target];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, writebackPipelineLayout, 0, 1, &set, 0, null);
            uint* parameters = stackalloc uint[12];
            parameters[0] = (uint)x0; parameters[1] = (uint)x1; parameters[2] = (uint)y0; parameters[3] = frame.WriteAddress & 0x7FFFFFu;
            parameters[4] = stride; parameters[5] = ctrl; parameters[6] = frame.Halve ? 1u : 0u; parameters[7] = (uint)frame.Width;
            parameters[8] = (uint)frame.Height; parameters[9] = BitConverter.SingleToUInt32Bits(renderScale); 
            parameters[10] = BitConverter.SingleToUInt32Bits(frame.LineScale); parameters[11] = BitConverter.SingleToUInt32Bits(frame.FirstLine);
            api.vkCmdPushConstants(command, writebackPipelineLayout, VkShaderStageFlags.Compute, 0, 48, parameters);
            api.vkCmdDispatch(command, (uint)((wordsPerRow + 63) / 64), (uint)(y1 - y0 + 1), 1);
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.AllCommands, dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            return true;
        }

        // The raster target holding the framebuffer the scanout shows, or -1.
        private int RasterPresentIndex()
        {
            if (renderScale == 1f) return -1;
            int shown = -1;
            for (int i = 0; i < rasterTargets.Length; i++)
            {
                ref RasterTarget t = ref rasterTargets[i];
                if (!t.Valid) continue;
                // Rendered field by field, the picture is the latest of its two fields' frames.
                if (t.Address == activeReadAddress || t.Frame.Field && t.Address == activeReadAddress2)
                    if (shown < 0 || t.Stamp > rasterTargets[shown].Stamp) shown = i;
            }
            return shown;
        }

        // Present the upscaled frame when the scanout shows the framebuffer it was
        // rendered to; the selected output filter applies to it.
        private bool PresentRaster(VkCommandBuffer command, uint imageIndex, int x, int y, int w, int h, int mode)
        {
            int index = RasterPresentIndex();
            if (index < 0) return false;
            ref RasterTarget t = ref rasterTargets[index];
            RasterFrame f = t.Frame;
            int horizontal = f.Halve ? 2 : 1;
            int x0 = Math.Clamp(f.ClipX0 * horizontal, 0, f.Width), x1 = Math.Clamp((f.ClipX1 + 1) * horizontal, x0 + 1, f.Width);
            int y0 = Math.Clamp((int)(f.ClipY0 * f.LineScale), 0, f.Height - 1), y1 = Math.Clamp((int)((f.ClipY1 + 1) * f.LineScale), y0 + 1, f.Height);
            int sourceWidth = Math.Min(t.Width, (int)MathF.Ceiling(f.Width * renderScale));
            int sourceHeight = Math.Min(t.Height, (int)MathF.Ceiling(f.Height * renderScale));
            int factor = Math.Max(1, (int)(UpscaleFactor / renderScale));
            bool filtered = mode >= 2 && upscaledPipeline != VkPipeline.Null
                && sourceWidth * factor <= ScanoutCapacityWidth * UpscaleFactor && sourceHeight * factor <= ScanoutCapacityHeight * UpscaleFactor;
            VkImage source = t.Image;
            float sourceScale = renderScale;
            if (filtered)
            {
                ImageBarrier(command, t.Image, VkImageAspectFlags.Color, VkImageLayout.TransferSrcOptimal, VkImageLayout.General,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead);
                RecordUpscaling(command, upscaledRasterSets[index], sourceWidth, sourceHeight, mode, factor);
                ImageBarrier(command, t.Image, VkImageAspectFlags.Color, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
                source = upscaledImage;
                sourceScale = renderScale * factor;
            }
            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D((int)(x0 * sourceScale), (int)(y0 * sourceScale), 0),
                SourceEnd = new VkOffset3D((int)MathF.Ceiling(x1 * sourceScale), (int)MathF.Ceiling(y1 * sourceScale), 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                DestinationStart = new VkOffset3D(x, y, 0),
                DestinationEnd = new VkOffset3D(x + w, y + h, 1)
            };
            api.vkCmdBlitImage(command, source, VkImageLayout.TransferSrcOptimal,
                images[imageIndex], VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region, mode == 0 ? VkFilter.Nearest : VkFilter.Linear);
            return true;
        }
    }
}
