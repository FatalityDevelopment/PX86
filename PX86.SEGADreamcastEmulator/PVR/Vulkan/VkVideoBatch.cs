using Vortice.Vulkan;
using PX86.SEGADreamcastEmulator.HWController;

namespace PX86.SEGADreamcastEmulator.PVR
{
    // One unit of work for the renderer thread: a STARTRENDER or a V-blank, with the texture
    // memory changed before it. The emulation thread writes geometry and changed memory straight
    // into these GPU-visible buffers and the GPU reads them there; there is no other copy.
    internal sealed unsafe class VideoBatch
    {
        public const int KindFrame = 0, KindRaster = 1;
        // Change list: 4 header words for every block texture memory has, then the blocks.
        public const int ChangeDataStart = VideoChanges.Blocks * 4;
        public const ulong ChangeBytes = (ChangeDataStart + (ulong)VideoChanges.Blocks * VideoChanges.BlockWords) * 4;

        private readonly DreamcastVulkan renderer;
        public int Kind;
        // Changed memory.
        public HostBuffer Changes;
        public int ChangedBlocks;
        public uint* ChangeHeaders => (uint*)Changes.Mapped;
        public uint* ChangeData => (uint*)Changes.Mapped + ChangeDataStart;
        // Raster.
        public HostBuffer Geometry;
        public RasterFrame Frame;
        public int[] Draws = new int[RasterFrame.DrawInts * 4096];
        public readonly uint[] Decodes = new uint[TextureCache.DecodeWords * 4096];
        public int DecodeCount;
        // V-blank.
        public int Width, Height;
        public uint ReadAddress, ReadAddress2;
        public VkDescriptorSet RasterSet, ChangeSet;

        public VideoBatch(DreamcastVulkan renderer) => this.renderer = renderer;

        // Room for a render's geometry. The buffer only grows past the largest frame so far; a
        // batch being written is in no GPU work, so nothing waits. Null: out of memory.
        public uint* Reserve(long words) => renderer.ReserveGeometry(this, (ulong)words * 4) < 0 ? null : (uint*)Geometry.Mapped;
    }

    // A buffer the CPU writes and shaders read.
    internal unsafe struct HostBuffer
    {
        public VkBuffer Buffer;
        public VkDeviceMemory Memory;
        public void* Mapped;
        public ulong Bytes;
    }

    public sealed unsafe partial class DreamcastVulkan
    {
        // Every batch there is: one being written, up to three queued, two on the GPU. The
        // emulation thread waits for one when the renderer falls behind, so a slow GPU slows the
        // machine instead of growing a queue.
        private const int BatchCount = 6;
        private readonly VideoBatch[] batches = new VideoBatch[BatchCount];
        private readonly VideoBatch[] freeBatches = new VideoBatch[BatchCount];
        private int freeBatchCount;
        private readonly Queue<VideoBatch> videoBatches = new(BatchCount);
        private int queuedDeviceFrames;
        // The batch each command slot's work reads, until that work is done.
        private readonly VideoBatch?[] slotBatches = new VideoBatch?[FrameCount];
        private VkDescriptorPool batchPool;

        internal VideoBatch? Acquire()
        {
            lock (frameSync)
                while (true)
                {
                    if (Result < 0 || !renderRunning || stopped) return null;
                    if (freeBatchCount != 0)
                    {
                        VideoBatch batch = freeBatches[--freeBatchCount];
                        batch.Kind = VideoBatch.KindRaster;
                        batch.ChangedBlocks = 0;
                        return batch;
                    }
                    Monitor.Wait(frameSync, 50);
                }
        }

        internal int Queue(VideoBatch batch)
        {
            lock (frameSync)
            {
                if (Result < 0 || !renderRunning || stopped)
                {
                    freeBatches[freeBatchCount++] = batch;
                    return Result;
                }
                videoBatches.Enqueue(batch);
                if (batch.Kind == VideoBatch.KindFrame) queuedDeviceFrames++;
            }
            frameSignal.Set();
            return 0;
        }

        private void ReleaseBatch(VideoBatch batch)
        {
            lock (frameSync)
            {
                freeBatches[freeBatchCount++] = batch;
                Monitor.PulseAll(frameSync);
            }
        }

        private void DropQueuedBatches()
        {
            while (videoBatches.TryDequeue(out VideoBatch? batch)) freeBatches[freeBatchCount++] = batch;
            queuedDeviceFrames = 0;
            Monitor.PulseAll(frameSync);
        }

        private int CreateHostBuffer(ulong bytes, out HostBuffer created)
        {
            created = default;
            var info = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.StorageBuffer, sharingMode = VkSharingMode.Exclusive };
            VkResult result = api.vkCreateBuffer(in info, out created.Buffer);
            if (result != VkResult.Success) return RasterFailure("host buffer", result);
            api.vkGetBufferMemoryRequirements(created.Buffer, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
            if (type < 0) return type;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            result = api.vkAllocateMemory(&allocation, out created.Memory);
            if (result == VkResult.Success) result = api.vkBindBufferMemory(created.Buffer, created.Memory, 0);
            void* mapped = null;
            if (result == VkResult.Success) result = api.vkMapMemory(created.Memory, 0, bytes, 0, &mapped);
            if (result != VkResult.Success) return RasterFailure("host memory", result);
            created.Mapped = mapped;
            created.Bytes = bytes;
            return 0;
        }

