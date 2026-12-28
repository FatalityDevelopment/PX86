using System;
using System.Runtime.InteropServices;
using PX86.SNESEmulator.Memory;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.SNESEmulator.HWController
{
    // All PPU pixel processing runs in a Vulkan compute pipeline on the renderer thread.
    public sealed unsafe partial class PPUVulkan
    {
        // Native SNES pixels are rendered into gpuOutput. Presentation scaling is separate.
        // Four bytes of color, twenty bytes of BG and sixteen bytes of
        // display/window state for each scanline.
        private const int LineStateOffset = 84;
        // Every line's palette and OAM, then the number of the VRAM copy it shows. VRAM is
        // copied again only when its bytes have changed since the line before.
        private const int LineMemoryOffset = LineStateOffset + NativeHeight * 64;
        private const int LineMemoryStride = 512 + 544;
        private const int VRAMBytes = 65536;
        private const int LineVRAMOffset = LineMemoryOffset + NativeHeight * LineMemoryStride;
        private const int VRAMCopiesOffset = LineVRAMOffset + NativeHeight * 4;
        private const int GPUFieldBytes = VRAMCopiesOffset + NativeHeight * VRAMBytes;
        private const int GPUInputBytes = GPUFieldBytes * 2 + 4;
        private const int OutputHeight = NativeHeight * 2;
        private readonly byte[] lineMemoryState = new byte[NativeHeight * LineMemoryStride];
        private readonly int[] lineVRAMState = new int[NativeHeight];
        private readonly byte[] vramCopies = new byte[NativeHeight * VRAMBytes];
        private int vramCopyCount;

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
        private int[] snapshotFieldBytes = [VRAMCopiesOffset, VRAMCopiesOffset];
        private int[] uploadFieldBytes = [VRAMCopiesOffset, VRAMCopiesOffset];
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
            if (api.vkCreateBuffer(in info, out gpuStateBuffers[slot]) != VkResult.Success)
                return -2;

            api.vkGetBufferMemoryRequirements(gpuStateBuffers[slot], out VkMemoryRequirements requirements);
            int memoryType = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
            if (memoryType < 0)
                return memoryType;

            var allocate = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = (uint)memoryType
            };
            if (api.vkAllocateMemory(&allocate, out gpuStateMemory[slot]) != VkResult.Success)
                return -2;
            if (api.vkBindBufferMemory(gpuStateBuffers[slot], gpuStateMemory[slot], 0) != VkResult.Success)
                return -2;
            void* address;
            if (api.vkMapMemory(gpuStateMemory[slot], 0, GPUInputBytes, 0, &address) != VkResult.Success)
                return -2;
            gpuStateMapped[slot] = (IntPtr)address;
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
                extent = new VkExtent3D(NativeWidth, OutputHeight, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined
            };
            if (api.vkCreateImage(in info, out gpuOutput) != VkResult.Success)
                return -2;

            api.vkGetImageMemoryRequirements(gpuOutput, out VkMemoryRequirements requirements);
            int memoryType = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (memoryType < 0)
                return memoryType;

            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = (uint)memoryType
            };
            if (api.vkAllocateMemory(&allocation, out gpuOutputMemory) != VkResult.Success)
                return -2;
            if (api.vkBindImageMemory(gpuOutput, gpuOutputMemory, 0) != VkResult.Success)
                return -2;

            var view = new VkImageViewCreateInfo
            {
                image = gpuOutput,
                viewType = VkImageViewType.Image2D,
                format = VkFormat.R8G8B8A8Unorm,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            if (api.vkCreateImageView(in view, out gpuOutputView) != VkResult.Success)
                return -2;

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
            if (api.vkCreateDescriptorSetLayout(in layout, out gpuSetLayout) != VkResult.Success)
                return -2;

            var push = new VkPushConstantRange { offset = 0, size = 8, stageFlags = VkShaderStageFlags.Compute };
            VkDescriptorSetLayout setLayout = gpuSetLayout;
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout,
                pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            if (api.vkCreatePipelineLayout(in pipelineLayout, out gpuPipelineLayout) != VkResult.Success)
                return -2;

            var poolSizes = stackalloc VkDescriptorPoolSize[2];
            poolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = FrameCount };
            poolSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = FrameCount };
            var poolInfo = new VkDescriptorPoolCreateInfo
            {
                maxSets = FrameCount,
                poolSizeCount = 2,
                pPoolSizes = poolSizes
            };
            if (api.vkCreateDescriptorPool(in poolInfo, out gpuPool) != VkResult.Success)
                return -2;

            for (int i = 0; i < FrameCount; i++)
            {
                var allocation = new VkDescriptorSetAllocateInfo
                {
                    descriptorPool = gpuPool, descriptorSetCount = 1, pSetLayouts = &setLayout
                };
                if (api.vkAllocateDescriptorSets(in allocation, out gpuSets[i]) != VkResult.Success)
                    return -2;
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
                if (api.vkCreateShaderModule(in moduleInfo, out VkShaderModule shader) != VkResult.Success)
                    return -2;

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
                    return -2;
            }

            int created = CreateGPUImage();
            if (created < 0) return created;
            return InitializeUpscaling();
        }

        // Snapshot raw byte-backed PPU memory, never rasterize pixels on the CPU.
        private void SnapshotGPU()
        {
            lock (gpuSnapshotLock)
            {
                int shownField = frameInterlace && field ? 1 : 0;
                int fieldBase = shownField * GPUFieldBytes;
                // The other field of an interlaced picture is in the buffer the renderer took.
                if (frameInterlace && !gpuSnapshotNew)
                {
                    int otherField = shownField ^ 1;
                    snapshotFieldBytes[otherField] = uploadFieldBytes[otherField];
                    Buffer.BlockCopy(gpuUpload, otherField * GPUFieldBytes, gpuSnapshot, otherField * GPUFieldBytes, uploadFieldBytes[otherField]);
                }
                gpuSnapshotNew = true;
                gpuSnapshot[GPUFieldBytes * 2] = (byte)((frameInterlace ? 1 : 0) | (field ? 2 : 0));
                Buffer.BlockCopy(ppu.Registers, 0, gpuSnapshot, fieldBase, 52);

                for (int layer = 0; layer < 4; layer++)
                {
                    int offset = fieldBase + 52 + layer * 4;
                    gpuSnapshot[offset] = (byte)ppu.BGScrollX[layer];
                    gpuSnapshot[offset + 1] = (byte)(ppu.BGScrollX[layer] >> 8);
                    gpuSnapshot[offset + 2] = (byte)ppu.BGScrollY[layer];
                    gpuSnapshot[offset + 3] = (byte)(ppu.BGScrollY[layer] >> 8);
                }

                for (int component = 0; component < 6; component++)
                {
                    int offset = fieldBase + 68 + component * 2;
                    gpuSnapshot[offset] = (byte)ppu.Mode7Matrix[component];
                    gpuSnapshot[offset + 1] = (byte)(ppu.Mode7Matrix[component] >> 8);
                }

                gpuSnapshot[fieldBase + 80] = (byte)ppu.FixedColor;
                gpuSnapshot[fieldBase + 81] = (byte)(ppu.FixedColor >> 8);

                Buffer.BlockCopy(lineColorState, 0, gpuSnapshot, fieldBase + LineStateOffset, lineColorState.Length);
                Buffer.BlockCopy(lineBGState, 0, gpuSnapshot, fieldBase + LineStateOffset + NativeHeight * 4, lineBGState.Length);
                Buffer.BlockCopy(lineWindowState, 0, gpuSnapshot, fieldBase + LineStateOffset + NativeHeight * 24, lineWindowState.Length);
                Buffer.BlockCopy(lineExtraState, 0, gpuSnapshot, fieldBase + LineStateOffset + NativeHeight * 40, lineExtraState.Length);
                Buffer.BlockCopy(lineMemoryState, 0, gpuSnapshot, fieldBase + LineMemoryOffset, lineMemoryState.Length);
                Buffer.BlockCopy(lineVRAMState, 0, gpuSnapshot, fieldBase + LineVRAMOffset, NativeHeight * 4);
                Buffer.BlockCopy(vramCopies, 0, gpuSnapshot, fieldBase + VRAMCopiesOffset, vramCopyCount * VRAMBytes);
                snapshotFieldBytes[shownField] = VRAMCopiesOffset + vramCopyCount * VRAMBytes;
            }
        }

        private void UploadGPU(int slot)
        {
            lock (gpuSnapshotLock)
                if (gpuSnapshotNew)
                {
                    (gpuUpload, gpuSnapshot) = (gpuSnapshot, gpuUpload);
                    (uploadFieldBytes, snapshotFieldBytes) = (snapshotFieldBytes, uploadFieldBytes);
                    gpuSnapshotNew = false;
                }
            byte* target = (byte*)gpuStateMapped[slot];
            fixed (byte* input = gpuUpload)
            {
                int flags = GPUFieldBytes * 2;
                *(uint*)(target + flags) = *(uint*)(input + flags);
                int fields = (input[flags] & 1) + 1;
                for (int shown = 0; shown < fields; shown++)
                    Buffer.MemoryCopy(input + shown * GPUFieldBytes, target + shown * GPUFieldBytes, GPUFieldBytes, uploadFieldBytes[shown]);
            }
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
            int* dimensions = stackalloc int[2] { NativeWidth, OutputHeight };
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 8, dimensions);
            api.vkCmdDispatch(command, (NativeWidth + 15u) / 16u, (OutputHeight + 15u) / 16u, 1);

            int mode = Volatile.Read(ref graphicsMode);
            if (mode >= 2)
                RecordUpscaling(command, NativeWidth, OutputHeight, mode);

            Transition(command, gpuOutput, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            gpuOutputLayout = VkImageLayout.TransferSrcOptimal;

            // After the stage the submission waits for the image's acquisition in.
            Transition(command, images[imageIndex], VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);

            // Preserve the rendered image's native pixel aspect when scaling to the window.
            // No emulated tiles or sprites are decoded at host-window resolution.
            graphics.FitPicture(NativeWidth, OutputHeight, NativeWidth, OutputHeight);
            int destinationWidth = width;
            int destinationHeight = height;
            if ((long)width * OutputHeight > (long)height * NativeWidth)
                destinationWidth = Math.Max(1, (int)((long)height * NativeWidth / OutputHeight));
            else
                destinationHeight = Math.Max(1, (int)((long)width * OutputHeight / NativeWidth));
            int halfScale = Volatile.Read(ref outputHalfScale);
            if (halfScale >= 2)
            {
                int selectedWidth = NativeWidth * halfScale / 2;
                int selectedHeight = OutputHeight * halfScale / 2;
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

            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D(0, 0, 0),
                SourceEnd = new VkOffset3D(NativeWidth * (mode >= 2 ? UpscaleFactor : 1), OutputHeight * (mode >= 2 ? UpscaleFactor : 1), 1),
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
