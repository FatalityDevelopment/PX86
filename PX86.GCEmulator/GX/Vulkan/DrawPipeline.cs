using System.Diagnostics;
using PX86.GCEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private ulong lastPipelineKey;
        private uint lastPipelineState;
        private VkPipeline lastPipeline;
        private int CreateDrawPipeline(uint topology, out VkPipeline pipeline)
        {
            uint blend = RAM.GX_BP_REGS[0x41] & 0xFFFF;
            bool alpha = (RAM.GX_BP_REGS[0x43] & 7) == 1;
            // Vulkan 1.3 owns cull and depth state dynamically. Keeping them
            // in this key would compile a different host pipeline whenever
            // GX changes a register, directly stalling CP.Advance().
            bool subtractMode = (blend & 0x800) != 0;
            bool logicMode = (blend & 3) == 2 && !subtractMode;
            bool blendMode = (blend & 1) != 0 || subtractMode;
            uint sourceFactor = (blend >> 8) & 7;
            uint destinationFactor = (blend >> 5) & 7;
            // Only values that affect VkPipelineColorBlendAttachmentState or
            // VkPipelineColorBlendStateCreateInfo belong in the cache key.
            // Texture state, disabled blend factors, disabled logic-op values,
            // and alpha semantics not used by the pipeline cannot create variants.
            bool alphaMatters = alpha && ((blend & 16) != 0 ||
                (blendMode && !subtractMode && (sourceFactor >= 6 || destinationFactor >= 6)));
            uint effective = (blend & 8u) | (alpha && (blend & 16) != 0 ? 16u : 0u);
            if (blendMode) effective |= 1u;
            if (logicMode) effective |= 2u | (blend & 0xF000u);
            if (subtractMode) effective |= 0x800u;
            else if (blendMode) effective |= blend & 0x7E0u;
            ulong key = effective | ((ulong)topology << 16) | (alphaMatters ? 1ul << 18 : 0);
            // Consecutive draws nearly always use the previous pipeline.
            if (key == lastPipelineKey && lastPipeline != VkPipeline.Null) { pipeline = lastPipeline; return 0; }
            if (drawPipelines.TryGetValue(key, out pipeline))
            {
                lastPipelineKey = key; lastPipeline = pipeline;
                return 0;
            }
            return BuildDrawPipeline(key, topology, blend, alpha, out pipeline);
        }

        // Creation is separate so the per-draw lookup above does not set up
        // (and zero) this method's ~1.6 KiB of Vulkan create-info structures.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private int BuildDrawPipeline(ulong key, uint topology, uint blend, bool alpha, out VkPipeline pipeline)
        {
            var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
            // Vertex attributes are fetched and converted by DrawVertexShader from
            // the storage buffer; no host-expanded vertex-input bindings remain.
            var input = new VkPipelineVertexInputStateCreateInfo();
            var assembly = new VkPipelineInputAssemblyStateCreateInfo
            {
                topology = topology == 0 ? VkPrimitiveTopology.TriangleList : topology == 1 ? VkPrimitiveTopology.LineList : VkPrimitiveTopology.PointList
            };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var rasterization = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill, lineWidth = 1,
                cullMode = VkCullModeFlags.None,
                frontFace = VkFrontFace.Clockwise
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var depthState = new VkPipelineDepthStencilStateCreateInfo
            {
                depthTestEnable = false,
                depthWriteEnable = false,
                depthCompareOp = VkCompareOp.Always,
                minDepthBounds = 0, maxDepthBounds = 1
            };
            VkBlendFactor source = ((blend >> 8) & 7) switch
            {
                0 => VkBlendFactor.Zero, 1 => VkBlendFactor.One,
                2 => VkBlendFactor.DstColor, 3 => VkBlendFactor.OneMinusDstColor,
                4 => VkBlendFactor.SrcAlpha, 5 => VkBlendFactor.OneMinusSrcAlpha,
                6 => alpha ? VkBlendFactor.DstAlpha : VkBlendFactor.One,
                _ => alpha ? VkBlendFactor.OneMinusDstAlpha : VkBlendFactor.Zero
            };
            VkBlendFactor destination = ((blend >> 5) & 7) switch
            {
                0 => VkBlendFactor.Zero, 1 => VkBlendFactor.One,
                2 => VkBlendFactor.SrcColor, 3 => VkBlendFactor.OneMinusSrcColor,
                4 => VkBlendFactor.SrcAlpha, 5 => VkBlendFactor.OneMinusSrcAlpha,
                6 => alpha ? VkBlendFactor.DstAlpha : VkBlendFactor.One,
                _ => alpha ? VkBlendFactor.OneMinusDstAlpha : VkBlendFactor.Zero
            };
            bool subtract = (blend & 0x800) != 0;
            var attachment = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = (blend & 1) != 0 || subtract,
                srcColorBlendFactor = subtract ? VkBlendFactor.One : source,
                dstColorBlendFactor = subtract ? VkBlendFactor.One : destination,
                colorBlendOp = subtract ? VkBlendOp.ReverseSubtract : VkBlendOp.Add,
                srcAlphaBlendFactor = subtract ? VkBlendFactor.One : source,
                dstAlphaBlendFactor = subtract ? VkBlendFactor.One : destination,
                alphaBlendOp = subtract ? VkBlendOp.ReverseSubtract : VkBlendOp.Add,
                colorWriteMask = ((blend & 8) != 0 ? VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B : 0) |
                    (alpha && (blend & 16) != 0 ? VkColorComponentFlags.A : 0)
            };
            var colorBlend = new VkPipelineColorBlendStateCreateInfo
            {
                logicOpEnable = (blend & 3) == 2 && !subtract,
                logicOp = (VkLogicOp)(blend >> 12), attachmentCount = 1, pAttachments = &attachment
            };
            var states = stackalloc VkDynamicState[6]
            {
                VkDynamicState.Viewport, VkDynamicState.Scissor,
                VkDynamicState.CullMode, VkDynamicState.DepthTestEnable,
                VkDynamicState.DepthWriteEnable, VkDynamicState.DepthCompareOp
            };
            var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 6, pDynamicStates = states };
            VkFormat colorFormat = VkFormat.R8G8B8A8Unorm;
            var rendering = new VkPipelineRenderingCreateInfo
            {
                colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat, depthAttachmentFormat = VkFormat.D32Sfloat
            };
            fixed (byte* entry = "main\0"u8)
            {
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = drawVertexShader, pName = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = drawFragmentShader, pName = entry };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering, stageCount = 2, pStages = stages,
                    pVertexInputState = &input, pInputAssemblyState = &assembly, pViewportState = &viewport,
                    pRasterizationState = &rasterization, pMultisampleState = &multisample,
                    pDepthStencilState = &depthState, pColorBlendState = &colorBlend, pDynamicState = &dynamic,
                    layout = drawPipelineLayout
                };
                long createStart = SystemMetrics.Enabled ? Stopwatch.GetTimestamp() : 0;
                VkResult result = api.vkCreateGraphicsPipeline(drawPipelineCache, info, out pipeline);
                if (createStart != 0)
                {
                    double elapsed = (Stopwatch.GetTimestamp() - createStart) * 1000.0 / Stopwatch.Frequency;
                    SystemMetrics.GxPipelineCreates++;
                    SystemMetrics.GxPipelineMs += elapsed;
                    if (elapsed > SystemMetrics.GxPipelineMaxMs) SystemMetrics.GxPipelineMaxMs = elapsed;
                }
                if (result != VkResult.Success) { ErrorContext = $"GX graphics pipeline: {result}."; return -2; }
            }
            drawPipelines.Add(key, pipeline);
            lastPipelineKey = key;
            lastPipeline = pipeline;
            return 0;
        }
    }
}
