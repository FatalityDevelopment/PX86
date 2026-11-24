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
        private const int VertexBufferBytes = 16 * 1024 * 1024;
        // Static expansion patterns (first 3 MiB), then a per-batch dynamic
        // region where runs of same-state strips/fans/line strips are written as
        // lists (the same per-primitive pattern, offset by each draw's first
        // vertex) so one indirect command draws the whole run.
        private const int StaticIndexBytes = 3 * 1024 * 1024;
        private const int DynamicIndexStart = StaticIndexBytes / 4;
        private const int DynamicIndexCapacity = 2 * 1024 * 1024;   // indices
        private const int IndexBufferBytes = StaticIndexBytes + DynamicIndexCapacity * 4;
        private int dynamicIndexUsed;
        private uint dynamicCommandStart;
        private uint lastCommand0, lastCommand2, lastCommand3;
        // Each batch owns an immutable, address-identical guest RAM view.
        private const int ArrayBufferBytes = (int)RAM.SIZE_MAIN_RAM;
        // Vulkan stream buffers: vertices, indices, immutable per-draw registers,
        // and EFB upload/readback. Mapped pointers belong to VkDeviceMemory.
        // Each submitted batch owns its buffers for the entire time the GPU may read them.
        private readonly VkBuffer[,] batchBuffers = new VkBuffer[DrawBatches, 7];
        private readonly VkDeviceMemory[,] batchMemory = new VkDeviceMemory[DrawBatches, 7];
        private readonly nint[,] batchMapped = new nint[DrawBatches, 7];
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
        private VkShaderModule drawVertexShader, drawFragmentShader;
        private readonly Dictionary<ulong, VkPipeline> drawPipelines = new();
        private VkPipelineCache drawPipelineCache;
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
        private uint drawLastCull, drawLastDepth;
        private int drawLastScissorLeft, drawLastScissorTop, drawLastScissorRight, drawLastScissorBottom;
        // Draw slots hold unique immutable GPU state, not individual primitives.
        // A run of identical BP/XF/CP state and texture memory shares one descriptor.
        private int drawSlot, drawCurrentStateSlot, vertexBytesUsed;
        private bool drawStateValid;
        private ulong drawStatePE, drawStateXF, drawStateCP, drawStateTex, drawStateTMEM, drawStateRAM;
        private int drawStateFormat;
        private VkDescriptorSet drawLastDescriptor;
        private uint gpuEfbFormat;
        private bool logicOperations;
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

        private void EndDrawRendering()
        {
            if (!drawRenderingOpen) return;
            EmitPendingDraws();
            api.vkCmdEndRendering(drawCommand);
            drawRenderingOpen = false;
        }

        // Partial submissions: a batch's recorded draws are submitted every
        // KickInterval draws (at most KicksPerBatch times) so the GPU executes
        // them while the CPU keeps recording; a copy or flush then waits only
        // for the remainder. Each part is a separate command buffer from the
        // batch's pool; a semaphore chain orders the parts, so the batch's
        // one fence (on its final part) covers all of them. The parts use the
        // batch's buffers at distinct offsets, exactly as one command buffer
        // would; the GPU commands are unchanged.
        private const int KickInterval = 1024, KicksPerBatch = 16;
        private readonly VkCommandBuffer[,] kickCommands = new VkCommandBuffer[DrawBatches, KicksPerBatch];
        private readonly VkSemaphore[,] kickSemaphores = new VkSemaphore[DrawBatches, KicksPerBatch];
        private readonly int[] kickCount = new int[DrawBatches];
        private int drawsSinceKick;

        // Submits drawCommand after this batch's earlier parts; a partial part
        // signals the next semaphore, the final part signals the fence.
        private VkResult SubmitBatchCommands(VkFence fence, bool partial)
        {
            int batch = drawBatch, parts = kickCount[batch];
            var command = new VkCommandBufferSubmitInfo { commandBuffer = drawCommand };
            var wait = new VkSemaphoreSubmitInfo
            {
                semaphore = parts != 0 ? kickSemaphores[batch, parts - 1] : VkSemaphore.Null,
                stageMask = VkPipelineStageFlags2.AllCommands
            };
            var signal = new VkSemaphoreSubmitInfo
            {
                semaphore = partial ? kickSemaphores[batch, parts] : VkSemaphore.Null,
                stageMask = VkPipelineStageFlags2.AllCommands
            };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1, pCommandBufferInfos = &command,
                waitSemaphoreInfoCount = parts != 0 ? 1u : 0u, pWaitSemaphoreInfos = &wait,
                signalSemaphoreInfoCount = partial ? 1u : 0u, pSignalSemaphoreInfos = &signal
            };
            return api.vkQueueSubmit2(queue, submit, fence);
        }

        private int KickDraws()
        {
            int batch = drawBatch, parts = kickCount[batch];
            EndDrawRendering();
            VkResult result = api.vkEndCommandBuffer(drawCommand);
            if (result != VkResult.Success) { ErrorContext = $"GX partial command end: {result}."; return -2; }
            result = SubmitBatchCommands(VkFence.Null, true);
            if (result != VkResult.Success) { ErrorContext = $"GX partial submission: {result}."; return -2; }
            kickCount[batch] = parts + 1;
            drawCommand = kickCommands[batch, parts];
            drawCommandsOpen = false;
            drawGraphicsStateValid = drawIndexBufferBound = false;
            drawLastDescriptor = VkDescriptorSet.Null;
            drawsSinceKick = 0;
            return 0;
        }

        private int WaitDrawBatch(int batch)
        {
            if (!drawPending[batch]) return 0;
            VkFence fence = drawFences[batch];
            long waitStart = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            VkResult result = api.vkWaitForFences(1, &fence, true, ulong.MaxValue);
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
            drawsSinceKick = 0;
            drawCommandsOpen = false;
            drawRenderingOpen = false;
            drawGraphicsStateValid = drawIndexBufferBound = drawStateValid = false;
            // The first texture binding in this batch must visit each image
            // again and record its in-flight batch reference. The cached
            // descriptor-image array alone does not carry ownership tracking.
            boundAdvance = ulong.MaxValue;
            drawLastDescriptor = VkDescriptorSet.Null;
            drawSlot = drawCurrentStateSlot = vertexBytesUsed = 0;
            dynamicIndexUsed = 0;
            indirectUsed = indirectFirst = indirectCount = 0;
            indirectMergePrimitive = 0;
            // Staging bytes cannot be overwritten until their submission completes.
            // The next slot has its own upload storage and is fence-safe here.
            vertexStagingUsed[next] = 0;
            return 0;
        }

        private int InitializeDraw()
        {
            // Cache compiled pipeline parts across GX state combinations. This
            // cache is device-owned and never touched from Gekko or the FIFO.
            var cacheInfo = new VkPipelineCacheCreateInfo();
            VkResult cacheResult = api.vkCreatePipelineCache(in cacheInfo, out drawPipelineCache);
            if (cacheResult != VkResult.Success)
            {
                ErrorContext = $"GX pipeline cache initialization: {cacheResult}.";
                return -2;
            }
            for (int batch = 0; batch < DrawBatches; batch++)
            for (int i = 0; i < drawBuffers.Length; i++)
            {
                ulong size = i switch
                {
                    0 => VertexBufferBytes, 1 => IndexBufferBytes,
                    2 => DrawSlots * DrawStateBytes, 3 => RAM.SIZE_EFB_PLANE * 2,
                    6 => IndirectCapacity * 20UL,
                    _ => ArrayBufferBytes
                };
                VkBufferUsageFlags usage = i switch
                {
                    0 => VkBufferUsageFlags.StorageBuffer,
                    1 => VkBufferUsageFlags.IndexBuffer,
                    2 => VkBufferUsageFlags.StorageBuffer,
                    3 => VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst,
                    4 => VkBufferUsageFlags.TransferSrc,
                    6 => VkBufferUsageFlags.IndirectBuffer,
                    _ => VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst
                };
                var buffer = new VkBufferCreateInfo { size = size, usage = usage, sharingMode = VkSharingMode.Exclusive };
                VkResult result = api.vkCreateBuffer(in buffer, out batchBuffers[batch, i]);
                if (result != VkResult.Success) { ErrorContext = $"GX stream buffer {i}: {result}."; return -2; }
                api.vkGetBufferMemoryRequirements(batchBuffers[batch, i], out VkMemoryRequirements requirements);
                int type = FindMemoryType(requirements.memoryTypeBits, i == 5
                    ? VkMemoryPropertyFlags.DeviceLocal
                    : VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
                if (type < 0) return type;
                var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
                result = api.vkAllocateMemory(&allocation, out batchMemory[batch, i]);
                if (result != VkResult.Success) { ErrorContext = $"GX stream allocation {i}: {result}."; return -2; }
                result = api.vkBindBufferMemory(batchBuffers[batch, i], batchMemory[batch, i], 0);
                if (result != VkResult.Success) { ErrorContext = $"GX stream binding {i}: {result}."; return -2; }
                if (i != 5)
                {
                    void* mapped;
                    result = api.vkMapMemory(batchMemory[batch, i], 0, requirements.size, 0, &mapped);
                    if (result != VkResult.Success) { ErrorContext = $"GX stream mapping {i}: {result}."; return -2; }
                    batchMapped[batch, i] = (nint)mapped;
                }
            }
            for (int i = 0; i < efbImages.Length; i++)
            {
                VkFormat format = i == 0 ? VkFormat.R8G8B8A8Unorm : VkFormat.D32Sfloat;
                var image = new VkImageCreateInfo
                {
                    imageType = VkImageType.Image2D, format = format,
                    extent = new VkExtent3D(RAM.EFB_WIDTH, RAM.EFB_HEIGHT, 1), mipLevels = 1, arrayLayers = 1,
                    samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                    usage = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst |
                        (i == 0 ? VkImageUsageFlags.Storage : VkImageUsageFlags.Sampled) |
                        (i == 0 ? VkImageUsageFlags.ColorAttachment : VkImageUsageFlags.DepthStencilAttachment),
                    sharingMode = VkSharingMode.Exclusive, initialLayout = VkImageLayout.Undefined
                };
                VkResult result = api.vkCreateImage(in image, out efbImages[i]);
                if (result != VkResult.Success) { ErrorContext = $"GX EFB image {i}: {result}."; return -2; }
                api.vkGetImageMemoryRequirements(efbImages[i], out VkMemoryRequirements requirements);
                int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
                if (type < 0) return type;
                var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
                result = api.vkAllocateMemory(&allocation, out efbMemory[i]);
                if (result != VkResult.Success) { ErrorContext = $"GX EFB allocation {i}: {result}."; return -2; }
                result = api.vkBindImageMemory(efbImages[i], efbMemory[i], 0);
                if (result != VkResult.Success) { ErrorContext = $"GX EFB binding {i}: {result}."; return -2; }
                var view = new VkImageViewCreateInfo
                {
                    image = efbImages[i], viewType = VkImageViewType.Image2D, format = format,
                    subresourceRange = new VkImageSubresourceRange(i == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth, 0, 1, 0, 1)
                };
                result = api.vkCreateImageView(in view, out efbViews[i]);
                if (result != VkResult.Success) { ErrorContext = $"GX EFB view {i}: {result}."; return -2; }
            }
            var bindings = stackalloc VkDescriptorSetLayoutBinding[4];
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
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 4, pBindings = bindings };
            VkResult created = api.vkCreateDescriptorSetLayout(in layout, out drawSetLayout);
            if (created != VkResult.Success) { ErrorContext = $"GX descriptor layout: {created}."; return -2; }
            VkDescriptorSetLayout setLayout = drawSetLayout;
            var pipelineLayout = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &setLayout };
            created = api.vkCreatePipelineLayout(in pipelineLayout, out drawPipelineLayout);
            if (created != VkResult.Success) { ErrorContext = $"GX pipeline layout: {created}."; return -2; }
            var poolSizes = stackalloc VkDescriptorPoolSize[2];
            poolSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = DrawSlots * DrawBatches * 3 };
            poolSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = DrawSlots * DrawBatches * 8 };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = DrawSlots * DrawBatches, poolSizeCount = 2, pPoolSizes = poolSizes };
            created = api.vkCreateDescriptorPool(in pool, out drawPool);
            if (created != VkResult.Success) { ErrorContext = $"GX descriptor pool: {created}."; return -2; }
            for (int i = 0; i < drawSets.Length; i++)
            {
                var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = drawPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
                created = api.vkAllocateDescriptorSets(in allocation, out drawSets[i]);
                if (created != VkResult.Success) { ErrorContext = $"GX descriptor set {i}: {created}."; return -2; }
                var buffer = new VkDescriptorBufferInfo { buffer = batchBuffers[i / DrawSlots, 2], offset = (ulong)((i % DrawSlots) * DrawStateBytes), range = DrawStateBytes };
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
                    buffer = batchBuffers[i / DrawSlots, 5], offset = 0, range = ArrayBufferBytes
                };
                var arrayWrite = new VkWriteDescriptorSet
                {
                    dstSet = drawSets[i], dstBinding = 3, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &arrays
                };
                VkWriteDescriptorSet* writes = stackalloc VkWriteDescriptorSet[3];
                writes[0] = write;
                writes[1] = vertexWrite;
                writes[2] = arrayWrite;
                api.vkUpdateDescriptorSets(3, writes, 0, null);
            }
            for (int stage = 0; stage < 2; stage++)
            {
                string resource = stage == 0 ? "Draw.vert.spv" : "Draw.frag.spv";
                int compiled = CompileDrawShader(stage, out byte[] bytes);
                if (compiled < 0) return compiled;
                fixed (byte* code = bytes)
                {
                    var module = new VkShaderModuleCreateInfo { codeSize = (nuint)bytes.Length, pCode = (uint*)code };
                    created = api.vkCreateShaderModule(in module, out VkShaderModule shader);
                    if (created != VkResult.Success) { ErrorContext = $"GX shader {resource}: {created}."; return -2; }
                    if (stage == 0) drawVertexShader = shader; else drawFragmentShader = shader;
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
                for (int part = 0; part < KicksPerBatch; part++)
                {
                    created = api.vkAllocateCommandBuffer(drawCommandPools[batch], out kickCommands[batch, part]);
                    if (created != VkResult.Success) { ErrorContext = $"GX partial command buffer {batch}: {created}."; return -2; }
                    created = api.vkCreateSemaphore(out kickSemaphores[batch, part]);
                    if (created != VkResult.Success) { ErrorContext = $"GX partial semaphore {batch}: {created}."; return -2; }
                }
                kickCount[batch] = 0;
            }
            // Newly allocated device memory contains no valid guest RAM snapshot.
            Array.Clear(vertexPageValid);
            Array.Clear(vertexStagingUsed);
            Array.Clear(vertexRangeChecked);
            InitializeIndexPatterns();
            SelectDrawBatch(0);
            return InitializeTextureDecoder();
        }

        private void ReleaseDraw()
        {
            ReleaseTextures();
            ReleaseTextureDecoder();
            foreach (VkPipeline pipeline in drawPipelines.Values) api.vkDestroyPipeline(pipeline);
            drawPipelines.Clear();
            lastPipeline = VkPipeline.Null;
            if (drawPipelineCache != VkPipelineCache.Null) api.vkDestroyPipelineCache(drawPipelineCache);
            drawPipelineCache = VkPipelineCache.Null;
            for (int batch = 0; batch < DrawBatches; batch++)
            {
                if (drawFences[batch] != VkFence.Null) api.vkDestroyFence(drawFences[batch]);
                for (int part = 0; part < KicksPerBatch; part++)
                {
                    if (kickSemaphores[batch, part] != VkSemaphore.Null) api.vkDestroySemaphore(kickSemaphores[batch, part]);
                    kickSemaphores[batch, part] = VkSemaphore.Null;
                    kickCommands[batch, part] = VkCommandBuffer.Null;
                }
                if (drawCommandPools[batch] != VkCommandPool.Null) api.vkDestroyCommandPool(drawCommandPools[batch]);
            }
            if (drawVertexShader != VkShaderModule.Null) api.vkDestroyShaderModule(drawVertexShader);
            if (drawFragmentShader != VkShaderModule.Null) api.vkDestroyShaderModule(drawFragmentShader);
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
            for (int i = 0; i < efbImages.Length; i++)
            {
                if (efbViews[i] != VkImageView.Null) api.vkDestroyImageView(efbViews[i]);
                if (efbImages[i] != VkImage.Null) api.vkDestroyImage(efbImages[i]);
                if (efbMemory[i] != VkDeviceMemory.Null) api.vkFreeMemory(efbMemory[i]);
            }
        }
    }
}
