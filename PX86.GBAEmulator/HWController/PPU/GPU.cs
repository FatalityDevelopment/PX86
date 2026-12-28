using System;
using System.Runtime.InteropServices;
using System.Threading;
using PX86.GBAEmulator.Memory;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.GBAEmulator.HWController
{
    // All PPU pixel processing runs in a Vulkan compute pipeline on the renderer thread.
    public sealed unsafe partial class PPUVulkan
    {
        private const int GPUInputBytes = PPU.FrameStateBytes;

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

        private byte[] gpuSnapshot = new byte[GPUInputBytes];
        private byte[] gpuUpload = new byte[GPUInputBytes];
        private int gpuSnapshotBytes = PPU.PagesOffset, gpuUploadBytes = PPU.PagesOffset;
        private bool gpuSnapshotNew;
        private readonly object gpuSnapshotLock = new();
        private readonly VkBuffer[] gpuStateBuffers = new VkBuffer[FrameCount];
        private readonly VkDeviceMemory[] gpuStateMemory = new VkDeviceMemory[FrameCount];
        private readonly IntPtr[] gpuStateMapped = new IntPtr[FrameCount];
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
                size = GPUInputBytes,
                usage = VkBufferUsageFlags.StorageBuffer,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult createBuffer = api.vkCreateBuffer(in info, out gpuStateBuffers[slot]);
            if (createBuffer != VkResult.Success)
            {
                ErrorContext = $"vkCreateBuffer for GBA frame {slot} failed: {createBuffer}.";
                return -2;
            }

            api.vkGetBufferMemoryRequirements(gpuStateBuffers[slot], out VkMemoryRequirements requirements);
            int memoryType = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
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
                ErrorContext = $"vkAllocateMemory for GBA state buffer {slot} failed: {allocateBufferMemory}.";
                return -2;
            }
            VkResult bindBufferMemory = api.vkBindBufferMemory(gpuStateBuffers[slot], gpuStateMemory[slot], 0);
            if (bindBufferMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindBufferMemory for GBA state buffer {slot} failed: {bindBufferMemory}.";
                return -2;
            }
            void* address;
            VkResult mapBufferMemory = api.vkMapMemory(gpuStateMemory[slot], 0, GPUInputBytes, 0, &address);
            if (mapBufferMemory != VkResult.Success)
            {
                ErrorContext = $"vkMapMemory for GBA state buffer {slot} failed: {mapBufferMemory}.";
                return -2;
            }
            gpuStateMapped[slot] = (IntPtr)address;
            return 0;
        }

        private int CreateGPUImage()
        {
            ReleaseGPUImage();

            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                extent = new VkExtent3D((uint)renderWidth, (uint)renderHeight, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined
            };
            VkResult createOutputImage = api.vkCreateImage(in info, out gpuOutput);
            if (createOutputImage != VkResult.Success)
            {
                ErrorContext = $"vkCreateImage for GBA framebuffer failed: {createOutputImage}.";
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
                ErrorContext = $"vkAllocateMemory for GBA framebuffer failed: {allocateOutputMemory}.";
                return -2;
            }
            VkResult bindOutputMemory = api.vkBindImageMemory(gpuOutput, gpuOutputMemory, 0);
            if (bindOutputMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindImageMemory for GBA framebuffer failed: {bindOutputMemory}.";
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
                ErrorContext = $"vkCreateImageView for GBA framebuffer failed: {createOutputView}.";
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
                    buffer = gpuStateBuffers[i],
                    offset = 0,
                    range = GPUInputBytes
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
            for (int i = 0; i < FrameCount; i++)
            {
                if (CreateGPUBuffer(i) < 0)
                    return -2;
            }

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
                ErrorContext = $"vkCreateDescriptorSetLayout for GBA PPU failed: {createSetLayout}.";
                return -2;
            }

            var push = new VkPushConstantRange { offset = 0, size = 12, stageFlags = VkShaderStageFlags.Compute };
            VkDescriptorSetLayout setLayout = gpuSetLayout;
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            VkResult createPipelineLayout = api.vkCreatePipelineLayout(in pipelineLayout, out gpuPipelineLayout);
            if (createPipelineLayout != VkResult.Success)
            {
                ErrorContext = $"vkCreatePipelineLayout for GBA PPU failed: {createPipelineLayout}.";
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
                ErrorContext = $"vkCreateDescriptorPool for GBA PPU failed: {createDescriptorPool}.";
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
                    ErrorContext = $"vkAllocateDescriptorSets for GBA frame {i} failed: {allocateDescriptorSet}.";
                    return -2;
                }
            }

            int result = GPUShader.CompilePPU(out byte[] bytecode, out string context);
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
                    ErrorContext = $"vkCreateShaderModule for GBA PPU failed: {createShader}.";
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
                    ErrorContext = $"vkCreateComputePipeline for GBA PPU failed: {build}.";
                    return -2;
                }
            }

            result = CreateGPUImage();
            if (result < 0)
                return result;
            result = InitializeScaling();
            if (result < 0) return result;
            return InitializeUpscaling();
        }

        // The console draws into one buffer, the newest complete frame waits in the second
        // and the renderer uploads the third: neither side waits for the other's copy.
        private void SnapshotGPU()
        {
            lock (gpuSnapshotLock)
            {
                (ppu.FrameState, gpuSnapshot) = (gpuSnapshot, ppu.FrameState);
                gpuSnapshotBytes = ppu.UsedFrameBytes;
                gpuSnapshotNew = true;
            }
        }

        private void UploadGPU(int slot)
        {
            lock (gpuSnapshotLock)
                if (gpuSnapshotNew)
                {
                    (gpuUpload, gpuSnapshot) = (gpuSnapshot, gpuUpload);
                    gpuUploadBytes = gpuSnapshotBytes;
                    gpuSnapshotNew = false;
                }
            fixed (byte* input = gpuUpload)
                Buffer.MemoryCopy(input, gpuStateMapped[slot].ToPointer(), GPUInputBytes, gpuUploadBytes);
        }

        private void RecordGPU(VkCommandBuffer command, int slot, uint imageIndex)
        {
            Transition(command, gpuOutput, gpuOutputLayout, VkImageLayout.General,
                gpuOutputLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.AllTransfer,
                gpuOutputLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);

            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, gpuPipeline);
            VkDescriptorSet set = gpuSets[slot];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
            int* dimensions = stackalloc int[3] { renderWidth, renderHeight, renderScale };
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 12, dimensions);
            api.vkCmdDispatch(command, (uint)((renderWidth + 15) / 16), (uint)((renderHeight + 15) / 16), 1);

            int mode = Volatile.Read(ref graphicsMode);
            if (mode == 2)
                RecordScaling(command);
            else if (mode >= 3)
                RecordUpscaling(command, renderWidth, renderHeight, mode - 1);

            Transition(command, gpuOutput, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite |
                (mode == 2 ? VkAccessFlags2.ShaderStorageRead : VkAccessFlags2.None),
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            gpuOutputLayout = VkImageLayout.TransferSrcOptimal;

            // After the stage the submission waits for the image's acquisition in.
            Transition(command, images[imageIndex], VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);

            // Preserve the rendered image's native pixel aspect when scaling to the window.
            // No emulated tiles or sprites are decoded at host-window resolution.
            graphics.FitPicture(renderWidth, renderHeight, NativeWidth, NativeHeight);
            int destinationWidth = width;
            int destinationHeight = height;
            if ((long)width * NativeHeight > (long)height * NativeWidth)
                destinationWidth = Math.Max(1, (int)((long)height * NativeWidth / NativeHeight));
            else
                destinationHeight = Math.Max(1, (int)((long)width * NativeHeight / NativeWidth));
            int halfScale = Volatile.Read(ref outputHalfScale);
            if (halfScale >= 2)
            {
                int selectedWidth = NativeWidth * halfScale / 2;
                int selectedHeight = NativeHeight * halfScale / 2;
                if (selectedWidth <= width && selectedHeight <= height)
                {
                    destinationWidth = selectedWidth;
                    destinationHeight = selectedHeight;
                }
            }
            int destinationX = (width - destinationWidth) / 2;
            int destinationY = (height - destinationHeight) / 2;

            var color = new VkClearColorValue();
            var colorRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            api.vkCmdClearColorImage(command, images[imageIndex], VkImageLayout.TransferDstOptimal, &color, 1, &colorRange);
            Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);

            VkImage sourceImage = mode >= 3 ? upscaledImage : mode == 2 ? scaledImages[ScalePasses - 1] : gpuOutput;
            int sourceScale = renderScale * (mode >= 2 ? 4 : 1);
            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D(0, 0, 0),
                SourceEnd = new VkOffset3D(NativeWidth * sourceScale, NativeHeight * sourceScale, 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                DestinationStart = new VkOffset3D(destinationX, destinationY, 0),
                DestinationEnd = new VkOffset3D(destinationX + destinationWidth, destinationY + destinationHeight, 1)
            };
            // Always resolve higher-resolution PPU samples when shrinking to
            // the physical output. Keep nearest-neighbor enlargement for None.
            VkFilter blitFilter = mode == 0 && destinationWidth >= renderWidth && destinationHeight >= renderHeight
                ? VkFilter.Nearest : VkFilter.Linear;
            api.vkCmdBlitImage(command, sourceImage, VkImageLayout.TransferSrcOptimal,
                images[imageIndex], VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region, blitFilter);

            if (gameplayCapture.TryPresent(command, slot, images[imageIndex])) return;
            Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.None, VkAccessFlags2.None);
        }

        private void ReleaseGPUImage()
        {
            if (gpuOutputView != VkImageView.Null)
                api.vkDestroyImageView(gpuOutputView);
            if (gpuOutput != VkImage.Null)
                api.vkDestroyImage(gpuOutput);
            if (gpuOutputMemory != VkDeviceMemory.Null)
                api.vkFreeMemory(gpuOutputMemory);
            gpuOutputView = VkImageView.Null;
            gpuOutput = VkImage.Null;
            gpuOutputMemory = VkDeviceMemory.Null;
            gpuOutputLayout = VkImageLayout.Undefined;
        }

        private int RecreateRenderTargets()
        {
            // All outstanding submissions have finished before these descriptors
            // and their images are changed by the renderer thread.
            ReleaseScaledImages();
            ReleaseUpscaledImage();
            int result = CreateGPUImage();
            if (result < 0)
                return result;
            result = CreateScaledImages();
            if (result < 0)
                return result;
            return CreateUpscaledImage();
        }

        private void ReleaseGPU()
        {
            if (device == VkDevice.Null)
                return;

            ReleaseUpscaling();
            ReleaseScaling();

            if (gpuPipeline != VkPipeline.Null)
                api.vkDestroyPipeline(gpuPipeline);
            if (gpuPool != VkDescriptorPool.Null)
                api.vkDestroyDescriptorPool(gpuPool);
            if (gpuPipelineLayout != VkPipelineLayout.Null)
                api.vkDestroyPipelineLayout(gpuPipelineLayout);
            if (gpuSetLayout != VkDescriptorSetLayout.Null)
                api.vkDestroyDescriptorSetLayout(gpuSetLayout);

            ReleaseGPUImage();

            for (int i = 0; i < FrameCount; i++)
            {
                if (gpuStateMapped[i] != IntPtr.Zero)
                    api.vkUnmapMemory(gpuStateMemory[i]);
                if (gpuStateBuffers[i] != VkBuffer.Null)
                    api.vkDestroyBuffer(gpuStateBuffers[i]);
                if (gpuStateMemory[i] != VkDeviceMemory.Null)
                    api.vkFreeMemory(gpuStateMemory[i]);
            }
        }
    }
}
