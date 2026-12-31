using System.Threading;
using System.Diagnostics;
using PX86.NDSEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPUVulkan
    {
        private int captureLine = -1, captureResult;
        private readonly ushort[] capturePixels = new ushort[PPU.ScreenWidth * PPU.ScreenHeight];
        private bool captureWhole3D, rawCaptureValid, rawSourceKnown;
        private ulong rawGeometryGeneration;
        private readonly byte[] rawCaptureRegisters = new byte[RAM.SIZE_ARM9_HW_REGS];
        public long CaptureLines, CaptureDispatches, CaptureWaitTicks, CaptureUploadBytes;

        // Texture and texture-palette banks have no CPU/DMA aperture while
        // mapped for 3D. VRAMCNT transitions invalidate the native capture.
        // Capture itself can write only LCDC banks, never mapped textures.
        private bool RawCaptureMatches()
        {
            if (!rawSourceKnown || rawGeometryGeneration != ppu.geometry.RenderGeneration) return false;
            ReadOnlySpan<byte> registers = new(RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS);
            if (!registers.Slice(0x60, 2).SequenceEqual(rawCaptureRegisters.AsSpan(0x60, 2)) ||
                registers[0x340] != rawCaptureRegisters[0x340] ||
                !registers.Slice(0x350, 0x70).SequenceEqual(rawCaptureRegisters.AsSpan(0x350, 0x70))) return false;
            // Ignore banks mapped to LCDC, BG, OBJ or disabled on both sides.
            for (int i = 0x240; i <= 0x246; i++)
            {
                int before = rawCaptureRegisters[i], after = registers[i];
                if (before != after && ((before & 0x87) == 0x83 || (after & 0x87) == 0x83)) return false;
            }
            return true;
        }

        public void InvalidateCapture()
        {
            rawCaptureValid = rawSourceKnown = false;
            pendingCount = 0;
        }

        // Composited capture lines (BG/OBJ/3D) are queued and rendered in one
        // dispatch at the end of the capture window, the way the display reads
        // the frame: per-line registers, palettes and OAM from the scanline
        // snapshots, VRAM and the render list from one copy.
        private readonly nint[] pendingDestination = new nint[PPU.ScreenHeight];
        private readonly int[] pendingOffset = new int[PPU.ScreenHeight], pendingWidth = new int[PPU.ScreenHeight];
        private int pendingFirst, pendingCount, captureCount;
        private TLB? pendingTLB;

        public int CaptureLine(int line, ushort* destination, int offset, int width, uint control, bool flush, TLB tlb)
        {
            if (!renderRunning || Result < 0) return -2;
            CaptureLines++;
            int result;
            bool raw = (control & 0x61000000u) == 0x01000000u;
            if (!raw)
            {
                if (pendingCount != 0 && line != pendingFirst + pendingCount && (result = FlushCapture()) < 0) return result;
                if (pendingCount == 0) pendingFirst = line;
                pendingDestination[pendingCount] = (nint)destination;
                pendingOffset[pendingCount] = offset;
                pendingWidth[pendingCount] = width;
                pendingCount++;
                pendingTLB = tlb;
                return flush ? FlushCapture() : 0;
            }
            if ((result = FlushCapture()) < 0) return result;
            bool matches = RawCaptureMatches();
            if (!rawCaptureValid || !matches)
            {
                rawCaptureValid = rawSourceKnown = false;
                // Start a frame with a full native raster. If the source changes
                // mid-frame, render just that row until it is stable for a second
                // line; then regenerate the reusable native raster once.
                captureWhole3D = line == 0 || matches;
                if ((result = DispatchCapture(line, 1, tlb)) < 0) return result;
                new Span<byte>(RAM.ARM9_HW_REGS, RAM.SIZE_ARM9_HW_REGS).CopyTo(rawCaptureRegisters);
                rawGeometryGeneration = ppu.geometry.RenderGeneration;
                rawSourceKnown = true;
                rawCaptureValid = captureWhole3D;
            }
            int source = line * PPU.ScreenWidth;
            for (int x = 0; x < width; x++) destination[(offset + x) & 0xFFFF] = capturePixels[source + x];
            return 0;
        }

        public int FlushCapture()
        {
            int count = pendingCount;
            if (count == 0) return 0;
            pendingCount = 0;
            if (!renderRunning || Result < 0) return -2;
            int first = pendingFirst;
            rawCaptureValid = rawSourceKnown = false;
            captureWhole3D = false;
            int result = DispatchCapture(first, count, pendingTLB!);
            if (result < 0) return result;
            for (int i = 0; i < count; i++)
            {
                ushort* destination = (ushort*)pendingDestination[i];
                int offset = pendingOffset[i], width = pendingWidth[i], source = (first + i) * PPU.ScreenWidth;
                for (int x = 0; x < width; x++) destination[(offset + x) & 0xFFFF] = capturePixels[source + x];
            }
            return 0;
        }

        private int DispatchCapture(int line, int count, TLB tlb)
        {
            ppu.CaptureVRAM(tlb);
            captureResult = -2;
            long start = Stopwatch.GetTimestamp();
            CaptureDispatches++;
            captureCount = count;
            Volatile.Write(ref captureLine, line);
            frameSignal.Set();
            while (Volatile.Read(ref captureLine) >= 0 && renderRunning)
                Thread.SpinWait(16);
            CaptureWaitTicks += Stopwatch.GetTimestamp() - start;
            return captureResult;
        }

        private int RenderCaptureLines(int line, int count)
        {
            // Wait for the selected state buffer before overwriting it. The renderer
            // thread exclusively records and submits GPU work.
            const int slot = 0;
            if (submittedFrames != 0)
            {
                ulong completed = submittedFrames;
                if (GraphicsWait.Semaphore(api, timeline, completed) != VkResult.Success) return CaptureFailure("wait for previous submission", line);
            }
            // Only the captured scanlines and the live geometry list are read by this
            // shader. Avoid uploading the other scanline snapshots.
            fixed (byte* source = ppu.FrameState)
            {
                byte* target = (byte*)gpuStateMapped[slot].ToPointer();
                int prefix = PPU.ScanlineOffset;
                Buffer.MemoryCopy(source, target, prefix, prefix);
                int rowOffset = PPU.ScanlineOffset + line * PPU.ScanlineStride, rowBytes = count * PPU.ScanlineStride;
                Buffer.MemoryCopy(source + rowOffset, target + rowOffset, rowBytes, rowBytes);
                int geometryWords = 4 + Geometry.TileCount * Geometry.TileWords + (int)*(uint*)(source + PPU.GeometryOffset) * Geometry.PolygonWords;
                int geometryBytes = geometryWords * 4;
                Buffer.MemoryCopy(source + PPU.GeometryOffset, target + PPU.GeometryOffset, geometryBytes, geometryBytes);
                int fifoOffset = PPU.DisplayFIFOOffset + line * PPU.ScreenWidth * 2, fifoBytes = count * PPU.ScreenWidth * 2;
                Buffer.MemoryCopy(source + fifoOffset, target + fifoOffset, fifoBytes, fifoBytes);
                int maskOffset = PPU.SpriteMaskOffset + line * PPU.SpriteMaskStride, maskBytes = count * PPU.SpriteMaskStride;
                Buffer.MemoryCopy(source + maskOffset, target + maskOffset, maskBytes, maskBytes);
                CaptureUploadBytes += prefix + rowBytes + geometryBytes + fifoBytes + maskBytes;
            }
            if (api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None) != VkResult.Success) return CaptureFailure("reset command pool", line);
            VkCommandBuffer command = commands[slot];
            if (api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit) != VkResult.Success) return CaptureFailure("begin command buffer", line);
            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, capturePipeline);
            VkDescriptorSet set = gpuSets[slot];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
            // Mode 2 renders the whole 3D raster; mode 1 composites lines line..line+count-1.
            int* dimensions = stackalloc int[4] { PPU.ScreenWidth, line, captureWhole3D ? 2 : 1, count };
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 16, dimensions);
            api.vkCmdDispatch(command, 16, captureWhole3D ? 12u : (uint)(count + 15) / 16, 1);
            int first = captureWhole3D ? 0 : line * PPU.ScreenWidth;
            int end = captureWhole3D ? PPU.ScreenWidth * PPU.ScreenHeight : first + count * PPU.ScreenWidth;
            var barrier = new VkMemoryBarrier2 { srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.Copy, dstAccessMask = VkAccessFlags2.TransferRead };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            var region = new VkBufferCopy { srcOffset = (ulong)(PPU.FrameBytes + first * 4), dstOffset = (ulong)(first * 4), size = (ulong)((end - first) * 4) };
            api.vkCmdCopyBuffer(command, gpuStateBuffers[slot], captureReadback, 1, &region);
            barrier = new VkMemoryBarrier2 { srcStageMask = VkPipelineStageFlags2.Copy, srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead };
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (api.vkEndCommandBuffer(command) != VkResult.Success) return CaptureFailure("end command buffer", line);
            var info = new VkCommandBufferSubmitInfo { commandBuffer = command };
            ulong nextValue = submittedFrames + 1;
            var signal = new VkSemaphoreSubmitInfo { semaphore = timeline, value = nextValue, stageMask = VkPipelineStageFlags2.AllCommands };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &info, signalSemaphoreInfoCount = 1, pSignalSemaphoreInfos = &signal };
            if (api.vkQueueSubmit2(queue, submit, VkFence.Null) != VkResult.Success) return CaptureFailure("submit", line);
            submittedFrames = nextValue;
            if (GraphicsWait.Semaphore(api, timeline, nextValue) != VkResult.Success) return CaptureFailure("wait for capture", line);
            uint* output = captureReadbackMapped;
            for (int x = first; x < end; x++) capturePixels[x] = (ushort)output[x];
            return 0;
        }

        // Capture results are copied by the GPU into host-cached memory: CPU
        // reads from the write-combined state buffer cost far more than the dispatch.
        private const int CaptureReadbackBytes = PPU.ScreenWidth * PPU.ScreenHeight * 4;
        private VkBuffer captureReadback;
        private VkDeviceMemory captureReadbackMemory;
        private uint* captureReadbackMapped;

        private int CreateCaptureReadback()
        {
            var info = new VkBufferCreateInfo
            {
                size = CaptureReadbackBytes,
                usage = VkBufferUsageFlags.TransferDst,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult create = api.vkCreateBuffer(in info, out captureReadback);
            if (create != VkResult.Success)
            {
                ErrorContext = $"vkCreateBuffer for NDS capture readback failed: {create}.";
                return -2;
            }
            api.vkGetBufferMemoryRequirements(captureReadback, out VkMemoryRequirements requirements);
            int memoryType = FindMemoryType(requirements.memoryTypeBits,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached);
            if (memoryType < 0)
                memoryType = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
            if (memoryType < 0)
                return memoryType;
            ErrorContext = string.Empty;
            var allocate = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)memoryType };
            VkResult result = api.vkAllocateMemory(&allocate, out captureReadbackMemory);
            if (result != VkResult.Success)
            {
                ErrorContext = $"vkAllocateMemory for NDS capture readback failed: {result}.";
                return -2;
            }
            if ((result = api.vkBindBufferMemory(captureReadback, captureReadbackMemory, 0)) != VkResult.Success)
            {
                ErrorContext = $"vkBindBufferMemory for NDS capture readback failed: {result}.";
                return -2;
            }
            void* address;
            if ((result = api.vkMapMemory(captureReadbackMemory, 0, CaptureReadbackBytes, 0, &address)) != VkResult.Success)
            {
                ErrorContext = $"vkMapMemory for NDS capture readback failed: {result}.";
                return -2;
            }
            captureReadbackMapped = (uint*)address;
            return 0;
        }

        private void ReleaseCaptureReadback()
        {
            if (captureReadbackMapped != null)
                api.vkUnmapMemory(captureReadbackMemory);
            if (captureReadback != VkBuffer.Null)
                api.vkDestroyBuffer(captureReadback);
            if (captureReadbackMemory != VkDeviceMemory.Null)
                api.vkFreeMemory(captureReadbackMemory);
            captureReadbackMapped = null;
            captureReadback = VkBuffer.Null;
            captureReadbackMemory = VkDeviceMemory.Null;
        }

        private int CaptureFailure(string operation, int line)
        {
            ErrorContext = $"NDS Vulkan display capture: {operation} failed at scanline {line}.";
            return -2;
        }
    }
}
