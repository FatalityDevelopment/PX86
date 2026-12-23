using Vortice.Vulkan;

namespace PX86.SEGASaturnEmulator.GPU
{
    public sealed unsafe partial class SaturnVulkan
    {
        // VDP1 draws and VDP2 presentations are ordered on the Saturn Vulkan queue.
        // Only CPU framebuffer reads require synchronous readback.
        public const int VDP1PacketWords = 32;
        private const int VDP1Scratch = HWController.VDP1.ScratchBase;
        private readonly Queue<VideoBatch> videoBatches = new();
        private int queuedDeviceFrames;
        private readonly AutoResetEvent readbackReady = new(false);
        private VkBuffer deviceReadback;
        private VkDeviceMemory deviceReadbackMemory;
        private uint* deviceMapped;
        private const int ReadbackBankBytes = HWController.VDP1.FramebufferPlaneBytes / 2;
        // Reuse the existing mapped Vulkan transfer buffer only while its
        // ordered native framebuffer contents are still current.
        private int readbackBank = -1;
        private ulong readbackEpoch;

        // Caller holds frameSync.
        private void InvalidateVDP1Readback()
        {
            readbackBank = -1;
            readbackEpoch++;
        }

        private sealed class VideoBatch
        {
            public int Kind; // 0 frame, 1 drawing, 2 masked bus writes, 3 read, 4 reset
            public uint[] Changes = Array.Empty<uint>(); // word address/value pairs
            public uint[] Packets = Array.Empty<uint>();
            public int Width, Height, Address, Done;
            public int ReadBytes, ReadOffset;
            public ulong ReadEpoch;
            public nint ReadDestination;
            public uint Value;
            public uint[] State = Array.Empty<uint>();
        }

        private static uint[] CaptureWords(uint[] words, int[] indices, int count, int baseWord)
        {
            if (count == 0) return Array.Empty<uint>();
            Array.Sort(indices, 0, count);
            uint[] changes = new uint[count * 2];
            for (int i = 0; i < count; i++)
            {
                int index = indices[i];
                changes[i * 2] = (uint)(baseWord + index);
                changes[i * 2 + 1] = words[index];
            }
            return changes;
        }

        private int EnqueueVideo(VideoBatch batch)
        {
            if (Result < 0) return Result;
            lock (frameSync)
            {
                if (!renderRunning || stopped && batch.Kind is not (5 or 6)) return -2;
                InvalidateVDP1Readback();
                videoBatches.Enqueue(batch);
                if (batch.Kind is 5 or 6) stateBatches++;
                if (batch.Kind == 0) queuedDeviceFrames++;
            }
            frameSignal.Set();
            return 0;
        }

        public int QueueVDP1Draw(VideoWrites writes, int memoryBase, uint[] packets, int count)
        {
            if (count <= 0 || count > packets.Length / VDP1PacketWords)
                return -2;
            return EnqueueVideo(new VideoBatch
            {
                Kind = 1,
                Changes = CaptureWords(writes.Words, writes.Indices, writes.Count, memoryBase / 4),
                Packets = packets.AsSpan(0, count * VDP1PacketWords).ToArray()
            });
        }

        public int QueueVDP1Writes(uint[] data, int count)
        {
            if (count < 1 || count > data.Length / 3 ||
                (long)VDP1Scratch + 8L + count * 12L > HWController.VDP1.GPUBytes) return -2;
            uint[] packets = new uint[count * 3 + 2];
            packets[0] = 2;
            packets[1] = (uint)count;
            Array.Copy(data, 0, packets, 2, count * 3);
            return EnqueueVideo(new VideoBatch { Kind = 2, Packets = packets });
        }

