using System.Diagnostics;
using PX86.GCEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private int UploadEfb()
        {
            // This staging range may still be referenced by earlier commands.
            // Submit them before replacing it with CPU-visible PE memory.
            int pending = FlushDraws(false);
            if (pending < 0) return pending;
            uint* colors = (uint*)drawMapped[3];
            float* depths = (float*)((byte*)drawMapped[3] + RAM.SIZE_EFB_PLANE);
            gpuEfbFormat = RAM.GX_BP_REGS[0x43] & 7;
            for (int i = 0; i < RAM.SIZE_EFB_PLANE / 4; i++)
            {
                uint packed = RAM.EFB_COLOR[i], red, green, blue, alpha = 255;
                switch (gpuEfbFormat)
                {
                    case 1:
                        red = packed >> 18 & 63; green = packed >> 12 & 63; blue = packed >> 6 & 63; alpha = packed & 63;
                        red = red << 2 | red >> 4; green = green << 2 | green >> 4;
                        blue = blue << 2 | blue >> 4; alpha = alpha << 2 | alpha >> 4;
                        break;
                    case 2:
                        red = packed >> 11 & 31; green = packed >> 5 & 63; blue = packed & 31;
                        red = red << 3 | red >> 2; green = green << 2 | green >> 4; blue = blue << 3 | blue >> 2;
                        break;
                    default:
                        red = packed >> 16 & 255; green = packed >> 8 & 255; blue = packed & 255;
                        break;
                }
                colors[i] = red | green << 8 | blue << 16 | alpha << 24;
                depths[i] = RAM.EFB_DEPTH[i] / 16777216f;
            }
            VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (begin != VkResult.Success) { ErrorContext = $"GX EFB upload begin: {begin}."; return -2; }
            drawCommandsOpen = true;
            for (int i = 0; i < 2; i++)
            {
                VkImageAspectFlags aspect = i == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth;
                var barrier = new VkImageMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                    dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferWrite,
                    oldLayout = efbLayouts[i], newLayout = VkImageLayout.TransferDstOptimal,
                    srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = efbImages[i],
                    subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
                };
                var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                api.vkCmdPipelineBarrier2(drawCommand, &dependency);
                var copy = new VkBufferImageCopy
                {
                    bufferOffset = (ulong)(i * RAM.SIZE_EFB_PLANE), imageSubresource = new VkImageSubresourceLayers(aspect, 0, 0, 1),
                    imageExtent = new VkExtent3D(RAM.EFB_WIDTH, RAM.EFB_HEIGHT, 1)
                };
                api.vkCmdCopyBufferToImage(drawCommand, drawBuffers[3], efbImages[i], VkImageLayout.TransferDstOptimal, 1, &copy);
                efbLayouts[i] = VkImageLayout.TransferDstOptimal;
            }
            EfbChanged = false;
            InvalidateCopyResults();
            gpuEfbDirty = false;
            return 0;
        }

        // PE format changes are register state, not permission to download and
        // re-upload the EFB. The color/depth images remain authoritative.
        public int ChangeEfbFormat(uint format)
        {
            lock (renderSync)
            {
                // Recorded draws carry their format in their pipeline and
                // shader state; only later reads interpret the EFB with it.
                if (gpuEfbFormat == format) return 0;
                gpuEfbFormat = format;
                InvalidateCopyResults();
                EfbReadRequired = true;
                return 0;
            }
        }

        // Explicit CPU EFB reads request exactly one GPU pixel. Normal draws,
        // clears, and EFB copies never download both full image planes.
        public int ReadEfbPixel(int x, int y, bool depth, out uint value)
        {
            value = 0;
            lock (renderSync)
            {
                int result;
                if (EfbChanged)
                {
                    result = UploadEfb();
                    if (result < 0) return result;
                }
                // Record the pixel copy after the outstanding draws in the same
                // command buffer. A guest-visible read still waits for completion,
                // but no intermediate draw submission or batch recycle is needed.
                EndDrawRendering();
                if (!drawCommandsOpen)
                {
                    VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                    if (begin != VkResult.Success) { ErrorContext = $"GX EFB pixel read begin: {begin}."; return -2; }
                    drawCommandsOpen = true;
                }
                int plane = depth ? 1 : 0;
                VkImageAspectFlags aspect = depth ? VkImageAspectFlags.Depth : VkImageAspectFlags.Color;
                var barrier = new VkImageMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllCommands,
                    srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                    dstStageMask = VkPipelineStageFlags2.AllTransfer,
                    dstAccessMask = VkAccessFlags2.TransferRead,
                    oldLayout = efbLayouts[plane], newLayout = VkImageLayout.TransferSrcOptimal,
                    srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                    image = efbImages[plane],
                    subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
                };
                var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                api.vkCmdPipelineBarrier2(drawCommand, &dependency);
                efbLayouts[plane] = VkImageLayout.TransferSrcOptimal;
                var region = new VkBufferImageCopy
                {
                    bufferOffset = 0,
                    imageSubresource = new VkImageSubresourceLayers(aspect, 0, 0, 1),
                    imageOffset = new VkOffset3D(x, y, 0),
                    imageExtent = new VkExtent3D(1, 1, 1)
                };
                api.vkCmdCopyImageToBuffer(drawCommand, efbImages[plane],
                    VkImageLayout.TransferSrcOptimal, drawBuffers[3], 1, &region);
                var toHost = new VkBufferMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllTransfer,
                    srcAccessMask = VkAccessFlags2.TransferWrite,
                    dstStageMask = VkPipelineStageFlags2.Host,
                    dstAccessMask = VkAccessFlags2.HostRead,
                    srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                    buffer = drawBuffers[3], offset = 0, size = 4
                };
                var hostDependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &toHost };
                api.vkCmdPipelineBarrier2(drawCommand, &hostDependency);

                uint* pixelResult = (uint*)drawMapped[3];
                long readStart = SystemMetrics.Enabled ? Stopwatch.GetTimestamp() : 0;
                result = SubmitDrawCommandBuffer("GX EFB pixel read");
                if (result < 0) return result;
                if (readStart != 0) SystemMetrics.Mark(ref SystemMetrics.EfbReadback, -1, readStart);
                uint packed = *pixelResult;
                if (depth)
                {
                    float z = *(float*)&packed;
                    value = (uint)Math.Clamp(z * 16777216f, 0f, 16777215f);
                }
                else
                {
                    uint red = packed & 255, green = packed >> 8 & 255;
                    uint blue = packed >> 16 & 255, alpha = packed >> 24;
                    value = gpuEfbFormat switch
                    {
                        1 => (red >> 2 << 18) | (green >> 2 << 12) | (blue >> 2 << 6) | (alpha >> 2),
                        2 => (red >> 3 << 11) | (green >> 2 << 5) | (blue >> 3),
                        _ => red << 16 | green << 8 | blue
                    };
                }
                return 0;
            }
        }

        public int FlushDraws(bool readback)
        {
            lock (renderSync)
            {
                // Partially submitted work still needs the batch's fenced final part.
                if (!drawCommandsOpen && !decodeOpen && kickCount[drawBatch] == 0 && (!readback || !gpuEfbDirty)) return 0;
                if (!drawCommandsOpen)
                {
                    VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                    if (begin != VkResult.Success) { ErrorContext = $"GX EFB readback begin: {begin}."; return -2; }
                    drawCommandsOpen = true;
                }
                EndDrawRendering();
                bool copyEfb = readback && gpuEfbDirty;
                long readbackStart = copyEfb && SystemMetrics.Enabled ? Stopwatch.GetTimestamp() : 0;
                if (copyEfb)
                {
                    var staging = new VkBufferMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferRead,
                        dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferWrite,
                        srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                        buffer = drawBuffers[3], offset = 0, size = RAM.SIZE_EFB_PLANE * 2
                    };
                    var stagingDependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &staging };
                    api.vkCmdPipelineBarrier2(drawCommand, &stagingDependency);
                    for (int i = 0; i < 2; i++)
                    {
                        VkImageAspectFlags aspect = i == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth;
                        var barrier = new VkImageMemoryBarrier2
                        {
                            srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryWrite,
                            dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferRead,
                            oldLayout = efbLayouts[i], newLayout = VkImageLayout.TransferSrcOptimal,
                            srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = efbImages[i],
                            subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
                        };
                        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                        api.vkCmdPipelineBarrier2(drawCommand, &dependency);
                        var copy = new VkBufferImageCopy
                        {
                            bufferOffset = (ulong)(i * RAM.SIZE_EFB_PLANE), imageSubresource = new VkImageSubresourceLayers(aspect, 0, 0, 1),
                            imageExtent = new VkExtent3D(RAM.EFB_WIDTH, RAM.EFB_HEIGHT, 1)
                        };
                        api.vkCmdCopyImageToBuffer(drawCommand, efbImages[i], VkImageLayout.TransferSrcOptimal, drawBuffers[3], 1, &copy);
                        efbLayouts[i] = VkImageLayout.TransferSrcOptimal;
                    }
                    staging.srcStageMask = VkPipelineStageFlags2.AllTransfer;
                    staging.srcAccessMask = VkAccessFlags2.TransferWrite;
                    staging.dstStageMask = VkPipelineStageFlags2.Host;
                    staging.dstAccessMask = VkAccessFlags2.HostRead;
                    api.vkCmdPipelineBarrier2(drawCommand, &stagingDependency);
                }
                VkResult result = api.vkEndCommandBuffer(drawCommand);
                if (result != VkResult.Success) { ErrorContext = $"GX command end: {result}."; return -2; }
                VkFence fence = drawFences[drawBatch];
                result = api.vkResetFences(1, &fence);
                if (result != VkResult.Success) { ErrorContext = $"GX fence reset: {result}."; return -2; }
                result = SubmitBatchCommands(fence, false);
                if (result != VkResult.Success) { ErrorContext = $"GX draw submission: {result}."; return -2; }
                drawPending[drawBatch] = true;
                // Guest-visible EFB reads require completion; normal draws never wait here.
                if (copyEfb)
                {
                    int completion = WaitDrawBatch(drawBatch);
                    if (completion < 0) return completion;
                }
                if (copyEfb)
                {
                    uint* colors = (uint*)drawMapped[3];
                    float* depths = (float*)((byte*)drawMapped[3] + RAM.SIZE_EFB_PLANE);
                    for (int i = 0; i < RAM.SIZE_EFB_PLANE / 4; i++)
                    {
                        uint packed = colors[i];
                        uint red = packed & 255, green = packed >> 8 & 255, blue = packed >> 16 & 255, alpha = packed >> 24;
                        RAM.EFB_COLOR[i] = gpuEfbFormat switch
                        {
                            1 => (red >> 2 << 18) | (green >> 2 << 12) | (blue >> 2 << 6) | (alpha >> 2),
                            2 => (red >> 3 << 11) | (green >> 2 << 5) | (blue >> 3),
                            _ => red << 16 | green << 8 | blue
                        };
                        RAM.EFB_DEPTH[i] = (uint)Math.Clamp(depths[i] * 16777216f, 0, 16777215);
                    }
                    gpuEfbDirty = false;
                    EfbReadRequired = false;
                    if (readbackStart != 0)
                        SystemMetrics.Mark(ref SystemMetrics.EfbReadback, -1, readbackStart);
                }
                return AdvanceDrawBatch();
            }
        }
    }
}
