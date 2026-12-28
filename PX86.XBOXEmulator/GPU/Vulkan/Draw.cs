using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private VkBuffer kelvinDrawBuffer;
        private VkDeviceMemory kelvinDrawMemory;
        private bool directKelvinDrawData;
        private VkShaderModule kelvinVertexShader;
        // Pixel shader variants (KelvinFragment.glsl). 0 is the full shader with
        // the software texture sampler and depth export, correct for every draw.
        // The others sample decoded and attachment images only: 1 exports depth
        // (DOT_ZW, polygon offset, imported depth), 2 has no export (depth is tested before
        // shading), 3 declares depth unchanged, for draws that may discard. 4 to 6 are
        // lean versions of 2, 3 and 1; 7 to 9 are those without the combiner program,
        // 10 to 12 take what 7 to 9 cannot: more textures, borders, longer formulas.
        private const uint KelvinVariants = 13;
        // Concurrent startup pipeline builds: each holds a lot of memory, and past this
        // many the longest single build sets the time.
        private const int KelvinPipelineBuilders = 16;
        private readonly VkShaderModule[] kelvinFragmentShaders = new VkShaderModule[KelvinVariants];
        private const int KelvinVariantShift = 26;
        private VkImage kelvinColorImage;
        private readonly VkImage[] kelvinDepthImages = new VkImage[3];
        private VkDeviceMemory kelvinColorMemory;
        private readonly VkDeviceMemory[] kelvinDepthMemories = new VkDeviceMemory[3];
        private VkImageView kelvinColorView;
        private readonly VkImageView[] kelvinDepthViews = new VkImageView[3];
        private VkImageLayout kelvinColorLayout;
        private readonly VkImageLayout[] kelvinDepthLayouts = new VkImageLayout[3];
        private VkFormat kelvinZ24Format = VkFormat.Undefined;
        private VkFormat DepthFormat(uint format) => format == 1 ? VkFormat.D16Unorm : kelvinZ24Format;
        private static VkImageAspectFlags DepthAspect(uint format) => format == 1 ? VkImageAspectFlags.Depth : VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil;
        private const uint DisplayWidth = 640, DisplayHeight = 480;
        private uint kelvinWidth, kelvinHeight;
        private readonly ulong[] kelvinQueryResults = new ulong[NV2A.SurfaceTransferCapacity];
        // Native topology classes and attachment formats. Every static output-state
        // variant is built in Init; the draw path never creates a pipeline.
        private readonly Dictionary<uint, VkPipeline> kelvinPipelines = new();
        private const uint NoColorAttachment = 1u << 25;
        private VkPipelineCache kelvinPipelineCache;
        private bool kelvinColorBlitSupported, kelvinColorLinearFilter;
        private VkFormat kelvinColorFormat = VkFormat.R8G8B8A8Unorm;
        private VkPrimitiveTopology kelvinTopology;
        private bool kelvinTopologyValid;
        private bool kelvinDynamicValid;
        private uint kelvinRaster, kelvinBlend, kelvinStencil, kelvinOps, kelvinControl, kelvinDepthFormat;
        private VkPipeline kelvinBoundPipeline;
        private uint kelvinViewportWidth, kelvinViewportHeight, kelvinBlendConstant;
        private uint kelvinScissorX, kelvinScissorY, kelvinScissorWidth, kelvinScissorHeight;
        private bool kelvinScissorValid;
        private bool kelvinViewportValid, kelvinBlendConstantValid;

        private int CreateKelvinDrawBuffer()
        {
            ulong size = NV2A.DrawDataWords * 4ul;
            // Compact draw state is produced by the host. Never read or patch
            // it through uncached BAR memory. Prefer cached coherent local
            // memory only when the device actually exposes it; otherwise use
            // cached host uploads and the existing ordered GPU DMA path.
            VkMemoryPropertyFlags host = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached;
            directKelvinDrawData = false;
            for (int i = 0; i < surfaceSlots.Length; i++)
            {
                SurfaceSlot slot = surfaceSlots[i];
                if (i == 0)
                {
                    if (SurfaceBuffer(VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.StorageBuffer,
                            host, out slot.Upload, out slot.UploadMemory, size,
                            VkMemoryPropertyFlags.DeviceLocal) < 0) return -2;
                    // SurfaceBuffer selects the preferred flags if possible.
                    directKelvinDrawData = lastSurfaceMemoryDeviceLocal;
                    if (!directKelvinDrawData && SurfaceBuffer(VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst,
                            VkMemoryPropertyFlags.DeviceLocal, out kelvinDrawBuffer, out kelvinDrawMemory, size) < 0) return -2;
                }
                else if (SurfaceBuffer(VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.StorageBuffer,
                    directKelvinDrawData ? host | VkMemoryPropertyFlags.DeviceLocal : host,
                    out slot.Upload, out slot.UploadMemory, size) < 0) return -2;
                void* mapped;
                VkResult status = api.vkMapMemory(slot.UploadMemory, 0, size, 0, &mapped);
                if (status != VkResult.Success) { ErrorContext = $"Kelvin draw mapping: {status}."; return -2; }
                slot.Mapped = (nint)mapped;
            }
            return 0;
        }


        private int CreateKelvinAttachment(uint w, uint h, VkFormat format, VkImageAspectFlags aspect,
            out VkImage image, out VkDeviceMemory memory, out VkImageView view, bool sampled = false)
        {
            image = VkImage.Null; memory = VkDeviceMemory.Null; view = VkImageView.Null;
            VkImageUsageFlags usage = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst |
                (aspect == VkImageAspectFlags.Color ? VkImageUsageFlags.ColorAttachment : VkImageUsageFlags.DepthStencilAttachment);
            if (sampled) usage |= VkImageUsageFlags.Sampled;
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = format, extent = new VkExtent3D(w, h, 1),
                mipLevels = 1, arrayLayers = 1, samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal, usage = usage, sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined
            };
            VkResult status = api.vkCreateImage(in info, out image);
            if (status != VkResult.Success) { ErrorContext = $"Kelvin attachment {format}: {status}."; return -2; }
            api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (type < 0) return type;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            status = api.vkAllocateMemory(&allocation, out memory);
            if (status != VkResult.Success) { ErrorContext = $"Kelvin attachment allocation: {status}."; return -2; }
            status = api.vkBindImageMemory(image, memory, 0);
            if (status != VkResult.Success) { ErrorContext = $"Kelvin attachment binding: {status}."; return -2; }
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image, viewType = VkImageViewType.Image2D, format = format,
                subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
            };
            status = api.vkCreateImageView(in viewInfo, out view);
            if (status != VkResult.Success) { ErrorContext = $"Kelvin attachment view: {status}."; return -2; }
            return 0;
        }

        private void ReleaseKelvinAttachments()
        {
            DiscardAttachmentCache();
            ReleaseDepthResolveViews();
            ReleaseEnhancedDepth();
            Array.Clear(enhancedSetViews);
            Array.Clear(enhancedPhysicalViews);
            ReleaseNativeAttachments();
            ReleaseEnhancedColors();
            if (kelvinColorView != VkImageView.Null) api.vkDestroyImageView(kelvinColorView);
            if (kelvinColorImage != VkImage.Null) api.vkDestroyImage(kelvinColorImage);
            if (kelvinColorMemory != VkDeviceMemory.Null) api.vkFreeMemory(kelvinColorMemory);
            kelvinColorView = VkImageView.Null;
            kelvinColorImage = VkImage.Null;
            kelvinColorMemory = VkDeviceMemory.Null;
            kelvinColorLayout = VkImageLayout.Undefined;
            for (int i = 1; i <= 2; i++)
            {
                if (kelvinDepthViews[i] != VkImageView.Null) api.vkDestroyImageView(kelvinDepthViews[i]);
                if (kelvinDepthImages[i] != VkImage.Null) api.vkDestroyImage(kelvinDepthImages[i]);
                if (kelvinDepthMemories[i] != VkDeviceMemory.Null) api.vkFreeMemory(kelvinDepthMemories[i]);
                kelvinDepthViews[i] = VkImageView.Null;
                kelvinDepthImages[i] = VkImage.Null;
                kelvinDepthMemories[i] = VkDeviceMemory.Null;
                kelvinDepthLayouts[i] = VkImageLayout.Undefined;
            }
            kelvinWidth = kelvinHeight = 0;
            retainedColorMask = 0;
            retainedDepthValid = retainedDepthWrite = false;
            retainedStencilMask = 0;
            kelvinRendering = kelvinQueryActive = false;
        }

        private int PrepareKelvinDraws(ReadOnlySpan<NV2A.SurfaceTransfer> transfers)
        {
            uint w = 0, h = 0, formats = 0;
            foreach (ref readonly NV2A.SurfaceTransfer transfer in transfers)
            {
                if (transfer.Operation != 4) continue;
                w = Math.Max(w, transfer.Width);
                h = Math.Max(h, transfer.Height);
                formats |= 1u << (int)transfer.Alpha;
            }
            if (w == 0) return 0;
            if (w > kelvinWidth || h > kelvinHeight)
            {
                // Only attachment growth requires retiring all existing GPU
                // references; normal draws keep sharing these ordered images.
                if (submittedFrames != 0 && WaitSurfaceGPU(submittedFrames) < 0) return -2;
                // Growth recreates every scaled image and drops their contents.
                // Start at the standard display size: a title that draws a
                // smaller offscreen scene first must not stall at its display.
                w = Math.Max(Math.Max(w, kelvinWidth), DisplayWidth);
                h = Math.Max(Math.Max(h, kelvinHeight), DisplayHeight);
                ReleaseKelvinAttachments();
                uint sw = Scaled(w), sh = Scaled(h);
                uint limit = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice).limits.maxImageDimension2D;
                if (sw > Math.Min(limit, 65535u) || sh > Math.Min(limit, 65535u))
                { ErrorContext = $"Xbox render size {activeRenderSize}: {sw}x{sh} exceeds Vulkan image limit {limit}."; return -2; }
                if (Enhanced && ValidateScaleFormat(kelvinColorFormat) < 0) return -2;
                if (CreateKelvinAttachment(sw, sh, kelvinColorFormat, VkImageAspectFlags.Color,
                        out kelvinColorImage, out kelvinColorMemory, out kelvinColorView, sampled: Enhanced) < 0) return -2;
                if (Enhanced && CreateKelvinAttachment(w, h, kelvinColorFormat, VkImageAspectFlags.Color,
                        out nativeColorImage, out nativeColorMemory, out nativeColorView) < 0) return -2;
                if (Enhanced && CreateEnhancedColors(sw, sh) < 0) return -2;
                kelvinWidth = w; kelvinHeight = h;
            }
            for (uint format = 1; format < (uint)kelvinDepthImages.Length; format++)
            {
                if ((formats & (1u << (int)format)) == 0 || kelvinDepthImages[format] != VkImage.Null) continue;
                VkFormat nativeFormat = DepthFormat(format);
                instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, nativeFormat, out VkFormatProperties properties);
                if ((properties.optimalTilingFeatures & VkFormatFeatureFlags.DepthStencilAttachment) == 0)
                { ErrorContext = $"Xbox NV2A depth attachment {nativeFormat} is unavailable."; return -2; }
                if (CreateKelvinAttachment(Scaled(kelvinWidth), Scaled(kelvinHeight), nativeFormat, DepthAspect(format),
                    out kelvinDepthImages[format], out kelvinDepthMemories[format], out kelvinDepthViews[format], sampled: Enhanced && depthSampleSupported[format]) < 0) return -2;
                if (Enhanced && depthSampleSupported[format] && BindDepthResolveImage(format) < 0) return -2;
            }
            PrepareCombiners(transfers);
            int first = executing.FirstWord, count = executing.DrawWords - first;
            uint* upload = (uint*)surfaceSlots[surfaceProducer].Mapped;
            fixed (uint* source = executing.Draw)
            {
                NativeDMA.Copy(source + first, upload + first, (nuint)count * 4);
                NativeDMA.Copy(source + NV2A.DrawDataLimit, upload + NV2A.DrawDataLimit, (nuint)combinerWords * 4);
            }
            Interlocked.Add(ref drawDataBytes, (count + combinerWords) * 4L);
            return 0;
        }

        private static VkBlendFactor KelvinBlendFactor(uint value) => value switch
        {
            0 => VkBlendFactor.Zero, 1 => VkBlendFactor.One,
            2 => VkBlendFactor.SrcColor, 3 => VkBlendFactor.OneMinusSrcColor,
            4 => VkBlendFactor.SrcAlpha, 5 => VkBlendFactor.OneMinusSrcAlpha,
            6 => VkBlendFactor.DstAlpha, 7 => VkBlendFactor.OneMinusDstAlpha,
            8 => VkBlendFactor.DstColor, 9 => VkBlendFactor.OneMinusDstColor,
            10 => VkBlendFactor.SrcAlphaSaturate,
            12 => VkBlendFactor.ConstantColor, 13 => VkBlendFactor.OneMinusConstantColor,
            14 => VkBlendFactor.ConstantAlpha, 15 => VkBlendFactor.OneMinusConstantAlpha,
            _ => VkBlendFactor.Zero
        };

        private static VkStencilOp KelvinStencilOp(uint value) => value switch
        {
            1 => VkStencilOp.Keep, 2 => VkStencilOp.Zero, 3 => VkStencilOp.Replace,
            4 => VkStencilOp.IncrementAndClamp, 5 => VkStencilOp.DecrementAndClamp,
            6 => VkStencilOp.Invert, 7 => VkStencilOp.IncrementAndWrap, 8 => VkStencilOp.DecrementAndWrap,
            _ => VkStencilOp.Keep
        };

        // Ignore irrelevant guest fields, including blend when logic operations win.
        // These are output state bits only; depth/stencil/raster state is core dynamic.
        private uint KelvinOutputKey(uint blend, uint mask)
        {
            uint key = dynamicColorMask ? 0 : (mask & 15) << 17;
            // With no color writes, blending and logic cannot change the target.
            if ((mask & 15) == 0) return key;
            bool logic = (blend & 0x10000) != 0;
            bool enabled = !logic && (blend & 8) != 0;
            if (logic && !dynamicLogicEnable) key |= 0x10000;
            if (logic && !dynamicLogicOp) key |= blend & 0xF000;
            if (enabled && !dynamicBlendEnable) key |= 8;
            if (enabled && !dynamicBlendEquation)
            {
                uint op = blend & 7, src = (blend >> 4) & 15, dst = (blend >> 8) & 15;
                if (op > 4) op = 2;
                if (src == 11) src = 0;
                if (dst == 11) dst = 0;
                // MIN/MAX ignore factors. Use one canonical pair.
                if (op == 3 || op == 4) { src = 1; dst = 0; }
                key |= op | (src << 4) | (dst << 8);
            }
            return key;
        }

        private static VkColorComponentFlags KelvinColorMask(uint mask) =>
            ((mask & 2) != 0 ? VkColorComponentFlags.R : 0) |
            ((mask & 4) != 0 ? VkColorComponentFlags.G : 0) |
            ((mask & 8) != 0 ? VkColorComponentFlags.B : 0) |
            ((mask & 1) != 0 ? VkColorComponentFlags.A : 0);

        private static VkBlendOp KelvinBlendOp(uint blend) => (blend & 7) switch
        {
            0 => VkBlendOp.Subtract, 1 => VkBlendOp.ReverseSubtract,
            3 => VkBlendOp.Min, 4 => VkBlendOp.Max, _ => VkBlendOp.Add
        };

        private int CreateKelvinPipelines()
        {
            const VkFormatFeatureFlags required = VkFormatFeatureFlags.DepthStencilAttachment |
                VkFormatFeatureFlags.TransferSrc | VkFormatFeatureFlags.TransferDst;
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.D16Unorm, out VkFormatProperties d16);
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.D24UnormS8Uint, out VkFormatProperties d24);
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.D32SfloatS8Uint, out VkFormatProperties d32);
            if ((d16.optimalTilingFeatures & required) != required)
            { ErrorContext = "Xbox NV2A D16 attachment unavailable."; return -2; }
            if ((d24.optimalTilingFeatures & required) == required) kelvinZ24Format = VkFormat.D24UnormS8Uint;
            else if ((d32.optimalTilingFeatures & required) == required) kelvinZ24Format = VkFormat.D32SfloatS8Uint;
            else
            { ErrorContext = $"Xbox NV2A Z24S8 attachment unavailable: D24S8={d24.optimalTilingFeatures}, D32S8={d32.optimalTilingFeatures}."; return -2; }

            // A native BGRA attachment matches the guest's packed A8R8G8B8 words.
            // Use RGBA with the existing conversion path if the native format lacks
            // any required attachment or transfer feature.
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.B8G8R8A8Unorm, out VkFormatProperties bgra);
            const VkFormatFeatureFlags colorRequired = VkFormatFeatureFlags.ColorAttachment | VkFormatFeatureFlags.ColorAttachmentBlend |
                VkFormatFeatureFlags.TransferSrc | VkFormatFeatureFlags.TransferDst | VkFormatFeatureFlags.SampledImage;
            if ((bgra.optimalTilingFeatures & colorRequired) == colorRequired) kelvinColorFormat = VkFormat.B8G8R8A8Unorm;

            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, kelvinColorFormat, out VkFormatProperties selectedColor);
            kelvinColorBlitSupported = (selectedColor.optimalTilingFeatures & VkFormatFeatureFlags.BlitSrc) != 0;
            kelvinColorLinearFilter = (selectedColor.optimalTilingFeatures & VkFormatFeatureFlags.SampledImageFilterLinear) != 0;

            if (CreateEnhancedTextureResources() < 0 || CreateDecodedTextureResources() < 0 || CreateDepthResolveResources() < 0 ||
                CreateColorResolveResources() < 0) return -2;

            // GLSL is built into SPIR-V by MSBuild. Native driver pipelines are
            // created here, before the console executes its first instruction.
            var outputKeys = new HashSet<uint>();
            for (uint mask = 0; mask < 16; mask++)
            {
                outputKeys.Add(KelvinOutputKey(0, mask));
                for (uint logic = 0; logic < 16; logic++)
                    outputKeys.Add(KelvinOutputKey(0x10000 | (logic << 12), mask));
                for (uint op = 0; op < 5; op++)
                    for (uint src = 0; src < 16; src++)
                        for (uint dst = 0; dst < 16; dst++)
                            outputKeys.Add(KelvinOutputKey(8 | op | (src << 4) | (dst << 8), mask));
            }
            // Pipelines that differ only in output state share their compiled
            // shaders. The first one of every shader/attachment combination is
            // built first, so the others find them in the pipeline cache.
            var distinct = new List<(uint Key, VkPrimitiveTopology Topology, uint Depth, uint Output, uint Variant)>();
            var shared = new List<(uint Key, VkPrimitiveTopology Topology, uint Depth, uint Output, uint Variant)>();
            uint classes = unrestrictedTopology ? 1u : 3u;
            for (uint topologyClass = 0; topologyClass < classes; topologyClass++)
            {
                VkPrimitiveTopology topology = topologyClass == 0 ? VkPrimitiveTopology.PointList :
                    topologyClass == 1 ? VkPrimitiveTopology.LineList : VkPrimitiveTopology.TriangleList;
                for (uint depthFormat = 0; depthFormat < 3; depthFormat++)
                {
                    uint baseKey = (depthFormat << 21) | (topologyClass << 23);
                    // Variant 0 (the full shader: software sampler, decoded and
                    // attachment images, exact depth export) is correct for every
                    // draw; the others only make common draws cheaper. Logic-op
                    // outputs and point/line topology classes are rare, so they get
                    // variant 0 alone and draws there fall back to it. This keeps
                    // the number of full-shader compilations small on any driver.
                    bool common = topologyClass == classes - 1;
                    bool first = true;
                    foreach (uint key in outputKeys)
                    {
                        uint variants = common && (key & 0x1F000) == 0 ? KelvinVariants : 1; // logic enable/op bits
                        for (uint variant = 0; variant < variants; variant++)
                            (first ? distinct : shared).Add((key | baseKey | (variant << KelvinVariantShift), topology, depthFormat, key, variant));
                        first = false;
                    }
                    // A null dynamic-rendering color attachment requires an
                    // undefined pipeline color format (VUID 08910). Preserve
                    // the complete Kelvin shader for depth, discard and queries.
                    for (uint variant = 0; variant < (common ? KelvinVariants : 1); variant++)
                        distinct.Add((baseKey | NoColorAttachment | (variant << KelvinVariantShift), topology, depthFormat, NoColorAttachment, variant));
                }
            }
            // The driver compiles a fragment shader once per variant, with or without a color
            // attachment; pipelines that share one wait for it. One of each goes first, so the
            // builders start on different shaders instead of all waiting for the same one.
            var seen = new HashSet<(uint Variant, bool Color)>();
            distinct = [.. distinct.OrderBy(recipe => seen.Add((recipe.Variant, recipe.Output != NoColorAttachment)) ? 0 : 1)];
            // Startup only: the driver compiles on every core (pipeline creation
            // and the pipeline cache are thread safe). The draw path never builds one.
            foreach (var recipes in new[] { distinct, shared })
            {
                var built = new VkPipeline[recipes.Count];
                int failed = 0;
                ShaderBuild.Run(recipes.Count, KelvinPipelineBuilders, recipes == distinct ? 90 : 4, i =>
                {
                    var recipe = recipes[i];
                    if (CreateKelvinPipeline(recipe.Topology, recipe.Depth, recipe.Output, kelvinFragmentShaders[recipe.Variant],
                        kelvinPipelineCache, out built[i]) < 0) Interlocked.Exchange(ref failed, 1);
                });
                // Every created pipeline is owned by the table, also after a failure.
                for (int i = 0; i < built.Length; i++)
                    if (built[i] != VkPipeline.Null) kelvinPipelines.Add(recipes[i].Key, built[i]);
                if (failed != 0) return -2;
            }
            return 0;
        }

        private int CreateKelvinPipeline(VkPrimitiveTopology topology, uint depthFormat, uint key, VkShaderModule fragment, VkPipelineCache cache, out VkPipeline pipeline)
        {
            bool noColor = (key & NoColorAttachment) != 0;
            key &= ~NoColorAttachment;
            var input = new VkPipelineVertexInputStateCreateInfo();
            var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = topology };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var rasterization = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill, lineWidth = 1,
                cullMode = VkCullModeFlags.None, frontFace = VkFrontFace.Clockwise
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var depth = new VkPipelineDepthStencilStateCreateInfo { depthCompareOp = VkCompareOp.Always, minDepthBounds = 0, maxDepthBounds = 1 };
            var attachment = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = (key & 8) != 0,
                srcColorBlendFactor = KelvinBlendFactor((key >> 4) & 15), dstColorBlendFactor = KelvinBlendFactor((key >> 8) & 15),
                srcAlphaBlendFactor = KelvinBlendFactor((key >> 4) & 15), dstAlphaBlendFactor = KelvinBlendFactor((key >> 8) & 15),
                colorBlendOp = KelvinBlendOp(key), alphaBlendOp = KelvinBlendOp(key),
                colorWriteMask = noColor ? (VkColorComponentFlags)0 : dynamicColorMask ? KelvinColorMask(15) : KelvinColorMask(key >> 17)
            };
            var color = new VkPipelineColorBlendStateCreateInfo
            {
                attachmentCount = 1, pAttachments = &attachment,
                logicOpEnable = (key & 0x10000) != 0, logicOp = (VkLogicOp)((key >> 12) & 15)
            };
            var states = stackalloc VkDynamicState[19]
            {
                VkDynamicState.Viewport, VkDynamicState.Scissor, VkDynamicState.BlendConstants,
                VkDynamicState.CullMode, VkDynamicState.FrontFace, VkDynamicState.PrimitiveTopology,
                VkDynamicState.DepthTestEnable, VkDynamicState.DepthWriteEnable, VkDynamicState.DepthCompareOp,
                VkDynamicState.StencilTestEnable, VkDynamicState.StencilOp,
                VkDynamicState.StencilReference, VkDynamicState.StencilCompareMask, VkDynamicState.StencilWriteMask,
                0, 0, 0, 0, 0
            };
            uint stateCount = 14;
            if (dynamicBlendEnable) states[stateCount++] = VkDynamicState.ColorBlendEnableEXT;
            if (dynamicBlendEquation) states[stateCount++] = VkDynamicState.ColorBlendEquationEXT;
            if (dynamicColorMask) states[stateCount++] = VkDynamicState.ColorWriteMaskEXT;
            if (dynamicLogicEnable) states[stateCount++] = VkDynamicState.LogicOpEnableEXT;
            if (dynamicLogicOp) states[stateCount++] = VkDynamicState.LogicOpEXT;
            var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = stateCount, pDynamicStates = states };
            VkFormat colorFormat = noColor ? VkFormat.Undefined : kelvinColorFormat;
            var rendering = new VkPipelineRenderingCreateInfo
            {
                colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat,
                depthAttachmentFormat = depthFormat != 0 ? DepthFormat(depthFormat) : VkFormat.Undefined,
                stencilAttachmentFormat = depthFormat == 2 ? DepthFormat(depthFormat) : VkFormat.Undefined
            };
            fixed (byte* entry = "main\0"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = kelvinVertexShader, pName = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragment, pName = entry };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering, stageCount = 2, pStages = stages,
                    pVertexInputState = &input, pInputAssemblyState = &assembly, pViewportState = &viewport,
                    pRasterizationState = &rasterization, pMultisampleState = &multisample, pDepthStencilState = &depth,
                    pColorBlendState = &color, pDynamicState = &dynamicState, layout = kelvinPipelineLayout
                };
                VkResult status = api.vkCreateGraphicsPipeline(cache, info, out pipeline);
                if (status != VkResult.Success) { ErrorContext = $"Kelvin graphics pipeline: {status}."; return -2; }
            }
            return 0;
        }

        private void KelvinImageBarrier(VkImage image, VkImageAspectFlags aspect, ref VkImageLayout oldLayout, VkImageLayout newLayout)
        {
            var source = KelvinImageAccess(oldLayout);
            var destination = KelvinImageAccess(newLayout);
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = source.Stage, srcAccessMask = source.Access,
                dstStageMask = destination.Stage, dstAccessMask = destination.Access,
                oldLayout = oldLayout, newLayout = newLayout, srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                image = image, subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(surfaceCommand, &dependency);
            oldLayout = newLayout;
        }

        private static (VkPipelineStageFlags2 Stage, VkAccessFlags2 Access) KelvinImageAccess(VkImageLayout layout) => layout switch
        {
            VkImageLayout.Undefined => (VkPipelineStageFlags2.None, VkAccessFlags2.None),
            VkImageLayout.ColorAttachmentOptimal => (VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite),
            VkImageLayout.DepthStencilAttachmentOptimal => (VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests, VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite),
            VkImageLayout.TransferSrcOptimal => (VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead),
            VkImageLayout.TransferDstOptimal => (VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite),
            VkImageLayout.ShaderReadOnlyOptimal => (VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead),
            VkImageLayout.DepthStencilReadOnlyOptimal => (VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests | VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.ShaderSampledRead),
            _ => (VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite)
        };

        private bool surfaceComputeBound;
        private void BindSurfaceCompute()
        {
            if (surfaceComputeBound) return;
            surfaceComputeBound = true;
            api.vkCmdBindPipeline(surfaceCommand, VkPipelineBindPoint.Compute, surfacePipeline);
            VkDescriptorSet set = surfaceSlots[surfaceProducer].Descriptor;
            api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Compute, surfacePipelineLayout, 0, 1, &set, 0, null);
        }

        private void KelvinConvert(NV2A.SurfaceTransfer transfer, uint operation)
        {
            // Scratch is GPU-local and shared with the existing blit pipeline.
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            BindSurfaceCompute();
            transfer.Operation = operation;
            if (kelvinColorFormat == VkFormat.B8G8R8A8Unorm && (operation == 5 || operation == 6))
                transfer.Operation += 9; // BGRA conversion variants (14/15).
            api.vkCmdPushConstants(surfaceCommand, surfacePipelineLayout, VkShaderStageFlags.Compute | VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment,
                0, (uint)sizeof(NV2A.SurfaceTransfer), &transfer);
            api.vkCmdDispatch(surfaceCommand, (transfer.Width + 7) / 8, (transfer.Height + 7) / 8, 1);
            SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
        }

        private bool NativeColorCopy(in NV2A.SurfaceTransfer transfer, bool upload)
        {
            if (kelvinColorFormat != VkFormat.B8G8R8A8Unorm || (transfer.Value != 8 && (upload || transfer.Value != 5)) ||
                transfer.Destination.Pitch == 0 || (transfer.Destination.Pitch & 3) != 0 ||
                (!upload && retainedColorMask != uint.MaxValue)) return false;
            NV2A.Surface target = transfer.Destination;
            ResolveRect rect = !upload && !colorDirty.Empty ? colorDirty : new ResolveRect { Right=transfer.Width, Bottom=transfer.Height };
            ulong offset = target.Address + (ulong)(target.Y+rect.Y) * target.Pitch + (ulong)(target.X+rect.X) * 4;
            if ((offset & 3) != 0 || target.Pitch / 4 < transfer.Width) return false;
            var region = new VkBufferImageCopy
            {
                bufferOffset = offset, bufferRowLength = target.Pitch / 4,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageOffset = new VkOffset3D((int)rect.X,(int)rect.Y,0),
                imageExtent = new VkExtent3D(rect.Width, rect.Height, 1)
            };
            // Same authoritative UMA allocation, no CPU conversion, scratch copy,
            // or compute dispatch. The attachment layout transition remains ordered.
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
            VkImage copyImage = Enhanced ? nativeColorImage : kelvinColorImage;
            if (Enhanced)
            {
                KelvinImageBarrier(copyImage, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferDstOptimal);
                if (!upload)
                {
                    BlitColorResolveRectangle(copyImage, transfer.Width, transfer.Height, in rect);
                    KelvinImageBarrier(copyImage, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferSrcOptimal);
                }
            }
            if (upload) api.vkCmdCopyBufferToImage(surfaceCommand, surfaceBuffer, copyImage, VkImageLayout.TransferDstOptimal, 1, &region);
            else api.vkCmdCopyImageToBuffer(surfaceCommand, copyImage, VkImageLayout.TransferSrcOptimal, surfaceBuffer, 1, &region);
            if (Enhanced && upload)
            {
                KelvinImageBarrier(copyImage, VkImageAspectFlags.Color, ref nativeColorLayout, VkImageLayout.TransferSrcOptimal);
                ScaledAttachmentBlit(copyImage, kelvinColorImage, transfer.Width, transfer.Height, VkImageAspectFlags.Color, true);
            }
            SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            return true;
        }

        private bool NativeDepthCopy(in NV2A.SurfaceTransfer transfer, VkImage image, bool upload)
        {
            if (Enhanced || transfer.Alpha != 1 || transfer.Source.Bytes != 2 || transfer.Source.Pitch == 0 ||
                (transfer.Source.Pitch & 1) != 0 || transfer.Source.Pitch / 2 < transfer.Width) return false;
            NV2A.Surface target = transfer.Source;
            ulong offset = target.Address + (ulong)target.Y * target.Pitch + (ulong)target.X * 2;
            if ((offset & 3) != 0 || transfer.Height == 0 || transfer.Width == 0 ||
                offset + (ulong)(transfer.Height - 1) * target.Pitch + (ulong)transfer.Width * 2 > RAM.SIZE_RAM) return false;
            var region = new VkBufferImageCopy
            {
                bufferOffset = offset, bufferRowLength = target.Pitch / 2,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
                imageExtent = new VkExtent3D(transfer.Width, transfer.Height, 1)
            };
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
            if (upload) api.vkCmdCopyBufferToImage(surfaceCommand, surfaceBuffer, image, VkImageLayout.TransferDstOptimal, 1, &region);
            else api.vkCmdCopyImageToBuffer(surfaceCommand, image, VkImageLayout.TransferSrcOptimal, surfaceBuffer, 1, &region);
            SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            return true;
        }

        private static bool CombinedZetaFits(in NV2A.SurfaceTransfer transfer) =>
            transfer.Alpha == 2 && (ulong)transfer.Width * transfer.Height * 5 + 3 <= RAM.SIZE_RAM;

        private void KelvinZetaCopy(in NV2A.SurfaceTransfer transfer, VkImage image, bool upload)
        {
            var regions = stackalloc VkBufferImageCopy[2];
            regions[0] = new VkBufferImageCopy
            {
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Depth, 0, 0, 1),
                imageExtent = new VkExtent3D(transfer.Width, transfer.Height, 1)
            };
            regions[1] = new VkBufferImageCopy
            {
                bufferOffset = (ulong)transfer.Width * transfer.Height * 4,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Stencil, 0, 0, 1),
                imageExtent = regions[0].imageExtent
            };
            CopyAttachmentScratch(in transfer, image, DepthAspect(transfer.Alpha), upload, 2, regions);
        }

        private void KelvinAttachmentCopy(in NV2A.SurfaceTransfer transfer, VkImage image, VkImageAspectFlags aspect, bool upload)
        {
            var region = new VkBufferImageCopy
            {
                imageSubresource = new VkImageSubresourceLayers(aspect, 0, 0, 1),
                imageExtent = new VkExtent3D(transfer.Width, transfer.Height, 1)
            };
            CopyAttachmentScratch(in transfer, image, aspect, upload, 1, &region);
        }

        private NV2A.SurfaceTransfer retainedColor;
        // Native coordinates relative to the persistent attachment. Like the
        // GS resolve regions, clipping must not turn into a full-surface upload.
        private struct ResolveRect
        {
            internal uint X, Y, Right, Bottom;
            internal bool Empty => Right <= X || Bottom <= Y;
            internal uint Width => Right-X;
            internal uint Height => Bottom-Y;
            internal void Add(uint x, uint y, uint w, uint h)
            {
                if (w == 0 || h == 0) return;
                if (Empty) { X=x; Y=y; Right=x+w; Bottom=y+h; return; }
                X=Math.Min(X,x); Y=Math.Min(Y,y); Right=Math.Max(Right,x+w); Bottom=Math.Max(Bottom,y+h);
            }
        }
        private ResolveRect colorDirty, depthDirty;
        private uint retainedColorMask;
        private bool retainedColorValid, retainedColorScanoutOnly;
        private NV2A.SurfaceTransfer retainedDepth;
        private bool retainedDepthValid, retainedDepthWrite;
        private bool retainedDepthImported;
        private uint retainedStencilMask;
        private bool kelvinRendering, kelvinQueryActive;
        private NV2A.SurfaceTransfer renderingTransfer;
        private bool renderingColor;

        private void EndKelvinQuery()
        {
            if (!kelvinQueryActive) return;
            SurfaceSlot slot = surfaceSlots[surfaceProducer];
            api.vkCmdEndQuery(surfaceCommand, slot.Queries, slot.QueryCount++);
            kelvinQueryActive = false;
        }

        private void EndKelvinRendering()
        {
            if (!kelvinRendering) return;
            EndKelvinQuery();
            api.vkCmdEndRendering(surfaceCommand);
            kelvinRendering = false;
        }

        private static bool SameSurface(in NV2A.Surface a, in NV2A.Surface b) =>
            a.Address == b.Address && a.Pitch == b.Pitch && a.Bytes == b.Bytes &&
            a.LogWidth == b.LogWidth && a.LogHeight == b.LogHeight && a.X == b.X && a.Y == b.Y;

        private static SurfaceInterval SurfaceBounds(in NV2A.Surface surface, uint width, uint height)
        {
            // The guest decoder already validated every active surface.
            // Use its aligned, conservative range for alias decisions.
            NV2A.SurfaceRange(in surface, width, height, out uint start, out uint length);
            return new SurfaceInterval(start, start + length);
        }
        private static bool Overlaps(in SurfaceInterval a, uint address, uint length) =>
            length != 0 && a.Start < (ulong)address + length && address < a.End;

        // Clip registers describe the affected rectangle, not a new image.
        // Keep the owning surface's coordinate domain (including its pitch)
        // and use a scissor for the narrower draw, as the GS surface cache does.
        private static bool ContainsRaster(in NV2A.Surface owner, uint ownerWidth, uint ownerHeight,
            in NV2A.Surface draw, uint width, uint height, out uint x, out uint y)
        {
            x = y = 0;
            if (owner.Address != draw.Address || owner.Pitch != draw.Pitch || owner.Bytes != draw.Bytes ||
                owner.LogWidth != draw.LogWidth || owner.LogHeight != draw.LogHeight ||
                draw.X < owner.X || draw.Y < owner.Y) return false;
            x = draw.X - owner.X; y = draw.Y - owner.Y;
            return (ulong)x + width <= ownerWidth && (ulong)y + height <= ownerHeight;
        }

        private static bool MatchRasterDomain(in NV2A.SurfaceTransfer draw, uint colorMask, uint raster,
            in NV2A.SurfaceTransfer colorTarget, in NV2A.SurfaceTransfer depthTarget,
            out NV2A.SurfaceTransfer owner, out uint x, out uint y)
        {
            owner = draw; x = y = 0;
            bool color = colorMask != 0, depth = draw.Alpha != 0;
            uint w = 0, h = 0;
            if (color)
            {
                if (colorTarget.Value != draw.Value ||
                    !ExactColorAttachment(draw.Value, raster) ||
                    !ContainsRaster(in colorTarget.Destination, colorTarget.Width, colorTarget.Height,
                        in draw.Destination, draw.Width, draw.Height, out x, out y)) return false;
                owner.Destination = colorTarget.Destination;
                w = colorTarget.Width; h = colorTarget.Height;
            }
            if (depth)
            {
                if (depthTarget.Alpha != draw.Alpha ||
                    !ContainsRaster(in depthTarget.Source, depthTarget.Width, depthTarget.Height,
                        in draw.Source, draw.Width, draw.Height, out uint dx, out uint dy)) return false;
                if (color && (dx != x || dy != y || w != depthTarget.Width || h != depthTarget.Height)) return false;
                owner.Source = depthTarget.Source;
                if (!color)
                {
                    x = dx; y = dy; w = depthTarget.Width; h = depthTarget.Height;
                    // The vertex shader uses the color rectangle's origin even
                    // for depth-only draws. Move it by the same clip offset.
                    if (draw.Destination.X < x || draw.Destination.Y < y) return false;
                    owner.Destination.X -= x; owner.Destination.Y -= y;
                }
            }
            if (w == 0 || h == 0 || (x == 0 && y == 0 && w == draw.Width && h == draw.Height)) return false;
            if (color && depth)
            {
                SurfaceInterval c = SurfaceBounds(in owner.Destination, w, h);
                SurfaceInterval z = SurfaceBounds(in owner.Source, w, h);
                if (Overlaps(in c, z.Start, z.End-z.Start)) return false;
            }
            owner.Width = w; owner.Height = h;
            return true;
        }

        private bool RetainedRasterDomain(in NV2A.SurfaceTransfer draw, uint colorMask, uint raster,
            out NV2A.SurfaceTransfer owner, out uint x, out uint y)
        {
            owner = draw; x = y = 0;
            if (!Enhanced || (colorMask != 0 && !ExactColorAttachment(draw.Value, raster))) return false;
            bool color = colorMask != 0, depth = draw.Alpha != 0;
            if (!color && !depth) return false;
            // Most draws match the active attachments; never scan inactive targets
            // if the current rendering domain is already correct.
            if ((!color || (retainedColorValid && !retainedColorScanoutOnly)) &&
                (!depth || retainedDepthValid))
            {
                bool sameColor = !color || (retainedColor.Value == draw.Value && retainedColor.Width == draw.Width &&
                    retainedColor.Height == draw.Height && SameSurface(in retainedColor.Destination, in draw.Destination));
                bool sameDepth = !depth || SameDepthTarget(in retainedDepth, in draw);
                if (sameColor && sameDepth) return false;
                if (MatchRasterDomain(in draw, colorMask, raster, in retainedColor, in retainedDepth, out owner, out x, out y)) return true;
            }
            int colorCount = color ? enhancedColors.Length : 0;
            int depthCount = depth ? DepthCacheCount : 0;
            for (int c = -1; c < colorCount; c++)
            {
                if (color && (c < 0 ? !retainedColorValid || retainedColorScanoutOnly : !enhancedColors[c].Valid || enhancedColors[c].ScanoutOnly)) continue;
                NV2A.SurfaceTransfer ct = c < 0 ? retainedColor : enhancedColors[c].Transfer;
                if (color && (ct.Value != draw.Value || !ContainsRaster(in ct.Destination, ct.Width, ct.Height,
                    in draw.Destination, draw.Width, draw.Height, out _, out _))) continue;
                for (int z = -1; z < depthCount; z++)
                {
                    if (c < 0 && z < 0) continue;
                    if (depth && (z < 0 ? !retainedDepthValid : !enhancedDepth[draw.Alpha, z].Valid)) continue;
                    NV2A.SurfaceTransfer zt = z < 0 ? retainedDepth : enhancedDepth[draw.Alpha, z].Transfer;
                    if (MatchRasterDomain(in draw, colorMask, raster, in ct, in zt, out owner, out x, out y)) return true;
                }
            }
            owner = draw; x = y = 0; return false;
        }

        // Eight-bit color channels are already represented exactly by the
        // native attachment. XRGB can also stay resident while alpha writes
        // are disabled: its imported alpha is one and remains one for blending.
        private static bool ExactColorAttachment(uint format, uint raster) =>
            format == 8 || ((format is 4 or 5) && (raster & (1u << 26)) == 0);

        private bool CanRetainColor(in NV2A.SurfaceTransfer transfer, uint colorMask, uint raster, bool defer565)
        {
            if (!retainedColorValid || (retainedColorScanoutOnly && !defer565) || transfer.Width != retainedColor.Width || transfer.Height != retainedColor.Height) return false;
            if (colorMask != 0 && ((!ExactColorAttachment(transfer.Value, raster) && !defer565) ||
                transfer.Value != retainedColor.Value || !SameSurface(in transfer.Destination, in retainedColor.Destination))) return false;
            SurfaceInterval bounds = SurfaceBounds(in retainedColor.Destination, retainedColor.Width, retainedColor.Height);
            if (transfer.Alpha != 0)
            {
                SurfaceInterval depth = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
                if (Overlaps(in bounds, depth.Start, depth.End - depth.Start)) return false;
            }
            return true;
        }

        private bool DrawReadsSurface(in NV2A.SurfaceTransfer transfer, in SurfaceInterval bounds)
        {
            uint[] words = BatchDrawState;
            int start = (int)transfer.Mask;
            if (words[start + 1] == 0)
                for (int i = 0; i < 16; i++)
                {
                    int entry = start + 16 + i * 4;
                    if (Overlaps(in bounds, words[entry + 1], words[entry + 3])) return true;
                }
            for (int i = 0; i < 4; i++)
            {
                int entry = start + NV2A.DrawTextures + i * 16;
                if (Overlaps(in bounds, words[entry], words[entry + 5]) ||
                    Overlaps(in bounds, words[entry + 8], words[entry + 9] * 4)) return true;
            }
            return false;
        }

        private bool CanRetainDepth(in NV2A.SurfaceTransfer transfer, uint colorMask)
        {
            if (!retainedDepthValid || transfer.Alpha == 0 || transfer.Alpha != retainedDepth.Alpha ||
                transfer.Width != retainedDepth.Width || transfer.Height != retainedDepth.Height ||
                !SameSurface(in transfer.Source, in retainedDepth.Source)) return false;
            SurfaceInterval bounds = SurfaceBounds(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height);
            if (colorMask != 0)
            {
                SurfaceInterval color = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
                if (Overlaps(in bounds, color.Start, color.End - color.Start)) return false;
            }
            // A shader reading packed UMA needs a resolve, not destruction of
            // the enhanced depth attachment. ExecuteKelvinDraw orders that read.
            return true;
        }

        private static bool ComputeTouchesSurface(in NV2A.SurfaceTransfer transfer, in SurfaceInterval bounds)
        {
            SurfaceInterval destination = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
            if (Overlaps(in bounds, destination.Start, destination.End - destination.Start)) return true;
            if (transfer.Operation is 0 or 5 or 7) return false;
            SurfaceInterval source = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
            return Overlaps(in bounds, source.Start, source.End - source.Start);
        }

        private void FlushKelvinComputeDependencies(in NV2A.SurfaceTransfer transfer, bool preserve = true)
        {
            EndKelvinRendering();
            SurfaceInterval destination = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
            int retained = -2, source = -2;
            uint dx = 0, dy = 0, sx = 0, sy = 0;
            if (Enhanced && preserve)
                retained = EnhancedWriteTarget(in transfer, in destination, out source, out dx, out dy, out sx, out sy);
            if (retainedColorValid)
            {
                SurfaceInterval bounds = SurfaceBounds(in retainedColor.Destination, retainedColor.Width, retainedColor.Height);
                if (ComputeTouchesSurface(in transfer, in bounds))
                {
                    if (retained == -1 && transfer.Operation == 0 && dx == 0 && dy == 0 &&
                        transfer.Width == retainedColor.Width && transfer.Height == retainedColor.Height)
                        retainedColorMask = 0; // The ordered native clear replaces every pixel.
                    FlushKelvinColor(keep: Enhanced && (retained == -1 || !Overlaps(in bounds, destination.Start, destination.End - destination.Start)));
                }
            }
            if (retainedDepthValid)
            {
                SurfaceInterval bounds = SurfaceBounds(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height);
                if (ComputeTouchesSurface(in transfer, in bounds))
                    FlushKelvinDepth(keep: !Overlaps(in bounds, destination.Start, destination.End - destination.Start));
            }
            if (Enhanced)
            {
                InvalidateEnhancedColorWrites(in destination, retained);
                InvalidateEnhancedDepthWrites(in destination);
                if (retained != -2)
                    UpdateEnhancedWrite(in transfer, retained, source, dx, dy, sx, sy);
                else if (preserve)
                    PreserveEnhancedBlit(in transfer);
            }
        }

        private bool ClearRetainedColor(in NV2A.SurfaceTransfer clear)
        {
            if (clear.Operation != 0 || !retainedColorValid || retainedColorScanoutOnly ||
                retainedColor.Value is not (4 or 5 or 8) || clear.Alpha != (0x100u | retainedColor.Value) ||
                clear.Mask == 0 || clear.Width == 0 || clear.Height == 0)
                return false;
            // A clear of some channels (whole bytes of A8R8G8B8) stays in the scaled image
            // too; resolving it through guest memory would bring the attachment back at
            // native resolution. X8R8G8B8 keeps its imported alpha of one.
            int components = clear.Mask == uint.MaxValue ? 15 : retainedColor.Value == 8 ? ClearComponents(clear.Mask) : -1;
            if (components <= 0) return false;
            NV2A.Surface target = retainedColor.Destination, rect = clear.Destination;
            if (rect.Address != target.Address || rect.Pitch != target.Pitch || rect.Bytes != target.Bytes ||
                rect.LogWidth != target.LogWidth || rect.LogHeight != target.LogHeight || rect.X < target.X || rect.Y < target.Y)
                return false;
            uint x = rect.X - target.X, y = rect.Y - target.Y;
            if ((ulong)x + clear.Width > retainedColor.Width || (ulong)y + clear.Height > retainedColor.Height) return false;
            SurfaceInterval bounds = SurfaceBounds(in target, retainedColor.Width, retainedColor.Height);
            if (retainedDepthValid)
            {
                SurfaceInterval depth = SurfaceBounds(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height);
                if (Overlaps(in bounds, depth.Start, depth.End - depth.Start)) return false;
            }
            InvalidateEnhancedColorWrites(in bounds);
            InvalidateEnhancedDepthWrites(in bounds);
            uint left = ScaledBoundary(x, retainedColor.Width), right = ScaledBoundary(x + clear.Width, retainedColor.Width);
            uint top = ScaledBoundary(y, retainedColor.Height), bottom = ScaledBoundary(y + clear.Height, retainedColor.Height);
            if (components != 15)
            {
                EndKelvinRendering();
                RecordMaskedClear(components, clear.Value, left, top, right, bottom);
                retainedColorMask |= clear.Mask;
                colorDirty.Add(x, y, clear.Width, clear.Height);
                MarkResidentColor();
                return true;
            }
            bool opened = !kelvinRendering || !renderingColor || renderingTransfer.Width != retainedColor.Width ||
                renderingTransfer.Height != retainedColor.Height;
            if (opened)
            {
                EndKelvinRendering();
                KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.ColorAttachmentOptimal);
                var attachment = new VkRenderingAttachmentInfo
                {
                    imageView = kelvinColorView, imageLayout = kelvinColorLayout,
                    loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
                };
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D(0, 0, Scaled(retainedColor.Width), Scaled(retainedColor.Height)), layerCount = 1,
                    colorAttachmentCount = 1, pColorAttachments = &attachment
                };
                api.vkCmdBeginRendering(surfaceCommand, &rendering);
                Interlocked.Increment(ref renderingScopes);
            }
            else EndKelvinQuery();
            var command = new VkClearAttachment
            {
                aspectMask = VkImageAspectFlags.Color, colorAttachment = 0,
                clearValue = new VkClearValue(((clear.Value >> 16) & 255u) / 255f, ((clear.Value >> 8) & 255u) / 255f,
                    (clear.Value & 255u) / 255f, retainedColor.Value is 4 or 5 ? 1f : (clear.Value >> 24) / 255f)
            };
            var area = new VkClearRect
            {
                rect = new VkRect2D((int)left, (int)top, right - left, bottom - top), baseArrayLayer = 0, layerCount = 1
            };
            api.vkCmdClearAttachments(surfaceCommand, 1, &command, 1, &area);
            if (opened) api.vkCmdEndRendering(surfaceCommand);
            retainedColorMask = uint.MaxValue;
            colorDirty.Add(x,y,clear.Width,clear.Height);
            MarkResidentColor();
            return true;
        }

        private bool ClearRetainedDepth(in NV2A.SurfaceTransfer clear)
        {
            if (clear.Operation != 0 || clear.Alpha is not (1 or 2) || !retainedDepthValid || clear.Alpha != retainedDepth.Alpha)
                return false;
            uint format = clear.Alpha;
            NV2A.Surface target = retainedDepth.Source, rect = clear.Destination;
            if (rect.Address != target.Address || rect.Pitch != target.Pitch || rect.Bytes != target.Bytes ||
                rect.LogWidth != target.LogWidth || rect.LogHeight != target.LogHeight || rect.X < target.X || rect.Y < target.Y)
                return false;
            uint x = rect.X - target.X, y = rect.Y - target.Y;
            if (clear.Width == 0 || clear.Height == 0 || (ulong)x + clear.Width > retainedDepth.Width ||
                (ulong)y + clear.Height > retainedDepth.Height) return false;
            bool depth = format == 1 ? clear.Mask == 0xFFFFu : (clear.Mask & 0xFFFFFF00u) == 0xFFFFFF00u;
            bool stencil = format == 2 && (clear.Mask & 255u) == 255u;
            uint supported = (depth ? (format == 1 ? 0xFFFFu : 0xFFFFFF00u) : 0u) | (stencil ? 255u : 0u);
            if (supported == 0 || clear.Mask != supported) return false;
            SurfaceInterval bounds = SurfaceBounds(in target, retainedDepth.Width, retainedDepth.Height);
            if (retainedColorValid)
            {
                SurfaceInterval color = SurfaceBounds(in retainedColor.Destination, retainedColor.Width, retainedColor.Height);
                if (Overlaps(in bounds, color.Start, color.End - color.Start)) return false;
            }
            InvalidateEnhancedColorWrites(in bounds);
            InvalidateEnhancedDepthWrites(in bounds);
            uint left = ScaledBoundary(x, retainedDepth.Width), right = ScaledBoundary(x + clear.Width, retainedDepth.Width);
            uint top = ScaledBoundary(y, retainedDepth.Height), bottom = ScaledBoundary(y + clear.Height, retainedDepth.Height);
            bool opened = !kelvinRendering || renderingTransfer.Alpha != format ||
                renderingTransfer.Width != retainedDepth.Width || renderingTransfer.Height != retainedDepth.Height ||
                !SameSurface(in renderingTransfer.Source, in target);
            if (opened)
            {
                EndKelvinRendering();
                KelvinImageBarrier(kelvinDepthImages[format], DepthAspect(format), ref kelvinDepthLayouts[format], VkImageLayout.DepthStencilAttachmentOptimal);
                var attachment = new VkRenderingAttachmentInfo
                {
                    imageView = kelvinDepthViews[format], imageLayout = kelvinDepthLayouts[format],
                    loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
                };
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D(0, 0, Scaled(retainedDepth.Width), Scaled(retainedDepth.Height)), layerCount = 1,
                    pDepthAttachment = &attachment, pStencilAttachment = format == 2 ? &attachment : null
                };
                api.vkCmdBeginRendering(surfaceCommand, &rendering);
                Interlocked.Increment(ref renderingScopes);
            }
            else EndKelvinQuery();
            uint z = format == 1 ? clear.Value & 0xFFFFu : clear.Value >> 8;
            float value = format == 1 ? z / 65535f : z / 16777215f;
            if (format == 2 && kelvinZ24Format == VkFormat.D32SfloatS8Uint)
                value = BitConverter.UInt32BitsToSingle(BitConverter.SingleToUInt32Bits(z * (1f / 16777216f)) + (z != 0 ? 1u : 0u));
            var command = new VkClearAttachment
            {
                aspectMask = (depth ? VkImageAspectFlags.Depth : (VkImageAspectFlags)0) |
                    (stencil ? VkImageAspectFlags.Stencil : (VkImageAspectFlags)0),
                clearValue = new VkClearValue(value, clear.Value & 255u)
            };
            var area = new VkClearRect
            {
                rect = new VkRect2D((int)left, (int)top, right - left, bottom - top), baseArrayLayer = 0, layerCount = 1
            };
            api.vkCmdClearAttachments(surfaceCommand, 1, &command, 1, &area);
            if (opened) api.vkCmdEndRendering(surfaceCommand);
            retainedDepthWrite |= depth;
            if (depth && clear.Width == retainedDepth.Width && clear.Height == retainedDepth.Height)
                retainedDepthImported = false;
            if (stencil) retainedStencilMask |= 255u;
            depthDirty.Add(x,y,clear.Width,clear.Height);
            return true;
        }

        private void FlushKelvinDepth(bool keep = false)
        {
            if (!retainedDepthValid) return;
            EndKelvinRendering();
            if (retainedDepthWrite || retainedStencilMask != 0)
            {
                uint format = retainedDepth.Alpha;
                VkImage image = kelvinDepthImages[format];
                if (Enhanced && depthSampleSupported[format])
                    ResolveSampledDepth(in retainedDepth, retainedDepthWrite, retainedStencilMask, in depthDirty);
                else
                {
                KelvinImageBarrier(image, DepthAspect(format), ref kelvinDepthLayouts[format], VkImageLayout.TransferSrcOptimal);
                if (Enhanced) ScaledDepthTransfer(in retainedDepth, image, false, retainedDepthWrite, retainedStencilMask);
                else if (retainedDepthWrite && NativeDepthCopy(in retainedDepth, image, false)) { }
                else if (retainedDepthWrite && retainedStencilMask != 0 && CombinedZetaFits(in retainedDepth))
                {
                    KelvinZetaCopy(in retainedDepth, image, false);
                    NV2A.SurfaceTransfer resolve = retainedDepth;
                    resolve.Mask = retainedStencilMask;
                    KelvinConvert(resolve, kelvinZ24Format == VkFormat.D32SfloatS8Uint ? 19u : 17u);
                }
                else
                {
                    if (retainedDepthWrite)
                    {
                        KelvinAttachmentCopy(in retainedDepth, image, VkImageAspectFlags.Depth, false);
                        KelvinConvert(retainedDepth, format == 2 && kelvinZ24Format == VkFormat.D32SfloatS8Uint ? 12u : 8u);
                    }
                    if (retainedStencilMask != 0)
                    {
                        KelvinAttachmentCopy(in retainedDepth, image, VkImageAspectFlags.Stencil, false);
                        NV2A.SurfaceTransfer resolve = retainedDepth;
                        resolve.Mask = retainedStencilMask;
                        KelvinConvert(resolve, 10);
                    }
                }
                }
                Interlocked.Increment(ref depthResolves);
                SurfaceInterval written = SurfaceBounds(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height);
                GuestMemoryWritten(written.Start, written.End);
            }
            retainedDepthWrite = false;
            retainedStencilMask = 0;
            depthDirty = default;
            if (!keep) { retainedDepthValid = false; DropDepthWatch(); }
        }

        private void FlushKelvinColor(bool keep = false)
        {
            if (retainedColorMask != 0)
            {
                EndKelvinRendering();
                if (!ResolveSampledColor())
                {
                    KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.TransferSrcOptimal);
                    if (!NativeColorCopy(in retainedColor, false))
                    {
                        // Native and ambiguous nearest-sample ties keep the established transfer path.
                        NV2A.SurfaceTransfer resolve = retainedColor;
                        ResolveRect rect = colorDirty.Empty ? new ResolveRect { Right = resolve.Width, Bottom = resolve.Height } : colorDirty;
                        CopyColorResolveScratch(in resolve, in rect);
                        resolve.Width = rect.Width; resolve.Height = rect.Height;
                        resolve.Destination.X += rect.X; resolve.Destination.Y += rect.Y;
                        resolve.Mask = retainedColorMask;
                        KelvinConvert(resolve, 6);
                    }
                }
                Interlocked.Increment(ref colorResolves);
                SurfaceInterval written = SurfaceBounds(in retainedColor.Destination, retainedColor.Width, retainedColor.Height);
                GuestMemoryWritten(written.Start, written.End);
                retainedColorMask = 0;
            }
            colorDirty = default;
            // A resolve does not destroy the attachment. Within this command
            // buffer, feedback reads can consume the published UMA while the
            // next draw continues using the identical native color image.
            // Actual alias writes, target changes and dirty host-page watches
            // invalidate it. A submission boundary alone no longer discards it.
            if (!keep) { retainedColorValid = retainedColorScanoutOnly = false; DropColorWatch(); }
        }

        // Only fold a complete, immediately preceding clear of the exact
        // attachment. No framebuffer read, intervening command, partial mask,
        // aliased target or quantized color format may use this path.
        private bool FoldAttachmentClears(ReadOnlySpan<NV2A.SurfaceTransfer> clears,
            in NV2A.SurfaceTransfer draw, out uint flags, out uint color, out uint zeta)
        {
            flags = color = zeta = 0;
            if (draw.Operation != 4) return false;
            uint[] words = BatchDrawState;
            int start = (int)draw.Mask;
            uint raster = words[start + NV2A.DrawRasterRegisters + (0x194C - 0x1800) / 4];
            if (draw.Value is 4 or 5) raster &= ~(1u << 26);
            if (RetainedRasterDomain(in draw, words[start + 11], raster, out _, out _, out _)) return false;
            // Even if the other attachment is incompatible, a folded clear
            // cannot discard an entire larger resident image for a subrectangle.
            if (Enhanced && retainedColorValid && retainedColor.Value == draw.Value &&
                ContainsRaster(in retainedColor.Destination, retainedColor.Width, retainedColor.Height,
                    in draw.Destination, draw.Width, draw.Height, out _, out _) &&
                (draw.Width != retainedColor.Width || draw.Height != retainedColor.Height)) return false;
            if (Enhanced && retainedDepthValid && retainedDepth.Alpha == draw.Alpha &&
                ContainsRaster(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height,
                    in draw.Source, draw.Width, draw.Height, out _, out _) &&
                (draw.Width != retainedDepth.Width || draw.Height != retainedDepth.Height)) return false;
            if (Enhanced)
            {
                foreach (ref readonly EnhancedColor entry in enhancedColors.AsSpan())
                    if (entry.Valid && entry.Transfer.Value == draw.Value &&
                        (draw.Width != entry.Transfer.Width || draw.Height != entry.Transfer.Height) &&
                        ContainsRaster(in entry.Transfer.Destination, entry.Transfer.Width, entry.Transfer.Height,
                            in draw.Destination, draw.Width, draw.Height, out _, out _)) return false;
                if (draw.Alpha != 0)
                    for (int i = 0; i < DepthCacheCount; i++)
                    {
                        ref EnhancedDepth entry = ref enhancedDepth[draw.Alpha, i];
                        if (entry.Valid && (draw.Width != entry.Transfer.Width || draw.Height != entry.Transfer.Height) &&
                            ContainsRaster(in entry.Transfer.Source, entry.Transfer.Width, entry.Transfer.Height,
                                in draw.Source, draw.Width, draw.Height, out _, out _)) return false;
                    }
            }
            uint count = words[start + 2];
            if (count == 0 || (words[start] == 3 && count < 2) ||
                (words[start] == 8 && count < 4) || (words[start] == 9 && count < 4)) return false;
            bool hasColor = words[start + 11] != 0;
            if (hasColor && draw.Alpha != 0)
            {
                SurfaceInterval colorBounds = SurfaceBounds(in draw.Destination, draw.Width, draw.Height);
                SurfaceInterval depthBounds = SurfaceBounds(in draw.Source, draw.Width, draw.Height);
                if (Overlaps(in colorBounds, depthBounds.Start, depthBounds.End - depthBounds.Start)) return false;
            }
            foreach (ref readonly NV2A.SurfaceTransfer clear in clears)
            {
                if (clear.Operation != 0 || clear.Width != draw.Width || clear.Height != draw.Height) return false;
                uint flag;
                if (clear.Alpha == (0x100u | draw.Value) && hasColor && (draw.Value is 4 or 5 or 8) && clear.Mask == uint.MaxValue &&
                    SameSurface(in clear.Destination, in draw.Destination))
                { flag = 1; color = clear.Value; }
                else if (clear.Alpha == draw.Alpha && (draw.Alpha == 1 && clear.Mask == 0xFFFF || draw.Alpha == 2 && clear.Mask == uint.MaxValue) &&
                    SameSurface(in clear.Destination, in draw.Source))
                { flag = 2; zeta = draw.Alpha == 1 ? clear.Value & 0xFFFF : clear.Value; }
                else return false;
                if ((flags & flag) != 0) return false;
                SurfaceInterval bounds = SurfaceBounds(in clear.Destination, clear.Width, clear.Height);
                if (DrawReadsSurface(in draw, in bounds)) return false;
                flags |= flag;
            }
            return flags != 0;
        }

        private int ExecuteKelvinDraw(NV2A.SurfaceTransfer transfer, uint clearFlags = 0,
            uint clearColor = 0, uint clearZeta = 0)
        {
            uint[] words = BatchDrawState;
            int start = (int)transfer.Mask;
            uint primitive = words[start], count = words[start + 2];
            count = primitive switch
            {
                3 => count > 1 ? count + 1 : 0,
                8 => count / 4 * 6,
                9 => count >= 4 ? (count / 2 - 1) * 6 : 0,
                _ => count
            };
            if (count == 0) return 0;
            VkPrimitiveTopology topology = primitive switch
            {
                1 => VkPrimitiveTopology.PointList, 2 => VkPrimitiveTopology.LineList,
                3 or 4 => VkPrimitiveTopology.LineStrip, 6 => VkPrimitiveTopology.TriangleStrip,
                7 or 10 => VkPrimitiveTopology.TriangleFan, _ => VkPrimitiveTopology.TriangleList
            };
            int registers = start + NV2A.DrawRasterRegisters - 0x1800 / 4;
            uint raster = words[registers + 0x194C / 4], blendState = words[registers + 0x1804 / 4];
            uint stencil = words[registers + 0x1950 / 4], ops = words[registers + 0x1954 / 4], control = words[registers + 0x1990 / 4];
            uint colorMask = words[start + 11], stencilMask = words[start + 13];
            // XRGB has no writable guest alpha. Keep the imported alpha at one
            // across draws, including blends that read destination alpha.
            if (colorMask == 0) raster &= ~(15u << 26);
            else if (transfer.Value is 3 or 4 or 5) raster &= ~(1u << 26);
            uint depthFormat = transfer.Alpha;
            uint topologyClass = unrestrictedTopology || topology == VkPrimitiveTopology.PointList ? 0u :
                topology == VkPrimitiveTopology.LineList || topology == VkPrimitiveTopology.LineStrip ? 1u : 2u;
            // RGB565 full RGB writes without blend/logic do not consume the previous
            // destination value. Retain enhanced samples across these draws; native
            // packing remains ordered at every actual guest-memory dependency.
            bool defer565 = Enhanced && transfer.Value == 3 && colorMask == 0xffffu && (blendState & 0x10008u) == 0;
            bool depthWrite = words[start + 12] != 0;
            bool clearColorAttachment = (clearFlags & 1) != 0, clearDepthAttachment = (clearFlags & 2) != 0;
            uint clipWidth = transfer.Width, clipHeight = transfer.Height, clipX = 0, clipY = 0;
            if (!clearColorAttachment && !clearDepthAttachment &&
                RetainedRasterDomain(in transfer, colorMask, raster, out NV2A.SurfaceTransfer domain, out clipX, out clipY))
            {
                transfer = domain;
                SelectEnhancedColor(in transfer, colorMask, false, defer565);
                if (SelectEnhancedDepth(in transfer) < 0) return -2;
            }
            else
            {
                clipX = clipY = 0;
                SelectEnhancedColor(in transfer, colorMask, clearColorAttachment, defer565);
                if (SelectEnhancedDepth(in transfer) < 0) return -2;
            }
            if (Enhanced)
            {
                if (colorMask != 0)
                {
                    SurfaceInterval colorBounds = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
                    InvalidateEnhancedColorWrites(in colorBounds);
                    InvalidateEnhancedDepthWrites(in colorBounds);
                }
                if (transfer.Alpha != 0 && (depthWrite || stencilMask != 0 || clearDepthAttachment))
                {
                    SurfaceInterval depthBounds = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
                    InvalidateEnhancedColorWrites(in depthBounds);
                    InvalidateEnhancedDepthWrites(in depthBounds);
                }
            }
            bool reuseColor = colorMask != 0 && !clearColorAttachment && CanRetainColor(in transfer, colorMask, raster, defer565);
            bool keepUnusedColor = colorMask == 0 && retainedColorValid;
            if (keepUnusedColor && transfer.Alpha != 0)
            {
                SurfaceInterval color = SurfaceBounds(in retainedColor.Destination, retainedColor.Width, retainedColor.Height);
                SurfaceInterval depth = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
                keepUnusedColor = !Overlaps(in color, depth.Start, depth.End - depth.Start);
            }
            if ((reuseColor || keepUnusedColor) && retainedColorMask != 0)
            {
                SurfaceInterval colorBounds = SurfaceBounds(in retainedColor.Destination, retainedColor.Width, retainedColor.Height);
                if (DrawReadsSurface(in transfer, in colorBounds)) FlushKelvinColor(keep: true);
            }
            bool reuseDepth = !clearDepthAttachment && CanRetainDepth(in transfer, colorMask);
            if (reuseDepth && (retainedDepthWrite || retainedStencilMask != 0))
            {
                SurfaceInterval bounds = SurfaceBounds(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height);
                if (DrawReadsSurface(in transfer, in bounds)) FlushKelvinDepth(keep: true);
            }
            bool keepUnusedDepth = transfer.Alpha == 0 && retainedDepthValid;
            if (keepUnusedDepth)
            {
                SurfaceInterval bounds = SurfaceBounds(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height);
                if (colorMask != 0)
                {
                    SurfaceInterval target = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
                    keepUnusedDepth = !Overlaps(in bounds, target.Start, target.End - target.Start);
                }
                if (keepUnusedDepth && (retainedDepthWrite || retainedStencilMask != 0) && DrawReadsSurface(in transfer, in bounds))
                    FlushKelvinDepth(keep: true);
            }
            // A depth/stencil-disabled draw does not change the attachment.
            // Keep a compatible bound depth image, but keep all guest depth
            // and stencil tests/writes disabled. No shader variants or guesses
            // about fragment depth/discard behavior are involved.
            // A texture this batch writes is decoded at its use, outside rendering.
            if (kelvinRendering && OrderedDecodePending(start, colorMask != 0)) EndKelvinRendering();
            bool sameExtent = kelvinRendering && transfer.Width == renderingTransfer.Width &&
                transfer.Height == renderingTransfer.Height;
            bool keepDepthScope = sameExtent && transfer.Alpha == 0 && keepUnusedDepth &&
                renderingTransfer.Alpha != 0 && SameDepthTarget(in retainedDepth, in renderingTransfer);
            bool depthMatches = sameExtent && (keepDepthScope ||
                (transfer.Alpha == renderingTransfer.Alpha && (transfer.Alpha == 0 || reuseDepth)));
            bool useColor = colorMask != 0;
            bool keepColorScope = !useColor && depthMatches && renderingColor && keepUnusedColor &&
                !clearColorAttachment && !clearDepthAttachment && !DrawReadsSurface(in transfer, in colorWatch);
            useColor |= keepColorScope;
            bool sameRendering = depthMatches && renderingColor == useColor &&
                (!useColor || reuseColor || keepColorScope) && !clearColorAttachment && !clearDepthAttachment;
            // Pipeline compatibility uses the physically bound attachments.
            // Dynamic depth/stencil state below continues to use guest depthFormat.
            uint pipelineDepthFormat = sameRendering && keepDepthScope ? renderingTransfer.Alpha : depthFormat;
            uint outputKey = useColor ? KelvinOutputKey(blendState, raster >> 26) : NoColorAttachment;
            uint pipelineKey = outputKey | (pipelineDepthFormat << 21) | (topologyClass << 23);
            if (!kelvinPipelines.TryGetValue(pipelineKey, out VkPipeline pipeline))
            {
                ErrorContext = $"Xbox NV2A missing initialized pipeline {pipelineKey:X8}.";
                return -2;
            }
            if (!sameRendering)
            {
                EndKelvinRendering();
                if (!reuseColor && !keepUnusedColor) FlushKelvinColor();
                if (!reuseDepth && !keepUnusedDepth) FlushKelvinDepth();
                RecordOrderedDecodes(start, useColor); // after every resolve this draw observes
                if (colorMask != 0 && !reuseColor) WatchColor(in transfer);
                if (transfer.Alpha != 0 && !reuseDepth) WatchDepth(in transfer);
                if (colorMask != 0 && !reuseColor && !clearColorAttachment)
                {
                    Interlocked.Increment(ref colorImports);
                    KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.TransferDstOptimal);
                    if (!NativeColorCopy(in transfer, true))
                    {
                        KelvinConvert(transfer, 5);
                        KelvinAttachmentCopy(in transfer, kelvinColorImage, VkImageAspectFlags.Color, true);
                    }
                }
                if (useColor)
                    KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.ColorAttachmentOptimal);
                else if (Enhanced && kelvinColorImage != VkImage.Null)
                    KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.ShaderReadOnlyOptimal);
                uint format = transfer.Alpha;
                if (format != 0)
                {
                    VkImage image = kelvinDepthImages[format];
                    VkImageAspectFlags aspects = DepthAspect(format);
                    if (!reuseDepth) retainedDepthImported = !clearDepthAttachment;
                    if (!reuseDepth && !clearDepthAttachment)
                    {
                        Interlocked.Increment(ref depthImports);
                        KelvinImageBarrier(image, aspects, ref kelvinDepthLayouts[format], VkImageLayout.TransferDstOptimal);
                        if (Enhanced) ScaledDepthTransfer(in transfer, image, true, true, format == 2 ? 255u : 0u);
                        else if (NativeDepthCopy(in transfer, image, true)) { }
                        else if (CombinedZetaFits(in transfer))
                        {
                            KelvinConvert(transfer, kelvinZ24Format == VkFormat.D32SfloatS8Uint ? 18u : 16u);
                            KelvinZetaCopy(in transfer, image, true);
                        }
                        else
                        {
                            KelvinConvert(transfer, format == 2 && kelvinZ24Format == VkFormat.D32SfloatS8Uint ? 11u : 7u);
                            KelvinAttachmentCopy(in transfer, image, VkImageAspectFlags.Depth, true);
                            if (format == 2)
                            {
                                KelvinConvert(transfer, 9);
                                KelvinAttachmentCopy(in transfer, image, VkImageAspectFlags.Stencil, true);
                            }
                        }
                    }
                    KelvinImageBarrier(image, aspects, ref kelvinDepthLayouts[format], VkImageLayout.DepthStencilAttachmentOptimal);
                }
                var color = new VkRenderingAttachmentInfo
                {
                    // A null dynamic-rendering attachment discards shader color
                    // output without discarding the actual resident color image.
                    imageView = useColor ? kelvinColorView : VkImageView.Null,
                    imageLayout = useColor ? kelvinColorLayout : VkImageLayout.Undefined,
                    loadOp = clearColorAttachment ? VkAttachmentLoadOp.Clear : useColor ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.DontCare,
                    storeOp = useColor ? VkAttachmentStoreOp.Store : VkAttachmentStoreOp.DontCare,
                    clearValue = new VkClearValue(((clearColor >> 16) & 255) / 255f,
                        ((clearColor >> 8) & 255) / 255f, (clearColor & 255) / 255f,
                        transfer.Value is 4 or 5 ? 1f : (clearColor >> 24) / 255f)
                };
                float clearDepth = format == 1 ? clearZeta / 65535f : (clearZeta >> 8) / 16777215f;
                if (clearDepthAttachment && format == 2 && kelvinZ24Format == VkFormat.D32SfloatS8Uint)
                {
                    uint z = clearZeta >> 8;
                    clearDepth = BitConverter.UInt32BitsToSingle(BitConverter.SingleToUInt32Bits(z * (1f / 16777216f)) + (z != 0 ? 1u : 0u));
                }
                var depth = new VkRenderingAttachmentInfo
                {
                    imageView = kelvinDepthViews[format], imageLayout = kelvinDepthLayouts[format],
                    loadOp = clearDepthAttachment ? VkAttachmentLoadOp.Clear : VkAttachmentLoadOp.Load,
                    storeOp = VkAttachmentStoreOp.Store,
                    clearValue = new VkClearValue(clearDepth, format == 2 ? clearZeta & 255u : 0u)
                };
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D(0, 0, Scaled(transfer.Width), Scaled(transfer.Height)), layerCount = 1,
                    colorAttachmentCount = 1, pColorAttachments = &color,
                    pDepthAttachment = format != 0 ? &depth : null,
                    pStencilAttachment = format == 2 ? &depth : null
                };
                api.vkCmdBeginRendering(surfaceCommand, &rendering);
                kelvinRendering = true;
                renderingTransfer = transfer;
                renderingColor = useColor;
                Interlocked.Increment(ref renderingScopes);
            }
            BindEnhancedTextures(useColor);
            NV2A.SurfaceTransfer rasterTransfer = transfer;
            uint physicalWidth = Scaled(transfer.Width), physicalHeight = Scaled(transfer.Height);
            if (Enhanced) rasterTransfer.Operation = physicalWidth | (physicalHeight << 16);
            KelvinRasterPush rasterPush = new KelvinRasterPush { Transfer = rasterTransfer };
            CaptureDecodedTextures(&rasterPush, start);
            if (Enhanced) CaptureEnhancedTextures(&rasterPush, start, useColor);
            DropStaleDecodes(&rasterPush, start);
            // The cheapest pixel shader variant that covers this draw.
            // (Rare key classes only have the full variant 0, looked up above.)
            if (kelvinPipelines.TryGetValue(pipelineKey | (KelvinShaderVariant(start, &rasterPush) << KelvinVariantShift), out VkPipeline variantPipeline))
                pipeline = variantPipeline;
            if (kelvinBoundPipeline != pipeline)
            {
                // All Kelvin pipelines share the same descriptor set and layout.
                // Graphics and compute descriptor bindings are independent.
                if (kelvinBoundPipeline == VkPipeline.Null)
                {
                    VkDescriptorSet set = surfaceSlots[surfaceProducer].Descriptor;
                    api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Graphics, kelvinPipelineLayout, 0, 1, &set, 0, null);
                    VkDescriptorSet decodedSet = decodedSets[surfaceProducer];
                    api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Graphics, kelvinPipelineLayout, 2, 1, &decodedSet, 0, null);
                }
                api.vkCmdBindPipeline(surfaceCommand, VkPipelineBindPoint.Graphics, pipeline);
                kelvinBoundPipeline = pipeline;
            }
            if (!kelvinTopologyValid || kelvinTopology != topology)
            {
                api.vkCmdSetPrimitiveTopology(surfaceCommand, topology);
                kelvinTopology = topology;
                kelvinTopologyValid = true;
            }
            if (!kelvinDynamicValid || raster != kelvinRaster || blendState != kelvinBlend || stencil != kelvinStencil ||
                ops != kelvinOps || control != kelvinControl || depthFormat != kelvinDepthFormat)
            {
                api.vkCmdSetCullMode(surfaceCommand, (control & (1u << 28)) == 0 ? VkCullModeFlags.None : ((control >> 21) & 3) switch
                {
                    1 => VkCullModeFlags.Front, 2 => VkCullModeFlags.Back, 3 => VkCullModeFlags.FrontAndBack, _ => VkCullModeFlags.None
                });
                api.vkCmdSetFrontFace(surfaceCommand, (control & 0x800000u) != 0 ? VkFrontFace.CounterClockwise : VkFrontFace.Clockwise);
                api.vkCmdSetDepthTestEnable(surfaceCommand, depthFormat != 0 && (raster & 0x4000) != 0);
                api.vkCmdSetDepthWriteEnable(surfaceCommand, depthFormat != 0 && (raster & 0x1004000) == 0x1004000);
                api.vkCmdSetDepthCompareOp(surfaceCommand, (VkCompareOp)((raster >> 16) & 7));
                api.vkCmdSetStencilTestEnable(surfaceCommand, depthFormat == 2 && (stencil & 1) != 0);
                api.vkCmdSetStencilOp(surfaceCommand, VkStencilFaceFlags.FrontAndBack, KelvinStencilOp(ops & 15),
                    KelvinStencilOp((ops >> 8) & 15), KelvinStencilOp((ops >> 4) & 15), (VkCompareOp)((stencil >> 4) & 7));
                api.vkCmdSetStencilReference(surfaceCommand, VkStencilFaceFlags.FrontAndBack, (stencil >> 8) & 255);
                api.vkCmdSetStencilCompareMask(surfaceCommand, VkStencilFaceFlags.FrontAndBack, (stencil >> 16) & 255);
                api.vkCmdSetStencilWriteMask(surfaceCommand, VkStencilFaceFlags.FrontAndBack, (raster & (1u << 25)) != 0 ? stencil >> 24 : 0);
                bool logicEnabled = (blendState & 0x10000) != 0;
                if (dynamicBlendEnable)
                {
                    VkBool32 blendEnable = !logicEnabled && (blendState & 8) != 0;
                    api.vkCmdSetColorBlendEnableEXT(surfaceCommand, 0, 1, &blendEnable);
                }
                if (dynamicBlendEquation)
                {
                    VkBlendOp equation = KelvinBlendOp(blendState);
                    var blendEquation = new VkColorBlendEquationEXT
                    {
                        srcColorBlendFactor = KelvinBlendFactor((blendState >> 4) & 15), dstColorBlendFactor = KelvinBlendFactor((blendState >> 8) & 15),
                        srcAlphaBlendFactor = KelvinBlendFactor((blendState >> 4) & 15), dstAlphaBlendFactor = KelvinBlendFactor((blendState >> 8) & 15),
                        colorBlendOp = equation, alphaBlendOp = equation
                    };
                    api.vkCmdSetColorBlendEquationEXT(surfaceCommand, 0, 1, &blendEquation);
                }
                if (dynamicColorMask)
                {
                    VkColorComponentFlags writeMask = KelvinColorMask(raster >> 26);
                    api.vkCmdSetColorWriteMaskEXT(surfaceCommand, 0, 1, &writeMask);
                }
                if (dynamicLogicEnable) api.vkCmdSetLogicOpEnableEXT(surfaceCommand, logicEnabled);
                if (dynamicLogicOp) api.vkCmdSetLogicOpEXT(surfaceCommand, (VkLogicOp)((blendState >> 12) & 15));
                kelvinRaster = raster; kelvinBlend = blendState; kelvinStencil = stencil;
                kelvinOps = ops; kelvinControl = control; kelvinDepthFormat = depthFormat;
                kelvinDynamicValid = true;
            }
            api.vkCmdPushConstants(surfaceCommand, kelvinPipelineLayout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment,
                0, (uint)sizeof(KelvinRasterPush), &rasterPush);
            if (!kelvinViewportValid || kelvinViewportWidth != transfer.Width || kelvinViewportHeight != transfer.Height)
            {
                var viewport = new VkViewport(0, 0, physicalWidth, physicalHeight, 0, 1);
                api.vkCmdSetViewport(surfaceCommand, 0, 1, &viewport);
                kelvinViewportWidth = transfer.Width; kelvinViewportHeight = transfer.Height;
                kelvinViewportValid = true;
            }
            uint left = ScaledBoundary(clipX, transfer.Width), top = ScaledBoundary(clipY, transfer.Height);
            uint right = ScaledBoundary(clipX + clipWidth, transfer.Width), bottom = ScaledBoundary(clipY + clipHeight, transfer.Height);
            uint scissorWidth = right-left, scissorHeight = bottom-top;
            if (!kelvinScissorValid || kelvinScissorX != left || kelvinScissorY != top ||
                kelvinScissorWidth != scissorWidth || kelvinScissorHeight != scissorHeight)
            {
                var scissor = new VkRect2D((int)left, (int)top, scissorWidth, scissorHeight);
                api.vkCmdSetScissor(surfaceCommand, 0, 1, &scissor);
                kelvinScissorX = left; kelvinScissorY = top;
                kelvinScissorWidth = scissorWidth; kelvinScissorHeight = scissorHeight;
                kelvinScissorValid = true;
            }
            uint constant = words[start + NV2A.DrawRasterRegisters + (0x1808 - 0x1800) / 4];
            if (!kelvinBlendConstantValid || kelvinBlendConstant != constant)
            {
                float* blend = stackalloc float[4] { ((constant >> 16) & 255) / 255f, ((constant >> 8) & 255) / 255f, (constant & 255) / 255f, (constant >> 24) / 255f };
                api.vkCmdSetBlendConstants(surfaceCommand, blend);
                kelvinBlendConstant = constant; kelvinBlendConstantValid = true;
            }
            bool query = words[start + 9] != 0; // Only guest-requested queries.
            SurfaceSlot slot = surfaceSlots[surfaceProducer];
            if (!query) EndKelvinQuery();
            else if (!kelvinQueryActive)
            {
                api.vkCmdBeginQuery(surfaceCommand, slot.Queries, slot.QueryCount, VkQueryControlFlags.Precise);
                kelvinQueryActive = true;
            }
            api.vkCmdDraw(surfaceCommand, count, 1, 0, 0);
            Interlocked.Increment(ref kelvinDrawCount);
            if (colorMask != 0)
            {
                retainedColor = transfer;
                retainedColorValid = true; retainedColorScanoutOnly = false;
                MarkResidentColor();
                retainedColorMask |= clearColorAttachment ? uint.MaxValue : colorMask;
                colorDirty.Add(clipX,clipY,clipWidth,clipHeight);
            }
            if (transfer.Alpha != 0)
            {
                retainedDepth = transfer;
                retainedDepthValid = true;
                retainedDepthWrite |= depthWrite || clearDepthAttachment;
                retainedStencilMask |= clearDepthAttachment && transfer.Alpha == 2 ? 255u : stencilMask;
                if (depthWrite || clearDepthAttachment || stencilMask != 0) depthDirty.Add(clipX,clipY,clipWidth,clipHeight);
            }
            // Preserve guest memory ordering for aliased targets; non-native
            // color formats still need the existing per-draw quantization.
            bool alias = false;
            if (colorMask != 0 && transfer.Alpha != 0)
            {
                SurfaceInterval colorBounds = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
                SurfaceInterval depthBounds = SurfaceBounds(in transfer.Source, transfer.Width, transfer.Height);
                alias = Overlaps(in colorBounds, depthBounds.Start, depthBounds.End - depthBounds.Start);
            }
            if (colorMask != 0 && ((!ExactColorAttachment(transfer.Value, raster) && !defer565) || alias))
            {
                // Preserve the last high-resolution RGB image for scanout only.
                // The next raster operation still imports the quantized guest pixels.
                bool keepScanout = Enhanced && !alias && transfer.Value == 3;
                FlushKelvinColor(keep: keepScanout);
                retainedColorScanoutOnly = keepScanout;
            }
            // A destination-dependent blend must still import quantized RGB565.
            // Subsequent full overwrites and enhanced texture reads can retain the image.
            if (defer565 && !alias) retainedColorScanoutOnly = true;
            if (alias) FlushKelvinDepth();
            return 0;
        }

        // The software sampler only when a fetching stage has neither a decoded
        // image nor an attachment image (the shader ignores an attachment image
        // for a cube-mapped stage).
        private uint KelvinShaderVariant(int start, KelvinRasterPush* push)
        {
            uint[] words = BatchDrawState;
            int registers = start + NV2A.DrawRasterRegisters - 0x1800 / 4;
            uint stages = words[registers + 0x199C / 4];
            bool software = false, volume = false;
            bool plain = true, flat = true;
            for (int stage = 0; stage < 4; stage++)
            {
                uint mode = (stages >> (stage * 5)) & 31;
                plain &= mode <= 4;
                flat &= mode <= 2;
                if (software || mode is 0 or 4 or 5 or 10 or 17 || (words[registers + 0x19CC / 4 + stage] & 0x40000000) == 0) continue;
                uint index = push->Index[stage];
                bool attachment = Enhanced && (index & 255) != 0 && mode is not (3 or 11 or 12 or 14);
                software = !attachment && ((index >> 8) & 255) == 0;
                int e = start + NV2A.DrawTextures + stage * 16;
                uint address = words[registers + 0x19BC / 4 + stage];
                volume |= words[e + 10] != 1;
                bool color = words[e + 4] is not (>= 0x2A and <= 0x36);
                flat &= color && words[e + 10] == 1 && words[e + 11] == 0;
                plain &= (index & 0x10000) == 0 && color &&
                    (attachment || words[e + 11] != 0 || ((address & 7) != 4 && ((address >> 8) & 7) != 4));
            }
            if (software) return 0;
            if (volume) return 1;
            // Early depth rejection can discard entire tiles after a buffer-to-image
            // upload. Export raster depth until a full depth clear replaces the import.
            uint direct = plain && (stages & ~1u) == 0 && CombinerProgram.IsDirect(words[registers + CombinerProgram.DirectWord]) &&
                (stages == 0 || words[start + NV2A.DrawTextures + 11] == 0) &&
                (words[start] < 5 || (words[registers + 0x1990 / 4] & 16) == 0) ? 3u : 0u;
            if (direct == 0 && flat && CombinerProgram.IsShort(words[registers + CombinerProgram.DirectWord]) &&
                (words[start] < 5 || (words[registers + 0x1990 / 4] & 16) == 0)) { plain = true; direct = 6; }
            if (retainedDepthImported && (words[registers + 0x194C / 4] & 0x4000u) != 0) return plain ? 6u + direct : 1u;
            // DOT_ZW and polygon offset change depth in the fragment shader.
            bool depthExport = words[start + 147] != 0;
            for (int stage = 0; stage < 4 && !depthExport; stage++) depthExport = ((stages >> (stage * 5)) & 31) == 10;
            if (depthExport) return plain ? 6u + direct : 1u;
            // Discard sources: alpha test, texture kill, clip-plane stages, stipple.
            bool discard = (words[registers + 0x194C / 4] & 0x1000) != 0 ||
                (words[start] >= 5 && (words[registers + 0x1990 / 4] & 16) != 0);
            for (int stage = 0; stage < 4 && !discard; stage++)
            {
                uint mode = (stages >> (stage * 5)) & 31;
                discard = mode == 5 || (mode != 0 && (words[registers + 0x19CC / 4 + stage] & 0x40000004) == 0x40000004);
            }
            return (discard ? 3u : 2u) + (plain ? 2u + direct : 0u);
        }

        private int CompleteKelvinQueries(SurfaceSlot slot)
        {
            slot.Samples = 0;
            if (slot.QueryCount == 0) return 0;
            fixed (ulong* samples = kelvinQueryResults)
            {
                VkResult status = api.vkGetQueryPoolResults(slot.Queries, 0, slot.QueryCount,
                    (nuint)(slot.QueryCount * 8u), samples, 8, VkQueryResultFlags.Bit64);
                if (status != VkResult.Success) { ErrorContext = $"Kelvin query results: {status}."; return -2; }
            }
            for (uint i = slot.LastResetQuery; i < slot.QueryCount; i++)
                slot.Samples += slot.QueryScale == 1f ? (uint)kelvinQueryResults[i] :
                    (uint)MathF.Round((uint)kelvinQueryResults[i] * slot.QueryScale);
            return 0;
        }

        private void ReleaseKelvinDraws()
        {
            foreach (VkPipeline pipeline in kelvinPipelines.Values)
                if (pipeline != VkPipeline.Null) api.vkDestroyPipeline(pipeline);
            kelvinPipelines.Clear();
            ReleaseMaskedClearPipelines();
            if (kelvinPipelineCache != VkPipelineCache.Null) api.vkDestroyPipelineCache(kelvinPipelineCache);
            kelvinPipelineCache = VkPipelineCache.Null;

            if (kelvinVertexShader != VkShaderModule.Null) api.vkDestroyShaderModule(kelvinVertexShader);
            foreach (VkShaderModule fragment in kelvinFragmentShaders) if (fragment != VkShaderModule.Null) api.vkDestroyShaderModule(fragment);
            Array.Clear(kelvinFragmentShaders);
            ReleaseKelvinAttachments();
            if (kelvinDrawBuffer != VkBuffer.Null) api.vkDestroyBuffer(kelvinDrawBuffer);
            if (kelvinDrawMemory != VkDeviceMemory.Null) api.vkFreeMemory(kelvinDrawMemory);
            foreach (SurfaceSlot slot in surfaceSlots)
            {
                if (slot.Queries != VkQueryPool.Null) api.vkDestroyQueryPool(slot.Queries);
                if (slot.Mapped != 0) api.vkUnmapMemory(slot.UploadMemory);
                if (slot.Upload != VkBuffer.Null) api.vkDestroyBuffer(slot.Upload);
                if (slot.UploadMemory != VkDeviceMemory.Null) api.vkFreeMemory(slot.UploadMemory);
            }
        }
    }
}