        public int ReadVDP1Word(int address, out uint value)
        {
            value = 0;
            if ((address & 3) != 0 || address < 0 || address >= VDP1Scratch) return -2;
            if (address >= HWController.VDP1.FramebufferBase && address < HWController.VDP1.DisplayBase)
            {
                uint raw = 0;
                int read = ReadVDP1Range(address, (byte*)&raw, 4);
                value = raw;
                return read;
            }
            VideoBatch batch = new() { Kind = 3, Address = address };
            int result = EnqueueVideo(batch);
            if (result < 0) return result;
            while (Volatile.Read(ref batch.Done) == 0)
            {
                if (Result < 0) return Result;
                if (!renderRunning) return -2;
                readbackReady.WaitOne(10);
            }
            value = batch.Value;
            return Result;
        }

        // A guest DMA read is a bus transaction against the native framebuffer,
        // not a presentation readback or a host-owned framebuffer cache.
        internal int ReadVDP1Range(int address, byte* destination, int bytes)
        {
            if (Result < 0) return Result;
            if (bytes <= 0 || address < HWController.VDP1.FramebufferBase ||
                bytes > HWController.VDP1.DisplayBase - address) return -2;
            int offset = (address - HWController.VDP1.FramebufferBase) % ReadbackBankBytes;
            int bank = address - offset;
            if (bytes > ReadbackBankBytes - offset) return -2;
            VideoBatch batch;
            lock (frameSync)
            {
                if (!renderRunning || stopped) return -2;
                if (readbackBank == bank)
                {
                    Buffer.MemoryCopy((byte*)deviceMapped + offset, destination, bytes, bytes);
                    return 0;
                }
                InvalidateVDP1Readback();
                batch = new VideoBatch
                {
                    Kind = 7, Address = bank, ReadOffset = offset,
                    ReadBytes = bytes, ReadDestination = (nint)destination,
                    ReadEpoch = readbackEpoch
                };
                videoBatches.Enqueue(batch);
            }
            frameSignal.Set();
            while (Volatile.Read(ref batch.Done) == 0)
            {
                if (Result < 0) return Result;
                if (!renderRunning) return -2;
                readbackReady.WaitOne(10);
            }
            return Result;
        }

        internal const int StateWords = VDP1Scratch / 4;

        internal int DumpState(uint[] state, out int width, out int height)
        {
            width = height = 0;
            if (state.Length != StateWords) return -2;
            VideoBatch batch = new() { Kind = 5, State = state };
            int result = EnqueueVideo(batch);
            if (result < 0) return result;
            while (Volatile.Read(ref batch.Done) == 0)
            {
                if (Result < 0) return Result;
                if (!renderRunning) return -2;
                readbackReady.WaitOne(10);
            }
            width = batch.Width;
            height = batch.Height;
            return Result;
        }

        internal int LoadState(uint[] state, int width, int height)
        {
            if (state.Length != StateWords || width < 1 || width > 704 || height < 1 || height > 512) return -2;
            VideoBatch batch = new() { Kind = 6, State = state, Width = width, Height = height };
            int result = EnqueueVideo(batch);
            if (result < 0) return result;
            while (Volatile.Read(ref batch.Done) == 0)
            {
                if (Result < 0) return Result;
                if (!renderRunning) return -2;
                readbackReady.WaitOne(10);
            }
            return Result;
        }

