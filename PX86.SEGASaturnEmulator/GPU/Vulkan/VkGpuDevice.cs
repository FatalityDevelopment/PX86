using System;
using System.Runtime.InteropServices;

using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.SEGASaturnEmulator.GPU
{
    // Scanout pixel processing runs in a Vulkan compute pipeline on the renderer thread.
    public sealed unsafe partial class SaturnVulkan
    {
        private const int OutputHeight = NativeHeight;

        [StructLayout(LayoutKind.Sequential)]
        private struct BlitRegion
        {
            public VkImageSubresourceLayers Source;
            public VkOffset3D SourceStart;
            public VkOffset3D SourceEnd;
            public VkImageSubresourceLayers Destination;
            public VkOffset3D DestinationStart;
            public VkOffset3D DestinationEnd;
        }

        private sealed class Writes
        {
            public readonly uint[] Values;
            public readonly int[] Indices;
            public readonly bool[] Dirty;
            public int Count;
            public bool Reset;
            public Writes(int words)
            {
                Values = new uint[words];
                Indices = new int[words];
                Dirty = new bool[words];
            }
            public void Clear()
            {
                for (int i = 0; i < Count; i++) Dirty[Indices[i]] = false;
                Count = 0;
                Reset = false;
            }
        }
        private Writes pending, active;
        private bool pendingFrame;
        private int pendingFrameWidth = 320, activeFrameWidth = 320;
        private int pendingFrameHeight = 224, activeFrameHeight = 224;
        private readonly VkBuffer[] gpuStateBuffers = new VkBuffer[FrameCount];
        private readonly VkDeviceMemory[] gpuStateMemory = new VkDeviceMemory[FrameCount];
        
        private readonly VkDescriptorSet[] gpuSets = new VkDescriptorSet[FrameCount];
        private VkDescriptorSetLayout gpuSetLayout;
        private VkDescriptorPool gpuPool;
        private VkPipelineLayout gpuPipelineLayout;
        private VkPipeline gpuPipeline, drawPipeline, layerPipeline, composePipeline;
        private VkBuffer scaledFramebuffer;
        private VkDeviceMemory scaledFramebufferMemory;
        private ulong scaledFramebufferBytes = 4;
        private bool scaledFramebufferSeed;
        private VkImage gpuOutput;
        private VkImageView gpuOutputView;
        private VkDeviceMemory gpuOutputMemory;
        private VkImageLayout gpuOutputLayout = VkImageLayout.Undefined;

        // Vulkan memory type selection follows the PS2 VkGsDevice allocation model.
        // This is used when allocating GPU resources, never during frame rendering.
        private int FindMemoryType(uint typeBits, VkMemoryPropertyFlags required)
        {
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);

            for (int i = 0; i < memory.memoryTypeCount; i++)
            {
                if ((typeBits & (1u << i)) == 0)
                    continue;

                if ((memory.memoryTypes[i].propertyFlags & required) != required)
                    continue;

                return i;
            }

            ErrorContext = $"No compatible Vulkan memory type: supported=0x{typeBits:X8}, required={required}.";
            return -2;
        }

        private int CreateGPUBuffer(int slot)
        {
            var info = new VkBufferCreateInfo
            {
                size = (ulong)GPUInputBytes,
                usage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult createBuffer = api.vkCreateBuffer(in info, out gpuStateBuffers[slot]);
            if (createBuffer != VkResult.Success)
            {
                ErrorContext = $"vkCreateBuffer for Saturn video frame {slot} failed: {createBuffer}.";
                return -2;
            }

            api.vkGetBufferMemoryRequirements(gpuStateBuffers[slot], out VkMemoryRequirements requirements);
            int memoryType = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (memoryType < 0)
                return memoryType;

            var allocate = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = (uint)memoryType
            };
            VkResult allocateBufferMemory = api.vkAllocateMemory(&allocate, out gpuStateMemory[slot]);
            if (allocateBufferMemory != VkResult.Success)
            {
                ErrorContext = $"vkAllocateMemory for Saturn video state buffer {slot} failed: {allocateBufferMemory}.";
                return -2;
            }
            VkResult bindBufferMemory = api.vkBindBufferMemory(gpuStateBuffers[slot], gpuStateMemory[slot], 0);
            if (bindBufferMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindBufferMemory for Saturn video state buffer {slot} failed: {bindBufferMemory}.";
                return -2;
            }
            return 0;
        }

        private ulong LayerOffset => (ulong)renderScale * (ulong)renderScale * HWController.VDP1.FramebufferPlaneBytes;

        private int CreateScaledFramebuffer()
        {
            // Behind the enhanced sprites, the backgrounds of a frame at their own size: eight words per dot.
            scaledFramebufferBytes = Enhanced ? LayerOffset + NativeWidth * NativeHeight * 32 : 4;
            var info = new VkBufferCreateInfo
            {
                size = scaledFramebufferBytes, usage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateBuffer(in info, out scaledFramebuffer);
            if (result != VkResult.Success) return VDP1Failure("scaled framebuffer", result);
            api.vkGetBufferMemoryRequirements(scaledFramebuffer, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (type < 0) return type;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            result = api.vkAllocateMemory(&allocation, out scaledFramebufferMemory);
            if (result == VkResult.Success) result = api.vkBindBufferMemory(scaledFramebuffer, scaledFramebufferMemory, 0);
            if (result != VkResult.Success) return VDP1Failure("scaled framebuffer memory", result);
            scaledFramebufferSeed = Enhanced;
            return 0;
        }

        private void ReleaseScaledFramebuffer()
        {
            if (scaledFramebuffer != VkBuffer.Null) api.vkDestroyBuffer(scaledFramebuffer);
            if (scaledFramebufferMemory != VkDeviceMemory.Null) api.vkFreeMemory(scaledFramebufferMemory);
            scaledFramebuffer = VkBuffer.Null;
            scaledFramebufferMemory = VkDeviceMemory.Null;
        }

        private int ApplyRenderSize()
        {
            string setting = Volatile.Read(ref requestedRenderSize);
            if (setting == activeRenderSize) return 0;
            int lines = PX86.Menus.ConsoleSettings.SEGASaturn.RenderLinesOf(setting);
            float factor = PX86.Menus.ConsoleSettings.SEGASaturn.RenderScaleOf(setting);
            int numerator = lines != 0 ? lines / 120 : factor == (int)factor ? (int)factor : (int)Math.Round(factor * 65536.0);
            int denominator = lines != 0 ? 2 : factor == (int)factor ? 1 : 65536;
            if (numerator == scaleNumerator && denominator == scaleDenominator && lines == activeRenderLines)
            {
                activeRenderSize = setting;
                return 0;
            }
            VkResult idle = api.vkDeviceWaitIdle();
            if (idle != VkResult.Success) return VDP1Failure("render-size synchronization", idle);
            ReleaseUpscaling();
            ReleaseScaledFramebuffer();
            scaleNumerator = numerator;
            scaleDenominator = denominator;
            activeRenderLines = lines;
            renderScale = (numerator + denominator - 1) / denominator;
            int result = CreateScaledFramebuffer();
            if (result < 0) return result;
            result = CreateGPUImage();
            if (result < 0) return result;
            activeRenderSize = setting;
            return 0;
        }

        private int CreateGPUImage()
        {
            if (gpuOutput != VkImage.Null)
            {
                api.vkDestroyImageView(gpuOutputView);
                api.vkDestroyImage(gpuOutput);
                api.vkFreeMemory(gpuOutputMemory);
                gpuOutputView = VkImageView.Null;
                gpuOutput = VkImage.Null;
                gpuOutputMemory = VkDeviceMemory.Null;
            }

            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                extent = new VkExtent3D((uint)ScanoutCapacityWidth, (uint)ScanoutCapacityHeight, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst,
                sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined
            };
            VkResult createOutputImage = api.vkCreateImage(in info, out gpuOutput);
            if (createOutputImage != VkResult.Success)
            {
                ErrorContext = $"vkCreateImage for Saturn video framebuffer failed: {createOutputImage}.";
                return -2;
            }

            api.vkGetImageMemoryRequirements(gpuOutput, out VkMemoryRequirements requirements);
            int memoryType = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (memoryType < 0)
                return memoryType;

            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = (uint)memoryType
            };
            VkResult allocateOutputMemory = api.vkAllocateMemory(&allocation, out gpuOutputMemory);
            if (allocateOutputMemory != VkResult.Success)
            {
                ErrorContext = $"vkAllocateMemory for Saturn video framebuffer failed: {allocateOutputMemory}.";
                return -2;
            }
            VkResult bindOutputMemory = api.vkBindImageMemory(gpuOutput, gpuOutputMemory, 0);
            if (bindOutputMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindImageMemory for Saturn video framebuffer failed: {bindOutputMemory}.";
                return -2;
            }

            var view = new VkImageViewCreateInfo
            {
                image = gpuOutput,
                viewType = VkImageViewType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            VkResult createOutputView = api.vkCreateImageView(in view, out gpuOutputView);
            if (createOutputView != VkResult.Success)
            {
                ErrorContext = $"vkCreateImageView for Saturn video framebuffer failed: {createOutputView}.";
                return -2;
            }

            gpuOutputLayout = VkImageLayout.Undefined;
            return UpdateGPUDescriptors();
        }

        private int UpdateGPUDescriptors()
        {
            var writes = stackalloc VkWriteDescriptorSet[3];
            for (int i = 0; i < FrameCount; i++)
            {
                var buffer = new VkDescriptorBufferInfo
                {
                    buffer = gpuStateBuffers[0],
                    offset = 0,
                    range = (ulong)GPUInputBytes
                };
                var image = new VkDescriptorImageInfo
                {
                    imageView = gpuOutputView,
                    imageLayout = VkImageLayout.General
                };
                writes[0] = new VkWriteDescriptorSet
                {
                    dstSet = gpuSets[i], dstBinding = 0,
                    descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer,
                    pBufferInfo = &buffer
                };
                writes[1] = new VkWriteDescriptorSet
                {
                    dstSet = gpuSets[i], dstBinding = 1,
                    descriptorCount = 1, descriptorType = VkDescriptorType.StorageImage,
                    pImageInfo = &image
                };
                var scaled = new VkDescriptorBufferInfo { buffer = scaledFramebuffer, offset = 0, range = scaledFramebufferBytes };
                writes[2] = new VkWriteDescriptorSet
                {
                    dstSet = gpuSets[i], dstBinding = 2,
                    descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer,
                    pBufferInfo = &scaled
                };
                api.vkUpdateDescriptorSets(3, writes, 0, null);
            }

            return 0;
        }

        private int InitializeGPU()
        {
            if (CreateGPUBuffer(0) < 0) return -2;
            if (CreateScaledFramebuffer() < 0) return -2;

            var bindings = stackalloc VkDescriptorSetLayoutBinding[3];
            bindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1, descriptorType = VkDescriptorType.StorageImage,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            bindings[2] = new VkDescriptorSetLayoutBinding
            {
                binding = 2, descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute
            };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 3, pBindings = bindings };
            VkResult createSetLayout = api.vkCreateDescriptorSetLayout(in layout, out gpuSetLayout);
            if (createSetLayout != VkResult.Success)
            {
                ErrorContext = $"vkCreateDescriptorSetLayout for Saturn video failed: {createSetLayout}.";
                return -2;
            }

            var push = new VkPushConstantRange { offset = 0, size = 28, stageFlags = VkShaderStageFlags.Compute };
            VkDescriptorSetLayout setLayout = gpuSetLayout;
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            VkResult createPipelineLayout = api.vkCreatePipelineLayout(in pipelineLayout, out gpuPipelineLayout);
            if (createPipelineLayout != VkResult.Success)
            {
                ErrorContext = $"vkCreatePipelineLayout for Saturn video failed: {createPipelineLayout}.";
                return -2;
            }

            var poolSizes = stackalloc VkDescriptorPoolSize[2];
            poolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = FrameCount * 2 };
            poolSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = FrameCount };
            var poolInfo = new VkDescriptorPoolCreateInfo
            {
                maxSets = FrameCount,
                poolSizeCount = 2,
                pPoolSizes = poolSizes
            };
            VkResult createDescriptorPool = api.vkCreateDescriptorPool(in poolInfo, out gpuPool);
            if (createDescriptorPool != VkResult.Success)
            {
                ErrorContext = $"vkCreateDescriptorPool for Saturn video failed: {createDescriptorPool}.";
                return -2;
            }

            for (int i = 0; i < FrameCount; i++)
            {
                var allocation = new VkDescriptorSetAllocateInfo
                {
                    descriptorPool = gpuPool, descriptorSetCount = 1, pSetLayouts = &setLayout
                };
                VkResult allocateDescriptorSet = api.vkAllocateDescriptorSets(in allocation, out gpuSets[i]);
                if (allocateDescriptorSet != VkResult.Success)
                {
                    ErrorContext = $"vkAllocateDescriptorSets for Saturn video frame {i} failed: {allocateDescriptorSet}.";
                    return -2;
                }
            }

            int built = CreateVideoPipeline("SCANOUT", out gpuPipeline);
            if (built == 0) built = CreateVideoPipeline("DRAW", out drawPipeline);
            if (built == 0) built = CreateVideoPipeline("LAYERS", out layerPipeline);
            if (built == 0) built = CreateVideoPipeline("COMPOSE", out composePipeline);
            if (built < 0) return built;

            int created = CreateGPUImage();
            if (created < 0) return created;
            if (Volatile.Read(ref graphicsMode) >= 2)
                return InitializeUpscaling();
            return 0;
        }

        private int CreateVideoPipeline(string step, out VkPipeline created)
        {
            created = VkPipeline.Null;
            int result = SaturnShaders.CompileShader(HWController.VDP2.ShaderOf(step), out byte[] bytecode, out string context, step);
            if (result < 0)
            {
                ErrorContext = context;
                return result;
            }

            fixed (byte* code = bytecode)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo
                {
                    codeSize = (nuint)bytecode.Length,
                    pCode = (uint*)code
                };
                VkResult createShader = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule shader);
                if (createShader != VkResult.Success)
                {
                    ErrorContext = $"vkCreateShaderModule for Saturn video failed: {createShader}.";
                    return -2;
                }

                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = shader,
                    pName = entry
                };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = gpuPipelineLayout };
                VkResult build = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out created);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(shader);
                if (build != VkResult.Success)
                {
                    ErrorContext = $"vkCreateComputePipeline for Saturn video failed: {build}.";
                    return -2;
                }
            }

            return 0;
        }

        private void RecordGPU(VkCommandBuffer command, int slot, uint imageIndex, bool clearOutput, int mode)
        {
            Transition(command, gpuOutput, gpuOutputLayout, VkImageLayout.General,
                gpuOutputLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.AllTransfer,
                gpuOutputLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite);

            if (clearOutput || gpuOutputLayout == VkImageLayout.Undefined)
            {
                var clear = new VkClearColorValue();
                var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
                api.vkCmdClearColorImage(command, gpuOutput, VkImageLayout.General, &clear, 1, &range);
                Transition(command, gpuOutput, VkImageLayout.General, VkImageLayout.General,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                    VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite);
            }

            VkDescriptorSet set = gpuSets[slot];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
            RecordScanout(command);

            if (mode >= 2)
                RecordUpscaling(command, ScanoutWidth, ScanoutHeight, mode, FilterFactor);

            Transition(command, gpuOutput, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            gpuOutputLayout = VkImageLayout.TransferSrcOptimal;

            // After the stage the submission waits for the image's acquisition in.
            Transition(command, images[imageIndex], VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);

            // Present only the visible scanlines of the completed frame.
            // Interlace mode 2 contains two fields in the same image.
            GetViewport(out int destinationX, out int destinationY, out int destinationWidth, out int destinationHeight);

            var color = new VkClearColorValue();
            var colorRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            api.vkCmdClearColorImage(command, images[imageIndex], VkImageLayout.TransferDstOptimal, &color, 1, &colorRange);
            Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);

            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D(0, 0, 0),
                SourceEnd = new VkOffset3D(ScanoutWidth * (mode >= 2 ? FilterFactor : 1), ScanoutHeight * (mode >= 2 ? FilterFactor : 1), 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                DestinationStart = new VkOffset3D(destinationX, destinationY, 0),
                DestinationEnd = new VkOffset3D(destinationX + destinationWidth, destinationY + destinationHeight, 1)
            };
            api.vkCmdBlitImage(command, mode >= 2 ? upscaledImage : gpuOutput, VkImageLayout.TransferSrcOptimal,
                images[imageIndex], VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region, mode == 0 ? VkFilter.Nearest : VkFilter.Linear);

            if (gameplayCapture.TryPresent(command, slot, images[imageIndex])) return;
            Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.None, VkAccessFlags2.None);
        }

        private void ReleaseGPU()
        {
            ReleaseUpscaling();
            if (device == VkDevice.Null)
                return;

            ReleaseScaledFramebuffer();
            if (gpuPipeline != VkPipeline.Null)
                api.vkDestroyPipeline(gpuPipeline);
            if (drawPipeline != VkPipeline.Null)
                api.vkDestroyPipeline(drawPipeline);
            if (layerPipeline != VkPipeline.Null)
                api.vkDestroyPipeline(layerPipeline);
            if (composePipeline != VkPipeline.Null)
                api.vkDestroyPipeline(composePipeline);
            if (gpuPool != VkDescriptorPool.Null)
                api.vkDestroyDescriptorPool(gpuPool);
            if (gpuPipelineLayout != VkPipelineLayout.Null)
                api.vkDestroyPipelineLayout(gpuPipelineLayout);
            if (gpuSetLayout != VkDescriptorSetLayout.Null)
                api.vkDestroyDescriptorSetLayout(gpuSetLayout);

            if (gpuOutputView != VkImageView.Null)
                api.vkDestroyImageView(gpuOutputView);
            if (gpuOutput != VkImage.Null)
                api.vkDestroyImage(gpuOutput);
            if (gpuOutputMemory != VkDeviceMemory.Null)
                api.vkFreeMemory(gpuOutputMemory);

            for (int i = 0; i < FrameCount; i++)
            {
                if (gpuStateBuffers[i] != VkBuffer.Null)
                    api.vkDestroyBuffer(gpuStateBuffers[i]);
                if (gpuStateMemory[i] != VkDeviceMemory.Null)
                    api.vkFreeMemory(gpuStateMemory[i]);
            }
        }
    }
}

