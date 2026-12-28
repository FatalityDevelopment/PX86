using System;
using System.Runtime.InteropServices;
using System.Threading;
using PX86.NDSEmulator.Memory;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.NDSEmulator.HWController
{
    // All PPU pixel processing runs in a Vulkan compute pipeline on the renderer thread.
    public sealed unsafe partial class PPUVulkan
    {
        private const int GPUInputBytes = PPU.FrameBytes + PPU.ScreenWidth * PPU.ScreenHeight * 4 + PPU.ScreenWidth * PPU.ScreenHeight * 2 * 8;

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

        private byte[] gpuSnapshot = new byte[PPU.FrameBytes];
        private readonly object gpuSnapshotLock = new();
        private readonly VkBuffer[] gpuStateBuffers = new VkBuffer[FrameCount];
        private readonly VkDeviceMemory[] gpuStateMemory = new VkDeviceMemory[FrameCount];
        private readonly IntPtr[] gpuStateMapped = new IntPtr[FrameCount];
        private readonly VkDescriptorSet[] gpuSets = new VkDescriptorSet[FrameCount];
        private VkDescriptorSetLayout gpuSetLayout;
        private VkDescriptorPool gpuPool;
        private VkPipelineLayout gpuPipelineLayout;
        private VkPipeline gpuPipeline, capturePipeline, layerPipeline;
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
                usage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult createBuffer = api.vkCreateBuffer(in info, out gpuStateBuffers[slot]);
            if (createBuffer != VkResult.Success)
            {
                ErrorContext = $"vkCreateBuffer for NDS frame {slot} failed: {createBuffer}.";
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
                ErrorContext = $"vkAllocateMemory for NDS state buffer {slot} failed: {allocateBufferMemory}.";
                return -2;
            }
            VkResult bindBufferMemory = api.vkBindBufferMemory(gpuStateBuffers[slot], gpuStateMemory[slot], 0);
            if (bindBufferMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindBufferMemory for NDS state buffer {slot} failed: {bindBufferMemory}.";
                return -2;
            }
            void* address;
            VkResult mapBufferMemory = api.vkMapMemory(gpuStateMemory[slot], 0, GPUInputBytes, 0, &address);
            if (mapBufferMemory != VkResult.Success)
            {
                ErrorContext = $"vkMapMemory for NDS state buffer {slot} failed: {mapBufferMemory}.";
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
                ErrorContext = $"vkCreateImage for NDS framebuffer failed: {createOutputImage}.";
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
                ErrorContext = $"vkAllocateMemory for NDS framebuffer failed: {allocateOutputMemory}.";
                return -2;
            }
            VkResult bindOutputMemory = api.vkBindImageMemory(gpuOutput, gpuOutputMemory, 0);
            if (bindOutputMemory != VkResult.Success)
            {
                ErrorContext = $"vkBindImageMemory for NDS framebuffer failed: {bindOutputMemory}.";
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
                ErrorContext = $"vkCreateImageView for NDS framebuffer failed: {createOutputView}.";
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
            if (CreateCaptureReadback() < 0)
                return -2;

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
                ErrorContext = $"vkCreateDescriptorSetLayout for NDS PPU failed: {createSetLayout}.";
                return -2;
            }

            var push = new VkPushConstantRange { offset = 0, size = 16, stageFlags = VkShaderStageFlags.Compute };
            VkDescriptorSetLayout setLayout = gpuSetLayout;
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            VkResult createPipelineLayout = api.vkCreatePipelineLayout(in pipelineLayout, out gpuPipelineLayout);
            if (createPipelineLayout != VkResult.Success)
            {
                ErrorContext = $"vkCreatePipelineLayout for NDS PPU failed: {createPipelineLayout}.";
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
                ErrorContext = $"vkCreateDescriptorPool for NDS PPU failed: {createDescriptorPool}.";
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
                    ErrorContext = $"vkAllocateDescriptorSets for NDS frame {i} failed: {allocateDescriptorSet}.";
                    return -2;
                }
            }

            // Three large shaders, each on a core of its own.
            var built = new VkPipeline[3];
            int failed = 0;
            ShaderBuild.Run(built.Length, built.Length, 3, i =>
            {
                byte[] bytecode;
                string context;
                int compiled = i == 0 ? GPUShader.CompilePPU(out bytecode, out context)
                    : i == 1 ? GPUShader.CompileCapture(out bytecode, out context)
                    : GPUShader.CompileLayers(out bytecode, out context);
                if (compiled < 0) ErrorContext = context;
                if (compiled < 0 || CreatePPUPipeline(bytecode, out built[i]) < 0) Interlocked.Exchange(ref failed, 1);
            });
            gpuPipeline = built[0];
            capturePipeline = built[1];
            layerPipeline = built[2];
            if (failed != 0) return -2;

            int result = CreateGPUImage();
            if (result < 0)
                return result;
            return ConfigureFilterTargets(Volatile.Read(ref graphicsMode));
        }

        private int CreatePPUPipeline(byte[] bytecode, out VkPipeline pipeline)
        {
            pipeline = VkPipeline.Null;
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
                    ErrorContext = $"vkCreateShaderModule for NDS PPU failed: {createShader}.";
                    return -2;
                }

                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = shader,
                    pName = entry
                };
                var pipelineInfo = new VkComputePipelineCreateInfo { stage = stage, layout = gpuPipelineLayout };
                VkResult build = api.vkCreateComputePipeline(VkPipelineCache.Null, pipelineInfo, out pipeline);
                api.vkDestroyShaderModule(shader);
                if (build != VkResult.Success)
                {
                    ErrorContext = $"vkCreateComputePipeline for NDS PPU failed: {build}.";
                    return -2;
                }
            }

            return 0;
        }

        // Exchange the producer and completed buffers; the renderer owns the
        // completed frame until its upload finishes. No frame-sized CPU copy.
        private void SnapshotGPU()
        {
            lock (gpuSnapshotLock)
            {
                (ppu.FrameState, gpuSnapshot) = (gpuSnapshot, ppu.FrameState);
                Volatile.Write(ref frameQueued, 1);
            }
        }

        // Inspect the completed scanline snapshots, not the live register bank.
        // Only runs while at least one LCD has not begun displaying guest output.
        internal static int PendingStartupScreens(byte* input, int pending)
        {
            for (int y = 0; y < PPU.ScreenHeight && pending != 0; y++)
            {
                byte* line = input + PPU.ScanlineOffset + y * PPU.ScanlineStride;
                int power = *(ushort*)(line + 0x100);
                if ((power & 1) == 0) continue;
                for (int physical = 0; physical < 2; physical++)
                {
                    int bit = 1 << physical;
                    if ((pending & bit) == 0) continue;
                    int engine = (power & 0x8000) != 0 ? physical : 1 - physical;
                    if (engine == 1 && (power & 512) == 0) continue;
                    uint display = *(uint*)(line + engine * 0x80);
                    uint mode = (display >> 16) & (engine == 0 ? 3u : 1u);
                    if (mode != 0 && (mode != 1 || (display & 128) == 0)) pending &= ~bit;
                }
            }
            return pending;
        }

        private void UploadGPU(int slot)
        {
            lock (gpuSnapshotLock)
            {
                fixed (byte* input = gpuSnapshot)
                {
                    frameStartupBlankMask = startupBlankMask;
                    if (startupBlankMask != 0) startupBlankMask = PendingStartupScreens(input, startupBlankMask);
                    byte* target = (byte*)gpuStateMapped[slot].ToPointer();
                    int count = (int)*(uint*)(input + PPU.GeometryOffset);
                    int geometryBytes = count == 0 ? 16 : (4 + Geometry.TileCount * Geometry.TileWords + count * Geometry.PolygonWords) * 4;
                    int prefix = PPU.GeometryOffset + geometryBytes;
                    Buffer.MemoryCopy(input, target, GPUInputBytes, prefix);
                    int maskBytes = PPU.ScreenHeight * PPU.SpriteMaskStride;
                    Buffer.MemoryCopy(input + PPU.SpriteMaskOffset, target + PPU.SpriteMaskOffset, maskBytes, maskBytes);
                }
                Volatile.Write(ref frameQueued, 0);
            }
        }

        private void RecordGPU(VkCommandBuffer command, int slot, uint imageIndex)
        {
            Transition(command, gpuOutput, gpuOutputLayout, VkImageLayout.General,
                gpuOutputLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.AllTransfer,
                gpuOutputLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);

            VkDescriptorSet set = gpuSets[slot];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
            // The upscale pass only repeats the 3D polygon coverage/interpolation work.
            // Native 2D tile/OAM candidates are calculated once and remain on the GPU.
            bool enhanced3D = renderLines != PPU.ScreenHeight;
            int* dimensions = stackalloc int[4] { renderWidth, renderHeight, enhanced3D ? 2 : 1, frameStartupBlankMask };
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 16, dimensions);
            if (enhanced3D)
            {
                api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, layerPipeline);
                api.vkCmdDispatch(command, 16, 24, 1);
                var layerBarrier = new VkMemoryBarrier2 { srcStageMask = VkPipelineStageFlags2.ComputeShader,
                    srcAccessMask = VkAccessFlags2.ShaderStorageWrite, dstStageMask = VkPipelineStageFlags2.ComputeShader,
                    dstAccessMask = VkAccessFlags2.ShaderStorageRead };
                var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &layerBarrier };
                api.vkCmdPipelineBarrier2(command, &dependency);
            }
            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, gpuPipeline);
            api.vkCmdDispatch(command, (uint)((renderWidth + 15) / 16), (uint)((renderHeight + 15) / 16), 1);

            int mode = activeGraphicsMode;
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

            graphics.FitPicture(NativeWidth, NativeHeight, NativeWidth, NativeHeight);
            int orientation = Volatile.Read(ref screenOrientation);
            int halfScale = Volatile.Read(ref outputHalfScale);
            var color = new VkClearColorValue();
            var colorRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            api.vkCmdClearColorImage(command, images[imageIndex], VkImageLayout.TransferDstOptimal, &color, 1, &colorRange);
            Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);

            VkImage sourceImage = mode >= 3 ? upscaledImage : mode == 2 ? scaledImages[ScalePasses - 1] : gpuOutput;
            int sourceScale = mode >= 2 ? 4 : 1;
            for (int screen = 0; screen < 2; screen++)
            {
                GetScreenBounds(width, height, orientation, halfScale, screen,
                    out int x, out int y, out int screenWidth, out int screenHeight);
                VkFilter blitFilter = mode == 0 && screenWidth >= renderWidth && screenHeight >= renderLines
                    ? VkFilter.Nearest : VkFilter.Linear;
                var region = new BlitRegion
                {
                    Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    SourceStart = new VkOffset3D(0, screen * renderLines * sourceScale, 0),
                    SourceEnd = new VkOffset3D(renderWidth * sourceScale, (screen + 1) * renderLines * sourceScale, 1),
                    Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    DestinationStart = new VkOffset3D(x, y, 0),
                    DestinationEnd = new VkOffset3D(x + screenWidth, y + screenHeight, 1)
                };
                if (screenWidth != 0 && screenHeight != 0)
                    api.vkCmdBlitImage(command, sourceImage, VkImageLayout.TransferSrcOptimal,
                        images[imageIndex], VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region, blitFilter);
            }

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

        private int activeGraphicsMode;

        private int ConfigureFilterTargets(int mode)
        {
            ReleaseScaledImages();
            ReleaseUpscaledImage();
            activeGraphicsMode = mode;
            if (mode < 2) return 0;
            var properties = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice);
            uint maximum = properties.limits.maxImageDimension2D;
            if ((uint)(renderWidth * 4) > maximum || (uint)(renderHeight * 4) > maximum)
            {
                ErrorContext = $"NDS selected filter requires {renderWidth * 4}x{renderHeight * 4} pixels, above Vulkan's {maximum} limit.";
                return -2;
            }
            if (mode == 2)
                return scalePipeline == VkPipeline.Null ? InitializeScaling() : CreateScaledImages();
            return upscaledPipeline == VkPipeline.Null ? InitializeUpscaling() : CreateUpscaledImage();
        }

        private int RecreateRenderTargets(int mode)
        {
            ReleaseScaledImages();
            ReleaseUpscaledImage();
            int result = CreateGPUImage();
            if (result < 0) return result;
            return ConfigureFilterTargets(mode);
        }

        private void ReleaseGPU()
        {
            if (device == VkDevice.Null)
                return;

            ReleaseUpscaling();
            ReleaseScaling();

            if (layerPipeline != VkPipeline.Null)
                api.vkDestroyPipeline(layerPipeline);
            if (capturePipeline != VkPipeline.Null)
                api.vkDestroyPipeline(capturePipeline);
            if (gpuPipeline != VkPipeline.Null)
                api.vkDestroyPipeline(gpuPipeline);
            if (gpuPool != VkDescriptorPool.Null)
                api.vkDestroyDescriptorPool(gpuPool);
            if (gpuPipelineLayout != VkPipelineLayout.Null)
                api.vkDestroyPipelineLayout(gpuPipelineLayout);
            if (gpuSetLayout != VkDescriptorSetLayout.Null)
                api.vkDestroyDescriptorSetLayout(gpuSetLayout);

            ReleaseGPUImage();
            ReleaseCaptureReadback();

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
