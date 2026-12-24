using System;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86
{
    // The actual 2D GPU painter. It never references the PS2 GS, its device,
    // command queue, render targets, or synchronization primitives.
    internal sealed unsafe partial class UIVulkan
    {
        private const VkFormat UIFormat = VkFormat.B8G8R8A8Unorm;

        [StructLayout(LayoutKind.Sequential)]
        private struct UIPush
        {
            public float X, Y, W, H;
            public float U, V, UW, VH;
            public float Radius, Opacity, Shape, Padding;
            public float R, G, B, A;
            public float ScreenWidth, ScreenHeight, PixelX, PixelY;
        }

        private static readonly string QuadVertex = """
            #version 450
            layout(push_constant) uniform Params {
                vec4 rect; vec4 tex; vec4 options; vec4 tint; vec4 screen;
            } p;
            layout(location = 0) out vec2 coord;
            layout(location = 1) out vec2 pixel;
            void main() {
                const vec2 corners[6] = vec2[6](
                    vec2(0,0), vec2(1,0), vec2(1,1),
                    vec2(0,0), vec2(1,1), vec2(0,1));
                coord = corners[gl_VertexIndex];
                vec2 xy = p.rect.xy + coord * p.rect.zw;
                if (int(p.options.z + 0.5) == 2) {
                    vec2 a = p.rect.xy;
                    vec2 b = p.rect.xy + p.rect.zw;
                    xy = mix(min(a,b) - vec2(p.options.x + 2.0),
                             max(a,b) + vec2(p.options.x + 2.0), coord);
                }
                pixel = xy;
                gl_Position = vec4(xy.x / p.screen.x * 2.0 - 1.0,
                                   xy.y / p.screen.y * 2.0 - 1.0, 0.0, 1.0);
            }
            """;

        private static readonly string QuadFragment = """
            #version 450
            layout(set=0,binding=0) uniform sampler2D atlas;
            layout(set=0,binding=1) uniform sampler2D backdrop;
            layout(push_constant) uniform Params {
                vec4 rect; vec4 tex; vec4 options; vec4 tint; vec4 screen;
            } p;
            layout(location=0) in vec2 coord;
            layout(location=1) in vec2 pixel;
            layout(location=0) out vec4 outputColor;

            void main() {
                int mode = int(p.options.z + 0.5);
                float opacity = clamp(p.options.y, 0.0, 1.0);
                vec4 ink = p.tint;
                float coverage = 1.0;
                if (mode == 0) {
                    vec2 halfSize = abs(p.rect.zw) * 0.5;
                    vec2 q = abs(pixel - p.rect.xy - p.rect.zw * 0.5) - halfSize + vec2(p.options.x);
                    float distance = length(max(q,0.0)) + min(max(q.x,q.y),0.0) - p.options.x;
                    coverage = 1.0 - smoothstep(-0.75,0.75,distance);
                } else if (mode == 1) {
                    vec2 center = p.rect.xy + p.rect.zw * 0.5;
                    float r = min(abs(p.rect.z),abs(p.rect.w)) * 0.5;
                    float distance = abs(length(pixel-center)-r);
                    coverage = 1.0 - smoothstep(p.options.x * 0.5 - 0.75,
                                                 p.options.x * 0.5 + 0.75,distance);
                } else if (mode == 2) {
                    vec2 a = p.rect.xy;
                    vec2 delta = p.rect.zw;
                    float u = clamp(dot(pixel-a,delta) / max(dot(delta,delta),0.0001),0.0,1.0);
                    float distance = length(pixel-(a+u*delta));
                    coverage = 1.0 - smoothstep(p.options.x * 0.5 - 0.75,
                                                 p.options.x * 0.5 + 0.75,distance);
                } else if (mode == 3) {
                    vec2 uv = (coord - vec2(0.5)) * 2.0;
                    coverage = pow(max(0.0,1.0 - dot(uv,uv)),3.0) * 0.3;
                } else if (mode == 4) {
                    vec4 sampleColor = texture(atlas,p.tex.xy+coord*p.tex.zw);
                    ink.rgb *= sampleColor.rgb;
                    coverage = sampleColor.a;
                } else if (mode == 5) {
                    vec2 uv = pixel/p.screen.xy;
                    vec2 px = vec2(2.25)/p.screen.xy;
                    vec3 color = vec3(0.0);
                    float weight = 0.0;
                    for (int y=-2;y<=2;y++) for (int x=-2;x<=2;x++) {
                        float w = float(9-abs(x)*2-abs(y)*2);
                        color += texture(backdrop,uv+vec2(x,y)*px).rgb*w;
                        weight += w;
                    }
                    ink.rgb = color/max(weight,1.0);
                    coverage = 1.0;
                } else if (mode == 6) {
                    // Both noise layers wrap independently. Sample the last
                    // and first rows explicitly instead of letting atlas
                    // filtering reach the transparent padding at the seam.
                    float xuv = (clamp(coord.x,0.0,1.0)*239.0+0.5)/240.0;
                    float nearY = coord.y*168.0 + p.screen.z*22.0;
                    float farY = coord.y*168.0 + p.screen.z*9.0;
                    float nearRow = mod(floor(nearY),512.0);
                    float farRow = mod(floor(farY),512.0);
                    vec2 na = p.tex.xy + vec2(xuv,(nearRow+0.5)/512.0)*p.tex.zw;
                    vec2 nb = p.tex.xy + vec2(xuv,(mod(nearRow+1.0,512.0)+0.5)/512.0)*p.tex.zw;
                    vec2 fa = p.tex.xy + vec2(xuv,(farRow+0.5)/512.0)*p.tex.zw;
                    vec2 fb = p.tex.xy + vec2(xuv,(mod(farRow+1.0,512.0)+0.5)/512.0)*p.tex.zw;
                    vec2 channels = vec2(
                        mix(texture(atlas,na).r,texture(atlas,nb).r,fract(nearY)),
                        mix(texture(atlas,fa).g,texture(atlas,fb).g,fract(farY)));
                    float vapor = (channels.x*255.0-128.0)*0.6 + (channels.y*255.0-128.0)*0.4;
                    float glow = max(0.0,1.0-abs(coord.x-0.63)*1.7);
                    float brightness = 0.12 + coord.y*0.04 + glow*0.06 + vapor*0.0025;
                    ink.rgb = clamp((vec3(7,9,11) + p.tint.rgb*255.0*brightness + vec3(vapor*0.07))/255.0,0.0,1.0);
                    coverage = 1.0;
                }
                outputColor = vec4(ink.rgb,ink.a*coverage*opacity);
            }
            """;

        private VkImageView[] renderViews = Array.Empty<VkImageView>();
        private readonly VkImage[] atlasImages = new VkImage[FrameCount];
        private readonly VkDeviceMemory[] atlasMemories = new VkDeviceMemory[FrameCount];
        private readonly VkImageView[] atlasViews = new VkImageView[FrameCount];
        private readonly VkImage[] backdropImages = new VkImage[FrameCount];
        private readonly bool[] backdropReady = new bool[FrameCount]; // in its sampled layout
        private readonly VkDeviceMemory[] backdropMemories = new VkDeviceMemory[FrameCount];
        private readonly VkImageView[] backdropViews = new VkImageView[FrameCount];
        private readonly VkDescriptorSet[] drawSets = new VkDescriptorSet[FrameCount];
        private VkSampler drawSampler;
        private VkDescriptorPool drawPool;
        private VkDescriptorSetLayout drawSetLayout;
        private VkPipelineLayout drawPipelineLayout;
        private VkPipeline drawPipeline;
        private bool drawInitialized;
        // Pinned: a compaction that moved it would write every page, used or not.
        private readonly int[] atlasPixels = GC.AllocateArray<int>(UIVulkanCanvas.TextureAtlasWidth * UIVulkanCanvas.TextureAtlasHeight, pinned: true);
        // Atlas textures are immutable between menu frames in the common case.
        // Keep the CPU pixel buffer and both per-frame GPU atlases resident until
        // the visible texture set actually changes (scrolling/culling/new artwork).
        private readonly UIBitmap[] previousAtlasTextures = new UIBitmap[4096];
        private readonly int[] previousAtlasVersions = new int[4096];
        private int previousAtlasCount;
        private long atlasRevision = 1;
        private readonly long[] slotAtlasRevision = new long[FrameCount];
        private readonly long[] atlasRowRevisions = new long[UIVulkanCanvas.TextureAtlasHeight];
        private readonly long[,] uploadedRowRevisions = new long[FrameCount, UIVulkanCanvas.TextureAtlasHeight];

        private void PrepareAtlas(UIVulkanCanvas canvas, out int usedRows)
        {
            bool same = canvas.Textures.Count == previousAtlasCount;
            if (same)
            {
                for (int i = 0; i < previousAtlasCount; i++)
                {
                    if (!ReferenceEquals(canvas.Textures[i], previousAtlasTextures[i]) ||
                        canvas.Textures[i].Mutable || canvas.Textures[i].Revision != previousAtlasVersions[i])
                    {
                        same = false;
                        break;
                    }
                }
            }
            if (!same) atlasRevision++;
            canvas.PackAtlas(atlasPixels, atlasRowRevisions, atlasRevision, out usedRows, same);
            if (!same)
            {
                int oldAtlasCount = previousAtlasCount;
                previousAtlasCount = Math.Min(canvas.Textures.Count, previousAtlasTextures.Length);
                for (int i = previousAtlasCount; i < oldAtlasCount; i++) previousAtlasTextures[i] = null!;
                for (int i = 0; i < previousAtlasCount; i++)
                {
                    previousAtlasTextures[i] = canvas.Textures[i];
                    previousAtlasVersions[i] = canvas.Textures[i].Revision;
                }
            }
        }


        private uint FindMemoryType(uint typeBits, VkMemoryPropertyFlags required)
        {
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties props);
            for (int i = 0; i < props.memoryTypeCount; i++)
                if ((typeBits & (1u << i)) != 0 && (props.memoryTypes[i].propertyFlags & required) == required)
                    return (uint)i;
            throw new InvalidOperationException("No suitable Vulkan UI image memory type exists.");
        }

        private VkImage CreateDrawImage(int imageWidth, int imageHeight, VkImageUsageFlags usage,
            out VkDeviceMemory memory, VkFormat? formatOverride = null)
        {
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D,
                format = formatOverride ?? UIFormat,
                extent = new VkExtent3D((uint)imageWidth, (uint)imageHeight, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = usage,
                sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined,
            };
            Check(api.vkCreateImage(in info, out VkImage image), "vkCreateImage(UI)");
            api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
            var alloc = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal),
            };
            Check(api.vkAllocateMemory(&alloc, out memory), "vkAllocateMemory(UI texture)");
            Check(api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory(UI texture)");
            return image;
        }

        private VkImageView CreateDrawView(VkImage image, VkFormat? formatOverride = null)
        {
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image,
                viewType = VkImageViewType.Image2D,
                format = formatOverride ?? UIFormat,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            Check(api.vkCreateImageView(in viewInfo, out VkImageView view), "vkCreateImageView(UI)");
            return view;
        }

        private VkShaderModule CreateDrawShader(string code, string name, UIShaderKind kind)
        {
            byte[] spirv = UIShaderCompiler.Compile(code, name, kind);
            fixed (byte* data = spirv)
            {
                var info = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)data };
                Check(api.vkCreateShaderModule(in info, out VkShaderModule module), "vkCreateShaderModule(UI)");
                return module;
            }
        }

        private void CreateGraphics()
        {
            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (uint i = 0; i < 2; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = i,
                    descriptorType = VkDescriptorType.CombinedImageSampler,
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Fragment,
                };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            Check(api.vkCreateDescriptorSetLayout(in layout, out drawSetLayout), "vkCreateDescriptorSetLayout(UI)");
            var range = new VkPushConstantRange
            {
                offset = 0, size = (uint)sizeof(UIPush),
                stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment,
            };
            VkDescriptorSetLayout setLayout = drawSetLayout;
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &range,
            };
            Check(api.vkCreatePipelineLayout(in pipelineLayout, out drawPipelineLayout), "vkCreatePipelineLayout(UI)");

            var poolSize = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = FrameCount * 2 };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = FrameCount, poolSizeCount = 1, pPoolSizes = &poolSize };
            Check(api.vkCreateDescriptorPool(in poolInfo, out drawPool), "vkCreateDescriptorPool(UI)");
            for (int i = 0; i < FrameCount; i++)
            {
                var alloc = new VkDescriptorSetAllocateInfo { descriptorPool = drawPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
                Check(api.vkAllocateDescriptorSets(in alloc, out drawSets[i]), "vkAllocateDescriptorSets(UI)");
            }

            var samplerInfo = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Linear,
                minFilter = VkFilter.Linear,
                addressModeU = VkSamplerAddressMode.ClampToEdge,
                addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge,
            };
            Check(api.vkCreateSampler(in samplerInfo, out drawSampler), "vkCreateSampler(UI)");

            VkShaderModule vertex = CreateDrawShader(QuadVertex, "ui.vert", UIShaderKind.Vertex);
            VkShaderModule fragment = VkShaderModule.Null;
            try
            {
                fragment = CreateDrawShader(QuadFragment, "ui.frag", UIShaderKind.Fragment);
                fixed (byte* entryPoint = "main\0"u8)
                {
                    var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                    stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vertex, pName = entryPoint };
                    stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragment, pName = entryPoint };
                    var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                    var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                    var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                    var raster = new VkPipelineRasterizationStateCreateInfo
                    {
                        polygonMode = VkPolygonMode.Fill, cullMode = VkCullModeFlags.None,
                        frontFace = VkFrontFace.CounterClockwise, lineWidth = 1.0f,
                    };
                    var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                    var blend = new VkPipelineColorBlendAttachmentState
                    {
                        blendEnable = true,
                        srcColorBlendFactor = VkBlendFactor.SrcAlpha,
                        dstColorBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                        colorBlendOp = VkBlendOp.Add,
                        srcAlphaBlendFactor = VkBlendFactor.One,
                        dstAlphaBlendFactor = VkBlendFactor.OneMinusSrcAlpha,
                        alphaBlendOp = VkBlendOp.Add,
                        colorWriteMask = VkColorComponentFlags.All,
                    };
                    var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blend };
                    var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                    var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                    VkFormat format = UIFormat;
                    var rendering = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &format };
                    var info = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &rendering,
                        stageCount = 2, pStages = stages,
                        pVertexInputState = &vertexInput, pInputAssemblyState = &assembly,
                        pViewportState = &viewportState, pRasterizationState = &raster,
                        pMultisampleState = &multisample, pColorBlendState = &colorBlend,
                        pDynamicState = &dynamic, layout = drawPipelineLayout,
                    };
                    Check(api.vkCreateGraphicsPipeline(VkPipelineCache.Null, info, out drawPipeline), "vkCreateGraphicsPipeline(UI)");
                }
            }
            finally
            {
                api.vkDestroyShaderModule(vertex);
                if (fragment != VkShaderModule.Null) api.vkDestroyShaderModule(fragment);
            }

            drawInitialized = true;
            CreateGraphicsTargets();
        }

        private void CreateGraphicsTargets()
        {
            if (!drawInitialized || swapchainImages.Length == 0) return;
            renderViews = new VkImageView[swapchainImages.Length];
            for (int i = 0; i < renderViews.Length; i++) renderViews[i] = CreateDrawView(swapchainImages[i]);
            for (int i = 0; i < FrameCount; i++)
            {
                // The atlas is independent of the swapchain and survives every
                // console/UI switch; allocate it only on initial renderer setup.
                if (atlasImages[i] == VkImage.Null)
                {
                    atlasImages[i] = CreateDrawImage(UIVulkanCanvas.TextureAtlasWidth,
                        UIVulkanCanvas.TextureAtlasHeight, VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, out atlasMemories[i]);
                    atlasViews[i] = CreateDrawView(atlasImages[i]);
                }
                VkFormat backdropFormat = UIFormat;
                backdropImages[i] = CreateDrawImage(width, height,
                    VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, out backdropMemories[i], backdropFormat);
                backdropViews[i] = CreateDrawView(backdropImages[i], backdropFormat);
                backdropReady[i] = false;
                var textures = stackalloc VkDescriptorImageInfo[2];
                textures[0] = new VkDescriptorImageInfo { sampler = drawSampler, imageView = atlasViews[i], imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
                textures[1] = new VkDescriptorImageInfo { sampler = drawSampler, imageView = backdropViews[i], imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
                var writes = stackalloc VkWriteDescriptorSet[2];
                for (uint binding = 0; binding < 2; binding++)
                    writes[binding] = new VkWriteDescriptorSet
                    {
                        dstSet = drawSets[i], dstBinding = binding,
                        descriptorCount = 1, descriptorType = VkDescriptorType.CombinedImageSampler,
                        pImageInfo = &textures[binding],
                    };
                api.vkUpdateDescriptorSets(writes[0]);
                api.vkUpdateDescriptorSets(writes[1]);
            }
        }

        // These views and blur targets depend on the window dimensions or
        // swapchain, unlike the persistent atlas images.
        private void DestroyPresentationTargets()
        {
            if (device == VkDevice.Null) return;
            foreach (VkImageView view in renderViews)
                if (view != VkImageView.Null) api.vkDestroyImageView(view);
            renderViews = Array.Empty<VkImageView>();
            for (int i = 0; i < FrameCount; i++)
            {
                if (backdropViews[i] != VkImageView.Null) api.vkDestroyImageView(backdropViews[i]);
                if (backdropImages[i] != VkImage.Null) api.vkDestroyImage(backdropImages[i]);
                if (backdropMemories[i] != VkDeviceMemory.Null) api.vkFreeMemory(backdropMemories[i]);
                backdropViews[i] = VkImageView.Null;
                backdropImages[i] = VkImage.Null;
                backdropMemories[i] = VkDeviceMemory.Null;
            }
        }

        private void DestroyGraphicsTargets()
        {
            if (device == VkDevice.Null) return;
            DestroyPresentationTargets();
            Array.Clear(slotAtlasRevision);
            Array.Clear(uploadedRowRevisions);
            for (int i = 0; i < FrameCount; i++)
            {
                if (atlasViews[i] != VkImageView.Null) api.vkDestroyImageView(atlasViews[i]);
                if (atlasImages[i] != VkImage.Null) api.vkDestroyImage(atlasImages[i]);
                if (atlasMemories[i] != VkDeviceMemory.Null) api.vkFreeMemory(atlasMemories[i]);
                atlasViews[i] = VkImageView.Null;
                atlasImages[i] = VkImage.Null;
                atlasMemories[i] = VkDeviceMemory.Null;
            }
        }

        private void DestroyGraphics()
        {
            DestroyGraphicsTargets();
            if (device == VkDevice.Null) return;
            if (drawPipeline != VkPipeline.Null) api.vkDestroyPipeline(drawPipeline);
            if (drawPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(drawPipelineLayout);
            if (drawSampler != VkSampler.Null) api.vkDestroySampler(drawSampler);
            if (drawPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(drawPool);
            if (drawSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(drawSetLayout);
            drawPipeline = VkPipeline.Null;
            drawPipelineLayout = VkPipelineLayout.Null;
            drawSampler = VkSampler.Null;
            drawPool = VkDescriptorPool.Null;
            drawSetLayout = VkDescriptorSetLayout.Null;
            drawInitialized = false;
        }

        private void BeginDrawRendering(VkCommandBuffer cmd, uint imageIndex, bool clear)
        {
            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = renderViews[imageIndex],
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = clear ? VkAttachmentLoadOp.Clear : VkAttachmentLoadOp.Load,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 1.0f),
            };
            var info = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)width, (uint)height),
                layerCount = 1, colorAttachmentCount = 1, pColorAttachments = &attachment,
            };
            api.vkCmdBeginRendering(cmd, &info);
            api.vkCmdSetViewport(cmd, 0, 0, width, height, 0, 1);
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, drawPipeline);
        }

        // Snapshot the already-painted backdrop before drawing a frosted glass
        // region. A blur pass never samples the image currently being written.
        private void SnapshotBackdrop(VkCommandBuffer cmd, uint imageIndex, int slot)
        {
            api.vkCmdEndRendering(cmd);
            ImageBarrier(cmd, swapchainImages[imageIndex], VkImageLayout.ColorAttachmentOptimal, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead);
            // After the draws that sampled an earlier snapshot of this frame.
            ImageBarrier(cmd, backdropImages[slot], VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.None, VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
            var region = new VkImageCopy
            {
                srcSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                dstSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                extent = new VkExtent3D((uint)width, (uint)height, 1),
            };
            api.vkCmdCopyImage(cmd, swapchainImages[imageIndex], VkImageLayout.TransferSrcOptimal,
                backdropImages[slot], VkImageLayout.TransferDstOptimal, 1, &region);
            ImageBarrier(cmd, backdropImages[slot], VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
            ImageBarrier(cmd, swapchainImages[imageIndex], VkImageLayout.TransferSrcOptimal, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
            BeginDrawRendering(cmd, imageIndex, false);
        }

        public void Present(UIVulkanCanvas canvas)
        {
            if (canvas.Width != width || canvas.Height != height || swapchainDirty)
            {
                // A hidden or minimized overlay has no presentable extent; the next
                // resize repaints once the surface matches the client again.
                if (!SurfaceMatches(canvas.Width, canvas.Height)) { swapchainDirty = true; return; }
                Check(api.vkDeviceWaitIdle(), "vkDeviceWaitIdle(UI resize)");
                CreateSwapchain(canvas.Width, canvas.Height);
            }

            int slot = (int)(submittedFrames % FrameCount);
            if (submittedFrames >= FrameCount)
            {
                ulong readyValue = submittedFrames - FrameCount + 1;
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &readyValue };
                // Allow one display interval for UI-only GPU backpressure so
                // a missed two-millisecond deadline doesn't skip a slide frame.
                // This never waits on the emulator's execution thread.
                VkResult result = api.vkWaitSemaphores(&wait, 16_000_000);
                if (result == VkResult.Timeout) return;
                Check(result, "vkWaitSemaphores(UI GPU)");
            }

            // Reuse the same 16 MB managed/mapped staging surfaces. Per-frame
            // painting does not allocate a new full-screen bitmap or GDI HDC.
            PrepareAtlas(canvas, out int rows);
            uint imageIndex = (uint)slot;
            if (!offscreen)
            {
                VkResult acquired = api.vkAcquireNextImageKHR(swapchain, 16_000_000, acquireSemaphores[slot], VkFence.Null, out imageIndex);
                if (acquired == VkResult.NotReady || acquired == VkResult.Timeout) return;
                if (acquired == VkResult.ErrorOutOfDateKHR) { swapchainDirty = true; return; }
                if (acquired != VkResult.Success && acquired != VkResult.SuboptimalKHR) Check(acquired, "vkAcquireNextImageKHR(UI GPU)");
                if (acquired == VkResult.SuboptimalKHR) swapchainDirty = true;
            }


            Check(api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None), "vkResetCommandPool(UI GPU)");
            VkCommandBuffer cmd = commands[slot];
            Check(api.vkBeginCommandBuffer(cmd, VkCommandBufferUsageFlags.OneTimeSubmit), "vkBeginCommandBuffer(UI GPU)");
            // Every draw binds the backdrop, also in a frame that takes no snapshot.
            if (!backdropReady[slot])
            {
                ImageBarrier(cmd, backdropImages[slot], VkImageLayout.Undefined, VkImageLayout.ShaderReadOnlyOptimal,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None,
                    VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
                backdropReady[slot] = true;
            }

            if (slotAtlasRevision[slot] != atlasRevision)
            {
                long previousRevision = slotAtlasRevision[slot];
                bool initialize = previousRevision == 0;
                const int rowBytes = UIVulkanCanvas.TextureAtlasWidth * sizeof(int);
                bool uploading = false;
                int row = 0;
                fixed (int* source = atlasPixels)
                {
                    while (row < rows)
                    {
                        if (!initialize && atlasRowRevisions[row] == uploadedRowRevisions[slot, row])
                        {
                            row++;
                            continue;
                        }
                        int first = row++;
                        while (row < rows && (initialize || atlasRowRevisions[row] != uploadedRowRevisions[slot, row])) row++;
                        if (!uploading)
                        {
                            // This slot's preceding GPU work has completed.
                            // Preserve all unmodified rows in its existing image.
                            ImageBarrier(cmd, atlasImages[slot],
                                initialize ? VkImageLayout.Undefined : VkImageLayout.ShaderReadOnlyOptimal,
                                VkImageLayout.TransferDstOptimal,
                                initialize ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.FragmentShader,
                                initialize ? VkAccessFlags2.None : VkAccessFlags2.ShaderSampledRead,
                                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite);
                            uploading = true;
                        }
                        int offset = first * rowBytes;
                        int bytes = (row - first) * rowBytes;
                        Buffer.MemoryCopy((byte*)source + offset, (byte*)uploadPixels[slot].ToPointer() + offset,
                            (long)uploadCapacity - offset, bytes);
                        var copy = new VkBufferImageCopy
                        {
                            bufferOffset = (ulong)offset,
                            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                            imageOffset = new VkOffset3D(0, first, 0),
                            imageExtent = new VkExtent3D(UIVulkanCanvas.TextureAtlasWidth, (uint)(row - first), 1),
                        };
                        api.vkCmdCopyBufferToImage(cmd, uploadBuffers[slot], atlasImages[slot], VkImageLayout.TransferDstOptimal, 1, &copy);
                        for (int uploaded = first; uploaded < row; uploaded++)
                            uploadedRowRevisions[slot, uploaded] = atlasRowRevisions[uploaded];
                    }
                }
                if (uploading)
                    ImageBarrier(cmd, atlasImages[slot], VkImageLayout.TransferDstOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                        VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite,
                        VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
                slotAtlasRevision[slot] = atlasRevision;
            }
            // After a stage the submission waits for the image's acquisition in.
            ImageBarrier(cmd, swapchainImages[imageIndex], VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);

            BeginDrawRendering(cmd, imageIndex, true);
            VkDescriptorSet set = drawSets[slot];
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, drawPipelineLayout, 0, 1, &set, 0, null);
            foreach (UIDrawCommand draw in canvas.Commands)
            {
                int left = Math.Clamp(draw.ClipLeft, 0, width);
                int top = Math.Clamp(draw.ClipTop, 0, height);
                int right = Math.Clamp(draw.ClipRight, 0, width);
                int bottom = Math.Clamp(draw.ClipBottom, 0, height);
                if (right <= left || bottom <= top) continue;
                if (draw.Shape == UIShape.Blur)
                {
                    SnapshotBackdrop(cmd, imageIndex, slot);
                    api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, drawPipelineLayout, 0, 1, &set, 0, null);
                }

                api.vkCmdSetScissor(cmd, left, top, (uint)(right - left), (uint)(bottom - top));
                var push = new UIPush
                {
                    X = draw.X, Y = draw.Y, W = draw.Width, H = draw.Height,
                    U = draw.U, V = draw.V, UW = draw.UWidth, VH = draw.VHeight,
                    Radius = draw.Radius, Opacity = draw.Opacity, Shape = (float)draw.Shape,
                    R = draw.Shape is UIShape.Fog or UIShape.Glow ? ((draw.Color >> 16) & 255) / 255.0f : (draw.Color & 255) / 255.0f,
                    G = ((draw.Color >> 8) & 255) / 255.0f,
                    B = draw.Shape is UIShape.Fog or UIShape.Glow ? (draw.Color & 255) / 255.0f : ((draw.Color >> 16) & 255) / 255.0f,
                    A = 1.0f, ScreenWidth = width, ScreenHeight = height, PixelX = draw.Time,
                };
                api.vkCmdPushConstants(cmd, drawPipelineLayout, VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment,
                    0, (uint)sizeof(UIPush), &push);
                api.vkCmdDraw(cmd, 6, 1, 0, 0);
            }
            api.vkCmdEndRendering(cmd);
            if (!Capture.TryPresentHost(cmd, swapchainImages[imageIndex], offscreen ? VkImageLayout.TransferSrcOptimal : VkImageLayout.PresentSrcKHR) && !offscreen)
                ImageBarrier(cmd, swapchainImages[imageIndex], VkImageLayout.ColorAttachmentOptimal, VkImageLayout.PresentSrcKHR,
                    VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None);
            Check(api.vkEndCommandBuffer(cmd), "vkEndCommandBuffer(UI GPU)");

            ulong value = submittedFrames + 1;
            var acquireWait = new VkSemaphoreSubmitInfo { semaphore = acquireSemaphores[slot], stageMask = VkPipelineStageFlags2.ColorAttachmentOutput | VkPipelineStageFlags2.Copy };
            var signals = stackalloc VkSemaphoreSubmitInfo[2];
            signals[0] = new VkSemaphoreSubmitInfo { semaphore = timeline, value = value, stageMask = VkPipelineStageFlags2.AllCommands };
            if (!offscreen) signals[1] = new VkSemaphoreSubmitInfo { semaphore = presentSemaphores[imageIndex], stageMask = VkPipelineStageFlags2.AllCommands };
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
            var submit = new VkSubmitInfo2
            {
                waitSemaphoreInfoCount = offscreen ? 0u : 1, pWaitSemaphoreInfos = &acquireWait,
                commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo,
                signalSemaphoreInfoCount = offscreen ? 1u : 2, pSignalSemaphoreInfos = signals,
            };
            Check(Capture.Submit(api, queue, submit, VkFence.Null), "vkQueueSubmit2(UI GPU)");
            submittedFrames = value;
            if (offscreen) return;
            VkResult present = api.vkQueuePresentKHR(queue, presentSemaphores[imageIndex], swapchain, imageIndex);
            if (present == VkResult.ErrorOutOfDateKHR || present == VkResult.SuboptimalKHR)
                swapchainDirty = true;
            else Check(present, "vkQueuePresentKHR(UI GPU)");
        }
    }
}
