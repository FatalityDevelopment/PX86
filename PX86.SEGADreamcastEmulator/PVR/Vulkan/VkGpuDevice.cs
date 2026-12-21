using System;
using System.Runtime.InteropServices;

using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // Scanout pixel processing runs in a Vulkan compute pipeline on the renderer thread.
    public sealed unsafe partial class DreamcastVulkan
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

        private int activeFrameWidth = 320, activeFrameHeight = 224;
        private readonly VkBuffer[] gpuStateBuffers = new VkBuffer[FrameCount];
        private readonly VkDeviceMemory[] gpuStateMemory = new VkDeviceMemory[FrameCount];
        
        private readonly VkDescriptorSet[] gpuSets = new VkDescriptorSet[FrameCount];
        private VkDescriptorSetLayout gpuSetLayout;
        private VkDescriptorPool gpuPool;
        private VkPipelineLayout gpuPipelineLayout;
        private VkPipeline gpuPipeline;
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
                ErrorContext = $"vkCreateBuffer for Dreamcast video frame {slot} failed: {createBuffer}.";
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
                ErrorContext = $"vkAllocateMemory for Dreamcast video state buffer {slot} failed: {allocateBufferMemory}.";
                return -2;
            }
            VkResult bindBufferMemory = api.vkBindBufferMemory(gpuStateBuffers[slot], gpuStateMemory[slot], 0);
            if (bindBufferMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindBufferMemory for Dreamcast video state buffer {slot} failed: {bindBufferMemory}.";
                return -2;
            }
            return 0;
        }

        private int ApplyRenderSize()
        {
            string setting = Volatile.Read(ref requestedRenderSize);
            if (setting == activeRenderSize) return 0;
            int lines = PX86.Menus.ConsoleSettings.SEGADreamcast.RenderLinesOf(setting);
            float factor = lines != 0 ? lines / 480f : PX86.Menus.ConsoleSettings.SEGADreamcast.RenderScaleOf(setting);
            VkResult idle = api.vkDeviceWaitIdle();
            if (idle != VkResult.Success) return RasterFailure("render-size synchronization", idle);
            ReleaseRasterTargets();
            renderScale = factor;
            activeRenderLines = lines;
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
                ErrorContext = $"vkCreateImage for Dreamcast video framebuffer failed: {createOutputImage}.";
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
                ErrorContext = $"vkAllocateMemory for Dreamcast video framebuffer failed: {allocateOutputMemory}.";
                return -2;
            }
            VkResult bindOutputMemory = api.vkBindImageMemory(gpuOutput, gpuOutputMemory, 0);
            if (bindOutputMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindImageMemory for Dreamcast video framebuffer failed: {bindOutputMemory}.";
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
                ErrorContext = $"vkCreateImageView for Dreamcast video framebuffer failed: {createOutputView}.";
                return -2;
            }

            gpuOutputLayout = VkImageLayout.Undefined;
            return UpdateGPUDescriptors();
        }

        private int UpdateGPUDescriptors()
        {
            var writes = stackalloc VkWriteDescriptorSet[2];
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
                api.vkUpdateDescriptorSets(2, writes, 0, null);
            }

            return 0;
        }

        private int InitializeGPU()
        {
            if (CreateGPUBuffer(0) < 0) return -2;

            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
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
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            VkResult createSetLayout = api.vkCreateDescriptorSetLayout(in layout, out gpuSetLayout);
            if (createSetLayout != VkResult.Success)
            {
                ErrorContext = $"vkCreateDescriptorSetLayout for Dreamcast video failed: {createSetLayout}.";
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
                ErrorContext = $"vkCreatePipelineLayout for Dreamcast video failed: {createPipelineLayout}.";
                return -2;
            }

            var poolSizes = stackalloc VkDescriptorPoolSize[2];
            poolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = FrameCount };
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
                ErrorContext = $"vkCreateDescriptorPool for Dreamcast video failed: {createDescriptorPool}.";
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
                    ErrorContext = $"vkAllocateDescriptorSets for Dreamcast video frame {i} failed: {allocateDescriptorSet}.";
                    return -2;
                }
            }

            int result = DreamcastShaders.CompileShader(shaderSource, out byte[] bytecode, out string context);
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
                    ErrorContext = $"vkCreateShaderModule for Dreamcast video failed: {createShader}.";
                    return -2;
                }

                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = shader,
                    pName = entry
                };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = gpuPipelineLayout };
                VkResult build = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out gpuPipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(shader);
                if (build != VkResult.Success)
                {
                    ErrorContext = $"vkCreateComputePipeline for Dreamcast video failed: {build}.";
                    return -2;
                }
            }

            int created = CreateGPUImage();
            if (created < 0) return created;
            if (Volatile.Read(ref graphicsMode) >= 2)
                return InitializeUpscaling();
            return 0;
        }

        private void RecordGPU(VkCommandBuffer command, int slot, uint imageIndex, bool clearOutput, int mode)
        {
            // An upscaled raster frame replaces the native scanout of its framebuffer.
            bool raster = RasterPresentIndex() >= 0;
            if (!raster) RecordNativeOutput(command, slot, clearOutput, mode);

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

            if (raster && PresentRaster(command, imageIndex, destinationX, destinationY, destinationWidth, destinationHeight, mode))
            {
                if (gameplayCapture.TryPresent(command, slot, images[imageIndex])) return;
                Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None);
                return;
            }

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

        // The framebuffer in texture memory, as the video output reads it.
        private void RecordNativeOutput(VkCommandBuffer command, int slot, bool clearOutput, int mode)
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

            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, gpuPipeline);
            VkDescriptorSet set = gpuSets[slot];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
            RecordScanout(command);

            if (mode >= 2)
            {
                TransitionUpscale(command, gpuOutput, VkImageLayout.General, VkImageLayout.General,
                    VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                    VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead);
                RecordUpscaling(command, upscaledSet, ScanoutWidth, ScanoutHeight, mode, FilterFactor);
            }

            Transition(command, gpuOutput, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            gpuOutputLayout = VkImageLayout.TransferSrcOptimal;
        }

        private void ReleaseGPU()
        {
            ReleaseUpscaling();
            if (device == VkDevice.Null)
                return;

            if (gpuPipeline != VkPipeline.Null)
                api.vkDestroyPipeline(gpuPipeline);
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

