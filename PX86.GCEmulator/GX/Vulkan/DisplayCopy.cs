using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Guest XFB and EFB texture copies are GPU compute operations. The only
        // CPU operation on the normal copy path is transferring completed words
        // into the emulated Gekko main-RAM backing, which the guest can read.
        private VkBuffer copyOutput;
        private VkDeviceMemory copyMemory;
        private nint copyMapped;
        private bool copyMemoryHostCoherent;
        private VkSampler copySampler;
        private VkDescriptorSetLayout copySetLayout;
        private VkDescriptorPool copyPool;
        private VkDescriptorSet copySet;
        private VkPipelineLayout copyPipelineLayout;
        private VkPipeline copyPipeline;
        // The last completed compute result remains in copyOutput. Repeating
        // an identical copy of an unchanged EFB needs only guest RAM DMA;
        // it does NOT require another GPU submission, fence or cache invalidate.
        // Any operation which modifies the EFB invalidates this result.
        private bool copyResultValid;
        private CopyParameters previousCopy;

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyParameters
        {
            public int Mode, Left, Top, Width, Height, FirstRow, LastRow, SourceFormat;
            public int DestinationFormat, Scale, TileWidth, TileHeight, TileWords;
            public int Filter0, Filter1, Gamma, Intensity, Columns, Rows;
            public int ClearR, ClearG, ClearB, ClearA, ClearRgb, ClearAlpha;
        }

        private bool ReuseCopyResult(CopyParameters parameters)
        {
            if (!copyResultValid || EfbChanged) return false;
            // CopyParameters consists solely of sequential int fields. Check
            // every field; hashing copy parameters could falsely alias copies.
            CopyParameters cached = previousCopy;
            int* next = (int*)&parameters;
            int* previous = (int*)&cached;
            for (int index = 0; index < sizeof(CopyParameters) / sizeof(int); index++)
                if (next[index] != previous[index]) return false;
            if (SystemMetrics.Enabled) SystemMetrics.GxCopyReuse++;
            return true;
        }

        private int InitializeCopies()
        {
            var buffer = new VkBufferCreateInfo
            {
                size = RAM.SIZE_EFB_PLANE,
                usage = VkBufferUsageFlags.StorageBuffer,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateBuffer(in buffer, out copyOutput);
            if (result != VkResult.Success) { ErrorContext = $"GX copy buffer: {result}."; return -2; }
            api.vkGetBufferMemoryRequirements(copyOutput, out VkMemoryRequirements requirements);
            // This buffer is read by the CPU after every EFB -> XFB copy.
            // Host-coherent does NOT imply host-cached. An uncached BAR/readback
            // allocation can make the CPU memcpy far slower than the GPU copy.
            // Prefer cached + coherent, then cached (explicit invalidate), then
            // coherent, without making assumptions about a particular GPU.
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice,
                out VkPhysicalDeviceMemoryProperties memoryTypes);
            int type = -1;
            int bestScore = -1;
            for (int index = 0; index < memoryTypes.memoryTypeCount; index++)
            {
                if ((requirements.memoryTypeBits & (1u << index)) == 0) continue;
                VkMemoryPropertyFlags flags = memoryTypes.memoryTypes[index].propertyFlags;
                if ((flags & VkMemoryPropertyFlags.HostVisible) == 0) continue;
                int score = ((flags & VkMemoryPropertyFlags.HostCached) != 0 ? 2 : 0) +
                    ((flags & VkMemoryPropertyFlags.HostCoherent) != 0 ? 1 : 0);
                if (score <= bestScore) continue;
                bestScore = score;
                type = index;
            }
            if (type < 0)
            {
                ErrorContext = $"GX copy buffer has no host-visible Vulkan memory type: 0x{requirements.memoryTypeBits:X8}.";
                return -2;
            }
            copyMemoryHostCoherent = (memoryTypes.memoryTypes[type].propertyFlags &
                VkMemoryPropertyFlags.HostCoherent) != 0;
            var allocation = new VkMemoryAllocateInfo
            {
                allocationSize = requirements.size,
                memoryTypeIndex = (uint)type
            };
            result = api.vkAllocateMemory(&allocation, out copyMemory);
            if (result != VkResult.Success) { ErrorContext = $"GX copy buffer allocation: {result}."; return -2; }
            result = api.vkBindBufferMemory(copyOutput, copyMemory, 0);
            if (result != VkResult.Success) { ErrorContext = $"GX copy buffer bind: {result}."; return -2; }
            void* mapped;
            result = api.vkMapMemory(copyMemory, 0, requirements.size, 0, &mapped);
            if (result != VkResult.Success) { ErrorContext = $"GX copy buffer mapping: {result}."; return -2; }
            copyMapped = (nint)mapped;

            var sampler = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Nearest,
                minFilter = VkFilter.Nearest,
                mipmapMode = VkSamplerMipmapMode.Nearest,
                addressModeU = VkSamplerAddressMode.ClampToEdge,
                addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge
            };
            result = api.vkCreateSampler(in sampler, out copySampler);
            if (result != VkResult.Success) { ErrorContext = $"GX copy sampler: {result}."; return -2; }
            var bindings = stackalloc VkDescriptorSetLayoutBinding[3];
            for (int i = 0; i < 3; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)i,
                    descriptorType = i == 2 ? VkDescriptorType.StorageBuffer :
                        i == 0 ? VkDescriptorType.StorageImage : VkDescriptorType.CombinedImageSampler,
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Compute
                };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 3, pBindings = bindings };
            result = api.vkCreateDescriptorSetLayout(in layout, out copySetLayout);
            if (result != VkResult.Success) { ErrorContext = $"GX copy descriptor layout: {result}."; return -2; }
            VkDescriptorSetLayout setLayout = copySetLayout;
            var push = new VkPushConstantRange
            {
                offset = 0,
                size = (uint)sizeof(CopyParameters),
                stageFlags = VkShaderStageFlags.Compute
            };
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1,
                pSetLayouts = &setLayout,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &push
            };
            result = api.vkCreatePipelineLayout(in pipelineLayout, out copyPipelineLayout);
            if (result != VkResult.Success) { ErrorContext = $"GX copy pipeline layout: {result}."; return -2; }
            var sizes = stackalloc VkDescriptorPoolSize[3];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = 1 };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 1 };
            sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 1 };
            var pool = new VkDescriptorPoolCreateInfo
            {
                maxSets = 1,
                poolSizeCount = 3,
                pPoolSizes = sizes
            };
            result = api.vkCreateDescriptorPool(in pool, out copyPool);
            if (result != VkResult.Success) { ErrorContext = $"GX copy descriptor pool: {result}."; return -2; }
            var setAllocation = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = copyPool,
                descriptorSetCount = 1,
                pSetLayouts = &setLayout
            };
            result = api.vkAllocateDescriptorSets(in setAllocation, out copySet);
            if (result != VkResult.Success) { ErrorContext = $"GX copy descriptors: {result}."; return -2; }

            VkDescriptorImageInfo color = new()
            {
                imageView = efbViews[0],
                imageLayout = VkImageLayout.General
            };
            VkDescriptorImageInfo depth = new()
            {
                sampler = copySampler,
                imageView = efbViews[1],
                imageLayout = VkImageLayout.ShaderReadOnlyOptimal
            };
            VkDescriptorBufferInfo output = new() { buffer = copyOutput, offset = 0, range = RAM.SIZE_EFB_PLANE };
            var writes = stackalloc VkWriteDescriptorSet[3];
            writes[0] = new VkWriteDescriptorSet
            {
                dstSet = copySet, dstBinding = 0, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &color
            };
            writes[1] = new VkWriteDescriptorSet
            {
                dstSet = copySet, dstBinding = 1, descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &depth
            };
            writes[2] = new VkWriteDescriptorSet
            {
                dstSet = copySet, dstBinding = 2, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &output
            };
            api.vkUpdateDescriptorSets(3, writes, 0, null);

            if (CopyShader.Compile(EfbCopySource, out byte[] shaderBytes, out string error) < 0)
            {
                ErrorContext = error;
                return -2;
            }
            fixed (byte* shader = shaderBytes)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo
                {
                    codeSize = (nuint)shaderBytes.Length,
                    pCode = (uint*)shader
                };
                result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (result != VkResult.Success) { ErrorContext = $"GX copy shader module: {result}."; return -2; }
                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = module,
                    pName = entry
                };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = copyPipelineLayout };
                result = api.vkCreateComputePipeline(VkPipelineCache.Null, pipeline, out copyPipeline);
                api.vkDestroyShaderModule(module);
                if (result != VkResult.Success) { ErrorContext = $"GX copy compute pipeline: {result}."; return -2; }
            }
            return 0;
        }

        private void ReleaseCopies()
        {
            if (device == VkDevice.Null) return;
            if (copyPipeline != VkPipeline.Null) api.vkDestroyPipeline(copyPipeline);
            if (copyPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(copyPool);
            if (copyPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(copyPipelineLayout);
            if (copySetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(copySetLayout);
            if (copySampler != VkSampler.Null) api.vkDestroySampler(copySampler);
            if (copyMapped != 0) api.vkUnmapMemory(copyMemory);
            if (copyOutput != VkBuffer.Null) api.vkDestroyBuffer(copyOutput);
            if (copyMemory != VkDeviceMemory.Null) api.vkFreeMemory(copyMemory);
            copyPipeline = VkPipeline.Null;
            copyPool = VkDescriptorPool.Null;
            copyPipelineLayout = VkPipelineLayout.Null;
            copySetLayout = VkDescriptorSetLayout.Null;
            copySampler = VkSampler.Null;
            copyOutput = VkBuffer.Null;
            copyMemory = VkDeviceMemory.Null;
            copyMapped = 0;
            copyMemoryHostCoherent = false;
        }

        private int DispatchCopy(CopyParameters parameters, int groupsX, int groupsY)
        {
            if (ReuseCopyResult(parameters)) return 0;
            copyResultValid = false;
            int result;
            if (EfbChanged)
            {
                result = UploadEfb();
                if (result < 0) return result;
            }
            // Copy results must reach guest RAM before returning, but earlier
            // rendering and the compute copy can share one ordered submission.
            EndDrawRendering();
            if (!drawCommandsOpen)
            {
                VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                if (begin != VkResult.Success) { ErrorContext = $"GX copy command begin: {begin}."; return -2; }
                drawCommandsOpen = true;
            }
            var barriers = stackalloc VkImageMemoryBarrier2[2];
            for (int i = 0; i < 2; i++)
            {
                VkImageAspectFlags aspect = i == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth;
                barriers[i] = new VkImageMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllCommands,
                    srcAccessMask = VkAccessFlags2.MemoryWrite,
                    dstStageMask = VkPipelineStageFlags2.ComputeShader,
                    dstAccessMask = i == 0 ? VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
                        : VkAccessFlags2.ShaderSampledRead,
                    oldLayout = efbLayouts[i],
                    newLayout = i == 0 ? VkImageLayout.General : VkImageLayout.ShaderReadOnlyOptimal,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    image = efbImages[i],
                    subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
                };
                efbLayouts[i] = i == 0 ? VkImageLayout.General : VkImageLayout.ShaderReadOnlyOptimal;
            }
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = barriers };
            api.vkCmdPipelineBarrier2(drawCommand, &dependency);
            api.vkCmdBindPipeline(drawCommand, VkPipelineBindPoint.Compute, copyPipeline);
            VkDescriptorSet set = copySet;
            api.vkCmdBindDescriptorSets(drawCommand, VkPipelineBindPoint.Compute, copyPipelineLayout, 0, 1, &set, 0, null);
            api.vkCmdPushConstants(drawCommand, copyPipelineLayout, VkShaderStageFlags.Compute,
                0, (uint)sizeof(CopyParameters), &parameters);
            api.vkCmdDispatch(drawCommand, (uint)((groupsX + 7) / 8), (uint)((groupsY + 7) / 8), 1);
            var toHost = new VkBufferMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.Host,
                dstAccessMask = VkAccessFlags2.HostRead,
                srcQueueFamilyIndex = uint.MaxValue,
                dstQueueFamilyIndex = uint.MaxValue,
                buffer = copyOutput,
                offset = 0,
                size = RAM.SIZE_EFB_PLANE
            };
            var hostDependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &toHost };
            api.vkCmdPipelineBarrier2(drawCommand, &hostDependency);
            int completed = SubmitDrawCommandBuffer("GX EFB copy");
            if (completed < 0) return completed;
            // The fence + shader->host barrier make the GPU writes complete.
            // Non-coherent, CPU-cached host memory ALSO requires explicit cache
            // invalidation before the following direct guest-RAM memcpy.
            if (!copyMemoryHostCoherent)
            {
                var mappedRange = new VkMappedMemoryRange
                {
                    memory = copyMemory,
                    offset = 0,
                    size = ulong.MaxValue // VK_WHOLE_SIZE; respects end-of-allocation alignment
                };
                VkResult invalidate = api.vkInvalidateMappedMemoryRanges(1, &mappedRange);
                if (invalidate != VkResult.Success)
                {
                    ErrorContext = $"GX copy readback cache invalidate: {invalidate}.";
                    return -2;
                }
            }
            // The fence has completed and the mapped readback has been
            // invalidated if required. This buffer may be reused until the
            // EFB changes or a different copy overwrites it.
            previousCopy = parameters;
            copyResultValid = true;
            if (SystemMetrics.Enabled) SystemMetrics.GxCopyDispatches++;
            return 0;
        }

        public int CopyDisplay(uint command, uint destination, uint stride, int left, int top, int width, int height)
        {
            long copyStart = SystemMetrics.Enabled ? Stopwatch.GetTimestamp() : 0;
            lock (renderSync)
            {
                CopyParameters parameters = new()
                {
                    Mode = 0, Left = left, Top = top, Width = width, Height = height,
                    FirstRow = (command & 1) != 0 ? top : 0,
                    LastRow = (command & 2) != 0 ? top + height - 1 : RAM.EFB_HEIGHT - 1,
                    SourceFormat = (int)(RAM.GX_BP_REGS[0x43] & 7),
                    Filter0 = (int)RAM.GX_BP_REGS[0x53],
                    Filter1 = (int)RAM.GX_BP_REGS[0x54],
                    Gamma = (int)(command >> 7 & 3)
                };
                int result = DispatchCopy(parameters, width / 2, height);
                if (result < 0) return result;
                fixed (uint* ram = RAM.MAIN_RAM)
                {
                    byte* source = (byte*)copyMapped;
                    int rowBytes = width * 2;
                    if (stride == (uint)rowBytes)
                    {
                        // A packed XFB is one contiguous DMA destination. Avoid
                        // per-row host transfers when no stride padding exists.
                        long bytes = (long)rowBytes * height;
                        Buffer.MemoryCopy(source, ram + (destination >> 2), bytes, bytes);
                    }
                    else
                    {
                        for (int row = 0; row < height; row++)
                        {
                            uint* destinationRow = ram + ((destination + (uint)row * stride) >> 2);
                            Buffer.MemoryCopy(source + row * rowBytes, destinationRow, rowBytes, rowBytes);
                        }
                    }
                }
                if (copyStart != 0)
                    SystemMetrics.Mark(ref SystemMetrics.XfbCopy, -1, copyStart);
                return 0;
            }
        }

        public int CopyTexture(uint command, uint destination, uint stride,
            int left, int top, int width, int height, int format,
            int scale, int tileWidth, int tileHeight, int tileWords, int columns, int rows)
        {
            lock (renderSync)
            {
                CopyParameters parameters = new()
                {
                    Mode = 1, Left = left, Top = top, Width = width, Height = height,
                    FirstRow = (command & 1) != 0 ? top : 0,
                    LastRow = (command & 2) != 0 ? top + height - 1 : RAM.EFB_HEIGHT - 1,
                    SourceFormat = (int)(RAM.GX_BP_REGS[0x43] & 7),
                    DestinationFormat = format, Scale = scale,
                    TileWidth = tileWidth, TileHeight = tileHeight, TileWords = tileWords,
                    Filter0 = (int)RAM.GX_BP_REGS[0x53],
                    Filter1 = (int)RAM.GX_BP_REGS[0x54],
                    Gamma = (int)(command >> 7 & 3),
                    Intensity = (command & 0x18000) == 0x18000 ? 1 : 0,
                    Columns = columns, Rows = rows
                };
                int result = DispatchCopy(parameters, columns, rows);
                if (result < 0) return result;
                int rowBytes = columns * tileWords * 4;
                fixed (uint* ram = RAM.MAIN_RAM)
                {
                    byte* source = (byte*)copyMapped;
                    if (stride == (uint)rowBytes)
                    {
                        long bytes = (long)rowBytes * rows;
                        Buffer.MemoryCopy(source, ram + (destination >> 2), bytes, bytes);
                    }
                    else
                    {
                        for (int row = 0; row < rows; row++)
                        {
                            uint* destinationRow = ram + ((destination + (uint)row * stride) >> 2);
                            Buffer.MemoryCopy(source + row * rowBytes, destinationRow, rowBytes, rowBytes);
                        }
                    }
                }
                return 0;
            }
        }
        private int SubmitDrawCommandBuffer(string context)
        {
            VkResult result = api.vkEndCommandBuffer(drawCommand);
            if (result != VkResult.Success) { ErrorContext = $"{context} command end: {result}."; return -2; }
            VkFence fence = drawFences[drawBatch];
            result = api.vkResetFences(1, &fence);
            if (result != VkResult.Success) { ErrorContext = $"{context} fence reset: {result}."; return -2; }
            result = SubmitBatchCommands(fence, false);
            if (result != VkResult.Success) { ErrorContext = $"{context} submission: {result}."; return -2; }
            drawPending[drawBatch] = true;
            // This command may produce a guest RAM copy. Complete it before returning.
            int completion = WaitDrawBatch(drawBatch);
            if (completion < 0) return completion;
            return AdvanceDrawBatch();
        }

        public int ClearEfb(uint format, uint color, uint depth, bool writeRgb, bool writeAlpha,
            bool writeDepth, int left, int top, int right, int bottom)
        {
            if (!writeRgb && !writeAlpha && !writeDepth) return 0;
            lock (renderSync)
            {
                int result;
                if (EfbChanged)
                {
                    result = UploadEfb();
                    if (result < 0) return result;
                }
                // EFB clears are GPU work. Preserve FIFO order in the current
                // command buffer rather than submitting draws, then the clear,
                // and recycling two batches for no CPU-visible output.
                EndDrawRendering();
                if (!drawCommandsOpen)
                {
                    VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                    if (begin != VkResult.Success) { ErrorContext = $"GX EFB clear begin: {begin}."; return -2; }
                    drawCommandsOpen = true;
                }

                if (writeRgb || writeAlpha)
                {
                    var barrier = new VkImageMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllCommands,
                        srcAccessMask = VkAccessFlags2.MemoryWrite,
                        dstStageMask = VkPipelineStageFlags2.ComputeShader,
                        dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite,
                        oldLayout = efbLayouts[0], newLayout = VkImageLayout.General,
                        srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                        image = efbImages[0],
                        subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
                    };
                    var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                    api.vkCmdPipelineBarrier2(drawCommand, &dependency);
                    efbLayouts[0] = VkImageLayout.General;
                    // The compute pipeline also declares the depth sampler;
                    // keep its descriptor layout valid even for a color-only clear.
                    var depthRead = new VkImageMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllCommands,
                        srcAccessMask = VkAccessFlags2.MemoryWrite,
                        dstStageMask = VkPipelineStageFlags2.ComputeShader,
                        dstAccessMask = VkAccessFlags2.ShaderSampledRead,
                        oldLayout = efbLayouts[1], newLayout = VkImageLayout.ShaderReadOnlyOptimal,
                        srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                        image = efbImages[1],
                        subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Depth, 0, 1, 0, 1)
                    };
                    var depthReadDependency = new VkDependencyInfo
                    {
                        imageMemoryBarrierCount = 1,
                        pImageMemoryBarriers = &depthRead
                    };
                    api.vkCmdPipelineBarrier2(drawCommand, &depthReadDependency);
                    efbLayouts[1] = VkImageLayout.ShaderReadOnlyOptimal;
                    uint packed = format switch
                    {
                        1 => (color & 0xFC0000u) | ((color & 0xFC00u) << 2) |
                            ((color & 0xFCu) << 4) | (color >> 26),
                        2 => ((color >> 8) & 0xF800u) | ((color >> 5) & 0x7E0u) | ((color >> 3) & 31u),
                        _ => color
                    };
                    int red, green, blue, alpha = 255;
                    if (format == 1)
                    {
                        uint r = (packed >> 18) & 63u, g = (packed >> 12) & 63u;
                        uint b = (packed >> 6) & 63u, a = packed & 63u;
                        red = (int)((r << 2) | (r >> 4));
                        green = (int)((g << 2) | (g >> 4));
                        blue = (int)((b << 2) | (b >> 4));
                        alpha = (int)((a << 2) | (a >> 4));
                    }
                    else if (format == 2)
                    {
                        uint r = packed >> 11 & 31u, g = packed >> 5 & 63u, b = packed & 31u;
                        red = (int)((r << 3) | (r >> 2));
                        green = (int)((g << 2) | (g >> 4));
                        blue = (int)((b << 3) | (b >> 2));
                    }
                    else
                    {
                        red = (int)(packed >> 16 & 255u);
                        green = (int)(packed >> 8 & 255u);
                        blue = (int)(packed & 255u);
                    }
                    CopyParameters parameters = new()
                    {
                        Mode = 2, Left = left, Top = top, Width = right - left, Height = bottom - top,
                        ClearR = red, ClearG = green, ClearB = blue, ClearA = alpha,
                        ClearRgb = writeRgb ? 1 : 0, ClearAlpha = writeAlpha ? 1 : 0
                    };
                    api.vkCmdBindPipeline(drawCommand, VkPipelineBindPoint.Compute, copyPipeline);
                    VkDescriptorSet set = copySet;
                    api.vkCmdBindDescriptorSets(drawCommand, VkPipelineBindPoint.Compute, copyPipelineLayout, 0, 1, &set, 0, null);
                    api.vkCmdPushConstants(drawCommand, copyPipelineLayout, VkShaderStageFlags.Compute,
                        0, (uint)sizeof(CopyParameters), &parameters);
                    if (parameters.Width > 0 && parameters.Height > 0)
                        api.vkCmdDispatch(drawCommand, (uint)((parameters.Width + 7) / 8),
                            (uint)((parameters.Height + 7) / 8), 1);
                }
                if (writeDepth)
                {
                    var barrier = new VkImageMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllCommands,
                        srcAccessMask = VkAccessFlags2.MemoryWrite,
                        dstStageMask = VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                        dstAccessMask = VkAccessFlags2.DepthStencilAttachmentWrite,
                        oldLayout = efbLayouts[1], newLayout = VkImageLayout.DepthStencilAttachmentOptimal,
                        srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                        image = efbImages[1],
                        subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Depth, 0, 1, 0, 1)
                    };
                    var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                    api.vkCmdPipelineBarrier2(drawCommand, &dependency);
                    efbLayouts[1] = VkImageLayout.DepthStencilAttachmentOptimal;
                    var attachment = new VkRenderingAttachmentInfo
                    {
                        imageView = efbViews[1], imageLayout = efbLayouts[1],
                        loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
                    };
                    var rendering = new VkRenderingInfo
                    {
                        renderArea = new VkRect2D(0, 0, RAM.EFB_WIDTH, RAM.EFB_HEIGHT),
                        layerCount = 1,
                        pDepthAttachment = &attachment
                    };
                    api.vkCmdBeginRendering(drawCommand, &rendering);
                    var clear = new VkClearAttachment
                    {
                        aspectMask = VkImageAspectFlags.Depth,
                        clearValue = new VkClearValue(depth / 16777215.0f, 0)
                    };
                    var rect = new VkClearRect
                    {
                        rect = new VkRect2D(left, top, (uint)Math.Max(0, right - left), (uint)Math.Max(0, bottom - top)),
                        baseArrayLayer = 0, layerCount = 1
                    };
                    api.vkCmdClearAttachments(drawCommand, 1, &clear, 1, &rect);
                    api.vkCmdEndRendering(drawCommand);
                }
                gpuEfbDirty = true;
                copyResultValid = false;
                EfbReadRequired = true;
                // The next draw, copy, read or presentation will submit this
                // recorded clear in order. A clear does not need a host wait.
                return 0;
            }
        }
    }
}
