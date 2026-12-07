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

        // Deferred readback. An EFB copy into main RAM is submitted without a
        // host wait; its rows are written into MAIN_RAM when anything first
        // touches their pages (RAM.ResolveGpuWrites, the Gekko slow path) or
        // before copyOutput is reused. Until then the pages are marked pending.
        // copyOutput holds CopySlots results (one EFB plane each); copies use
        // the slots in turn, so a copy waits only when it needs the slot of
        // the oldest still-pending copy. Pending copies resolve in order.
        private const int CopySlots = 16;
        private readonly VkDescriptorSet[] copySets = new VkDescriptorSet[CopySlots];
        private nint copyMappedBase;
        private int copySlot;
        private ulong copySubmitValue;
        private struct PendingCopy
        {
            public int Slot, RowBytes, Rows;
            public ulong TimelineValue, Sequence;
            public uint Destination, Stride;
        }
        private readonly PendingCopy[] pendingCopies = new PendingCopy[CopySlots];
        private readonly System.Collections.Generic.List<uint>[] pendingPages = NewPageLists();
        private static System.Collections.Generic.List<uint>[] NewPageLists()
        {
            var lists = new System.Collections.Generic.List<uint>[CopySlots];
            for (int i = 0; i < CopySlots; i++) lists[i] = new();
            return lists;
        }
        private int pendingHead, pendingCount;
        // CPU snapshots (texture sources) of bytes a pending copy will write,
        // filled from its slot when it resolves.
        private readonly System.Collections.Generic.List<(uint[] Target, int TargetByte, int SourceByte, int Bytes)>[] pendingFills =
            NewFillLists();
        private static System.Collections.Generic.List<(uint[], int, int, int)>[] NewFillLists()
        {
            var lists = new System.Collections.Generic.List<(uint[], int, int, int)>[CopySlots];
            for (int i = 0; i < CopySlots; i++) lists[i] = new();
            return lists;
        }

        // For byte ranges about to be read from guest RAM: the pending copy
        // (index into pendingCopies) whose slot holds exactly what RAM will
        // contain there, i.e. the newest pending copy overlapping any range,
        // contiguous and covering every range. -1: no pending copy overlaps
        // (RAM already holds these bytes). -2: an overlap no slot can serve.
        private int CoveringPendingCopy(ReadOnlySpan<int> addresses, ReadOnlySpan<int> sizes)
        {
            for (int n = pendingCount - 1; n >= 0; n--)
            {
                int index = (pendingHead + n) % CopySlots;
                ref PendingCopy copy = ref pendingCopies[index];
                ulong start = copy.Destination;
                ulong end = start + (ulong)copy.Stride * (uint)(copy.Rows - 1) + (uint)copy.RowBytes;
                bool overlaps = false, covers = copy.Stride == (uint)copy.RowBytes;
                for (int i = 0; i < addresses.Length; i++)
                {
                    ulong first = (uint)addresses[i], last = first + (uint)sizes[i];
                    if (last > start && first < end) overlaps = true;
                    if (first < start || last > end) covers = false;
                }
                if (overlaps) return covers ? index : -2;
            }
            return -1;
        }

        private ulong copySequence;
        // The pending copy with this sequence number, if it has not resolved.
        private bool PendingCopyAlive(ulong sequence, out int index)
        {
            for (int n = 0; n < pendingCount; n++)
            {
                index = (pendingHead + n) % CopySlots;
                if (pendingCopies[index].Sequence == sequence) return true;
            }
            index = -1;
            return false;
        }
        // Drops queued fills into a snapshot that is being rebuilt.
        private void CancelPendingFills(uint[] target)
        {
            for (int i = 0; i < CopySlots; i++) pendingFills[i].RemoveAll(fill => ReferenceEquals(fill.Target, target));
        }
        private ulong PendingCopySlotOffset(int index, uint address) =>
            (ulong)RAM.SIZE_EFB_PLANE * (uint)pendingCopies[index].Slot + (address - pendingCopies[index].Destination);

        private void AddPendingFill(int index, uint[] target, int targetByte, uint address, int bytes) =>
            pendingFills[index].Add((target, targetByte, (int)(address - pendingCopies[index].Destination), bytes));

        // GPU copy of a pending copy's bytes (guest RAM layout) into a buffer.
        // The barrier orders it after the compute copy submitted earlier.
        private void RecordPendingCopyBarrier(VkCommandBuffer command)
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferRead
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
        }
        private void RecordPendingCopyRead(VkCommandBuffer command, int index, uint address, int bytes, VkBuffer target, ulong targetOffset)
        {
            ref PendingCopy copy = ref pendingCopies[index];
            var region = new VkBufferCopy
            {
                srcOffset = (ulong)RAM.SIZE_EFB_PLANE * (uint)copy.Slot + (address - copy.Destination),
                dstOffset = targetOffset,
                size = (ulong)bytes
            };
            api.vkCmdCopyBuffer(command, copyOutput, target, 1, &region);
        }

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
                size = (ulong)RAM.SIZE_EFB_PLANE * CopySlots,
                usage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc,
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
            copyMappedBase = copyMapped = (nint)mapped;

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
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = CopySlots };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = CopySlots };
            sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = CopySlots };
            var pool = new VkDescriptorPoolCreateInfo
            {
                maxSets = CopySlots,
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
            for (int slot = 0; slot < CopySlots; slot++)
            {
                result = api.vkAllocateDescriptorSets(in setAllocation, out copySet);
                if (result != VkResult.Success) { ErrorContext = $"GX copy descriptors: {result}."; return -2; }
                copySets[slot] = copySet;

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
                VkDescriptorBufferInfo output = new() { buffer = copyOutput, offset = (ulong)RAM.SIZE_EFB_PLANE * (uint)slot, range = RAM.SIZE_EFB_PLANE };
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
            }
            copySet = copySets[0];
            copySlot = CopySlots - 1;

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
            if (pendingCount != 0) ResolvePendingCopy();
            if (RAM.GpuCopyResolver == (Func<int>)ResolvePendingCopy) RAM.GpuCopyResolver = null;
            if (RAM.GpuRangeResolver == (Func<uint, uint, int>)ResolvePendingRange) RAM.GpuRangeResolver = null;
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
            copyMapped = copyMappedBase = 0;
            copyMemoryHostCoherent = false;
        }

        // 0: copyMapped holds the result now (reused). 1: submitted into the
        // next slot; the result is readable after its CompleteCopyReadback.
        private int DispatchCopy(CopyParameters parameters, int groupsX, int groupsY)
        {
            int resolved;
            if (ReuseCopyResult(parameters))
            {
                // The repeated result and every earlier copy reach RAM first.
                resolved = ResolvePendingCopy();
                return resolved < 0 ? resolved : 0;
            }
            int slot = (copySlot + 1) % CopySlots;
            // The slot's previous copy is the oldest pending one: complete it.
            while (pendingCount != 0 && pendingCopies[pendingHead].Slot == slot)
            {
                resolved = ResolveOldestCopy();
                if (resolved < 0) return resolved;
            }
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
            VkDescriptorSet set = copySets[slot];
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
                offset = (ulong)RAM.SIZE_EFB_PLANE * (uint)slot,
                size = RAM.SIZE_EFB_PLANE
            };
            var hostDependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &toHost };
            api.vkCmdPipelineBarrier2(drawCommand, &hostDependency);
            // A partial part of the current batch that signals the copy's
            // timeline value; the batch's final part still carries its fence.
            ulong copyValue = ++copyTimelineValue;
            int completed = kickCount[drawBatch] < KicksPerBatch
                ? KickDraws(copyValue)
                : SubmitDrawCommandBuffer("GX EFB copy", waitForCompletion: false, copyValue);
            if (completed < 0) return completed;
            copySubmitValue = copyValue;
            copySlot = slot;
            copyMapped = copyMappedBase + (nint)RAM.SIZE_EFB_PLANE * slot;
            previousCopy = parameters;
            copyResultValid = true;
            if (SystemMetrics.Enabled) SystemMetrics.GxCopyDispatches++;
            return 1;
        }

        // The submitted copy's timeline value and, for non-coherent memory, the
        // cache invalidation that makes the GPU's words visible to the CPU.
        private int CompleteCopyReadback(ulong value)
        {
            if (copyTimelineCompleted < value)
            {
                ulong done;
                VkResult status = api.vkGetSemaphoreCounterValue(copyTimeline, &done);
                if (status == VkResult.Success && done < value)
                {
                    // Most copies finish within a fraction of a millisecond: poll
                    // briefly before a blocking wait (host wait strategy only).
                    long spinEnd = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 500;
                    do
                    {
                        System.Threading.Thread.SpinWait(16);
                        status = api.vkGetSemaphoreCounterValue(copyTimeline, &done);
                    }
                    while (status == VkResult.Success && done < value && Stopwatch.GetTimestamp() < spinEnd);
                    if (status == VkResult.Success && done < value)
                    {
                        VkSemaphore semaphore = copyTimeline;
                        var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
                        status = api.vkWaitSemaphores(&wait, ulong.MaxValue);
                        done = value;
                    }
                }
                if (status != VkResult.Success) { ErrorContext = $"GX copy completion: {status}."; return -2; }
                copyTimelineCompleted = done;
            }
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
            return 0;
        }

        // Rows of copyOutput into guest RAM (stride may pad each row).
        private void WriteCopyToRam(byte* source, uint destination, uint stride, int rowBytes, int rows)
        {
            fixed (uint* ram = RAM.MAIN_RAM)
            {
                if (stride == (uint)rowBytes)
                {
                    // One contiguous DMA destination: no per-row transfers.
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
        }

        // A copy submitted without waiting: its pages are pending until resolved.
        // The copy just submitted (copySlot) is pending until resolved. Pages
        // count their pending copies; the first marks and the last unmarks.
        private void DeferCopyToRam(uint destination, uint stride, int rowBytes, int rows)
        {
            int tail = (pendingHead + pendingCount) % CopySlots;
            pendingCopies[tail] = new PendingCopy
            {
                Slot = copySlot, TimelineValue = copySubmitValue, Sequence = ++copySequence,
                Destination = destination, Stride = stride, RowBytes = rowBytes, Rows = rows
            };
            var pages = pendingPages[tail];
            pages.Clear();
            pendingFills[tail].Clear();
            Memory.TLB tlb = HWController.HWController.Gekko.tlb;
            for (int row = 0; row < rows; row++)
            {
                uint start = destination + (uint)row * stride;
                uint end = start + (uint)rowBytes - 1;
                for (uint page = start >> 12; page <= end >> 12; page++)
                {
                    if (pages.Count != 0 && pages[^1] >= page) continue;
                    pages.Add(page);
                    if (RAM.GpuPendingPages[page]++ == 0) tlb.MarkGpuPendingPage(page);
                }
            }
            pendingCount++;
            RAM.GpuPendingCopies = pendingCount;
        }

        // Writes the oldest pending copy into guest RAM.
        private int ResolveOldestCopy()
        {
            ref PendingCopy copy = ref pendingCopies[pendingHead];
            int result = CompleteCopyReadback(copy.TimelineValue);
            if (result < 0) return result;
            byte* slotData = (byte*)(copyMappedBase + (nint)RAM.SIZE_EFB_PLANE * copy.Slot);
            WriteCopyToRam(slotData, copy.Destination, copy.Stride, copy.RowBytes, copy.Rows);
            foreach (var fill in pendingFills[pendingHead])
                fixed (uint* target = fill.Target)
                    Buffer.MemoryCopy(slotData + fill.SourceByte, (byte*)target + fill.TargetByte, fill.Bytes, fill.Bytes);
            pendingFills[pendingHead].Clear();
            Memory.TLB tlb = HWController.HWController.Gekko.tlb;
            foreach (uint page in pendingPages[pendingHead])
                if (--RAM.GpuPendingPages[page] == 0) tlb.UnmarkGpuPendingPage(page);
            pendingPages[pendingHead].Clear();
            pendingHead = (pendingHead + 1) % CopySlots;
            pendingCount--;
            RAM.GpuPendingCopies = pendingCount;
            return 0;
        }

        // Writes pending copies into guest RAM, oldest first, through the
        // newest one whose rows overlap [address, address + bytes).
        internal int ResolvePendingRange(uint address, uint bytes)
        {
            if (pendingCount == 0) return 0;
            lock (renderSync)
            {
                ulong first = address, last = (ulong)address + bytes;
                int through = -1;
                for (int i = 0; i < pendingCount; i++)
                {
                    ref PendingCopy copy = ref pendingCopies[(pendingHead + i) % CopySlots];
                    ulong start = copy.Destination;
                    ulong end = start + (ulong)(copy.Rows - 1) * copy.Stride + (uint)copy.RowBytes;
                    if (last <= start || first >= end) continue;
                    if (copy.Stride == (uint)copy.RowBytes) { through = i; continue; }
                    // Rows from the first one that can reach the range.
                    ulong row = first >= start + (uint)copy.RowBytes ? (first - start - (uint)copy.RowBytes) / copy.Stride + 1 : 0;
                    for (; row < (ulong)copy.Rows; row++)
                    {
                        ulong rowStart = start + row * copy.Stride;
                        if (rowStart >= last) break;
                        if (rowStart + (uint)copy.RowBytes > first) { through = i; break; }
                    }
                }
                for (; through >= 0; through--)
                {
                    int result = ResolveOldestCopy();
                    if (result < 0) return result;
                }
                return 0;
            }
        }

        // Writes every pending copy into guest RAM, oldest first (RAM.GpuCopyResolver).
        internal int ResolvePendingCopy()
        {
            if (pendingCount == 0) return 0;
            lock (renderSync)
            {
                while (pendingCount != 0)
                {
                    int result = ResolveOldestCopy();
                    if (result < 0) return result;
                }
                return 0;
            }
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
                if (result == 0) WriteCopyToRam((byte*)copyMapped, destination, stride, width * 2, height);
                else DeferCopyToRam(destination, stride, width * 2, height);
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
                // The copy shader assigns one invocation to each encoded word
                // (paired AR/GB words for RGBA8): eight invocations per tile.
                int result = DispatchCopy(parameters, columns * 8, rows);
                if (result < 0) return result;
                int rowBytes = columns * tileWords * 4;
                if (result == 0) WriteCopyToRam((byte*)copyMapped, destination, stride, rowBytes, rows);
                else DeferCopyToRam(destination, stride, rowBytes, rows);
                return 0;
            }
        }
        private int SubmitDrawCommandBuffer(string context, bool waitForCompletion = true, ulong copyValue = 0)
        {
            VkResult result = api.vkEndCommandBuffer(drawCommand);
            if (result != VkResult.Success) { ErrorContext = $"{context} command end: {result}."; return -2; }
            VkFence fence = drawFences[drawBatch];
            result = api.vkResetFences(1, &fence);
            if (result != VkResult.Success) { ErrorContext = $"{context} fence reset: {result}."; return -2; }
            result = SubmitBatchCommands(fence, false, copyValue);
            if (result != VkResult.Success) { ErrorContext = $"{context} submission: {result}."; return -2; }
            drawPending[drawBatch] = true;
            // Callers that read the result now complete it here; a deferred
            // EFB copy completes it when its RAM is first needed.
            if (waitForCompletion)
            {
                int completion = WaitDrawBatch(drawBatch);
                if (completion < 0) return completion;
            }
            return AdvanceDrawBatch();
        }

        // The EFB pixel format's quantization of a clear color, as 8-bit channels.
        private static void ClearColor(uint format, uint color, out int red, out int green, out int blue, out int alpha)
        {
            uint packed = format switch
            {
                1 => (color & 0xFC0000u) | ((color & 0xFC00u) << 2) |
                    ((color & 0xFCu) << 4) | (color >> 26),
                2 => ((color >> 8) & 0xF800u) | ((color >> 5) & 0x7E0u) | ((color >> 3) & 31u),
                _ => color
            };
            alpha = 255;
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
                // Whole-pixel clears (color with alpha, and/or depth) are attachment
                // clears inside the open EFB render pass: no pass break and no
                // barriers. The RGBA8 unorm attachment stores c / 255 exactly as
                // the compute clear does. Partial color masks use the compute clear.
                if (writeRgb == writeAlpha)
                {
                    int clearLeft = Math.Clamp(left, 0, RAM.EFB_WIDTH), clearTop = Math.Clamp(top, 0, RAM.EFB_HEIGHT);
                    int clearRight = Math.Clamp(right, 0, RAM.EFB_WIDTH), clearBottom = Math.Clamp(bottom, 0, RAM.EFB_HEIGHT);
                    if (clearRight > clearLeft && clearBottom > clearTop)
                    {
                        int opened = OpenDrawRendering();
                        if (opened < 0) return opened;
                        // Draws recorded before the clear stay ahead of it.
                        EmitPendingDraws();
                        var attachments = stackalloc VkClearAttachment[2];
                        uint count = 0;
                        if (writeRgb)
                        {
                            ClearColor(format, color, out int red, out int green, out int blue, out int alpha);
                            attachments[count++] = new VkClearAttachment
                            {
                                aspectMask = VkImageAspectFlags.Color, colorAttachment = 0,
                                clearValue = new VkClearValue(red / 255.0f, green / 255.0f, blue / 255.0f, alpha / 255.0f)
                            };
                        }
                        if (writeDepth)
                            attachments[count++] = new VkClearAttachment
                            {
                                aspectMask = VkImageAspectFlags.Depth,
                                clearValue = new VkClearValue(depth / 16777215.0f, 0)
                            };
                        var clearRect = new VkClearRect
                        {
                            rect = new VkRect2D(clearLeft, clearTop, (uint)(clearRight - clearLeft), (uint)(clearBottom - clearTop)),
                            baseArrayLayer = 0, layerCount = 1
                        };
                        api.vkCmdClearAttachments(drawCommand, count, attachments, 1, &clearRect);
                    }
                    gpuEfbDirty = true;
                    copyResultValid = false;
                    EfbReadRequired = true;
                    return 0;
                }
                // Partial color mask: the compute clear, outside the render pass,
                // in FIFO order in the current command buffer.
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
                    ClearColor(format, color, out int red, out int green, out int blue, out int alpha);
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
                        dstAccessMask = VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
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