        private int CreateVDP1Readback(ulong bytes = HWController.VDP1.FramebufferPlaneBytes / 2)
        {
            var info = new VkBufferCreateInfo
            {
                size = bytes, usage = VkBufferUsageFlags.TransferDst, sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateBuffer(in info, out deviceReadback);
            if (result != VkResult.Success) return VDP1Failure("readback buffer", result);
            api.vkGetBufferMemoryRequirements(deviceReadback, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
            if (type < 0) return type;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            result = api.vkAllocateMemory(&allocation, out deviceReadbackMemory);
            if (result == VkResult.Success) result = api.vkBindBufferMemory(deviceReadback, deviceReadbackMemory, 0);
            void* mapped = null;
            if (result == VkResult.Success) result = api.vkMapMemory(deviceReadbackMemory, 0, bytes, 0, &mapped);
            if (result != VkResult.Success) return VDP1Failure("readback memory", result);
            deviceMapped = (uint*)mapped;
            return 0;
        }

        private int VDP1Failure(string operation, VkResult result)
        {
            ErrorContext = $"Vulkan device command {operation} failed: {result}.";
            return -2;
        }

        private void VDP1Barrier(VkCommandBuffer command, VkPipelineStageFlags2 fromStage, VkAccessFlags2 fromAccess,
            VkPipelineStageFlags2 toStage, VkAccessFlags2 toAccess)
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = fromStage, srcAccessMask = fromAccess,
                dstStageMask = toStage, dstAccessMask = toAccess
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
        }

        private void UploadVDP1Data(VkCommandBuffer command, int address, uint* data, int count)
        {
            while (count > 0)
            {
                int part = Math.Min(16384, count);
                api.vkCmdUpdateBuffer(command, gpuStateBuffers[0], (ulong)address, (ulong)part * 4, data);
                count -= part;
                address += part * 4;
                data += part;
            }
        }

        private void UploadVDP1Changes(VkCommandBuffer command, uint[] changes)
        {
            uint* values = stackalloc uint[16384];
            int position = 0;
            while (position < changes.Length)
            {
                uint index = changes[position++];
                values[0] = changes[position++];
                int count = 1;
                while (position < changes.Length && count < 16384 && changes[position] == index + (uint)count)
                {
                    values[count++] = changes[position + 1];
                    position += 2;
                }
                UploadVDP1Data(command, (int)index * 4, values, count);
            }
        }

        private void BindVDP1Pipeline(VkCommandBuffer command)
        {
            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, gpuPipeline);
            VkDescriptorSet set = gpuSets[0];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
        }

        private void SeedScaledFramebuffer(VkCommandBuffer command)
        {
            if (!scaledFramebufferSeed) return;
            scaledFramebufferSeed = false;
            VDP1Barrier(command, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
            for (int plane = 0; plane < renderScale * renderScale; plane++)
            {
                var copy = new VkBufferCopy
                {
                    srcOffset = HWController.VDP1.FramebufferBase,
                    dstOffset = (ulong)plane * HWController.VDP1.FramebufferPlaneBytes,
                    size = HWController.VDP1.FramebufferPlaneBytes
                };
                api.vkCmdCopyBuffer(command, gpuStateBuffers[0], scaledFramebuffer, 1, &copy);
            }
        }

        private void DispatchVDP1(VkCommandBuffer command, int packetOffset, uint groupsX, uint groupsY, uint numerator, uint denominator)
        {
            uint* constants = stackalloc uint[7] { 0, 0, (uint)VDP1Scratch / 4 + (uint)packetOffset, numerator, denominator, 0, 0 };
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 28, constants);
            api.vkCmdDispatch(command, groupsX, groupsY, 1);
        }

