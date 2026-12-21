using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    // Clears of some channels of a resident (scaled) color attachment. A clear
    // attachment command writes every channel, so these draw one triangle with
    // the guest's channel mask as the pipeline's color write mask. One static
    // pipeline per mask: no dependency on dynamic color write mask support.
    public sealed unsafe partial class XboxVulkan
    {
        private VkShaderModule maskedClearVertex, maskedClearFragment;
        private readonly VkPipeline[] maskedClearPipelines = new VkPipeline[16];

        private int CreateMaskedClearPipelines()
        {
            if (LoadKelvinShader("MaskedClear.vert.spv", out maskedClearVertex) < 0 ||
                LoadKelvinShader("MaskedClear.frag.spv", out maskedClearFragment) < 0) return -2;
            var input = new VkPipelineVertexInputStateCreateInfo();
            var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
            var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
            var rasterization = new VkPipelineRasterizationStateCreateInfo
            {
                polygonMode = VkPolygonMode.Fill, lineWidth = 1, cullMode = VkCullModeFlags.None, frontFace = VkFrontFace.Clockwise
            };
            var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
            var depth = new VkPipelineDepthStencilStateCreateInfo { depthCompareOp = VkCompareOp.Always, minDepthBounds = 0, maxDepthBounds = 1 };
            var states = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
            var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = states };
            VkFormat colorFormat = kelvinColorFormat;
            var rendering = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat };
            fixed (byte* entry = "main\0"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = maskedClearVertex, pName = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = maskedClearFragment, pName = entry };
                for (uint mask = 1; mask < 16; mask++)
                {
                    var attachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = (VkColorComponentFlags)mask };
                    var color = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &attachment };
                    // The Kelvin layout: binding this pipeline disturbs no descriptor set
                    // or push constant layout the Kelvin draws rely on.
                    var info = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &rendering, stageCount = 2, pStages = stages,
                        pVertexInputState = &input, pInputAssemblyState = &assembly, pViewportState = &viewport,
                        pRasterizationState = &rasterization, pMultisampleState = &multisample, pDepthStencilState = &depth,
                        pColorBlendState = &color, pDynamicState = &dynamicState, layout = kelvinPipelineLayout
                    };
                    VkResult status = api.vkCreateGraphicsPipeline(VkPipelineCache.Null, info, out maskedClearPipelines[mask]);
                    if (status != VkResult.Success) { ErrorContext = $"Xbox masked clear pipeline: {status}."; return -2; }
                }
            }
            return 0;
        }

        private void ReleaseMaskedClearPipelines()
        {
            for (int i = 0; i < maskedClearPipelines.Length; i++)
            {
                if (maskedClearPipelines[i] != VkPipeline.Null) api.vkDestroyPipeline(maskedClearPipelines[i]);
                maskedClearPipelines[i] = VkPipeline.Null;
            }
            if (maskedClearVertex != VkShaderModule.Null) api.vkDestroyShaderModule(maskedClearVertex);
            if (maskedClearFragment != VkShaderModule.Null) api.vkDestroyShaderModule(maskedClearFragment);
            maskedClearVertex = maskedClearFragment = VkShaderModule.Null;
        }

        // Channels of a packed A8R8G8B8 clear mask as Vulkan components; -1 when a
        // byte is only partly written (bit masks keep the native path).
        private static int ClearComponents(uint mask)
        {
            int components = 0;
            for (int b = 0; b < 4; b++)
            {
                uint lane = (mask >> (b * 8)) & 255u;
                if (lane == 0) continue;
                if (lane != 255u) return -1;
                components |= b switch { 0 => (int)VkColorComponentFlags.B, 1 => (int)VkColorComponentFlags.G, 2 => (int)VkColorComponentFlags.R, _ => (int)VkColorComponentFlags.A };
            }
            return components;
        }

        // Inside no rendering scope: records its own color-only scope over the scaled image.
        private void RecordMaskedClear(int components, uint value, uint left, uint top, uint right, uint bottom)
        {
            KelvinImageBarrier(kelvinColorImage, VkImageAspectFlags.Color, ref kelvinColorLayout, VkImageLayout.ColorAttachmentOptimal);
            uint width = Scaled(retainedColor.Width), height = Scaled(retainedColor.Height);
            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = kelvinColorView, imageLayout = kelvinColorLayout,
                loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
            };
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, width, height), layerCount = 1,
                colorAttachmentCount = 1, pColorAttachments = &attachment
            };
            api.vkCmdBeginRendering(surfaceCommand, &rendering);
            Interlocked.Increment(ref renderingScopes);
            api.vkCmdBindPipeline(surfaceCommand, VkPipelineBindPoint.Graphics, maskedClearPipelines[components]);
            var viewport = new VkViewport { x = 0, y = 0, width = width, height = height, minDepth = 0, maxDepth = 1 };
            api.vkCmdSetViewport(surfaceCommand, 0, 1, &viewport);
            var scissor = new VkRect2D((int)left, (int)top, right - left, bottom - top);
            api.vkCmdSetScissor(surfaceCommand, 0, 1, &scissor);
            float* color = stackalloc float[4]
            {
                ((value >> 16) & 255u) / 255f, ((value >> 8) & 255u) / 255f, (value & 255u) / 255f, (value >> 24) / 255f
            };
            api.vkCmdPushConstants(surfaceCommand, kelvinPipelineLayout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, 16, color);
            api.vkCmdDraw(surfaceCommand, 3, 1, 0, 0);
            api.vkCmdEndRendering(surfaceCommand);
            // The next Kelvin draw rebinds its pipeline and restates what this one changed.
            kelvinBoundPipeline = VkPipeline.Null;
            kelvinDynamicValid = kelvinTopologyValid = false;
            kelvinViewportValid = kelvinScissorValid = kelvinBlendConstantValid = false;
        }
    }
}
