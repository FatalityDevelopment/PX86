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
        // Draw pipelines are selected, never built, while a game runs: every
        // pipeline any GX state can select is built by BuildDrawPipelines at
        // renderer initialization (with the same key and blend functions).
        private int CreateDrawPipeline(uint topology, int shader, out VkPipeline pipeline)
        {
            uint blend = RAM.GX_BP_REGS[0x41] & 0xFFFF;
            bool alpha = (RAM.GX_BP_REGS[0x43] & 7) == 1;
            bool constantAlphaEnabled = (RAM.GX_BP_REGS[0x42] & 0x100) != 0;
            ulong key = DrawBlendKey(blend, alpha, constantAlphaEnabled, topology);
            key |= (ulong)PipelineShader(key, shader) << DrawShaderShift;
            // Consecutive draws nearly always use the previous pipeline.
            if (key == lastPipelineKey && lastPipeline != VkPipeline.Null) { pipeline = lastPipeline; return 0; }
            drawBlend = DrawBlendState(blend, alpha, key);
            if (!drawPipelines.TryGetValue(DrawPipelineKey(key), out pipeline))
            {
                ErrorContext = $"GX draw pipeline 0x{key:X} was not built at initialization.";
                return -2;
            }
            lastPipelineKey = key;
            lastPipeline = pipeline;
            return 0;
        }

        // Builds every draw pipeline: each blend register value, EFB alpha
        // storage, constant-alpha enable and topology, through the same key
        // function the draws use. Distinct keys build once.
        private int BuildDrawPipelines()
        {
            long start = Stopwatch.GetTimestamp();
            var keys = new HashSet<ulong>();
            // The first pipeline of every shader and topology makes the driver compile the
            // shaders; the others differ in output state only and are built once those exist.
            var distinct = new List<(ulong Key, uint Topology, VkPipelineColorBlendAttachmentState Blend)>();
            var shared = new List<(ulong Key, uint Topology, VkPipelineColorBlendAttachmentState Blend)>();
            for (uint topology = 0; topology < 3; topology++)
            {
                int first = 0;
                for (int alphaFormat = 0; alphaFormat < 2; alphaFormat++)
                    for (int constantAlphaEnabled = 0; constantAlphaEnabled < 2; constantAlphaEnabled++)
                        for (uint blend = 0; blend <= 0xFFFF; blend++)
                        {
                            ulong key = DrawBlendKey(blend, alphaFormat != 0, constantAlphaEnabled != 0, topology);
                            for (int variant = 0; variant < DrawShaders; variant++)
                            {
                                if (PipelineShader(key, variant) != variant) continue;
                                ulong pipelineKey = DrawPipelineKey(key | (ulong)variant << DrawShaderShift);
                                if (!keys.Add(pipelineKey)) continue;
                                int shader = (pipelineKey & DualSourceKey) != 0 ? 1 << DrawShaders : 1 << variant;
                                ((first & shader) == 0 ? distinct : shared).Add((pipelineKey, topology, DrawBlendState(blend, alphaFormat != 0, key)));
                                first |= shader;
                            }
                        }
            }
            foreach (var recipes in new[] { distinct, shared })
            {
                var built = new VkPipeline[recipes.Count];
                int failed = 0;
                ShaderBuild.Run(recipes.Count, Environment.ProcessorCount, recipes == distinct ? 5 : 2, i =>
                {
                    var recipe = recipes[i];
                    if (BuildDrawPipeline(recipe.Key, recipe.Topology, recipe.Blend, out built[i]) < 0) Interlocked.Exchange(ref failed, 1);
                });
                // Every created pipeline is owned by the table, also after a failure.
                for (int i = 0; i < built.Length; i++)
                    if (built[i] != VkPipeline.Null) drawPipelines.Add(recipes[i].Key, built[i]);
                if (failed != 0) return -2;
            }
            DrawPipelineBuildMs = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
            return 0;
        }
        // Time BuildDrawPipelines took (driver pipeline-cache hits make it short).
        public double DrawPipelineBuildMs;

        // Every value of the inputs that changes the host pipeline: blend
        // register (0x41 low 16 bits), EFB alpha storage, PE constant-alpha
        // enable, topology. Vulkan 1.3 owns cull and depth state dynamically.
        private ulong DrawBlendKey(uint blend, bool alpha, bool constantAlphaEnabled, uint topology)
        {
            bool colorWrite = (blend & 8) != 0, alphaWrite = alpha && (blend & 16) != 0;
            // Only values that affect VkPipelineColorBlendAttachmentState or
            // VkPipelineColorBlendStateCreateInfo belong in the key, and states
            // with identical results share one: a draw that writes no channel
            // needs no blend or logic state at all.
            if (!colorWrite && !alphaWrite) return (ulong)topology << 16;
            bool subtractMode = (blend & 0x800) != 0;
            bool logicMode = (blend & 3) == 2 && !subtractMode && ((blend >> 12) & 15) != 3; // COPY = none
            bool blendMode = (blend & 1) != 0 || subtractMode;
            uint sourceFactor = (blend >> 8) & 7;
            uint destinationFactor = (blend >> 5) & 7;
            // Without EFB alpha, destination-alpha factors are One and Zero.
            if (!alpha)
            {
                if (sourceFactor >= 6) sourceFactor = 7 - sourceFactor;
                if (destinationFactor >= 6) destinationFactor = 7 - destinationFactor;
            }
            // Blending One, Zero passes the source through: no blending.
            if (blendMode && !subtractMode && sourceFactor == 1 && destinationFactor == 0) blendMode = false;
            bool alphaMatters = alpha && blendMode && !subtractMode && (sourceFactor >= 6 || destinationFactor >= 6);
            uint effective = (colorWrite ? 8u : 0u) | (alphaWrite ? 16u : 0u);
            if (blendMode) effective |= 1u;
            if (logicMode) effective |= 2u | (blend & 0xF000u);
            if (subtractMode) effective |= 0x800u;
            else if (blendMode) effective |= sourceFactor << 8 | destinationFactor << 5;
            // PE constant alpha with alpha writes: the EFB alpha is the constant
            // itself (fragment output 0), not blended.
            bool constantAlpha = blendMode && alphaWrite && constantAlphaEnabled;
            // Only a constant alpha written under a source alpha blend needs two
            // alphas; two outputs halve the blending rate.
            bool dualSource = dualSourceBlend && constantAlpha && !subtractMode &&
                (sourceFactor is 4 or 5 || destinationFactor is 4 or 5);
            return effective | ((ulong)topology << 16) | (alphaMatters ? 1ul << 18 : 0) |
                (constantAlpha ? ConstantAlphaKey : 0) | (dualSource ? DualSourceKey : 0);
        }

        // The blend attachment state of a draw key (with its blend register
        // and EFB alpha storage, which the key reduces).
        private static VkPipelineColorBlendAttachmentState DrawBlendState(uint blend, bool alpha, ulong key)
        {
            bool subtractMode = (blend & 0x800) != 0;
            bool blendMode = (blend & 1) != 0 || subtractMode;
            bool constantAlpha = (key & ConstantAlphaKey) != 0;
            bool dualSource = (key & DualSourceKey) != 0;
            VkBlendFactor sourceAlpha = dualSource ? VkBlendFactor.Src1Alpha : VkBlendFactor.SrcAlpha;
            VkBlendFactor inverseSourceAlpha = dualSource ? VkBlendFactor.OneMinusSrc1Alpha : VkBlendFactor.OneMinusSrcAlpha;
            VkBlendFactor source = ((blend >> 8) & 7) switch
            {
                0 => VkBlendFactor.Zero, 1 => VkBlendFactor.One,
                2 => VkBlendFactor.DstColor, 3 => VkBlendFactor.OneMinusDstColor,
                4 => sourceAlpha, 5 => inverseSourceAlpha,
                6 => alpha ? VkBlendFactor.DstAlpha : VkBlendFactor.One,
                _ => alpha ? VkBlendFactor.OneMinusDstAlpha : VkBlendFactor.Zero
            };
            VkBlendFactor destination = ((blend >> 5) & 7) switch
            {
                0 => VkBlendFactor.Zero, 1 => VkBlendFactor.One,
                2 => VkBlendFactor.SrcColor, 3 => VkBlendFactor.OneMinusSrcColor,
                4 => sourceAlpha, 5 => inverseSourceAlpha,
                6 => alpha ? VkBlendFactor.DstAlpha : VkBlendFactor.One,
                _ => alpha ? VkBlendFactor.OneMinusDstAlpha : VkBlendFactor.Zero
            };
            return new VkPipelineColorBlendAttachmentState
            {
                blendEnable = blendMode,
                srcColorBlendFactor = subtractMode ? VkBlendFactor.One : source,
                dstColorBlendFactor = subtractMode ? VkBlendFactor.One : destination,
                colorBlendOp = subtractMode ? VkBlendOp.ReverseSubtract : VkBlendOp.Add,
                srcAlphaBlendFactor = constantAlpha ? VkBlendFactor.One : subtractMode ? VkBlendFactor.One : source,
                dstAlphaBlendFactor = constantAlpha ? VkBlendFactor.Zero : subtractMode ? VkBlendFactor.One : destination,
                alphaBlendOp = !constantAlpha && subtractMode ? VkBlendOp.ReverseSubtract : VkBlendOp.Add,
                colorWriteMask = ((blend & 8) != 0 ? VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B : 0) |
                    (alpha && (blend & 16) != 0 ? VkColorComponentFlags.A : 0)
            };
        }

        // The pipeline a draw key selects. With dynamic blend state, logical
        // operations and topology remain pipeline state; blend factors,
        // subtract and channel masks are set per draw. Dual-source pipelines
        // are built with their complete blend state (all of it is in the key),
        // fixing the Src1 factors together with the shader's second output.
        private ulong DrawPipelineKey(ulong key) =>
            dynamicBlend && (key & DualSourceKey) == 0 ? key & (0x3F002UL | DrawShaderBits) : key;

        private int BuildDrawPipeline(ulong key, uint topology, VkPipelineColorBlendAttachmentState attachment, out VkPipeline pipeline)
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
            var colorBlend = new VkPipelineColorBlendStateCreateInfo
            {
                logicOpEnable = (key & 2) != 0,
                logicOp = (VkLogicOp)((key >> 12) & 15), attachmentCount = 1, pAttachments = &attachment
            };
            bool dualSource = (key & DualSourceKey) != 0;
            var states = stackalloc VkDynamicState[9]
            {
                VkDynamicState.Viewport, VkDynamicState.Scissor,
                VkDynamicState.CullMode, VkDynamicState.DepthTestEnable,
                VkDynamicState.DepthWriteEnable, VkDynamicState.DepthCompareOp,
                VkDynamicState.ColorBlendEnableEXT, VkDynamicState.ColorBlendEquationEXT, VkDynamicState.ColorWriteMaskEXT
            };
            var dynamic = new VkPipelineDynamicStateCreateInfo
            {
                dynamicStateCount = dynamicBlend && !dualSource ? 9u : 6u, pDynamicStates = states
            };
            VkFormat colorFormat = VkFormat.R8G8B8A8Unorm;
            var rendering = new VkPipelineRenderingCreateInfo
            {
                colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat, depthAttachmentFormat = VkFormat.D32Sfloat
            };
            fixed (byte* entry = "main\0"u8)
            {
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = drawVertexShader, pName = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = (key & DualSourceKey) != 0 ? drawDualSourceShader : drawFragmentShaders[(int)(key >> DrawShaderShift)], pName = entry };
                var info = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &rendering, stageCount = key >> DrawShaderShift == DepthOnlyShader ? 1u : 2u, pStages = stages,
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
            return 0;
        }
    }
}