        private int ProcessVideoBatch(VideoBatch batch, bool skipPresentation)
        {
            if (batch.Kind == 0)
            {
                // Present in command order. A failed acquisition leaves VDP2's
                // dirty words pending for the next presentation, not the drawing bank.
                lock (frameSync)
                {
                    for (int i = 0; i < batch.Changes.Length; i += 2)
                    {
                        int index = (int)batch.Changes[i];
                        pending.Values[index] = batch.Changes[i + 1];
                        if (!pending.Dirty[index])
                        {
                            pending.Dirty[index] = true;
                            pending.Indices[pending.Count++] = index;
                        }
                    }
                    pendingFrameWidth = batch.Width;
                    pendingFrameHeight = batch.Height;
                    pendingFrame = true;
                }
                return skipPresentation ? 0 : Present();
            }
            int sizeResult = ApplyRenderSize();
            if (sizeResult < 0) return sizeResult;
            if (batch.Kind == 5)
            {
                ReleaseVDP1Readback();
                int readback = CreateVDP1Readback(VDP1Scratch);
                if (readback < 0) return readback;
            }
            int slot = (int)(submittedCommands % FrameCount);
            if (submittedCommands >= FrameCount)
            {
                ulong completed = submittedCommands - FrameCount + 1;
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &completed };
                VkResult ready = api.vkWaitSemaphores(&wait, 250_000_000);
                if (ready != VkResult.Success) return VDP1Failure("command slot wait", ready);
            }
            VkCommandBuffer command = commands[slot];
            VkResult result = api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None);
            if (result == VkResult.Success) result = api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (result != VkResult.Success) return VDP1Failure("begin", result);
            VDP1Barrier(command, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
            if (batch.Kind == 4)
            {
                api.vkCmdFillBuffer(command, gpuStateBuffers[0], 0, (ulong)GPUInputBytes, 0);
                if (Enhanced) api.vkCmdFillBuffer(command, scaledFramebuffer, 0, scaledFramebufferBytes, 0);
                scaledFramebufferSeed = false;
            }
            else if (batch.Kind is 3 or 5 or 7)
            {
                ulong bytes = batch.Kind == 5 ? (ulong)VDP1Scratch :
                    batch.Kind == 7 ? (ulong)ReadbackBankBytes : 4UL;
                var copy = new VkBufferCopy { srcOffset = (ulong)batch.Address, dstOffset = 0, size = bytes };
                api.vkCmdCopyBuffer(command, gpuStateBuffers[0], deviceReadback, 1, &copy);
                VDP1Barrier(command, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.Host, VkAccessFlags2.HostRead);
            }
            else if (batch.Kind == 6)
            {
                fixed (uint* state = batch.State)
                    UploadVDP1Data(command, 0, state, batch.State.Length);
                lock (frameSync)
                {
                    active.Clear();
                    pending.Clear();
                    pendingFrame = true;
                    pendingFrameWidth = batch.Width;
                    pendingFrameHeight = batch.Height;
                }
                scaledFramebufferSeed = Enhanced;
            }
            else
            {
                SeedScaledFramebuffer(command);
                UploadVDP1Changes(command, batch.Changes);
                if (gpuOutputLayout != VkImageLayout.General)
                {
                    Transition(command, gpuOutput, gpuOutputLayout, VkImageLayout.General,
                        gpuOutputLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.AllCommands,
                        gpuOutputLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                        VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);
                    gpuOutputLayout = VkImageLayout.General;
                }
                BindVDP1Pipeline(command);
                fixed (uint* data = batch.Packets)
                {
                    UploadVDP1Data(command, VDP1Scratch, data, batch.Packets.Length);
                    VDP1Barrier(command, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
                        VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
                    if (batch.Kind == 2)
                        DispatchVDP1(command, 0, (data[1] + 255) / 256, 1, (uint)scaleNumerator, (uint)scaleDenominator);
                    else
                    {
                        uint groupAddress = 0, groupWidth = 0, groupBytes = 0;
                        uint groupLeft = 0, groupTop = 0, groupRight = 0, groupBottom = 0;
                        for (int i = 0; i < batch.Packets.Length; i += VDP1PacketWords)
                        {
                            uint* packet = data + i;
                            // Pixels in different byte lanes can still share a storage word.
                            // Order any overlap with the entire outstanding dispatch group,
                            // including native and enhanced writes. Disjoint word rectangles
                            // have no framebuffer dependency and read the same immutable VRAM.
                            uint left = packet[4] * packet[3] / 4;
                            uint right = packet[6] * packet[3] / 4;
                            uint top = packet[5], bottom = packet[7];
                            bool resetGroup = i == 0;
                            if (!resetGroup && (groupAddress != packet[1] || groupWidth != packet[2] || groupBytes != packet[3] ||
                                (left <= groupRight && right >= groupLeft && top <= groupBottom && bottom >= groupTop)))
                            {
                                VDP1Barrier(command, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
                                resetGroup = true;
                            }
                            if (resetGroup)
                            {
                                groupAddress = packet[1]; groupWidth = packet[2]; groupBytes = packet[3];
                                groupLeft = left; groupRight = right; groupTop = top; groupBottom = bottom;
                            }
                            else
                            {
                                groupLeft = Math.Min(groupLeft, left); groupRight = Math.Max(groupRight, right);
                                groupTop = Math.Min(groupTop, top); groupBottom = Math.Max(groupBottom, bottom);
                            }
                            uint w = packet[6] - packet[4] + 1, h = packet[7] - packet[5] + 1;
                            DispatchVDP1(command, i, (w + 15) / 16, (h + 15) / 16, 1, 1);
                            if (Enhanced)
                            {
                                int sw = GridEnd((int)packet[6] + 1) - GridEnd((int)packet[4]);
                                int sh = GridEnd((int)packet[7] + 1) - GridEnd((int)packet[5]);
                                DispatchVDP1(command, i, (uint)(sw + 15) / 16,
                                    (uint)(sh + 15) / 16, (uint)scaleNumerator, (uint)scaleDenominator);
                            }
                        }
                    }
                }
            }
            result = api.vkEndCommandBuffer(command);
            if (result != VkResult.Success) return VDP1Failure("end", result);
            ulong nextValue = submittedCommands + 1;
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var signal = new VkSemaphoreSubmitInfo
            {
                semaphore = timeline,
                value = nextValue,
                stageMask = VkPipelineStageFlags2.AllCommands
            };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1, pCommandBufferInfos = &commandInfo,
                signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal
            };
            result = api.vkQueueSubmit2(queue, submit, VkFence.Null);
            if (result != VkResult.Success) return VDP1Failure("submit", result);
            submittedCommands = nextValue;
            if (batch.Kind is 3 or 5 or 6 or 7)
            {
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &nextValue };
                result = api.vkWaitSemaphores(&wait, 250_000_000);
                if (result != VkResult.Success) return VDP1Failure("framebuffer readback wait", result);
                if (batch.Kind == 3) batch.Value = *deviceMapped;
                else if (batch.Kind == 7)
                {
                    // The emulated CPU bus is held until the transfer completes;
                    // the RAM destination is pinned by the TLB for the session.
                    Buffer.MemoryCopy((byte*)deviceMapped + batch.ReadOffset,
                        (void*)batch.ReadDestination, batch.ReadBytes, batch.ReadBytes);
                    lock (frameSync)
                    {
                        if (batch.ReadEpoch == readbackEpoch && renderRunning && !stopped)
                            readbackBank = batch.Address;
                    }
                }
                else if (batch.Kind == 5)
                {
                    new ReadOnlySpan<uint>(deviceMapped, StateWords).CopyTo(batch.State);
                    lock (frameSync)
                    {
                        // A skipped presentation may have left dirty VDP2 words in the queue.
                        for (int i = 0; i < pending.Count; i++)
                        {
                            int index = pending.Indices[i];
                            batch.State[index] = pending.Values[index];
                        }
                        batch.Width = pendingFrame ? pendingFrameWidth : activeFrameWidth;
                        batch.Height = pendingFrame ? pendingFrameHeight : activeFrameHeight;
                    }
                    ReleaseVDP1Readback();
                    int readback = CreateVDP1Readback();
                    if (readback < 0) return readback;
                }
                Volatile.Write(ref batch.Done, 1);
                readbackReady.Set();
            }
            return 0;
        }

        private void ReleaseVDP1Readback()
        {
            lock (frameSync) InvalidateVDP1Readback();
            if (deviceMapped != null) api.vkUnmapMemory(deviceReadbackMemory);
            if (deviceReadback != VkBuffer.Null) api.vkDestroyBuffer(deviceReadback);
            if (deviceReadbackMemory != VkDeviceMemory.Null) api.vkFreeMemory(deviceReadbackMemory);
            deviceMapped = null;
            deviceReadback = VkBuffer.Null;
            deviceReadbackMemory = VkDeviceMemory.Null;
        }
    }
}
