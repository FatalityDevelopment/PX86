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
                // R8G8B8A8_UNORM byte layout.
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
            // Clears inside the open EFB render pass, behind the draws recorded so
            // far: a run of equal values on one plane is one clear of its pixels.
            result = OpenDrawRendering();
            if (result < 0) return result;
            EmitPendingDraws();
            const int RectLimit = 256;
            var rects = stackalloc VkClearRect[RectLimit];
            for (int first = start; first < end;)
            {
                EfbPixelWrite run = pendingEfbWrites[first];
                uint count = 0;
                for (; first < end && count < RectLimit; first++)
                {
                    EfbPixelWrite pixel = pendingEfbWrites[first];
                    if (pixel.Depth != run.Depth || pixel.Value != run.Value) break;
                    rects[count++] = new VkClearRect
                    {
                        rect = ScaledRect(pixel.X, pixel.Y, pixel.X + 1, pixel.Y + 1), baseArrayLayer = 0, layerCount = 1
                    };
                }
                uint value = run.Value;
                var clear = new VkClearAttachment
                {
                    aspectMask = run.Depth ? VkImageAspectFlags.Depth : VkImageAspectFlags.Color, colorAttachment = 0,
                    clearValue = run.Depth ? new VkClearValue(*(float*)&value, 0) : new VkClearValue((value & 255) / 255.0f,
                        (value >> 8 & 255) / 255.0f, (value >> 16 & 255) / 255.0f, (value >> 24) / 255.0f)
                };
                api.vkCmdClearAttachments(drawCommand, 1, &clear, count, rects);
            }
            gpuEfbDirty = true;
            return 0;
        }

    }
}
