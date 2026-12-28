using System.Buffers.Binary;
using System.Runtime.InteropServices;
using PX86.GCEmulator.Memory;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private const int DrawSlots = 1024;
        private const int IndirectCapacity = 8192;
        private bool multiDrawIndirect;
        private bool subgroupState;     // fragment shaders can take their draw state per group
        private int indirectRunLimit = 1;
        private int indirectUsed, indirectFirst, indirectCount;
        private bool indirectIndexed;
        private byte indirectMergePrimitive;
        private VkPipeline indirectPipeline;

        // Compatible runs of primitives are recorded with one Vulkan command,
        // with the individual draw parameters consumed by the GPU.
        private void EmitPendingDraws()
        {
            if (indirectCount == 0) return;
            // Merged counts stay in host memory while the run is open. Publish
            // the final command once, before Vulkan can consume this range.
            ((uint*)drawMapped[6] + (indirectUsed - 1) * 5)[0] = lastCommand0;
            if (indirectIndexed)
                api.vkCmdDrawIndexedIndirect(drawCommand, drawBuffers[6],
                    (ulong)indirectFirst * 20UL, (uint)indirectCount, 20);
            else
                api.vkCmdDrawIndirect(drawCommand, drawBuffers[6],
                    (ulong)indirectFirst * 20UL, (uint)indirectCount, 20);
            indirectCount = 0;
            indirectMergePrimitive = 0;
        }
        private const int DrawBatches = 3;
        private const int DrawStateBytes = 0x4A00;
        // Room for the largest single draw; games use a tenth of it per batch.
        private const int VertexBufferBytes = (RAM.GX_MAX_VERTICES + 1) * RAM.GX_VERTEX_RECORD_BYTES;
        // Static expansion patterns (first 3 MiB), then a per-batch dynamic
        // region where runs of same-state strips/fans/line strips are written as
        // lists (the same per-primitive pattern, offset by each draw's first
        // vertex) so one indirect command draws the whole run.
        private const int StaticIndexBytes = 3 * 1024 * 1024;
        private const int DynamicIndexStart = StaticIndexBytes / 4;
        private const int DynamicIndexCapacity = 1024 * 1024;   // indices
        private const int IndexBufferBytes = StaticIndexBytes + DynamicIndexCapacity * 4;
        private int dynamicIndexUsed;
        private uint dynamicCommandStart;
        private uint lastCommand0, lastCommand2, lastCommand3;
        // Each batch owns an immutable, address-identical guest RAM view.
        private const int ArrayBufferBytes = (int)RAM.SIZE_MAIN_RAM;
        // Its page maps: one upload adds at most 25 KB (every block and the root).
        private const int PageMapBytes = 4 * 1024 * 1024;
        // Vulkan stream buffers: vertices, indices, immutable per-draw registers,
        // and EFB upload/readback. Mapped pointers belong to VkDeviceMemory.
        // Each submitted batch owns its buffers for the entire time the GPU may read them.
        private readonly VkBuffer[,] batchBuffers = new VkBuffer[DrawBatches, 7];
        private readonly VkDeviceMemory[,] batchMemory = new VkDeviceMemory[DrawBatches, 7];
        private readonly nint[,] batchMapped = new nint[DrawBatches, 7];
        // Per-batch buffers: raw vertices, indices, draw state, EFB readback,
        // immutable indexed-array pages, immutable page maps, indirect commands.
        private readonly VkBuffer[] drawBuffers = new VkBuffer[7];
        private readonly nint[] drawMapped = new nint[7];
        private readonly VkImage[] efbImages = new VkImage[2];
        private readonly VkImageView[] efbViews = new VkImageView[2];
        private readonly VkDeviceMemory[] efbMemory = new VkDeviceMemory[2];
        private readonly VkImageLayout[] efbLayouts = new VkImageLayout[2];
        private readonly VkDescriptorSet[] drawSets = new VkDescriptorSet[DrawSlots * DrawBatches];
        private VkDescriptorPool drawPool;
        private VkDescriptorSetLayout drawSetLayout;
        private VkPipelineLayout drawPipelineLayout;
        private VkShaderModule drawVertexShader, drawDualSourceShader;
        private readonly VkShaderModule[] drawFragmentShaders = new VkShaderModule[DrawShaders];
        // Pipeline key bit: the blend reads source alpha from dual-source output 1.
        private const ulong DualSourceKey = 1ul << 20;
        // Pipeline key bit: PE constant alpha replaces the EFB alpha written.
        private const ulong ConstantAlphaKey = 1ul << 19;
        private readonly Dictionary<ulong, VkPipeline> drawPipelines = new();
        private VkPipelineCache drawPipelineCache;
        // Driver-owned pipeline data is reusable only for the matching adapter
        // and cache UUID. These host fields contain no emulated state.
        private string drawPipelineCachePath = string.Empty;
        private readonly byte[] drawPipelineCacheHeader = new byte[32];
        private readonly VkCommandPool[] drawCommandPools = new VkCommandPool[DrawBatches];
        private readonly VkCommandBuffer[] drawCommands = new VkCommandBuffer[DrawBatches];
        private readonly VkFence[] drawFences = new VkFence[DrawBatches];
        private readonly bool[] drawPending = new bool[DrawBatches];
        private VkCommandBuffer drawCommand;
        private int drawBatch;
        private bool drawCommandsOpen, drawRenderingOpen, gpuEfbDirty;
        // Dynamic graphics commands are retained within one Vulkan command buffer.
        // The state is invalidated every time the command pool is recycled.
        private bool drawGraphicsStateValid, drawIndexBufferBound;
        private VkPipeline drawLastPipeline;
        private uint drawLastCull, drawLastDepth, drawLastBlend;
        private bool dynamicBlend;
        private VkPipelineColorBlendAttachmentState drawBlend;
        private int drawLastScissorLeft, drawLastScissorTop, drawLastScissorRight, drawLastScissorBottom;
        // Draw slots hold unique immutable GPU state, not individual primitives.
        // A run of identical BP/XF/CP state and texture memory shares one descriptor.
        private int drawSlot, drawCurrentStateSlot, vertexBytesUsed;
        private bool drawStateValid;
        private ulong drawStatePE, drawStateXF, drawStateCP, drawStateTex, drawStateTMEM, drawStateRAM;
        private int drawStateFormat;
        private VkDescriptorSet drawLastDescriptor;
        // The set holding the current textures (written by BindTextures into
        // a slot set of this batch, never rewritten while the batch is live)
        // and the state slot last bound with it.
        private VkDescriptorSet drawTextureSet;
        private uint gpuEfbFormat;
        private bool logicOperations;
        // Draw fragments output the TEV result twice: index 0 is what the EFB
        // stores (alpha replaced by the PE constant alpha when enabled), index 1
        // carries the TEV alpha that the blend factors read.
        private bool dualSourceBlend;
        public bool EfbChanged = true;
        // CPU-visible EFB planes need refreshing after draws or queued pokes.
        public bool EfbReadRequired;
        public ulong DrawCount;
        // Indexed expansions are invariant across guest draws. Fill the GPU's
        // index stream once for each submission batch, never per draw.
        private readonly uint[] drawIndexStarts = new uint[4];

        private void InitializeIndexPatterns()
        {
            // The GPU fetches these immutable indices; CPU command handling
            // only chooses the pattern and element count for the guest primitive.
            int maximum = RAM.GX_MAX_VERTICES;
            for (int batch = 0; batch < DrawBatches; batch++)
            {
                uint* indices = (uint*)batchMapped[batch, 1];
                int offset = 0;
                if (batch == 0) drawIndexStarts[0] = 0; // quads
                for (uint vertex = 0; vertex + 3 < maximum; vertex += 4)
                {
                    indices[offset++] = vertex;     indices[offset++] = vertex + 1; indices[offset++] = vertex + 2;
                    indices[offset++] = vertex;     indices[offset++] = vertex + 2; indices[offset++] = vertex + 3;
                }
                if (batch == 0) drawIndexStarts[1] = (uint)offset; // triangle strip
                for (uint vertex = 2; vertex < maximum; vertex++)
                {
                    indices[offset++] = vertex - 2 + (vertex & 1);
                    indices[offset++] = vertex - 1 - (vertex & 1);
                    indices[offset++] = vertex;
                }
                if (batch == 0) drawIndexStarts[2] = (uint)offset; // triangle fan
                for (uint vertex = 2; vertex < maximum; vertex++)
                {
                    indices[offset++] = 0;
                    indices[offset++] = vertex - 1;
                    indices[offset++] = vertex;
                }
                if (batch == 0) drawIndexStarts[3] = (uint)offset; // line strip
                for (uint vertex = 1; vertex < maximum; vertex++)
                {
                    indices[offset++] = vertex - 1;
                    indices[offset++] = vertex;
                }
            }
        }

        private void SelectDrawBatch(int batch)
        {
            drawBatch = batch;
            drawCommand = drawCommands[batch];
            for (int i = 0; i < drawBuffers.Length; i++)
            {
                drawBuffers[i] = batchBuffers[batch, i];
                drawMapped[i] = batchMapped[batch, i];
            }
        }

        // Opens the draw command buffer and the EFB render pass (both attachments
        // in attachment layouts), unless already open.
        private int OpenDrawRendering()
        {
            if (!drawCommandsOpen)
            {
                VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                if (begin != VkResult.Success) { ErrorContext = $"GX command begin: {begin}."; return -2; }
                drawCommandsOpen = true;
            }
            if (!drawRenderingOpen)
            {
                var barriers = stackalloc VkImageMemoryBarrier2[2];
                for (int i = 0; i < 2; i++)
                {
                    VkImageLayout layout = i == 0 ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.DepthStencilAttachmentOptimal;
                    barriers[i] = new VkImageMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                        dstStageMask = VkPipelineStageFlags2.AllGraphics, dstAccessMask = i == 0
                            ? VkAccessFlags2.ColorAttachmentRead | VkAccessFlags2.ColorAttachmentWrite
                            : VkAccessFlags2.DepthStencilAttachmentRead | VkAccessFlags2.DepthStencilAttachmentWrite,
                        oldLayout = efbLayouts[i], newLayout = layout,
                        srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = efbImages[i],
                        subresourceRange = new VkImageSubresourceRange(i == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth, 0, 1, 0, 1)
                    };
                    efbLayouts[i] = layout;
                }
                var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = barriers };
                api.vkCmdPipelineBarrier2(drawCommand, &dependency);
                var color = new VkRenderingAttachmentInfo
                {
                    imageView = efbViews[0], imageLayout = efbLayouts[0], loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
                };
                var depth = new VkRenderingAttachmentInfo
                {
                    imageView = efbViews[1], imageLayout = efbLayouts[1], loadOp = VkAttachmentLoadOp.Load, storeOp = VkAttachmentStoreOp.Store
                };
                var rendering = new VkRenderingInfo
                {
                    renderArea = new VkRect2D(0, 0, (uint)EfbWidth, (uint)EfbHeight), layerCount = 1,
                    colorAttachmentCount = 1, pColorAttachments = &color, pDepthAttachment = &depth
                };
                api.vkCmdBeginRendering(drawCommand, &rendering);
                drawRenderingOpen = true;
            }
            return 0;
        }

        private void EndDrawRendering()
        {
            if (!drawRenderingOpen) return;
            EmitPendingDraws();
            api.vkCmdEndRendering(drawCommand);
            drawRenderingOpen = false;
        }

        // Partial submissions: a batch's recorded draws are submitted every
        // KickInterval vertices (at most KicksPerBatch times) so the GPU executes
        // them while the CPU keeps recording; a copy or flush then waits only
        // for the remainder. Each part is a separate command buffer from the
        // batch's pool that ends with a full barrier, which orders the parts;
        // the batch's one fence (on its final part) covers all of them, as a
        // fence covers everything submitted to the queue before it. The parts use the
        // batch's buffers at distinct offsets, exactly as one command buffer
        // would; the GPU commands are unchanged.
        // Count captured vertices, since CP can combine many guest primitives
        // into one Draw call. A call count delays submission as merging improves,
        // leaving the GPU idle until a copy makes the CPU wait for all its work.
        // Every submission has a fixed host and GPU cost of its own: smaller parts
        // lose more to it than the earlier start gains.
        private const int KickInterval = 24576, KicksPerBatch = 16;
        private readonly VkCommandBuffer[,] kickCommands = new VkCommandBuffer[DrawBatches, KicksPerBatch];
        private readonly int[] kickCount = new int[DrawBatches];
        private int verticesSinceKick;
        // A guest read that waited leaves the GPU without work: the next part
        // is a small one, to start it again at once, and the following parts
        // double up to KickInterval.
        private const int FirstKickInterval = 3072;
        private int kickInterval = KickInterval;
        // EFB copies complete on this timeline (one value per copy), not on
        // their batch's fence: a copy is submitted as a partial part of the
        // current batch, so copies never rotate the batch ring or wait for
        // the batch submitted DrawBatches copies earlier.
        private VkSemaphore copyTimeline;
        private ulong copyTimelineValue, copyTimelineCompleted;

        // Submits drawCommand after this batch's earlier parts; the final part
        // signals the fence.
        private VkResult SubmitBatchCommands(VkFence fence, ulong copyValue = 0)
        {
            var commands = stackalloc VkCommandBufferSubmitInfo[2];
            uint commandCount = 0;
            if (decodeOpen)
            {
                // This part's texture decodes run ahead of its draws.
                VkResult finished = FinishTextureDecodes();
                if (finished != VkResult.Success) return finished;
                commands[commandCount++] = new VkCommandBufferSubmitInfo { commandBuffer = decodeCommand };
            }
            commands[commandCount++] = new VkCommandBufferSubmitInfo { commandBuffer = drawCommand };
            var signal = new VkSemaphoreSubmitInfo
            {
                semaphore = copyTimeline, value = copyValue, stageMask = VkPipelineStageFlags2.AllCommands
            };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = commandCount, pCommandBufferInfos = commands,
                signalSemaphoreInfoCount = copyValue != 0 ? 1u : 0u, pSignalSemaphoreInfos = &signal
            };
            return api.vkQueueSubmit2(queue, submit, fence);
        }

        // The guest marked its commands so far as complete (draw done, token):
        // start them, if they are worth a submission. The batch stays current,
        // so a guest marking often does not wait for the batch ring; what is
        // left here goes with the next part, copy or reader.
        private const int StartVertices = 2048;
        public int StartDraws()
        {
            lock (renderSync)
            {
                if (!drawCommandsOpen || verticesSinceKick < StartVertices) return 0;
                return kickCount[drawBatch] < KicksPerBatch ? KickDraws() : FlushDraws(false);
            }
        }

        private int KickDraws(ulong copyValue = 0)
        {
            int batch = drawBatch, parts = kickCount[batch];
            EndDrawRendering();
            var order = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &order };
            api.vkCmdPipelineBarrier2(drawCommand, &dependency);
            VkResult result = api.vkEndCommandBuffer(drawCommand);
            if (result != VkResult.Success) { ErrorContext = $"GX partial command end: {result}."; return -2; }
            result = SubmitBatchCommands(VkFence.Null, copyValue);
            if (result != VkResult.Success) { ErrorContext = $"GX partial submission: {result}."; return -2; }
            kickCount[batch] = parts + 1;
            drawCommand = kickCommands[batch, parts];
            drawCommandsOpen = false;
            drawGraphicsStateValid = drawIndexBufferBound = false;
            drawLastDescriptor = VkDescriptorSet.Null;
            verticesSinceKick = 0;
            kickInterval = Math.Min(kickInterval * 2, KickInterval);
            return 0;
        }

        private int WaitDrawBatch(int batch)
        {
            if (!drawPending[batch]) return 0;
            VkFence fence = drawFences[batch];
            long waitStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            // Most waits (EFB copies) end within a fraction of a millisecond:
            // poll the fence briefly before a blocking wait, so a completed
            // batch does not also pay the kernel wake-up. Host wait strategy
            // only; no guest-visible timing depends on it.
            VkResult result = api.vkGetFenceStatus(fence);
            if (result == VkResult.NotReady)
            {
                long spinEnd = System.Diagnostics.Stopwatch.GetTimestamp() + System.Diagnostics.Stopwatch.Frequency / 500;
                do
                {
                    System.Threading.Thread.SpinWait(16);
                    result = api.vkGetFenceStatus(fence);
                }
                while (result == VkResult.NotReady && System.Diagnostics.Stopwatch.GetTimestamp() < spinEnd);
                if (result == VkResult.NotReady) result = api.vkWaitForFences(1, &fence, true, ulong.MaxValue);
            }
            if (waitStart != 0)
            {
                SystemMetrics.GpuFenceTicks += System.Diagnostics.Stopwatch.GetTimestamp() - waitStart;
                SystemMetrics.GpuFenceWaits++;
            }
            if (result != VkResult.Success) { ErrorContext = $"GX submission completion: {result}."; return -2; }
            drawPending[batch] = false;
            int released = ReleaseCompletedTextureData(batch);
            if (released < 0) return released;
            CompleteTextureReferences(batch);
            return 0;
        }

        private int WaitAllDraws()
        {
            for (int batch = 0; batch < DrawBatches; batch++)
            {
                int result = WaitDrawBatch(batch);
                if (result < 0) return result;
            }
            return 0;
        }

        private int AdvanceDrawBatch()
        {
            int next = (drawBatch + 1) % DrawBatches;
            int result = WaitDrawBatch(next);
            if (result < 0) return result;
            VkResult reset = api.vkResetCommandPool(drawCommandPools[next], VkCommandPoolResetFlags.None);
            if (reset != VkResult.Success) { ErrorContext = $"GX command pool reset: {reset}."; return -2; }
            SelectDrawBatch(next);
            kickCount[next] = 0;
            verticesSinceKick = 0;
            drawCommandsOpen = false;
            drawRenderingOpen = false;
            drawGraphicsStateValid = drawIndexBufferBound = drawStateValid = false;
            // The first texture binding in this batch must visit each image
            // again and record its in-flight batch reference. The cached
            // descriptor-image array alone does not carry ownership tracking.
            boundAdvance = ulong.MaxValue;
            Array.Clear(textureSetCache);    // sets of the recycled batch
            drawLastDescriptor = VkDescriptorSet.Null;
            drawSlot = drawCurrentStateSlot = vertexBytesUsed = 0;
            dynamicIndexUsed = 0;
            indirectUsed = indirectFirst = indirectCount = 0;
            indirectMergePrimitive = 0;
            // Reuse this batch's immutable page versions while both
            // buffers still have room. Recycle only after its fence.
            vertexRangeChecked[next] = false;
            if (vertexArrayUsed[next] >= ArrayBufferBytes / 2 || vertexMapUsed[next] >= PageMapBytes / 8)
            {
                vertexArrayUsed[next] = vertexMapUsed[next] = 0;
                Array.Clear(vertexPageValid, next * RAM.GX_RAM_PAGE_COUNT, RAM.GX_RAM_PAGE_COUNT);
            }
            return 0;
        }

        private int InitializeDraw()
        {
            // Like GS, retain the driver's compiled pipeline data across sessions.
            // Cache files are optional; missing or incompatible data starts empty.
            var properties = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice);
            BinaryPrimitives.WriteUInt32LittleEndian(drawPipelineCacheHeader, 32);
            BinaryPrimitives.WriteUInt32LittleEndian(drawPipelineCacheHeader.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt32LittleEndian(drawPipelineCacheHeader.AsSpan(8), properties.vendorID);
            BinaryPrimitives.WriteUInt32LittleEndian(drawPipelineCacheHeader.AsSpan(12), properties.deviceID);
            new ReadOnlySpan<byte>(properties.pipelineCacheUUID, 16).CopyTo(drawPipelineCacheHeader.AsSpan(16));
            string cacheKey = $"{properties.vendorID:X8}-{properties.deviceID:X8}-{properties.driverVersion:X8}-" +
                Convert.ToHexString(drawPipelineCacheHeader.AsSpan(16));
            drawPipelineCachePath = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "GCEmulator", "Vulkan", "pipelines-" + cacheKey + ".bin");
            PipelineCacheFile.Clean(drawPipelineCachePath);
            // The file goes straight to the driver, which keeps its own copy.
            void* initial = null;
            VkResult cacheResult = VkResult.NotReady;
            drawPipelineCacheBytes = 0;
            try
            {
                using var file = File.OpenHandle(drawPipelineCachePath);
                long bytes = RandomAccess.GetLength(file);
                if (bytes >= 32 && bytes <= MaxPipelineCacheBytes)
                {
                    initial = NativeMemory.Alloc((nuint)bytes);
                    var data = new Span<byte>(initial, (int)bytes);
                    if (RandomAccess.Read(file, data, 0) == bytes && data[..32].SequenceEqual(drawPipelineCacheHeader))
                    {
                        var cacheInfo = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)bytes, pInitialData = initial };
                        cacheResult = api.vkCreatePipelineCache(in cacheInfo, out drawPipelineCache);
                        if (cacheResult == VkResult.Success) drawPipelineCacheBytes = bytes;
                    }
                }
            }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            finally { NativeMemory.Free(initial); }
            if (cacheResult != VkResult.Success)
                cacheResult = api.vkCreatePipelineCache(new VkPipelineCacheCreateInfo(), out drawPipelineCache);
            if (cacheResult != VkResult.Success)
            {
                ErrorContext = $"GX pipeline cache initialization: {cacheResult}.";
                return -2;
            }
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties streamMemory);
            for (int batch = 0; batch < DrawBatches; batch++)
            for (int i = 0; i < drawBuffers.Length; i++)
            {
                ulong size = i switch
                {
                    0 => VertexBufferBytes, 1 => IndexBufferBytes,
                    2 => DrawSlots * DrawStateBytes, 3 => RAM.SIZE_EFB_PLANE * 2,
                    5 => PageMapBytes, 6 => IndirectCapacity * 20UL,
                    _ => ArrayBufferBytes
                };
                VkBufferUsageFlags usage = i switch
                {
                    0 => VkBufferUsageFlags.StorageBuffer,
                    1 => VkBufferUsageFlags.IndexBuffer,
                    2 => VkBufferUsageFlags.StorageBuffer,
                    3 => VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst,
                    4 => VkBufferUsageFlags.StorageBuffer,
                    6 => VkBufferUsageFlags.IndirectBuffer,
                    _ => VkBufferUsageFlags.StorageBuffer
                };
                var buffer = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
                VkResult result = api.vkCreateBuffer(in buffer, out batchBuffers[batch, i]);
                if (result != VkResult.Success) { ErrorContext = $"GX stream buffer {i}: {result}."; return -2; }
                api.vkGetBufferMemoryRequirements(batchBuffers[batch, i], out VkMemoryRequirements requirements);
                int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
                if (type < 0) return type;
                // Vertices, array snapshots, registers and commands are written
                // by the CPU and read by the GPU. Prefer coherent mapped VRAM
                // when exposed, so shader fetches do not traverse system memory.
                // CPU readback retains its existing host-memory placement.
                int fallbackType = type;
                if (i == 4)
                {
                    // Indexed-array page snapshots are written by the CPU every
                    // batch (whole 4 KiB pages): cached host memory takes those
                    // copies at memory speed instead of across the PCIe BAR.
                    const VkMemoryPropertyFlags cached = VkMemoryPropertyFlags.HostVisible |
                        VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached;
                    for (int candidate = 0; candidate < streamMemory.memoryTypeCount; candidate++)
                    {
                        if ((requirements.memoryTypeBits & (1u << candidate)) == 0 ||
                            (streamMemory.memoryTypes[candidate].propertyFlags & cached) != cached) continue;
                        type = candidate;
                        break;
                    }
                }
                else if (i is 0 or 1 or 2 or 5 or 6)
                {
                    const VkMemoryPropertyFlags preferred = VkMemoryPropertyFlags.DeviceLocal |
                        VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
                    for (int candidate = 0; candidate < streamMemory.memoryTypeCount; candidate++)
                    {
                        if ((requirements.memoryTypeBits & (1u << candidate)) == 0 ||
                            (streamMemory.memoryTypes[candidate].propertyFlags & preferred) != preferred) continue;
                        type = candidate;
                        break;
                    }
                }
                var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
                result = api.vkAllocateMemory(&allocation, out batchMemory[batch, i]);
                if (result != VkResult.Success && type != fallbackType)
                {
                    // A limited mapped VRAM heap may not fit every stream.
                    // Retry with the original compatible host-visible type.
                    allocation.memoryTypeIndex = (uint)fallbackType;
                    result = api.vkAllocateMemory(&allocation, out batchMemory[batch, i]);
                }
                if (result != VkResult.Success) { ErrorContext = $"GX stream allocation {i}: {result}."; return -2; }
                result = api.vkBindBufferMemory(batchBuffers[batch, i], batchMemory[batch, i], 0);
                if (result != VkResult.Success) { ErrorContext = $"GX stream binding {i}: {result}."; return -2; }
                void* mapped;
                result = api.vkMapMemory(batchMemory[batch, i], 0, requirements.size, 0, &mapped);
                if (result != VkResult.Success) { ErrorContext = $"GX stream mapping {i}: {result}."; return -2; }
                batchMapped[batch, i] = (nint)mapped;
            }
            int efb = CreateEfbImages();
            if (efb < 0) return efb;
            var bindings = stackalloc VkDescriptorSetLayoutBinding[5];
            // All of the batch's register snapshots: each draw selects its state
            // slot through firstInstance (see DrawShader), so a set changes
            // only with its textures and draws of different states still merge.
            bindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment
            };
            bindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1, descriptorType = VkDescriptorType.CombinedImageSampler, descriptorCount = 8,
                stageFlags = VkShaderStageFlags.Fragment
            };
            bindings[2] = new VkDescriptorSetLayoutBinding
            {
                binding = 2, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Vertex
            };
            bindings[3] = new VkDescriptorSetLayoutBinding
            {
                binding = 3, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Vertex
            };
            bindings[4] = new VkDescriptorSetLayoutBinding
            {
                binding = 4, descriptorType = VkDescriptorType.StorageBuffer, descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Vertex
            };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 5, pBindings = bindings };
            VkResult created = api.vkCreateDescriptorSetLayout(in layout, out drawSetLayout);
            if (created != VkResult.Success) { ErrorContext = $"GX descriptor layout: {created}."; return -2; }
            VkDescriptorSetLayout setLayout = drawSetLayout;
            // Expanded lines/points use firstInstance for their records; their
            // state slot is this push constant.
            var drawPush = new VkPushConstantRange { offset = 0, size = 4, stageFlags = VkShaderStageFlags.Vertex };
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &drawPush
            };
            created = api.vkCreatePipelineLayout(in pipelineLayout, out drawPipelineLayout);
            if (created != VkResult.Success) { ErrorContext = $"GX pipeline layout: {created}."; return -2; }
            var poolSizes = stackalloc VkDescriptorPoolSize[2];
            poolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = DrawSlots * DrawBatches * 4 };
            poolSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = DrawSlots * DrawBatches * 8 };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = DrawSlots * DrawBatches, poolSizeCount = 2, pPoolSizes = poolSizes };
            created = api.vkCreateDescriptorPool(in pool, out drawPool);
            if (created != VkResult.Success) { ErrorContext = $"GX descriptor pool: {created}."; return -2; }
            VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[4];
            for (int i = 0; i < drawSets.Length; i++)
            {
                var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = drawPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
                created = api.vkAllocateDescriptorSets(in allocation, out drawSets[i]);
                if (created != VkResult.Success) { ErrorContext = $"GX descriptor set {i}: {created}."; return -2; }
                var buffer = new VkDescriptorBufferInfo { buffer = batchBuffers[i / DrawSlots, 2], offset = 0, range = (ulong)DrawSlots * DrawStateBytes };
                var write = new VkWriteDescriptorSet
                {
                    dstSet = drawSets[i], dstBinding = 0, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &buffer
                };
                var vertex = new VkDescriptorBufferInfo
                {
                    buffer = batchBuffers[i / DrawSlots, 0], offset = 0, range = VertexBufferBytes
                };
                var vertexWrite = new VkWriteDescriptorSet
                {
                    dstSet = drawSets[i], dstBinding = 2, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &vertex
                };
                var arrays = new VkDescriptorBufferInfo
                {
                    buffer = batchBuffers[i / DrawSlots, 4], offset = 0, range = ArrayBufferBytes
                };
                var arrayWrite = new VkWriteDescriptorSet
                {
                    dstSet = drawSets[i], dstBinding = 3, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &arrays
                };
                var pageMap = new VkDescriptorBufferInfo
                {
                    buffer = batchBuffers[i / DrawSlots, 5], offset = 0, range = PageMapBytes
                };
                var pageMapWrite = new VkWriteDescriptorSet
                {
                    dstSet = drawSets[i], dstBinding = 4, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &pageMap
                };
                writes[0] = write;
                writes[1] = vertexWrite;
                writes[2] = arrayWrite;
                writes[3] = pageMapWrite;
                api.vkUpdateDescriptorSets(4, writes, 0, null);
            }
            // The fragment shaders, then the vertex shader and (when supported) the dual-source one.
            var shaders = new byte[DrawShaders + (dualSourceBlend ? 2 : 1)][];
            int failed = 0;
            ShaderBuild.Run(shaders.Length, Environment.ProcessorCount, 1, i =>
            {
                if (i == DepthOnlyShader || (i < DrawShaders && i != 0 && !dynamicBlend)) return;
                if (CompileDrawShader(i, out shaders[i]) < 0) Interlocked.Exchange(ref failed, 1);
            });
            if (failed != 0) return -2;
            for (int variant = 0; variant < shaders.Length; variant++)
            {
                byte[] bytes = shaders[variant];
                if (bytes == null) continue;
                fixed (byte* code = bytes)
                {
                    var module = new VkShaderModuleCreateInfo { codeSize = (nuint)bytes.Length, pCode = (uint*)code };
                    created = api.vkCreateShaderModule(in module, out VkShaderModule shader);
                    if (created != VkResult.Success) { ErrorContext = $"GX shader {variant}: {created}."; return -2; }
                    if (variant == DrawShaders) drawVertexShader = shader;
                    else if (variant < DrawShaders) drawFragmentShaders[variant] = shader;
                    else drawDualSourceShader = shader;
                }
            }
            for (int batch = 0; batch < DrawBatches; batch++)
            {
                created = api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, queueFamily, out drawCommandPools[batch]);
                if (created != VkResult.Success) { ErrorContext = $"GX command pool {batch}: {created}."; return -2; }
                created = api.vkAllocateCommandBuffer(drawCommandPools[batch], out drawCommands[batch]);
                if (created != VkResult.Success) { ErrorContext = $"GX command buffer {batch}: {created}."; return -2; }
                created = api.vkCreateFence(out drawFences[batch]);
                if (created != VkResult.Success) { ErrorContext = $"GX fence {batch}: {created}."; return -2; }
                for (int part = 0; part <= KicksPerBatch; part++)
                {
                    created = api.vkAllocateCommandBuffer(drawCommandPools[batch], out decodeCommands[batch, part]);
                    if (created != VkResult.Success) { ErrorContext = $"GX decode command buffer {batch}: {created}."; return -2; }
                }
                for (int part = 0; part < KicksPerBatch; part++)
                {
                    created = api.vkAllocateCommandBuffer(drawCommandPools[batch], out kickCommands[batch, part]);
                    if (created != VkResult.Success) { ErrorContext = $"GX partial command buffer {batch}: {created}."; return -2; }
                }
                kickCount[batch] = 0;
            }
            var timelineType = new VkSemaphoreTypeCreateInfo { semaphoreType = VkSemaphoreType.Timeline, initialValue = 0 };
            var timelineInfo = new VkSemaphoreCreateInfo { pNext = &timelineType };
            created = api.vkCreateSemaphore(in timelineInfo, out copyTimeline);
            if (created != VkResult.Success) { ErrorContext = $"GX copy timeline: {created}."; return -2; }
            copyTimelineValue = copyTimelineCompleted = 0;
            // Newly allocated device memory contains no valid guest RAM snapshot.
            Array.Clear(vertexPageValid);
            Array.Clear(vertexArrayUsed);
            Array.Clear(vertexMapUsed);
            Array.Clear(vertexRangeChecked);
            Array.Clear(vertexLayoutRangeValid);
            InitializeIndexPatterns();
            SelectDrawBatch(0);
            // Every draw pipeline exists before the game runs.
            int pipelines = BuildDrawPipelines();
            if (pipelines < 0) return pipelines;
            return InitializeTextureDecoder();
        }

        // Every pipeline is built: the driver's cache goes to its file, then away with the shader
        // modules. The pipelines hold their own code.
        private const long MaxPipelineCacheBytes = 128 * 1024 * 1024;
        private long drawPipelineCacheBytes;
        private void FinishPipelineCache()
        {
            nuint size = 0;
            if (api.vkGetPipelineCacheData(drawPipelineCache, &size, null) == VkResult.Success && (long)size != drawPipelineCacheBytes)
            {
                // A cache only grows. One that was loaded and still missed pipelines holds those of
                // older shaders, which cannot be taken out: the next start makes a new file.
                if (drawPipelineCacheBytes != 0) PipelineCacheFile.Delete(drawPipelineCachePath);
                else if (size >= 32 && size <= (nuint)MaxPipelineCacheBytes)
                {
                    void* data = NativeMemory.Alloc(size);
                    if (api.vkGetPipelineCacheData(drawPipelineCache, &size, data) == VkResult.Success)
                        PipelineCacheFile.Save(drawPipelineCachePath, new ReadOnlySpan<byte>(data, (int)size));
                    NativeMemory.Free(data);
                }
            }
            api.vkDestroyPipelineCache(drawPipelineCache);
            drawPipelineCache = VkPipelineCache.Null;
            ReleaseDrawShaders();
        }

        private void ReleaseDrawShaders()
        {
            if (drawVertexShader != VkShaderModule.Null) api.vkDestroyShaderModule(drawVertexShader);
            foreach (VkShaderModule shader in drawFragmentShaders)
                if (shader != VkShaderModule.Null) api.vkDestroyShaderModule(shader);
            Array.Clear(drawFragmentShaders);
            if (drawDualSourceShader != VkShaderModule.Null) api.vkDestroyShaderModule(drawDualSourceShader);
            drawVertexShader = drawDualSourceShader = VkShaderModule.Null;
        }

        private void ReleaseDraw()
        {
            ReleaseTextures();
            HeapDestroy();
            ReleaseTextureDecoder();
            foreach (VkPipeline pipeline in drawPipelines.Values) api.vkDestroyPipeline(pipeline);
            drawPipelines.Clear();
            lastPipeline = VkPipeline.Null;
            if (drawPipelineCache != VkPipelineCache.Null) api.vkDestroyPipelineCache(drawPipelineCache);
            drawPipelineCache = VkPipelineCache.Null;
            for (int batch = 0; batch < DrawBatches; batch++)
            {
                if (drawFences[batch] != VkFence.Null) api.vkDestroyFence(drawFences[batch]);
                for (int part = 0; part < KicksPerBatch; part++) kickCommands[batch, part] = VkCommandBuffer.Null;
                if (drawCommandPools[batch] != VkCommandPool.Null) api.vkDestroyCommandPool(drawCommandPools[batch]);
            }
            if (copyTimeline != VkSemaphore.Null) api.vkDestroySemaphore(copyTimeline);
            copyTimeline = VkSemaphore.Null;
            ReleaseDrawShaders();
            if (drawPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(drawPool);
            if (drawPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(drawPipelineLayout);
            if (drawSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(drawSetLayout);
            for (int batch = 0; batch < DrawBatches; batch++)
            for (int i = 0; i < drawBuffers.Length; i++)
            {
                if (batchMapped[batch, i] != 0) api.vkUnmapMemory(batchMemory[batch, i]);
                if (batchBuffers[batch, i] != VkBuffer.Null) api.vkDestroyBuffer(batchBuffers[batch, i]);
                if (batchMemory[batch, i] != VkDeviceMemory.Null) api.vkFreeMemory(batchMemory[batch, i]);
            }
            ReleaseEfbImages();
        }
    }
}
