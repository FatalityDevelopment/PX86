using System.Diagnostics;
using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private const ulong ReportScratchOffset = RAM.SIZE_RAM;
        // Layout matches Surface.comp: query results, counter, report records.
        private const ulong ReportCounterOffset = ReportScratchOffset + NV2A.SurfaceTransferCapacity * 4;
        private const ulong ReportOutOffset = ReportCounterOffset + 16;
        private const ulong ReportEventOffset = ReportOutOffset + NV2A.ReportCapacity * 16ul;
        private const ulong ReportScratchEnd = ReportEventOffset + NV2A.SurfaceTransferCapacity * 16ul;
        // ZPASS reset/report events of the batch being recorded (see Surface.comp op 23).
        private readonly uint[] reportEvents = new uint[NV2A.SurfaceTransferCapacity * 4];
        private int reportEventCount;
        private const ulong ReportSlotBytes = NV2A.ReportCapacity * 16ul;
        private bool reportCounterDirty = true;
        private VkBuffer surfaceBuffer, surfaceScratch, previousScanoutBuffer, scanoutFlags, reportReadback;
        private VkDeviceMemory surfaceMemory, surfaceScratchMemory, previousScanoutMemory, scanoutFlagsMemory, reportReadbackMemory;
        private nint surfaceMapped, scanoutFlagsMapped, reportMapped;
        private VkDescriptorSetLayout surfaceSetLayout;
        private VkDescriptorPool surfacePool;
        private VkDescriptorSet surfaceSet, resolveScratchSet;
        private VkPipelineLayout surfacePipelineLayout;
        private VkPipeline surfacePipeline, scanoutComparePipeline;
        private VkCommandBuffer surfaceCommand;
        private readonly record struct SurfaceInterval(uint Start, uint End);
        private sealed class SurfaceSlot
        {
            internal VkCommandPool Pool;
            internal VkCommandBuffer Command;
            internal VkBuffer Upload;
            internal VkDescriptorSet Descriptor;
            internal VkDeviceMemory UploadMemory;
            internal nint Mapped;
            internal VkQueryPool Queries;
            internal uint QueryCount, Samples, LastResetQuery;
            internal float QueryScale;
            internal bool ResetSamples;
            internal ulong Timeline;
            // 0 = free, 1 = submitted. The decoded batch keeps the results.
            internal int State;
            internal bool Part; // ran the front of a batch that was still open
            internal NV2A.DecodedBatch? Batch;
            internal readonly List<SurfaceInterval> Ranges = new(1024);
            internal int Index, ReportCount;
            internal readonly uint[] ReportAddresses = new uint[NV2A.ReportCapacity];
        }
        private readonly SurfaceSlot[] surfaceSlots = new SurfaceSlot[NV2A.SurfaceSlots];
        private int surfaceProducer, surfaceRetire;
        private readonly VkBufferCopy[] linearBlitRegions = new VkBufferCopy[1024];
        private List<SurfaceInterval> surfaceWriteRanges => surfaceSlots[surfaceProducer].Ranges;

        // This pipeline manipulates native guest surface data on the GPU. No
        // host-side pixel conversion, clear, blit or blending loops are used.
        // GPU scratch holds a complete source snapshot for overlapping blits.


        private bool lastSurfaceMemoryDeviceLocal, surfaceRamDeviceLocal;
        private int SurfaceBuffer(VkBufferUsageFlags usage, VkMemoryPropertyFlags properties, out VkBuffer buffer, out VkDeviceMemory memory, ulong size = RAM.SIZE_RAM,
            VkMemoryPropertyFlags preferred = 0)
        {
            buffer = VkBuffer.Null; memory = VkDeviceMemory.Null;
            var info = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
            VkResult result = api.vkCreateBuffer(in info, out buffer);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface buffer: {result}."; return -2; }
            api.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements requirements);
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties available);
            int type = -1;
            if (preferred != 0)
            {
                VkMemoryPropertyFlags wanted = properties | preferred;
                for (int i = 0; i < available.memoryTypeCount; i++)
                    if ((requirements.memoryTypeBits & (1u << i)) != 0 && (available.memoryTypes[i].propertyFlags & wanted) == wanted)
                    { type = i; break; }
            }
            if (type < 0) type = FindMemoryType(requirements.memoryTypeBits, properties);
            if (type < 0) return type;
            lastSurfaceMemoryDeviceLocal = (available.memoryTypes[type].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) != 0;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            result = api.vkAllocateMemory(&allocation, out memory);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface allocation: {result}."; return -2; }
            result = api.vkBindBufferMemory(buffer, memory, 0);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface memory binding: {result}."; return -2; }
            return 0;
        }

        private int CreateSurfaceTransfers()
        {
            if (surfacePipeline != VkPipeline.Null) return 0;
            // One authoritative CPU/GPU RAM allocation. CPU-cached host memory
            // is mandatory: never place normal CPU RAM in write-combined BAR memory.
            VkMemoryPropertyFlags host = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached;
            if (SurfaceBuffer(VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst,
                host, out surfaceBuffer, out surfaceMemory) < 0) return -2;
            surfaceRamDeviceLocal = lastSurfaceMemoryDeviceLocal;
            if (SurfaceBuffer(VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst,
                VkMemoryPropertyFlags.DeviceLocal, out surfaceScratch, out surfaceScratchMemory, ReportScratchEnd) < 0 ||
                SurfaceBuffer(VkBufferUsageFlags.TransferDst, host, out reportReadback, out reportReadbackMemory,
                ReportSlotBytes * NV2A.SurfaceSlots) < 0 ||
                SurfaceBuffer(VkBufferUsageFlags.StorageBuffer, VkMemoryPropertyFlags.DeviceLocal,
                out previousScanoutBuffer, out previousScanoutMemory) < 0 ||
                SurfaceBuffer(VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, host,
                out scanoutFlags, out scanoutFlagsMemory, FrameCount * 4ul) < 0 ||
                CreateKelvinDrawBuffer() < 0) return -2;
            void* mapped;
            VkResult result = api.vkMapMemory(surfaceMemory, 0, RAM.SIZE_RAM, 0, &mapped);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A UMA mapping: {result}."; return -2; }
            surfaceMapped = (nint)mapped;
            if (gpu.SharedRAM.BindMapping(surfaceMapped) < 0)
            { ErrorContext = "Xbox NV2A invalid shared RAM mapping."; return -2; }
            result = api.vkMapMemory(scanoutFlagsMemory, 0, FrameCount * 4ul, 0, &mapped);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout flag mapping: {result}."; return -2; }
            scanoutFlagsMapped = (nint)mapped;
            result = api.vkMapMemory(reportReadbackMemory, 0, ReportSlotBytes * NV2A.SurfaceSlots, 0, &mapped);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A report readback mapping: {result}."; return -2; }
            reportMapped = (nint)mapped;
            foreach (SurfaceSlot slot in surfaceSlots)
            {
                result = api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, queueFamily, out slot.Pool);
                if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface command pool: {result}."; return -2; }
                result = api.vkAllocateCommandBuffer(slot.Pool, out slot.Command);
                if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface command buffer: {result}."; return -2; }
            }

            var bindings = stackalloc VkDescriptorSetLayoutBinding[5];
            for (int i = 0; i < 5; i++) bindings[i] = new VkDescriptorSetLayoutBinding
            { binding = (uint)i, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1, stageFlags = i is 1 or 3 or 4 ? VkShaderStageFlags.Compute : VkShaderStageFlags.Compute | VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 5, pBindings = bindings };
            result = api.vkCreateDescriptorSetLayout(in layout, out surfaceSetLayout);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface descriptor layout: {result}."; return -2; }
            VkDescriptorSetLayout setLayout = surfaceSetLayout;
            var push = new VkPushConstantRange { size = (uint)sizeof(NV2A.SurfaceTransfer), stageFlags = VkShaderStageFlags.Compute | VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment };
            var pipelineLayout = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &push };
            result = api.vkCreatePipelineLayout(in pipelineLayout, out surfacePipelineLayout);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface pipeline layout: {result}."; return -2; }
            var size = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 5 * (NV2A.SurfaceSlots + 1) };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = NV2A.SurfaceSlots + 1, poolSizeCount = 1, pPoolSizes = &size };
            result = api.vkCreateDescriptorPool(in pool, out surfacePool);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface descriptor pool: {result}."; return -2; }
            var setAllocation = new VkDescriptorSetAllocateInfo { descriptorPool = surfacePool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            var buffers = stackalloc VkDescriptorBufferInfo[5];
            buffers[0] = new VkDescriptorBufferInfo { buffer = surfaceBuffer, range = RAM.SIZE_RAM };
            buffers[1] = new VkDescriptorBufferInfo { buffer = surfaceScratch, range = ReportScratchEnd };
            buffers[3] = new VkDescriptorBufferInfo { buffer = previousScanoutBuffer, range = RAM.SIZE_RAM };
            buffers[4] = new VkDescriptorBufferInfo { buffer = scanoutFlags, range = FrameCount * 4ul };
            var writes = stackalloc VkWriteDescriptorSet[5];
            foreach (SurfaceSlot slot in surfaceSlots)
            {
                result = api.vkAllocateDescriptorSets(in setAllocation, out slot.Descriptor);
                if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface descriptor allocation: {result}."; return -2; }
                buffers[2] = new VkDescriptorBufferInfo { buffer = directKelvinDrawData ? slot.Upload : kelvinDrawBuffer, range = NV2A.DrawDataWords * 4ul };
                for (int i = 0; i < 5; i++) writes[i] = new VkWriteDescriptorSet
                { dstSet = slot.Descriptor, dstBinding = (uint)i, descriptorCount = 1, descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = buffers + i };
                api.vkUpdateDescriptorSets(5, writes, 0, null);
            }
            // The sampled resolve pipelines only access set 0 binding 0.
            // Bind existing device-local scratch there for packed linear writes.
            // No shader variant, CPU copy, or extra device allocation is needed.
            result = api.vkAllocateDescriptorSets(in setAllocation, out resolveScratchSet);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A resolve scratch descriptor: {result}."; return -2; }
            buffers[0] = new VkDescriptorBufferInfo { buffer = surfaceScratch, range = RAM.SIZE_RAM };
            for (int i = 0; i < 5; i++) writes[i].dstSet = resolveScratchSet;
            api.vkUpdateDescriptorSets(5, writes, 0, null);
            surfaceSet = surfaceSlots[0].Descriptor; // scanout does not access draw binding 2
            if (SurfaceShader.Load("Surface.comp.spv", out byte[] spirv, out string error) < 0) { ErrorContext = error; return -2; }
            fixed (byte* shader = spirv)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)spirv.Length, pCode = (uint*)shader };
                result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface shader: {result}."; return -2; }
                var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = surfacePipelineLayout };
                result = api.vkCreateComputePipeline(kelvinPipelineCache, pipeline, out surfacePipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface compute pipeline: {result}."; return -2; }
            }
            if (SurfaceShader.Load("ScanoutCompare.comp.spv", out byte[] scanoutCode, out string scanoutError) < 0)
            { ErrorContext = scanoutError; return -2; }
            fixed (byte* shader = scanoutCode)
            fixed (byte* entry = "main\0"u8)
            {
                var moduleInfo = new VkShaderModuleCreateInfo { codeSize = (nuint)scanoutCode.Length, pCode = (uint*)shader };
                result = api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module);
                if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout compare shader: {result}."; return -2; }
                var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry };
                var pipeline = new VkComputePipelineCreateInfo { stage = stage, layout = surfacePipelineLayout };
                result = api.vkCreateComputePipeline(kelvinPipelineCache, pipeline, out scanoutComparePipeline);
                ShaderBuild.Step();
                api.vkDestroyShaderModule(module);
                if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout compare pipeline: {result}."; return -2; }
            }
            return 0;
        }

        // Morton order makes each fully covered recursive block contiguous.
        // Record exact byte intervals for guest instruction-cache invalidation.
        private static void SwizzleIntervals(List<SurfaceInterval> ranges, in NV2A.Surface surface,
            uint width, uint height, uint x, uint y, uint lx, uint ly)
        {
            uint w = 1u << (int)lx, h = 1u << (int)ly;
            if (x >= surface.X + width || y >= surface.Y + height || x + w <= surface.X || y + h <= surface.Y) return;
            if (x >= surface.X && y >= surface.Y && x + w <= surface.X + width && y + h <= surface.Y + height)
            {
                uint start = surface.Address + NV2A.SurfaceSwizzle(x, y, surface.LogWidth, surface.LogHeight) * surface.Bytes;
                ranges.Add(new SurfaceInterval(start, start + w * h * surface.Bytes));
                return;
            }
            if (lx > ly)
            {
                SwizzleIntervals(ranges, in surface, width, height, x, y, lx - 1, ly);
                SwizzleIntervals(ranges, in surface, width, height, x + (w >> 1), y, lx - 1, ly);
            }
            else if (ly != 0)
            {
                SwizzleIntervals(ranges, in surface, width, height, x, y, lx, ly - 1);
                SwizzleIntervals(ranges, in surface, width, height, x, y + (h >> 1), lx, ly - 1);
            }
        }
        private static void SurfaceIntervals(List<SurfaceInterval> ranges, in NV2A.Surface surface, uint width, uint height)
        {
            if (surface.Pitch == 0) { SwizzleIntervals(ranges, in surface, width, height, 0, 0, surface.LogWidth, surface.LogHeight); return; }
            uint start = surface.Address + surface.Y * surface.Pitch + surface.X * surface.Bytes;
            uint rowBytes = width * surface.Bytes;
            if (rowBytes == surface.Pitch) ranges.Add(new SurfaceInterval(start, start + rowBytes * height));
            else for (uint y = 0; y < height; y++, start += surface.Pitch) ranges.Add(new SurfaceInterval(start, start + rowBytes));
        }
        private static void MergeIntervals(List<SurfaceInterval> ranges)
        {
            if (ranges.Count < 2) return;
            ranges.Sort(static (a, b) => a.Start.CompareTo(b.Start));
            int n = 0;
            for (int i = 1; i < ranges.Count; i++)
            {
                SurfaceInterval old = ranges[n], next = ranges[i];
                if (next.Start <= old.End) ranges[n] = new SurfaceInterval(old.Start, Math.Max(old.End, next.End));
                else ranges[++n] = next;
            }
            if (++n < ranges.Count) ranges.RemoveRange(n, ranges.Count - n);
        }
        // A masked storage-buffer store in system RAM incurs a read/modify/write
        // per pixel (and atomics for sub-word pixels). Stage the exact dirty
        // rectangle in existing GPU-local scratch and use ordered buffer DMA.
        // The original shader, sample positions, mask and packing are unchanged.
        // Only whole aligned guest words are copied; no row padding is touched.
        private uint PrepareResolveScratch(ref NV2A.Surface target, uint width, uint height, uint mask)
        {
            if (surfaceRamDeviceLocal || mask == 0 || target.Pitch == 0 || width == 0 || height == 0 ||
                target.Bytes is not (1 or 2 or 4)) return 0;
            ulong row = (ulong)width * target.Bytes;
            ulong start = target.Address + (ulong)target.Y * target.Pitch + (ulong)target.X * target.Bytes;
            ulong end = start + (ulong)(height - 1) * target.Pitch + row;
            uint full = target.Bytes == 4 ? uint.MaxValue : (1u << (int)(target.Bytes * 8)) - 1u;
            // Full 32-bit direct stores are already coalesced and need no RMW.
            if (target.Bytes == 4 && (mask & full) == full) return 0;
            if (((start | row | target.Pitch) & 3) != 0 || row > target.Pitch ||
                end > RAM.SIZE_RAM || row * height > RAM.SIZE_RAM) return 0;
            bool contiguous = row == target.Pitch || height == 1;
            if (!contiguous && height > linearBlitRegions.Length) return 0;
            uint count = contiguous ? 1u : height;
            bool preserve = (mask & full) != full;
            for (uint y = 0; y < count; y++)
            {
                ulong from = start + y * (ulong)target.Pitch, to = y * row;
                ulong size = contiguous ? row * height : row;
                linearBlitRegions[y] = new VkBufferCopy { srcOffset = to, dstOffset = from, size = size };
            }
            if (preserve)
            {
                // Copy the old words before the resolve, preserving all masked
                // lanes. Scratch is GPU-local and ordered on the same queue.
                SurfaceBarrier(VkPipelineStageFlags2.AllCommands | VkPipelineStageFlags2.Host,
                    VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite | VkAccessFlags2.HostWrite,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
                for (uint y = 0; y < count; y++)
                {
                    ref VkBufferCopy region = ref linearBlitRegions[y];
                    ulong offset = region.srcOffset;
                    region.srcOffset = region.dstOffset;
                    region.dstOffset = offset;
                }
                fixed (VkBufferCopy* regions = linearBlitRegions)
                    api.vkCmdCopyBuffer(surfaceCommand, surfaceBuffer, surfaceScratch, count, regions);
                for (uint y = 0; y < count; y++)
                {
                    ref VkBufferCopy region = ref linearBlitRegions[y];
                    ulong offset = region.srcOffset;
                    region.srcOffset = region.dstOffset;
                    region.dstOffset = offset;
                }
            }
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            target.Address = target.X = target.Y = 0;
            target.Pitch = (uint)row;
            return count;
        }

        private void FinishResolveScratch(uint count)
        {
            if (count != 0)
            {
                SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
                fixed (VkBufferCopy* regions = linearBlitRegions)
                    api.vkCmdCopyBuffer(surfaceCommand, surfaceScratch, surfaceBuffer, count, regions);
                SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.AllCommands | VkPipelineStageFlags2.Host, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite | VkAccessFlags2.HostRead);
            }
            else SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
        }

        private void SurfaceBarrier(VkPipelineStageFlags2 source, VkAccessFlags2 sourceAccess, VkPipelineStageFlags2 destination, VkAccessFlags2 destinationAccess)
        {
            MemoryBarrier(surfaceCommand, source, sourceAccess, destination, destinationAccess);
        }
        private void MemoryBarrier(VkCommandBuffer cmd, VkPipelineStageFlags2 source, VkAccessFlags2 sourceAccess, VkPipelineStageFlags2 destination, VkAccessFlags2 destinationAccess)
        {
            var barrier = new VkMemoryBarrier2 { srcStageMask = source, srcAccessMask = sourceAccess, dstStageMask = destination, dstAccessMask = destinationAccess };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(cmd, &dependency);
        }

        // The worker's decoded batch: draw state words for every Kelvin packet.
        private NV2A.DecodedBatch executing = null!;
        private ReadOnlySpan<uint> BatchDrawData => executing.DrawSpan;
        private uint[] BatchDrawState => executing.Draw;

        private int ExecuteSurfaceTransfers(NV2A.DecodedBatch batch, bool part = false)
        {
            if (batch.TransferCount == 0) return 0;
            executing = batch;
            SurfaceSlot slot = surfaceSlots[surfaceProducer];
            // PS2/N64 style: retire an older submission only when reusing its slot.
            if (WaitSurfaceSlot(slot) < 0) return -2;
            if (UpdateRenderScale() < 0) return -2;
            CheckAttachmentWatches();
            slot.QueryScale = QueryScale;
            surfaceCommand = slot.Command;
            slot.QueryCount = slot.LastResetQuery = 0;
            slot.ResetSamples = false;
            slot.ReportCount = 0;
            reportEventCount = 0;
            long started = Stopwatch.GetTimestamp();
            ReadOnlySpan<NV2A.SurfaceTransfer> transfers = batch.TransferSpan;
            if (PrepareKelvinDraws(transfers) < 0) return -2;
            Interlocked.Increment(ref surfaceBatchCount);
            surfaceWriteRanges.Clear();
            foreach (ref readonly NV2A.SurfaceWrite write in batch.WriteSpan)
                SurfaceIntervals(surfaceWriteRanges, write.Target, write.Width, write.Height);
            MergeIntervals(surfaceWriteRanges);
            PrepareTextureReads(transfers, slot);
            PrepareDecodedTextures(transfers, slot);
            long recorded = Stopwatch.GetTimestamp();
            Interlocked.Add(ref prepareTicks, recorded - started);
            VkResult result = api.vkResetCommandPool(slot.Pool, VkCommandPoolResetFlags.None);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface pool reset: {result}."; return -2; }
            result = api.vkBeginCommandBuffer(surfaceCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface begin: {result}."; return -2; }
            surfaceComputeBound = false; // compute bind state is local to this command buffer
            kelvinDynamicValid = false;
            kelvinTopologyValid = false;
            kelvinViewportValid = kelvinScissorValid = kelvinBlendConstantValid = false;
            kelvinBoundPipeline = VkPipeline.Null;
            PrepareEnhancedTextureSets();
            SurfaceBarrier(VkPipelineStageFlags2.Host | VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.HostWrite | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            if (reportCounterDirty)
            {
                uint value = batch.ZPassCount;
                api.vkCmdUpdateBuffer(surfaceCommand, surfaceScratch, ReportCounterOffset, 4, &value);
                SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
                reportCounterDirty = false;
            }
            // Transfer the compact command/state stream only. Guest UMA is not
            // copied or snapshotted. Shader reads stay in device-local memory.
            if (!directKelvinDrawData && !BatchDrawData.IsEmpty)
            {
                ulong first = (ulong)batch.FirstWord * 4, programs = NV2A.DrawDataLimit * 4ul;
                VkBufferCopy* copies = stackalloc VkBufferCopy[2];
                uint count = 0;
                if (batch.DrawWords > batch.FirstWord)
                    copies[count++] = new VkBufferCopy { srcOffset = first, dstOffset = first, size = (ulong)batch.DrawWords * 4 - first };
                if (combinerWords != 0)
                    copies[count++] = new VkBufferCopy { srcOffset = programs, dstOffset = programs, size = (ulong)combinerWords * 4 };
                if (count != 0) api.vkCmdCopyBuffer(surfaceCommand, slot.Upload, kelvinDrawBuffer, count, copies);
                SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderStorageRead);
            }
            CopyTextureReads(slot);
            RecordTextureDecodes(slot);
            uint queryCount = 0;
            ReadOnlySpan<uint> drawWords = BatchDrawData;
            foreach (ref readonly NV2A.SurfaceTransfer transfer in transfers)
                if (transfer.Operation == 4 && drawWords[(int)transfer.Mask + 9] != 0) queryCount++;
            if (queryCount != 0) api.vkCmdResetQueryPool(surfaceCommand, slot.Queries, 0, queryCount);
            for (int index = 0; index < transfers.Length; index++)
            {
                NV2A.SurfaceTransfer transfer = transfers[index];
                if (transfer.Operation is 0 or 1 or 2 or 3)
                {
                    // Clears and blits write guest memory (flushes resolve through FlushKelvin*).
                    SurfaceInterval written = SurfaceBounds(in transfer.Destination, transfer.Width, transfer.Height);
                    GuestMemoryWritten(written.Start, written.End);
                }
                if (transfer.Operation == 0 && index + 1 < transfers.Length)
                {
                    int drawIndex = index + 1;
                    if (transfers[drawIndex].Operation == 0 && drawIndex + 1 < transfers.Length) drawIndex++;
                    ReadOnlySpan<NV2A.SurfaceTransfer> clears = transfers.Slice(index, drawIndex - index);
                    if (FoldAttachmentClears(clears, in transfers[drawIndex], out uint flags, out uint color, out uint zeta))
                    {
                        // A full clear of the identical rectangle supersedes
                        // pending attachment contents; do not resolve discarded pixels.
                        ref readonly NV2A.SurfaceTransfer draw = ref transfers[drawIndex];
                        if ((flags & 1) != 0 && retainedColorValid && retainedColor.Width == draw.Width &&
                            retainedColor.Height == draw.Height && SameSurface(in retainedColor.Destination, in draw.Destination))
                        { retainedColorMask = 0; colorDirty = default; }
                        if ((flags & 2) != 0 && retainedDepthValid && retainedDepth.Width == draw.Width &&
                            retainedDepth.Height == draw.Height && SameSurface(in retainedDepth.Source, in draw.Source))
                        { retainedDepthWrite = false; retainedStencilMask = 0; depthDirty = default; }
                        foreach (ref readonly NV2A.SurfaceTransfer clear in clears) FlushKelvinComputeDependencies(in clear, preserve: false);
                        if (ExecuteKelvinDraw(transfers[drawIndex], flags, color, zeta) < 0) return -2;
                        index = drawIndex;
                        continue;
                    }
                }
                if (transfer.Operation == 4)
                {
                    if (ExecuteKelvinDraw(transfer) < 0) return -2;
                    continue;
                }
                if (transfer.Operation is 6 or 7)
                {
                    // A reset or report only closes the occlusion query; the
                    // rendering scope continues. Every record is computed after
                    // the batch's draws (ResolveReports): the console writes the
                    // records to guest RAM when the batch is published, so no
                    // GPU work inside the batch depends on them.
                    EndKelvinQuery();
                    int at = reportEventCount++ * 4;
                    reportEvents[at] = slot.QueryCount | (transfer.Operation == 6 ? 0x80000000u : 0u);
                    if (transfer.Operation == 6)
                    {
                        // A reset discards unread query results.
                        slot.ResetSamples = true; slot.LastResetQuery = slot.QueryCount;
                    }
                    else
                    {
                        reportEvents[at + 1] = transfer.Mask; reportEvents[at + 2] = transfer.Value;
                        reportEvents[at + 3] = (uint)slot.ReportCount;
                        slot.ReportAddresses[slot.ReportCount++] = transfer.Destination.Address;
                    }
                    continue;
                }
                if (transfer.Operation == 5)
                {
                    // Guest observation of render targets: resolve retained
                    // attachments to UMA at this point of the command stream.
                    EndKelvinRendering();
                    FlushKelvinColor(keep: true);
                    FlushKelvinDepth(keep: true);
                    continue;
                }
                if (transfer.Operation == 0)
                {
                    if (SelectEnhancedDepthClear(in transfer) < 0) return -2;
                    if (ClearRetainedDepth(in transfer) || ClearRetainedColor(in transfer)) continue;
                }
                FlushKelvinComputeDependencies(in transfer);
                // Full, contiguous word-aligned clears need no compute shader,
                // read/modify/write, or GPU scratch. Partial masks, padding and
                // tiled rectangles still use the existing native compute path.
                if (transfer.Operation == 0 && transfer.Destination.Pitch != 0 &&
                    transfer.Destination.Bytes is 2 or 4 &&
                    transfer.Mask == (transfer.Destination.Bytes == 2 ? 0xFFFFu : uint.MaxValue))
                {
                    NV2A.Surface target = transfer.Destination;
                    ulong rowBytes = (ulong)transfer.Width * target.Bytes;
                    ulong start = target.Address + (ulong)target.Y * target.Pitch + (ulong)target.X * target.Bytes;
                    ulong length = rowBytes * transfer.Height;
                    if ((transfer.Height == 1 || rowBytes == target.Pitch) && (start & 3) == 0 &&
                        length != 0 && (length & 3) == 0 && start + length <= RAM.SIZE_RAM)
                    {
                        uint value = transfer.Value;
                        if (target.Bytes == 2) { value &= 0xFFFF; value |= value << 16; }
                        SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                            VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
                        api.vkCmdFillBuffer(surfaceCommand, surfaceBuffer, start, length, value);
                        SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                            VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
                        continue;
                    }
                }
                // Pure source-copy blits between disjoint linear rectangles
                // need neither the compute snapshot nor the second dispatch.
                // Overlap, forced channel bits and blending retain the original
                // GPU scratch path. All offsets/sizes are aligned conservatively.
                if (transfer.Operation == 1 && transfer.Mask == 0 &&
                    transfer.Source.Pitch != 0 && transfer.Destination.Pitch != 0 &&
                    transfer.Source.Bytes == transfer.Destination.Bytes)
                {
                    NV2A.Surface src = transfer.Source, dst = transfer.Destination;
                    ulong rowBytes = (ulong)transfer.Width * src.Bytes;
                    ulong from = src.Address + (ulong)src.Y * src.Pitch + (ulong)src.X * src.Bytes;
                    ulong to = dst.Address + (ulong)dst.Y * dst.Pitch + (ulong)dst.X * dst.Bytes;
                    ulong fromEnd = from + (ulong)(transfer.Height - 1) * src.Pitch + rowBytes;
                    ulong toEnd = to + (ulong)(transfer.Height - 1) * dst.Pitch + rowBytes;
                    bool contiguous = transfer.Height == 1 || (rowBytes == src.Pitch && rowBytes == dst.Pitch);
                    if (((from | to | rowBytes | src.Pitch | dst.Pitch) & 3) == 0 &&
                        rowBytes != 0 && transfer.Height != 0 && rowBytes <= src.Pitch && rowBytes <= dst.Pitch &&
                        fromEnd <= RAM.SIZE_RAM && toEnd <= RAM.SIZE_RAM &&
                        (fromEnd <= to || toEnd <= from) && (contiguous || transfer.Height <= 1024))
                    {
                        uint regions = contiguous ? 1u : transfer.Height;
                        for (uint y = 0; y < regions; y++)
                            linearBlitRegions[y] = new VkBufferCopy
                            {
                                srcOffset = from + (ulong)y * src.Pitch,
                                dstOffset = to + (ulong)y * dst.Pitch,
                                size = contiguous ? rowBytes * transfer.Height : rowBytes
                            };
                        SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                            VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
                        fixed (VkBufferCopy* copies = linearBlitRegions)
                            api.vkCmdCopyBuffer(surfaceCommand, surfaceBuffer, surfaceBuffer, regions, copies);
                        SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                            VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
                        continue;
                    }
                }
                BindSurfaceCompute();
                NV2A.SurfaceTransfer parameters = transfer;
                if (parameters.Operation != 0)
                {
                    parameters.Operation = 1;
                    api.vkCmdPushConstants(surfaceCommand, surfacePipelineLayout, VkShaderStageFlags.Compute | VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, (uint)sizeof(NV2A.SurfaceTransfer), &parameters);
                    api.vkCmdDispatch(surfaceCommand, (parameters.Width + 7) / 8, (parameters.Height + 7) / 8, 1);
                    SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
                    parameters.Operation = transfer.Operation == 3 ? 3u : 2u;
                }
                api.vkCmdPushConstants(surfaceCommand, surfacePipelineLayout, VkShaderStageFlags.Compute | VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, (uint)sizeof(NV2A.SurfaceTransfer), &parameters);
                api.vkCmdDispatch(surfaceCommand, (parameters.Width + 7) / 8, (parameters.Height + 7) / 8, 1);
                SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            }
            EndKelvinRendering();
            ResolveReports(slot);
            // Depth stays retained; every GPU consumer flushes it first and
            // guest observation queues an explicit flush (operation 5). Color
            // is the same, except for a scanout that reads guest RAM: publish it
            // with its batch unless the resident scanout path shows it directly.
            if (!part && !RetainedColorScanoutResident()) FlushKelvinColor(keep: true);
            // Render targets the guest reads are this batch's results: resolve them now.
            if (!part && batch.ObservedWrites.Count != 0)
            {
                if (retainedColorMask != 0 && ObservedBy(batch, SurfaceBounds(in retainedColor.Destination, retainedColor.Width, retainedColor.Height)))
                    FlushKelvinColor(keep: true);
                if (retainedDepthValid && ObservedBy(batch, SurfaceBounds(in retainedDepth.Source, retainedDepth.Width, retainedDepth.Height)))
                    FlushKelvinDepth(keep: true);
            }
            if (slot.ReportCount != 0)
            {
                SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
                var records = new VkBufferCopy { srcOffset = ReportOutOffset, dstOffset = (ulong)slot.Index * ReportSlotBytes, size = (ulong)slot.ReportCount * 16 };
                api.vkCmdCopyBuffer(surfaceCommand, surfaceScratch, reportReadback, 1, &records);
            }
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead);
            result = api.vkEndCommandBuffer(surfaceCommand);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface end: {result}."; return -2; }
            ulong nextValue = submittedFrames + 1;
            var signal = new VkSemaphoreSubmitInfo { semaphore = timeline, value = nextValue, stageMask = VkPipelineStageFlags2.AllCommands };
            var command = new VkCommandBufferSubmitInfo { commandBuffer = surfaceCommand };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &command, signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal };
            result = api.vkQueueSubmit2(queue, submit, VkFence.Null);
            if (result != VkResult.Success) { ErrorContext = $"Xbox NV2A surface submit: {result}."; return -2; }
            submittedFrames = nextValue;
            long submitted = Stopwatch.GetTimestamp();
            Interlocked.Add(ref recordTicks, submitted - recorded);
            slot.Timeline = nextValue;
            FinishDecodedTextures(nextValue);
            slot.Batch = batch;
            slot.Part = part;
            if (!part) Volatile.Write(ref batch.State, 2);
            Volatile.Write(ref slot.State, 1);
            surfaceProducer = (surfaceProducer + 1) % NV2A.SurfaceSlots;
            // Like GX KickDraws: return immediately. All device-local scratch,
            // draw buffer and attachments are ordered on the same Vulkan queue
            // by the next command buffer's AllCommands memory barrier.
            return 0;
        }

        // After the batch's draws: one copy of every occlusion query result and
        // one pass that applies the resets and writes every report record.
        private void ResolveReports(SurfaceSlot slot)
        {
            if (slot.QueryCount == 0 && reportEventCount == 0) return;
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
            if (slot.QueryCount != 0)
                api.vkCmdCopyQueryPoolResults(surfaceCommand, slot.Queries, 0, slot.QueryCount, surfaceScratch,
                    ReportScratchOffset, 4, VkQueryResultFlags.Wait);
            if (reportEventCount != 0)
                fixed (uint* events = reportEvents)
                    api.vkCmdUpdateBuffer(surfaceCommand, surfaceScratch, ReportEventOffset, (ulong)reportEventCount * 16, events);
            SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            BindSurfaceCompute();
            NV2A.SurfaceTransfer parameters = new() { Operation = 23, Width = (uint)reportEventCount, Height = slot.QueryCount,
                Value = BitConverter.SingleToUInt32Bits(slot.QueryScale) };
            api.vkCmdPushConstants(surfaceCommand, surfacePipelineLayout, VkShaderStageFlags.Compute | VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment,
                0, (uint)sizeof(NV2A.SurfaceTransfer), &parameters);
            api.vkCmdDispatch(surfaceCommand, 1, 1, 1);
            SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
        }

        // Results of the open batch's parts, until its last submission retires.
        private uint partSamples;
        private bool partReset;
        private readonly List<(uint Address, uint A, uint B, uint C, uint D)> partReports = new(16);
        private void ClearPartResults() { partSamples = 0; partReset = false; partReports.Clear(); }

        private bool SurfaceGPUPending => Volatile.Read(ref surfaceSlots[surfaceRetire].State) == 1;

        // Renderer thread only. Publish completed slots in submission order.
        private int CollectSurfaceSlots()
        {
            if (!SurfaceGPUPending) return 0;
            ulong done = 0;
            VkResult status = api.vkGetSemaphoreCounterValue(timeline, &done);
            if (status != VkResult.Success) { ErrorContext = $"Xbox NV2A timeline query: {status}."; return -2; }
            bool retired = false;
            while (SurfaceGPUPending)
            {
                SurfaceSlot slot = surfaceSlots[surfaceRetire];
                if (slot.Timeline > done) break;
                if (CompleteKelvinQueries(slot) < 0) return -2;
                // Results go to the batch; the console publishes them when
                // guest time reaches a point that observes them.
                NV2A.DecodedBatch batch = slot.Batch!;
                if (slot.ResetSamples) { partSamples = 0; partReset = true; }
                partSamples += slot.Samples;
                uint* record = (uint*)(reportMapped + slot.Index * (nint)ReportSlotBytes);
                for (int i = 0; i < slot.ReportCount; i++, record += 4)
                    partReports.Add((slot.ReportAddresses[i], record[0], record[1], record[2], record[3]));
                slot.Batch = null;
                if (!slot.Part)
                {
                    batch.Samples = partSamples; batch.ResetSamples = partReset;
                    batch.Writeback.Clear();
                    foreach (SurfaceInterval range in slot.Ranges) batch.Writeback.Add((range.Start, range.End));
                    batch.Reports.Clear();
                    batch.Reports.AddRange(partReports);
                    ClearPartResults();
                    Volatile.Write(ref batch.State, 3);
                }
                Volatile.Write(ref slot.State, 0);
                surfaceRetire = (surfaceRetire + 1) % NV2A.SurfaceSlots;
                retired = true;
            }
            if (retired) batchRetired.Set();
            return 0;
        }

        // Worker, console barrier pending: poll the timeline for short waits.
        private int SpinSurfaceGPU(ulong value)
        {
            long start = Stopwatch.GetTimestamp();
            for (int spins = 0; spins < 8192; spins++)
            {
                ulong done = 0;
                VkResult status = api.vkGetSemaphoreCounterValue(timeline, &done);
                if (status != VkResult.Success) { ErrorContext = $"Xbox NV2A timeline query: {status}."; return -2; }
                if (done >= value)
                {
                    Interlocked.Add(ref retireTicks, Stopwatch.GetTimestamp() - start);
                    int retired = CollectSurfaceSlots();
                    return retired < 0 ? retired : CollectPresentedSlots();
                }
                Thread.SpinWait(16);
            }
            return WaitSurfaceGPU(value);
        }

        private int WaitSurfaceGPU(ulong value, ulong timeout = ulong.MaxValue)
        {
            VkSemaphore semaphore = timeline;
            var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
            long start = Stopwatch.GetTimestamp();
            VkResult status = api.vkWaitSemaphores(&wait, timeout);
            Interlocked.Add(ref retireTicks, Stopwatch.GetTimestamp() - start);
            if (status != VkResult.Success && status != VkResult.Timeout) { ErrorContext = $"Xbox NV2A surface retirement: {status}."; return -2; }
            // Both submission classes signal the same ordered timeline. Retire
            // earlier completed scanouts even when the requested surface is busy.
            int retired = CollectSurfaceSlots();
            if (retired < 0) return retired;
            retired = CollectPresentedSlots();
            if (retired < 0) return retired;
            return status == VkResult.Timeout ? 1 : 0;
        }

        private int WaitSurfaceSlot(SurfaceSlot slot)
        {
            if (Volatile.Read(ref slot.State) == 0) return 0;
            if (CollectSurfaceSlots() < 0) return -2;
            if (Volatile.Read(ref slot.State) == 1)
            {
                long waitStart = Stopwatch.GetTimestamp();
                int status = WaitSurfaceGPU(slot.Timeline);
                Interlocked.Add(ref reuseWaitTicks, Stopwatch.GetTimestamp() - waitStart);
                if (status < 0) return -2;
            }
            return 0;
        }

        private int DrainSurfaceSlots()
        {
            // The producer points at the next free slot or the oldest occupied
            // slot when full. A drain retires GPU work and console metadata.
            for (int i = 0; i < NV2A.SurfaceSlots; i++)
                if (WaitSurfaceSlot(surfaceSlots[(surfaceProducer + i) % NV2A.SurfaceSlots]) < 0) return -2;
            return 0;
        }

        // ---- Console side of the decoded batch ring -------------------------
        // Never publishes on a host schedule: only HandOff (full ring, oldest
        // batch only), SynchronizeGPU (all) and renderer synchronization.
        private readonly AutoResetEvent batchRetired = new(false);
        private int syncRequest;

        private int HandOff()
        {
            while (gpu.HandOffBatch() != 0)
            {
                // Full ring: retire exactly the oldest batch, waiting for it.
                int status = WaitOldestBatch();
                if (status < 0) return status;
                gpu.PublishOldestBatch();
            }
            signal.Set();
            return 0;
        }

        // The retained color can be scanned out from its attachment (a blit to
        // the swapchain image) in the shape of the current scanout.
        private bool RetainedColorScanoutResident() =>
            kelvinColorBlitSupported && retainedColorValid && !retainedColorScanoutOnly && frame.Width != 0 &&
            retainedColor.Width == (uint)frame.Width && retainedColor.Height == (uint)frame.Height &&
            retainedColor.Destination.Pitch == (uint)frame.Pitch && retainedColor.Destination.Bytes == (uint)frame.BytesPerPixel &&
            retainedColor.Destination.X == 0 && retainedColor.Destination.Y == 0;

        private static bool ObservedBy(NV2A.DecodedBatch batch, SurfaceInterval bounds)
        {
            foreach (var (start, end) in batch.ObservedWrites)
                if (start < bounds.End && bounds.Start < end) return true;
            return false;
        }

        private int WaitOldestBatch()
        {
            NV2A.DecodedBatch? batch = gpu.OldestBatch;
            if (batch == null) return 0;
            if (Volatile.Read(ref batch.State) is not (1 or 2)) return 0;
            long start = Stopwatch.GetTimestamp();
            Volatile.Write(ref syncRequest, 1);
            signal.Set();
            // A guest barrier is a short wait for already submitted work:
            // poll instead of sleeping through a scheduler quantum.
            for (int spins = 0; Volatile.Read(ref batch.State) is 1 or 2; spins++)
            {
                if (Volatile.Read(ref result) < 0 || !running) return -2;
                if (spins < 4096) Thread.SpinWait(32);
                else { Volatile.Write(ref syncRequest, 1); signal.Set(); batchRetired.WaitOne(1); }
            }
            Interlocked.Add(ref guestWaitTicks, Stopwatch.GetTimestamp() - start);
            return 0;
        }

        // A guest barrier, ordered GPU write or report: decoded work up to the
        // observed batch is finished and published before guest time continues.
        // limit: newest batch sequence to publish (a pending page names the
        // batch that writes it); later batches stay in flight.
        private int SynchronizeGPU(ulong limit)
        {
            int status = 0;
            bool flush = limit == ulong.MaxValue && gpu.DeferredResultsPending;
            if (flush && !gpu.QueueAttachmentFlush())
            {
                status = HandOff();
                if (status >= 0 && !gpu.QueueAttachmentFlush()) status = -2;
            }
            if (status >= 0 && limit > gpu.HandoffSequence) status = HandOff();
            NV2A.DecodedBatch? batch;
            while (status >= 0 && (batch = gpu.OldestBatch) != null && batch.Sequence <= limit)
            {
                status = WaitOldestBatch();
                if (status >= 0) gpu.PublishOldestBatch();
            }
            if (status >= 0 && flush) gpu.ClearDeferredResults();
            if (status >= 0 && limit == ulong.MaxValue) gpu.GpuDrained();
            if (status >= 0) gpu.PublishDMAWrites();
            return status;
        }

        // Guest access to a pending page (chain exit before the instruction).
        // Release pages only become watched; GPU-written pages synchronize
        // through their writer; a store to a GPU source synchronizes through
        // its newest reader. The instruction then reruns. The guards are
        // line-precise: an access that touches no pending-result line (on a
        // page that also holds one) is a store to a GPU-source line, which
        // waits only for that source's reader, never for every batch.
        private int ObserveGpuResult(uint address, int width)
        {
            if (width > 0 && gpu.GpuResultSequence(address) != 0 &&
                !PX86.XBOXEmulator.CPU.JITx86_x86ia32.GpuLinesMarked(false, address, width))
            {
                ulong reader = gpu.GpuSourceSequence(address);
                if (reader == 0 || !PX86.XBOXEmulator.CPU.JITx86_x86ia32.GpuLinesMarked(true, address, width)) return 0;
                gpu.SourceRefilled(address);
                int settled = SynchronizeGPU(reader);
                if (settled >= 0) gpu.SettleGpuSource(address);
                return settled;
            }
            if (gpu.GpuResultSequence(address) == 0)
            {
                ulong source = gpu.GpuSourceSequence(address);
                if (source == 0) return 0;
                gpu.SourceRefilled(address);
                int synced = SynchronizeGPU(source);
                if (synced >= 0) gpu.SettleGpuSource(address);
                return synced;
            }
            // A report whose batch completed in guest time: the host GPU must
            // deliver it now.
            if (gpu.DueReport(address) is ulong report and not 0) return SynchronizeGPU(report);
            if (gpu.ReleasePageInOpenBatch(address))
            {
                if (gpu.ObserveOpenRelease(address)) return 0;
                int status = HandOff();
                if (status < 0) return status;
            }
            if (gpu.ObserveRelease(address)) return 0;
            // A render target read: later writes of it become batch results.
            if (gpu.GpuResultSequence(address) == ulong.MaxValue) gpu.ObserveSurfacePage(address);
            return SynchronizeGPU(gpu.GpuResultSequence(address));
        }

        // After renderer synchronization the worker has retired or discarded everything.
        private void PublishRetiredBatches()
        {
            NV2A.DecodedBatch? batch;
            while ((batch = gpu.OldestBatch) != null && Volatile.Read(ref batch.State) is 3 or 4)
                gpu.PublishOldestBatch();
            gpu.PublishDMAWrites();
        }

        // Worker: next decoded batch in handoff order, if any.
        private NV2A.DecodedBatch? NextBatch
        {
            get
            {
                NV2A.DecodedBatch batch = gpu.Batches[gpu.BatchExecute];
                return Volatile.Read(ref batch.State) == 1 ? batch : null;
            }
        }
        private const int PartSubmissions = 2; // with this many in flight the GPU has work enough
        private bool PartReady
        {
            get
            {
                if (Volatile.Read(ref gpu.OpenPart.State) != 1) return false;
                int busy = 0;
                foreach (SurfaceSlot slot in surfaceSlots) if (slot.State == 1) busy++;
                return busy < PartSubmissions;
            }
        }
        private int ExecutePart()
        {
            NV2A.DecodedBatch part = gpu.OpenPart;
            if (Interlocked.CompareExchange(ref part.State, 2, 1) != 1) return 0;
            bool ran = gpu.RanSequence == part.Sequence;
            part.FirstTransfer = ran ? gpu.RanTransfers : 0;
            part.FirstWord = ran ? gpu.RanWords : 0;
            int status = 0;
            if (part.TransferCount > part.FirstTransfer) status = ExecuteSurfaceTransfers(part, part: true);
            gpu.RanSequence = part.Sequence; gpu.RanTransfers = part.TransferCount; gpu.RanWords = part.DrawWords;
            Volatile.Write(ref part.State, 0);
            return status;
        }
        private int ExecuteBatch(NV2A.DecodedBatch batch)
        {
            // The whole rest runs now: a part of it still on offer is void.
            NV2A.DecodedBatch part = gpu.OpenPart;
            if (Interlocked.CompareExchange(ref part.State, 2, 1) == 1)
                Volatile.Write(ref part.State, part.Sequence <= batch.Sequence ? 0 : 1);
            if (gpu.RanSequence == batch.Sequence) { batch.FirstTransfer = gpu.RanTransfers; batch.FirstWord = gpu.RanWords; }
            int status = ExecuteSurfaceTransfers(batch);
            if (status >= 0) gpu.BatchExecute = (gpu.BatchExecute + 1) % NV2A.SurfaceSlots;
            return status;
        }

        private void ReleaseSurfaceTransfers()
        {
            ReleaseKelvinDraws();
            ReleaseDepthResolveResources();
            ReleaseColorResolveResources();
            ReleaseEnhancedTextureResources();
            if (scanoutComparePipeline != VkPipeline.Null) api.vkDestroyPipeline(scanoutComparePipeline);
            scanoutComparePipeline = VkPipeline.Null;
            if (surfacePipeline != VkPipeline.Null) api.vkDestroyPipeline(surfacePipeline);
            if (surfacePipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(surfacePipelineLayout);
            if (surfacePool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(surfacePool);
            if (surfaceSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(surfaceSetLayout);
            foreach (SurfaceSlot slot in surfaceSlots)
                if (slot.Pool != VkCommandPool.Null) api.vkDestroyCommandPool(slot.Pool);
            if (surfaceMapped != 0) { gpu.SharedRAM.UnbindMapping(); api.vkUnmapMemory(surfaceMemory); }
            if (scanoutFlagsMapped != 0) api.vkUnmapMemory(scanoutFlagsMemory);
            if (reportMapped != 0) api.vkUnmapMemory(reportReadbackMemory);
            if (reportReadback != VkBuffer.Null) api.vkDestroyBuffer(reportReadback);
            if (reportReadbackMemory != VkDeviceMemory.Null) api.vkFreeMemory(reportReadbackMemory);
            reportMapped = 0; reportReadback = VkBuffer.Null; reportReadbackMemory = VkDeviceMemory.Null;
            if (surfaceBuffer != VkBuffer.Null) api.vkDestroyBuffer(surfaceBuffer);
            if (surfaceScratch != VkBuffer.Null) api.vkDestroyBuffer(surfaceScratch);
            if (previousScanoutBuffer != VkBuffer.Null) api.vkDestroyBuffer(previousScanoutBuffer);
            if (scanoutFlags != VkBuffer.Null) api.vkDestroyBuffer(scanoutFlags);
            if (surfaceMemory != VkDeviceMemory.Null) api.vkFreeMemory(surfaceMemory);
            if (surfaceScratchMemory != VkDeviceMemory.Null) api.vkFreeMemory(surfaceScratchMemory);
            if (previousScanoutMemory != VkDeviceMemory.Null) api.vkFreeMemory(previousScanoutMemory);
            if (scanoutFlagsMemory != VkDeviceMemory.Null) api.vkFreeMemory(scanoutFlagsMemory);
            surfacePipeline = VkPipeline.Null; surfacePipelineLayout = VkPipelineLayout.Null;
            surfacePool = VkDescriptorPool.Null; surfaceSetLayout = VkDescriptorSetLayout.Null;
            surfaceMapped = scanoutFlagsMapped = 0;
            surfaceBuffer = surfaceScratch = previousScanoutBuffer = scanoutFlags = VkBuffer.Null;
            surfaceMemory = surfaceScratchMemory = previousScanoutMemory = scanoutFlagsMemory = VkDeviceMemory.Null;
        }
    }
}