        private void ReleaseHostBuffer(ref HostBuffer buffer)
        {
            if (buffer.Mapped != null) api.vkUnmapMemory(buffer.Memory);
            if (buffer.Buffer != VkBuffer.Null) api.vkDestroyBuffer(buffer.Buffer);
            if (buffer.Memory != VkDeviceMemory.Null) api.vkFreeMemory(buffer.Memory);
            buffer = default;
        }

        internal int ReserveGeometry(VideoBatch batch, ulong bytes)
        {
            if (batch.Geometry.Bytes >= bytes) return 0;
            ulong size = Math.Max(System.Numerics.BitOperations.RoundUpToPowerOf2(bytes), 4UL << 20);
            ReleaseHostBuffer(ref batch.Geometry);
            int created = CreateHostBuffer(size, out batch.Geometry);
            if (created < 0) return created;
            WriteStorageBuffer(batch.RasterSet, 1, batch.Geometry.Buffer, size);
            return 0;
        }

        private void WriteStorageBuffer(VkDescriptorSet set, uint binding, VkBuffer buffer, ulong bytes)
        {
            var info = new VkDescriptorBufferInfo { buffer = buffer, offset = 0, range = bytes };
            var write = new VkWriteDescriptorSet
            {
                dstSet = set, dstBinding = binding, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer, pBufferInfo = &info
            };
            api.vkUpdateDescriptorSets(1, &write, 0, null);
        }

        // All batches, with room for frames of ordinary size, before emulation starts.
        private int InitializeBatches()
        {
            var poolSize = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = BatchCount * 5 };
            var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = BatchCount * 2, poolSizeCount = 1, pPoolSizes = &poolSize };
            VkResult result = api.vkCreateDescriptorPool(in poolInfo, out batchPool);
            if (result != VkResult.Success) return RasterFailure("batch descriptor pool", result);
            VkDescriptorSetLayout rasterLayout = rasterSetLayout, changeLayout = memorySetLayout;
            for (int i = 0; i < BatchCount; i++)
            {
                var batch = new VideoBatch(this);
                var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = batchPool, descriptorSetCount = 1, pSetLayouts = &rasterLayout };
                result = api.vkAllocateDescriptorSets(in allocation, out batch.RasterSet);
                allocation.pSetLayouts = &changeLayout;
                if (result == VkResult.Success) result = api.vkAllocateDescriptorSets(in allocation, out batch.ChangeSet);
                if (result != VkResult.Success) return RasterFailure("batch descriptor set", result);
                batches[i] = batch;
                int created = CreateHostBuffer(VideoBatch.ChangeBytes, out batch.Changes);
                if (created < 0) return created;
                created = ReserveGeometry(batch, 4UL << 20);
                if (created < 0) return created;
                WriteStorageBuffer(batch.RasterSet, 0, gpuStateBuffers[0], (ulong)GPUInputBytes);
                WriteStorageBuffer(batch.RasterSet, 2, textureHeap, (ulong)TextureCache.HeapWords * 4);
                WriteStorageBuffer(batch.ChangeSet, 0, gpuStateBuffers[0], (ulong)GPUInputBytes);
                WriteStorageBuffer(batch.ChangeSet, 1, batch.Changes.Buffer, VideoBatch.ChangeBytes);
                freeBatches[i] = batch;
            }
            freeBatchCount = BatchCount;
            return 0;
        }

        private void ReleaseBatches()
        {
            for (int i = 0; i < BatchCount; i++)
            {
                if (batches[i] == null) continue;
                ReleaseHostBuffer(ref batches[i].Changes);
                ReleaseHostBuffer(ref batches[i].Geometry);
            }
            if (batchPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(batchPool);
            batchPool = VkDescriptorPool.Null;
            freeBatchCount = 0;
        }

        // The next command buffer, once the GPU is done with what it last recorded; that work's
        // batch is free again.
        private int BeginCommands(out int slot, out VkCommandBuffer command)
        {
            slot = (int)(submittedCommands % FrameCount);
            command = commands[slot];
            if (submittedCommands >= FrameCount)
            {
                ulong completed = submittedCommands - FrameCount + 1;
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &completed };
                VkResult ready;
                // A frame may take the GPU long; only a lost device ends the wait.
                do ready = api.vkWaitSemaphores(&wait, 250_000_000);
                while (ready == VkResult.Timeout && renderRunning);
                if (ready != VkResult.Success) return RasterFailure("command slot wait", ready);
            }
            if (slotBatches[slot] is VideoBatch finished)
            {
                slotBatches[slot] = null;
                ReleaseBatch(finished);
            }
            VkResult result = api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None);
            if (result == VkResult.Success) result = api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit);
            return result == VkResult.Success ? 0 : RasterFailure("begin", result);
        }

        // Ends and submits a command buffer that presents nothing; the batch is the slot's until
        // the GPU is done.
        private int SubmitCommands(int slot, VkCommandBuffer command, VideoBatch batch)
        {
            VkResult result = api.vkEndCommandBuffer(command);
            if (result != VkResult.Success) return RasterFailure("end", result);
            ulong nextValue = submittedCommands + 1;
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var signal = new VkSemaphoreSubmitInfo { semaphore = timeline, value = nextValue, stageMask = VkPipelineStageFlags2.AllCommands };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo,
                signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal
            };
            result = api.vkQueueSubmit2(queue, submit, VkFence.Null);
            if (result != VkResult.Success) return RasterFailure("submit", result);
            submittedCommands = nextValue;
            slotBatches[slot] = batch;
            Interlocked.Increment(ref submissions);
            return 0;
        }
    }
}
