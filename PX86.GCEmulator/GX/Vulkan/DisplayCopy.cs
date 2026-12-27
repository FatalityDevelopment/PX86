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
        private VkPipelineLayout copyPipelineLayout;
        private VkPipeline copyPipeline;
        // The last completed compute result remains in copyOutput. Repeating
        // an identical copy of an unchanged EFB needs only guest RAM DMA;
        // it does NOT require another GPU submission, fence or cache invalidate.
        // Any operation which modifies the EFB invalidates this result.
        private bool copyResultValid;
        private CopyParameters previousCopy;
        // Whole-EFB texture-copy encode. Repeated texture copies of the EFB
        // that differ only in their source rectangle (a tiled readback) are
        // served from one encode of every tile-aligned position: each later
        // copy is a gather of its tile rows from that slot, with no GPU
        // submission or wait of its own. EFB clears and draws with known pixel
        // bounds (DrawBounds.cs) only exclude the copies whose sampled pixels
        // they touched; other draws, uploads, pokes and format changes end it,
        // as does reuse of its slot.
        private bool copyGridValid;
        private CopyParameters copyGrid;
        private int copyGridSlot;
        private ulong copyGridValue;
        private readonly System.Collections.Generic.List<(int Left, int Top, int Right, int Bottom)> copyGridDirty = new();
        private const int CopyGridDirtyLimit = 256;
        // Counts EFB changes other than clears and draws; with few draws since
        // the previous texture copy, it is a tiled readback in progress.
        private ulong copyEfbEpoch;
        private CopyParameters lastTextureCopy;
        private ulong lastTextureCopyEpoch = ulong.MaxValue;
        private int copyDrawsSinceTexture;
        private const int CopyGridDrawLimit = 16;

        // An EFB content change other than a clear or draw ends both cached copy results.
        private void InvalidateCopyResults()
        {
            copyResultValid = false;
            copyGridValid = false;
            copyEfbEpoch++;
        }

        // An EFB clear of [left, right) x [top, bottom).
        private void NoteEfbClear(int left, int top, int right, int bottom)
        {
            copyResultValid = false;
            if (!copyGridValid) return;
            if (copyGridDirty.Count == CopyGridDirtyLimit) { copyGridValid = false; return; }
            copyGridDirty.Add((left, top, right, bottom));
        }

        // Deferred readback. An EFB copy into main RAM is submitted without a
        // host wait; its rows are written into MAIN_RAM when anything first
        // touches their pages (RAM.ResolveGpuWrites, the Gekko slow path) or
        // before copyOutput is reused. Until then the pages are marked pending.
        // copyOutput holds CopySlots results (one EFB plane each); copies use
        // the slots in turn, so a copy waits only when it needs the slot of
        // the oldest still-pending copy. Pending copies resolve in order.
        private const int CopySlots = 32;
        // Per slot and EFB plane: a copy reads one plane, the other stays an attachment.
        private readonly VkDescriptorSet[,] copySets = new VkDescriptorSet[CopySlots, 2];
        private nint copyMappedBase;
        private int copySlot;
        private ulong copySubmitValue;
        private struct PendingCopy
        {
            public int Slot, RowBytes, Rows;
            public ulong TimelineValue, Sequence;
            public uint Destination, Stride;
            // Row r of the result is at SourceOffset + r * SourceStride in the slot.
            public uint SourceOffset, SourceStride;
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
                // Served bytes must be one contiguous run in RAM and in the slot.
                bool overlaps = false, covers = copy.Stride == (uint)copy.RowBytes && copy.SourceStride == (uint)copy.RowBytes;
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

        // A texture made of several pending copies, or of one and of RAM. Every 32 bytes
        // belong to the newest copy that writes them; no two regions overlap.
        private readonly byte[] composeOwned = new byte[1 << 18];
        private readonly System.Collections.Generic.List<VkBufferCopy> composeRegions = new();
        private readonly System.Collections.Generic.List<(int Copy, int Source, int Target, int Bytes)> composeRuns = new();
        private bool ComposePendingCopies(ReadOnlySpan<int> addresses, ReadOnlySpan<int> sizes, ReadOnlySpan<int> targets)
        {
            composeRegions.Clear();
            composeRuns.Clear();
            int blocks = (targets[^1] + sizes[^1]) >> 5;
            if (blocks > composeOwned.Length) return false;
            composeOwned.AsSpan(0, blocks).Clear();
            for (int n = pendingCount - 1; n >= 0; n--)
            {
                int index = (pendingHead + n) % CopySlots;
                ref PendingCopy copy = ref pendingCopies[index];
                bool whole = copy.Stride == (uint)copy.RowBytes && copy.SourceStride == (uint)copy.RowBytes;
                int rows = whole ? 1 : copy.Rows;
                long rowBytes = whole ? (long)copy.RowBytes * copy.Rows : copy.RowBytes;
                long end = copy.Destination + (long)copy.Stride * (rows - 1) + rowBytes;
                for (int level = 0; level < addresses.Length; level++)
                {
                    long first = (uint)addresses[level], last = first + (uint)sizes[level];
                    if (last <= copy.Destination || first >= end) continue;
                    if (((copy.Destination | copy.Stride | (uint)copy.RowBytes) & 31) != 0) return false;
                    // Later rows replace earlier ones where the pitch is below the width.
                    for (int row = rows - 1; row >= 0; row--)
                    {
                        long start = copy.Destination + (long)copy.Stride * row;
                        long from = Math.Max(start, first), to = Math.Min(start + rowBytes, last);
                        if (from >= to) continue;
                        int block = (int)(from - first + targets[level]) >> 5, stop = (int)(to - first + targets[level]) >> 5;
                        int source = (int)(row * copy.SourceStride + (from - start)) - (block << 5);
                        while (block < stop)
                        {
                            Span<byte> rest = composeOwned.AsSpan(block, stop - block);
                            int free = rest.IndexOf((byte)0);
                            if (free < 0) break;
                            int count = rest[free..].IndexOf((byte)1);
                            if (count < 0) count = rest.Length - free;
                            rest.Slice(free, count).Fill(1);
                            block += free;
                            composeRuns.Add((index, source + (block << 5), block << 5, count << 5));
                            composeRegions.Add(new VkBufferCopy
                            {
                                srcOffset = (ulong)RAM.SIZE_EFB_PLANE * (uint)copy.Slot + copy.SourceOffset + (ulong)(source + (block << 5)),
                                dstOffset = (ulong)block << 5, size = (ulong)count << 5
                            });
                            block += count;
                        }
                    }
                }
            }
            return true;
        }

        private void RecordComposedRead(VkCommandBuffer command, VkBuffer target)
        {
            fixed (VkBufferCopy* regions = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(composeRegions))
                api.vkCmdCopyBuffer(command, copyOutput, target, (uint)composeRegions.Count, regions);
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
            if (pendingCount == 0) return;
            foreach (var fills in pendingFills)
                for (int i = fills.Count - 1; i >= 0; i--)
                    if (ReferenceEquals(fills[i].Target, target)) fills.RemoveAt(i);
        }
        private ulong PendingCopySlotOffset(int index, uint address) =>
            (ulong)RAM.SIZE_EFB_PLANE * (uint)pendingCopies[index].Slot + pendingCopies[index].SourceOffset +
            (address - pendingCopies[index].Destination);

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
                srcOffset = (ulong)RAM.SIZE_EFB_PLANE * (uint)copy.Slot + copy.SourceOffset + (address - copy.Destination),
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
            // Texture copies: the command's clamp bits. Band != 0 (whole-EFB
            // encodes only): rows clamp per band of Band rows from Top, as a
            // copy of that band alone would clamp them.
            public int ClampTop, ClampBottom, Band;
            public float RenderScale;
        }

        private static int CopyPlane(in CopyParameters copy) => copy.SourceFormat == 3 ? 1 : 0;

        private bool ReuseCopyResult(CopyParameters parameters)
        {
            if (!copyResultValid || EfbChanged) return false;
            // CopyParameters consists solely of sequential 32-bit fields. Check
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
            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (int i = 0; i < 2; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)i,
                    descriptorType = i == 1 ? VkDescriptorType.StorageBuffer : VkDescriptorType.CombinedImageSampler,
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Compute
                };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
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
            var sizes = stackalloc VkDescriptorPoolSize[2];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = CopySlots * 2 };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = CopySlots * 2 };
            var pool = new VkDescriptorPoolCreateInfo
            {
                maxSets = CopySlots * 2,
                poolSizeCount = 2,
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
            for (int plane = 0; plane < 2; plane++)
            {
                result = api.vkAllocateDescriptorSets(in setAllocation, out VkDescriptorSet copySet);
                if (result != VkResult.Success) { ErrorContext = $"GX copy descriptors: {result}."; return -2; }
                copySets[slot, plane] = copySet;

                VkDescriptorBufferInfo output = new() { buffer = copyOutput, offset = (ulong)RAM.SIZE_EFB_PLANE * (uint)slot, range = RAM.SIZE_EFB_PLANE };
                WriteEfbDescriptor(copySet, plane);
                var write = new VkWriteDescriptorSet
                {
                    dstSet = copySet, dstBinding = 1, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &output
                };
                api.vkUpdateDescriptorSets(1, &write, 0, null);
            }
            copySlot = CopySlots - 1;

            int built = BuildCopyPipeline(EfbCopySource, "efb_copy", copyPipelineLayout, out copyPipeline);
            return built < 0 ? built : InitializeEnhancedCopies();
        }

        private int BuildCopyPipeline(string source, string name, VkPipelineLayout layout, out VkPipeline pipeline)
        {
            pipeline = VkPipeline.Null;
            if (CopyShader.Compile(source, name, out byte[] shaderBytes, out string error) < 0)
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
                VkResult result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (result != VkResult.Success) { ErrorContext = $"GX copy shader module: {result}."; return -2; }
                var stage = new VkPipelineShaderStageCreateInfo
                {
                    stage = VkShaderStageFlags.Compute,
                    module = module,
                    pName = entry
                };
                var info = new VkComputePipelineCreateInfo { stage = stage, layout = layout };
                result = api.vkCreateComputePipeline(VkPipelineCache.Null, info, out pipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (result != VkResult.Success) { ErrorContext = $"GX copy compute pipeline: {result}."; return -2; }
            }
            return 0;
        }

        // The EFB plane a copy samples (binding 0 of both copy layouts).
        private void WriteEfbDescriptor(VkDescriptorSet set, int plane)
        {
            var source = new VkDescriptorImageInfo
            {
                sampler = copySampler, imageView = efbViews[plane], imageLayout = VkImageLayout.ShaderReadOnlyOptimal
            };
            var write = new VkWriteDescriptorSet
            {
                dstSet = set, dstBinding = 0, descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = &source
            };
            api.vkUpdateDescriptorSets(1, &write, 0, null);
        }

        // New EFB images; no submitted copy still uses the sets.
        private void UpdateCopyDescriptors()
        {
            for (int slot = 0; slot < CopySlots; slot++)
                for (int plane = 0; plane < 2; plane++) WriteEfbDescriptor(copySets[slot, plane], plane);
        }

        private void ReleaseCopies()
        {
            if (pendingCount != 0) ResolvePendingCopy();
            InvalidateCopyResults();
            if (RAM.GpuCopyResolver == (Func<int>)ResolvePendingCopy) RAM.GpuCopyResolver = null;
            if (RAM.GpuRangeResolver == (Func<uint, uint, int>)ResolvePendingRange) RAM.GpuRangeResolver = null;
            if (device == VkDevice.Null) return;
            ReleaseEnhancedCopies();
            ReleaseEnhancedPipelines();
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
        // enhanced: above native size, the scaled image of the copy to these
        // bytes is recorded with it.
        private int DispatchCopy(CopyParameters parameters, int groupsX, int groupsY,
            bool enhanced, uint destination, uint stride, int rowBytes, int rows)
        {
            int resolved;
            if (ReuseCopyResult(parameters) && (!enhanced || RepeatsEnhancedCopy(destination, stride, rowBytes, rows)))
            {
                // The repeated result and every earlier copy reach RAM first.
                resolved = ResolvePendingCopy();
                return resolved < 0 ? resolved : 0;
            }
            int slot = (copySlot + 1) % CopySlots;
            // Every pending copy still reading the slot completes first, in order.
            for (int n = pendingCount - 1; n >= 0; n--)
            {
                if (pendingCopies[(pendingHead + n) % CopySlots].Slot != slot) continue;
                for (; n >= 0; n--)
                {
                    resolved = ResolveOldestCopy();
                    if (resolved < 0) return resolved;
                }
            }
            copyResultValid = false;
            if (slot == copyGridSlot) copyGridValid = false;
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
            int plane = CopyPlane(parameters);
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderSampledRead,
                oldLayout = efbLayouts[plane],
                newLayout = VkImageLayout.ShaderReadOnlyOptimal,
                srcQueueFamilyIndex = uint.MaxValue,
                dstQueueFamilyIndex = uint.MaxValue,
                image = efbImages[plane],
                subresourceRange = new VkImageSubresourceRange(EfbAspect(plane), 0, 1, 0, 1)
            };
            efbLayouts[plane] = VkImageLayout.ShaderReadOnlyOptimal;
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(drawCommand, &dependency);
            api.vkCmdBindPipeline(drawCommand, VkPipelineBindPoint.Compute, copyPipeline);
            VkDescriptorSet set = copySets[slot, plane];
            api.vkCmdBindDescriptorSets(drawCommand, VkPipelineBindPoint.Compute, copyPipelineLayout, 0, 1, &set, 0, null);
            api.vkCmdPushConstants(drawCommand, copyPipelineLayout, VkShaderStageFlags.Compute,
                0, (uint)sizeof(CopyParameters), &parameters);
            api.vkCmdDispatch(drawCommand, (uint)((groupsX + 7) / 8), (uint)((groupsY + 7) / 8), 1);
            if (enhanced)
            {
                ReplaceEnhancedCopies(destination, stride, rowBytes, rows);
                result = RecordEnhancedCopy(parameters, destination, stride, rowBytes, rows);
                if (result < 0) return result;
            }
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
                    kickInterval = FirstKickInterval;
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
        private void WriteCopyToRam(byte* source, uint destination, uint stride, int rowBytes, int rows) =>
            WriteCopyToRam(source, (uint)rowBytes, destination, stride, rowBytes, rows);
        private void WriteCopyToRam(byte* source, uint sourceStride, uint destination, uint stride, int rowBytes, int rows)
        {
            uint* ram = RAM.MAIN_RAM;
            if (sourceStride != (uint)rowBytes)
            {
                for (int row = 0; row < rows; row++)
                {
                    uint* destinationRow = ram + ((destination + (uint)row * stride) >> 2);
                    Buffer.MemoryCopy(source + (nint)row * sourceStride, destinationRow, rowBytes, rowBytes);
                }
            }
            else if (stride == (uint)rowBytes)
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

        // A copy submitted without waiting: its pages are pending until resolved.
        // The copy just submitted (copySlot) is pending until resolved. Pages
        // count their pending copies; the first marks and the last unmarks.
        private int DeferCopyToRam(uint destination, uint stride, int rowBytes, int rows) =>
            DeferCopyToRam(destination, stride, rowBytes, rows, copySlot, copySubmitValue, 0, (uint)rowBytes);
        // A pending copy whose rows are read from any slot at any offset and pitch.
        private int DeferCopyToRam(uint destination, uint stride, int rowBytes, int rows,
            int slot, ulong timelineValue, uint sourceOffset, uint sourceStride)
        {
            // Copies served from an existing slot take a queue entry without a slot of their own.
            if (pendingCount == CopySlots)
            {
                int resolved = ResolveOldestCopy();
                if (resolved < 0) return resolved;
            }
            int tail = (pendingHead + pendingCount) % CopySlots;
            pendingCopies[tail] = new PendingCopy
            {
                Slot = slot, TimelineValue = timelineValue, Sequence = ++copySequence,
                Destination = destination, Stride = stride, RowBytes = rowBytes, Rows = rows,
                SourceOffset = sourceOffset, SourceStride = sourceStride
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
            return 0;
        }

        // Writes the oldest pending copy into guest RAM.
        private int ResolveOldestCopy()
        {
            ref PendingCopy copy = ref pendingCopies[pendingHead];
            int result = CompleteCopyReadback(copy.TimelineValue);
            if (result < 0) return result;
            byte* slotData = (byte*)(copyMappedBase + (nint)RAM.SIZE_EFB_PLANE * copy.Slot + (nint)copy.SourceOffset);
            WriteCopyToRam(slotData, copy.SourceStride, copy.Destination, copy.Stride, copy.RowBytes, copy.Rows);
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
                // Data beside a copy: its page takes the slow path until the copy is
                // written, so that happens as soon as the GPU is done (ResolveReadyCopies).
                if (through < 0) resolveReadyThrough = copySequence;
                for (; through >= 0; through--)
                {
                    int result = ResolveOldestCopy();
                    if (result < 0) return result;
                }
                return 0;
            }
        }

        // The newest copy (PendingCopy.Sequence) to write into guest RAM once it is complete.
        private ulong resolveReadyThrough;

        // Writes the completed ones of those copies, oldest first, without waiting. When this
        // happens is not visible to the guest: every access to a copy's bytes completes it.
        private int ResolveReadyCopies()
        {
            lock (renderSync)
            {
                ulong done;
                VkResult status = api.vkGetSemaphoreCounterValue(copyTimeline, &done);
                if (status != VkResult.Success) { ErrorContext = $"GX copy completion: {status}."; return -2; }
                while (pendingCount != 0 && pendingCopies[pendingHead].Sequence <= resolveReadyThrough)
                {
                    if (pendingCopies[pendingHead].TimelineValue > done) return 0;
                    int result = ResolveOldestCopy();
                    if (result < 0) return result;
                }
                resolveReadyThrough = 0;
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
                    Gamma = (int)(command >> 7 & 3), RenderScale = RenderScale
                };
                int result = DispatchCopy(parameters, width / 2, height, Enhanced, destination, stride, width * 2, height);
                if (result < 0) return result;
                if (result == 0) WriteCopyToRam((byte*)copyMapped, destination, stride, width * 2, height);
                else
                {
                    result = DeferCopyToRam(destination, stride, width * 2, height);
                    if (result < 0) return result;
                    if (Enhanced) SnapshotEnhancedCopy();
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
                    Columns = columns, Rows = rows,
                    ClampTop = (int)(command & 1), ClampBottom = (int)(command >> 1 & 1),
                    RenderScale = RenderScale
                };
                int rowBytes = columns * tileWords * 4;
                int result;
                uint gridOffset = 0, gridStride = 0;
                bool fromGrid = copyGridValid && !EfbChanged && GridServes(parameters, out gridOffset, out gridStride);
                // A further copy, with only clears and a few draws since the
                // previous texture copy, that differs from it only in its
                // rectangle: encode every tile position once, then serve this
                // and later such copies from that slot.
                if (!fromGrid && lastTextureCopyEpoch == copyEfbEpoch && copyDrawsSinceTexture <= CopyGridDrawLimit &&
                    !EfbChanged && SameTiledCopy(lastTextureCopy, parameters) &&
                    (lastTextureCopy.Left != parameters.Left || lastTextureCopy.Top != parameters.Top))
                {
                    CopyParameters grid = GridFor(parameters);
                    if (GridCovers(grid, parameters, out gridOffset, out gridStride))
                    {
                        result = DispatchCopy(grid, grid.Columns * 8, grid.Rows, false, 0, 0, 0, 0);
                        if (result < 0) return result;
                        copyGrid = grid;
                        copyGridSlot = copySlot;
                        copyGridValue = copySubmitValue;
                        copyGridDirty.Clear();
                        copyGridValid = fromGrid = true;
                    }
                }
                lastTextureCopy = parameters;
                lastTextureCopyEpoch = copyEfbEpoch;
                copyDrawsSinceTexture = 0;
                if (fromGrid)
                {
                    if (SystemMetrics.Enabled) SystemMetrics.GxCopyReuse++;
                    if (Enhanced) ReplaceEnhancedCopies(destination, stride, rowBytes, rows);
                    return DeferCopyToRam(destination, stride, rowBytes, rows, copyGridSlot, copyGridValue, gridOffset, gridStride);
                }
                // The copy shader assigns one invocation to each encoded word
                // (paired AR/GB words for RGBA8): eight invocations per tile.
                result = DispatchCopy(parameters, columns * 8, rows, Enhanced, destination, stride, rowBytes, rows);
                if (result < 0) return result;
                if (result == 0) WriteCopyToRam((byte*)copyMapped, destination, stride, rowBytes, rows);
                else
                {
                    result = DeferCopyToRam(destination, stride, rowBytes, rows);
                    if (result < 0) return result;
                    if (Enhanced) SnapshotEnhancedCopy();
                }
                return 0;
            }
        }

        // Texture copies with the same encoding and size (the rectangle may differ).
        private static bool SameTiledCopy(in CopyParameters a, in CopyParameters b) =>
            SameEncoding(a, b) && a.Width == b.Width && a.Height == b.Height;

        // Every parameter that shapes an encoded word other than its position.
        private static bool SameEncoding(in CopyParameters a, in CopyParameters b) =>
            a.Mode == b.Mode && a.SourceFormat == b.SourceFormat && a.DestinationFormat == b.DestinationFormat &&
            a.Scale == b.Scale && a.TileWidth == b.TileWidth && a.TileHeight == b.TileHeight &&
            a.TileWords == b.TileWords && a.Filter0 == b.Filter0 && a.Filter1 == b.Filter1 &&
            a.Gamma == b.Gamma && a.Intensity == b.Intensity &&
            a.ClampTop == b.ClampTop && a.ClampBottom == b.ClampBottom;

        // The whole-EFB texture copy whose tile grid contains the copy's tiles.
        // Copies whose height is whole tile rows get one band per copy height,
        // clamped like the copy (Band); others clamp only at the EFB edges.
        private static CopyParameters GridFor(in CopyParameters copy)
        {
            int spanX = copy.TileWidth * copy.Scale, spanY = copy.TileHeight * copy.Scale;
            CopyParameters grid = copy;
            grid.Band = copy.Height % spanY == 0 ? copy.Height : 0;
            grid.Left = copy.Left % spanX;
            grid.Top = copy.Top % (grid.Band != 0 ? grid.Band : spanY);
            grid.Width = RAM.EFB_WIDTH - grid.Left;
            grid.Height = RAM.EFB_HEIGHT - grid.Top;
            grid.Columns = (grid.Width + spanX - 1) / spanX;
            grid.Rows = (grid.Height + spanY - 1) / spanY;
            grid.FirstRow = 0;
            grid.LastRow = RAM.EFB_HEIGHT - 1;
            return grid;
        }

        // Rows the copy's filter taps reach: one scaled row beyond each side
        // when the outer taps weigh anything (before the copy's row clamp).
        private static void CopyRowReach(in CopyParameters copy, out int low, out int high)
        {
            int outer0 = (copy.Filter0 & 63) + ((copy.Filter0 >> 6) & 63);
            int outer2 = ((copy.Filter1 >> 6) & 63) + ((copy.Filter1 >> 12) & 63);
            low = copy.Top - (outer0 != 0 ? copy.Scale : 0);
            high = copy.Top + copy.Rows * copy.TileHeight * copy.Scale - 1 + (outer2 != 0 ? copy.Scale : 0);
        }

        // Whether the grid holds exactly the copy's words: same encoding, tiles
        // on the grid and inside it, and every EFB row the copy samples clamped
        // to the same row as the grid clamps it. A banded grid clamps each band
        // as the copy of that band does; an unbanded one only at the EFB edges.
        // The copy's rows are then at offset + n * sourceStride in the grid's slot.
        private static bool GridCovers(in CopyParameters grid, in CopyParameters copy, out uint offset, out uint sourceStride)
        {
            offset = sourceStride = 0;
            if (copy.Mode != 1 || copy.Band != 0 || !SameEncoding(grid, copy)) return false;
            int spanX = copy.TileWidth * copy.Scale, spanY = copy.TileHeight * copy.Scale;
            int dx = copy.Left - grid.Left, dy = copy.Top - grid.Top;
            if (dx < 0 || dy < 0 || dx % spanX != 0 || dy % spanY != 0) return false;
            int column = dx / spanX, row = dy / spanY;
            if (column + copy.Columns > grid.Columns || row + copy.Rows > grid.Rows) return false;
            if ((long)grid.Columns * grid.Rows * grid.TileWords * 4 > RAM.SIZE_EFB_PLANE) return false;
            if (grid.Band != 0)
            {
                // The copy is exactly one band: its clamp rows are the band's.
                if (copy.Height != grid.Band || dy % grid.Band != 0) return false;
            }
            else
            {
                CopyRowReach(copy, out int low, out int high);
                int lastEfbRow = RAM.EFB_HEIGHT - 1;
                if (copy.FirstRow > Math.Max(low, 0) || Math.Min(copy.LastRow, lastEfbRow) < Math.Min(high, lastEfbRow))
                    return false;
            }
            uint tileBytes = (uint)copy.TileWords * 4;
            sourceStride = (uint)grid.Columns * tileBytes;
            offset = (uint)row * sourceStride + (uint)column * tileBytes;
            return true;
        }

        // The current grid covers the copy and no clear or draw since the
        // grid's encode touched an EFB pixel the copy samples.
        private bool GridServes(in CopyParameters copy, out uint offset, out uint sourceStride)
        {
            if (!GridCovers(copyGrid, copy, out offset, out sourceStride)) return false;
            if (copyGridDirty.Count == 0) return true;
            int lastEfbRow = RAM.EFB_HEIGHT - 1, lastEfbColumn = RAM.EFB_WIDTH - 1;
            // Sampled rows: the filter's reach, clamped as the copy clamps it.
            CopyRowReach(copy, out int low, out int high);
            int top = Math.Min(Math.Max(Math.Min(Math.Max(low, copy.FirstRow), copy.LastRow), 0), lastEfbRow);
            int bottom = Math.Min(Math.Max(Math.Min(Math.Max(high, copy.FirstRow), copy.LastRow), 0), lastEfbRow);
            int left = Math.Min(Math.Max(copy.Left, 0), lastEfbColumn);
            int right = Math.Min(Math.Max(copy.Left + copy.Columns * copy.TileWidth * copy.Scale - 1, 0), lastEfbColumn);
            foreach (var dirty in copyGridDirty)
                if (dirty.Left <= right && dirty.Right > left && dirty.Top <= bottom && dirty.Bottom > top) return false;
            return true;
        }

        private int SubmitDrawCommandBuffer(string context, bool waitForCompletion = true, ulong copyValue = 0)
        {
            VkResult result = api.vkEndCommandBuffer(drawCommand);
            if (result != VkResult.Success) { ErrorContext = $"{context} command end: {result}."; return -2; }
            VkFence fence = drawFences[drawBatch];
            result = api.vkResetFences(1, &fence);
            if (result != VkResult.Success) { ErrorContext = $"{context} fence reset: {result}."; return -2; }
            result = SubmitBatchCommands(fence, copyValue);
            if (result != VkResult.Success) { ErrorContext = $"{context} submission: {result}."; return -2; }
            drawPending[drawBatch] = true;
            // Callers that read the result now complete it here; a deferred
            // EFB copy completes it when its RAM is first needed.
            if (waitForCompletion)
            {
                int completion = WaitDrawBatch(drawBatch);
                if (completion < 0) return completion;
                kickInterval = FirstKickInterval;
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
                // Clears run inside the open EFB render pass: no pass break and no
                // barriers. The RGBA8 unorm attachment stores c / 255 exactly.
                // A clear of whole pixels (color with alpha, and/or depth) is an
                // attachment clear; one that keeps some channels is a masked draw.
                int clearLeft = Math.Clamp(left, 0, RAM.EFB_WIDTH), clearTop = Math.Clamp(top, 0, RAM.EFB_HEIGHT);
                int clearRight = Math.Clamp(right, 0, RAM.EFB_WIDTH), clearBottom = Math.Clamp(bottom, 0, RAM.EFB_HEIGHT);
                if (clearRight > clearLeft && clearBottom > clearTop)
                {
                    int opened = OpenDrawRendering();
                    if (opened < 0) return opened;
                    // Draws recorded before the clear stay ahead of it.
                    EmitPendingDraws();
                    VkRect2D area = ScaledRect(clearLeft, clearTop, clearRight, clearBottom);
                    ClearColor(format, color, out int red, out int green, out int blue, out int alpha);
                    var attachments = stackalloc VkClearAttachment[2];
                    uint count = 0;
                    if (writeRgb && writeAlpha)
                        attachments[count++] = new VkClearAttachment
                        {
                            aspectMask = VkImageAspectFlags.Color, colorAttachment = 0,
                            clearValue = new VkClearValue(red / 255.0f, green / 255.0f, blue / 255.0f, alpha / 255.0f)
                        };
                    if (writeDepth)
                        attachments[count++] = new VkClearAttachment
                        {
                            aspectMask = VkImageAspectFlags.Depth,
                            clearValue = new VkClearValue(depth / 16777215.0f, 0)
                        };
                    if (count != 0)
                    {
                        var clearRect = new VkClearRect { rect = area, baseArrayLayer = 0, layerCount = 1 };
                        api.vkCmdClearAttachments(drawCommand, count, attachments, 1, &clearRect);
                    }
                    if (writeRgb != writeAlpha)
                    {
                        uint packed = (uint)(red | green << 8 | blue << 16 | alpha << 24);
                        var viewport = new VkViewport(0, 0, EfbWidth, EfbHeight, 0, 1);
                        api.vkCmdBindPipeline(drawCommand, VkPipelineBindPoint.Graphics, clearPipelines[writeRgb ? 0 : 1]);
                        api.vkCmdSetViewport(drawCommand, 0, 1, &viewport);
                        api.vkCmdSetScissor(drawCommand, 0, 1, &area);
                        api.vkCmdPushConstants(drawCommand, drawPipelineLayout, VkShaderStageFlags.Vertex, 0, 4, &packed);
                        api.vkCmdDraw(drawCommand, 3, 1, 0, 0);
                        // The next draw sets its own pipeline and dynamic state again.
                        drawGraphicsStateValid = false;
                    }
                }
                gpuEfbDirty = true;
                NoteEfbClear(left, top, right, bottom);
                EfbReadRequired = true;
                return 0;
            }
        }
    }
}
