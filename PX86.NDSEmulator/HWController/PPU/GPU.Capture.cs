using System.Threading;
using System.Diagnostics;
using PX86.NDSEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.NDSEmulator.HWController
{
    public sealed unsafe partial class PPUVulkan
    {
        private readonly AutoResetEvent captureReady = new(false);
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
            ReadOnlySpan<byte> registers = RAM.ARM9_HW_REGS;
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

        public void InvalidateCapture() => rawCaptureValid = rawSourceKnown = false;

        public int CaptureLine(int line, ushort* destination, int offset, int width, uint control, TLB tlb)
        {
            if (!renderRunning || Result < 0) return -2;
            CaptureLines++;
            bool raw = (control & 0x61000000u) == 0x01000000u;
            bool matches = raw && RawCaptureMatches();
            if (!rawCaptureValid || !matches)
            {
                rawCaptureValid = rawSourceKnown = false;
                // Start a frame with a full native raster. If the source changes
                // mid-frame, render just that row until it is stable for a second
                // line; then regenerate the reusable native raster once.
                captureWhole3D = raw && (line == 0 || matches);
                ppu.CaptureVRAM(tlb);
                captureResult = -2;
                long start = Stopwatch.GetTimestamp();
                CaptureDispatches++;
                Volatile.Write(ref captureLine, line);
                frameSignal.Set();
                captureReady.WaitOne();
                CaptureWaitTicks += Stopwatch.GetTimestamp() - start;
                if (captureResult < 0) return captureResult;
                if (raw)
                {
                    RAM.ARM9_HW_REGS.AsSpan().CopyTo(rawCaptureRegisters);
                    rawGeometryGeneration = ppu.geometry.RenderGeneration;
                    rawSourceKnown = true;
                    rawCaptureValid = captureWhole3D;
                }
            }
            int source = rawCaptureValid ? line * PPU.ScreenWidth : 0;
            for (int x = 0; x < width; x++) destination[(offset + x) & 0xFFFF] = capturePixels[source + x];
            return 0;
        }

        private int RenderCaptureLine(int line)
        {
            // Wait for the selected state buffer before overwriting it. The renderer
            // thread exclusively records and submits GPU work.
            const int slot = 0;
            if (submittedFrames != 0)
            {
                ulong completed = submittedFrames;
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &completed };
                if (api.vkWaitSemaphores(&wait, ulong.MaxValue) != VkResult.Success) return CaptureFailure("wait for previous submission", line);
            }
            // Only the current scanline and the live geometry list are read by this
            // shader. Avoid uploading the other 191 scanline snapshots on every capture.
            fixed (byte* source = ppu.FrameState)
            {
                byte* target = (byte*)gpuStateMapped[slot].ToPointer();
                int prefix = PPU.ScanlineOffset;
                Buffer.MemoryCopy(source, target, prefix, prefix);
                int rowOffset = PPU.ScanlineOffset + line * PPU.ScanlineStride;
                Buffer.MemoryCopy(source + rowOffset, target + rowOffset, PPU.ScanlineStride, PPU.ScanlineStride);
                int geometryWords = 4 + Geometry.TileCount * Geometry.TileWords + (int)*(uint*)(source + PPU.GeometryOffset) * Geometry.PolygonWords;
                int geometryBytes = geometryWords * 4;
                Buffer.MemoryCopy(source + PPU.GeometryOffset, target + PPU.GeometryOffset, geometryBytes, geometryBytes);
                int fifoOffset = PPU.DisplayFIFOOffset + line * PPU.ScreenWidth * 2;
                Buffer.MemoryCopy(source + fifoOffset, target + fifoOffset, PPU.ScreenWidth * 2, PPU.ScreenWidth * 2);
                int maskOffset = PPU.SpriteMaskOffset + line * PPU.SpriteMaskStride;
                Buffer.MemoryCopy(source + maskOffset, target + maskOffset, PPU.SpriteMaskStride, PPU.SpriteMaskStride);
                CaptureUploadBytes += prefix + PPU.ScanlineStride + geometryBytes + PPU.ScreenWidth * 2 + PPU.SpriteMaskStride;
            }
            if (api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None) != VkResult.Success) return CaptureFailure("reset command pool", line);
            VkCommandBuffer command = commands[slot];
            if (api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit) != VkResult.Success) return CaptureFailure("begin command buffer", line);
            api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, capturePipeline);
            VkDescriptorSet set = gpuSets[slot];
            api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
            int* dimensions = stackalloc int[4] { PPU.ScreenWidth, line, captureWhole3D ? 2 : 1, 0 };
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 16, dimensions);
            api.vkCmdDispatch(command, 16, captureWhole3D ? 12u : 1u, 1);
            var barrier = new VkMemoryBarrier2 { srcStageMask = VkPipelineStageFlags2.ComputeShader, srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (api.vkEndCommandBuffer(command) != VkResult.Success) return CaptureFailure("end command buffer", line);
            var info = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &info };
            if (api.vkQueueSubmit2(queue, submit, VkFence.Null) != VkResult.Success) return CaptureFailure("submit", line);
            if (api.vkQueueWaitIdle(queue) != VkResult.Success) return CaptureFailure("wait for capture", line);
            uint* output = (uint*)((byte*)gpuStateMapped[slot].ToPointer() + PPU.FrameBytes);
            int pixels = captureWhole3D ? PPU.ScreenWidth * PPU.ScreenHeight : PPU.ScreenWidth;
            for (int x = 0; x < pixels; x++) capturePixels[x] = (ushort)output[x];
            return 0;
        }

        private int CaptureFailure(string operation, int line)
        {
            ErrorContext = $"NDS Vulkan display capture: {operation} failed at scanline {line}.";
            return -2;
        }
    }
}
