using System;
using System.Collections.Generic;
using PX86.GCEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private readonly List<EfbPixelWrite> pendingEfbWrites = new();
        private readonly Dictionary<(ulong Sequence, int X, int Y, bool Depth), int> pendingPixelIndex = new();

        private readonly struct EfbPixelWrite
        {
            public readonly ulong FifoSequence;
            public readonly int X;
            public readonly int Y;
            public readonly bool Depth;
            public readonly uint Value;

            public EfbPixelWrite(ulong fifoSequence, int x, int y, bool depth, uint value)
            {
                FifoSequence = fifoSequence;
                X = x;
                Y = y;
                Depth = depth;
                Value = value;
            }
        }

        // CPU EFB writes only enqueue a hardware operation. The Vulkan owner
        // applies it after earlier FIFO bursts and before later ones.
        public void QueueEfbWrite(ulong fifoSequence, int x, int y, bool depth, uint format, uint value)
        {
            if (depth)
            {
                float z = (value & 0xFFFFFFu) / 16777216f;
                value = *(uint*)&z;
            }
            else
            {
                uint r, g, b, a = 255;
                if (format == 1)
                {
                    uint packed = (value & 0xFC0000u) | ((value & 0xFC00u) << 2) |
                        ((value & 0xFCu) << 4) | (value >> 26);
                    r = packed >> 18 & 63; g = packed >> 12 & 63;
                    b = packed >> 6 & 63; a = packed & 63;
                    r = r << 2 | r >> 4; g = g << 2 | g >> 4;
                    b = b << 2 | b >> 4; a = a << 2 | a >> 4;
                }
                else if (format == 2)
                {
                    uint packed = ((value >> 8) & 0xF800u) | ((value >> 5) & 0x7E0u) |
                        ((value >> 3) & 31u);
                    r = packed >> 11 & 31; g = packed >> 5 & 63; b = packed & 31;
                    r = r << 3 | r >> 2; g = g << 2 | g >> 4; b = b << 3 | b >> 2;
                }
                else
                {
                    r = value >> 16 & 255; g = value >> 8 & 255; b = value & 255;
                }
                // R8G8B8A8_UNORM byte layout on the mapped Vulkan upload buffer.
                value = r | g << 8 | b << 16 | a << 24;
            }
            EfbReadRequired = true;
            InvalidateCopyResults();
            var key = (fifoSequence, x, y, depth);
            if (pendingPixelIndex.TryGetValue(key, out int existing))
                pendingEfbWrites[existing] = new EfbPixelWrite(fifoSequence, x, y, depth, value);
            else
            {
                pendingPixelIndex.Add(key, pendingEfbWrites.Count);
                pendingEfbWrites.Add(new EfbPixelWrite(fifoSequence, x, y, depth, value));
            }
        }

        public int DrainEfbWrites()
        {
            if (pendingEfbWrites.Count == 0) return 0;
            int consumed = 0;
            while (consumed < pendingEfbWrites.Count)
            {
                ulong sequence = pendingEfbWrites[consumed].FifoSequence;
                int result = HWController.CP.Advance(sequence);
                if (result < 0)
                {
                    ErrorContext = HWController.CP.LastError;
                    return result;
                }
                int next = consumed + 1;
                while (next < pendingEfbWrites.Count && pendingEfbWrites[next].FifoSequence == sequence) next++;
                result = ApplyEfbWrites(consumed, next);
                if (result < 0) return result;
                consumed = next;
            }
            pendingEfbWrites.Clear();
            pendingPixelIndex.Clear();
            return 0;
        }

        private int ApplyEfbWrites(int start, int end)
        {
            int result;
            if (EfbChanged)
            {
                result = UploadEfb();
                if (result < 0) return result;
            }
            result = FlushDraws(false);
            if (result < 0) return result;

            // drawBuffers[3] is a host-coherent transfer staging buffer owned
            // by this Vulkan command pool. Earlier commands have completed.
            // A single submission handles every pending pixel in a FIFO epoch.
            int offset = start;
            const int BatchPixels = RAM.SIZE_EFB_PLANE / 4;
            while (offset < end)
            {
                int count = Math.Min(end - offset, BatchPixels);
                uint* mapped = (uint*)drawMapped[3];
                for (int i = 0; i < count; i++) mapped[i] = pendingEfbWrites[offset + i].Value;

                VkResult begun = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                if (begun != VkResult.Success)
                {
                    ErrorContext = $"GX CPU EFB update command begin: {begun}.";
                    return -2;
                }
                drawCommandsOpen = true;

                var staging = new VkBufferMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.Host,
                    srcAccessMask = VkAccessFlags2.HostWrite,
                    dstStageMask = VkPipelineStageFlags2.AllTransfer,
                    dstAccessMask = VkAccessFlags2.TransferRead,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    buffer = drawBuffers[3], offset = 0, size = (ulong)count * 4
                };
                var dependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &staging };
                api.vkCmdPipelineBarrier2(drawCommand, &dependency);

                for (int plane = 0; plane < 2; plane++)
                {
                    VkImageAspectFlags aspect = plane == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth;
                    var barrier = new VkImageMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllCommands,
                        srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                        dstStageMask = VkPipelineStageFlags2.AllTransfer,
                        dstAccessMask = VkAccessFlags2.TransferWrite,
                        oldLayout = efbLayouts[plane], newLayout = VkImageLayout.TransferDstOptimal,
                        srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                        image = efbImages[plane],
                        subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1)
                    };
                    var layout = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                    api.vkCmdPipelineBarrier2(drawCommand, &layout);
                    efbLayouts[plane] = VkImageLayout.TransferDstOptimal;
                }
                for (int i = 0; i < count; i++)
                {
                    EfbPixelWrite pixel = pendingEfbWrites[offset + i];
                    int plane = pixel.Depth ? 1 : 0;
                    var region = new VkBufferImageCopy
                    {
                        bufferOffset = (ulong)i * 4,
                        imageSubresource = new VkImageSubresourceLayers(
                            pixel.Depth ? VkImageAspectFlags.Depth : VkImageAspectFlags.Color, 0, 0, 1),
                        imageOffset = new VkOffset3D(pixel.X, pixel.Y, 0),
                        imageExtent = new VkExtent3D(1, 1, 1)
                    };
                    api.vkCmdCopyBufferToImage(drawCommand, drawBuffers[3],
                        efbImages[plane], VkImageLayout.TransferDstOptimal, 1, &region);
                }
                result = SubmitDrawCommandBuffer("GX CPU EFB updates");
                if (result < 0) return result;
                offset += count;
            }
            gpuEfbDirty = true;
            return 0;
        }

    }
}
