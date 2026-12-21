using System;
using System.IO;
using Vortice.Vulkan;

namespace PX86.N64Emulator.HWController
{
    // DIAG: headless frame capture for renderer comparisons. PX86_N64_FRAMEDUMP is a comma
    // list of presented-frame numbers; at each, the VI output image (render resolution) is
    // copied back and written to <cwd>/dumps/frame_<n>.ppm. Delete this file and its two
    // DIAG call sites (RecordPresentation, Present) to remove it.
    public sealed unsafe partial class RDPVulkan
    {
        private static readonly ulong[] diagDumpFrames = ParseDumpFrames();
        private VkBuffer diagDumpBuffer;
        private VkDeviceMemory diagDumpMemory;
        private void* diagDumpMapped;
        private int diagDumpWidth, diagDumpHeight;
        private bool diagDumpRecorded;
        private ulong diagDumpFrame;

        private static ulong[] ParseDumpFrames()
        {
            string? value = Environment.GetEnvironmentVariable("PX86_N64_FRAMEDUMP");
            if (string.IsNullOrEmpty(value))
                return Array.Empty<ulong>();
            var list = new System.Collections.Generic.List<ulong>();
            foreach (string part in value.Split(','))
                if (ulong.TryParse(part.Trim(), out ulong frame))
                    list.Add(frame);
            return list.ToArray();
        }

        // Capture the actual image selected for presentation, before upscaling.
        private void DiagRecordFrameDump(int width, int height)
        {
            diagDumpRecorded = false;
            if (diagDumpFrames.Length == 0 || Array.IndexOf(diagDumpFrames, PresentedFrames) < 0)
                return;
            ulong bytes = (ulong)(OutputWidth * renderScale * OutputHeight * renderScale * 4);
            if (diagDumpBuffer == VkBuffer.Null)
            {
                var info = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.TransferDst, sharingMode = VkSharingMode.Exclusive };
                if (api.vkCreateBuffer(in info, out diagDumpBuffer) != VkResult.Success)
                    return;
                api.vkGetBufferMemoryRequirements(diagDumpBuffer, out VkMemoryRequirements requirements);
                instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);
                VkMemoryPropertyFlags flags = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
                uint type = uint.MaxValue;
                for (uint i = 0; i < memory.memoryTypeCount; i++)
                    if ((requirements.memoryTypeBits & (1u << (int)i)) != 0 && (memory.memoryTypes[(int)i].propertyFlags & flags) == flags)
                    {
                        type = i;
                        break;
                    }
                var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = type };
                if (type == uint.MaxValue || api.vkAllocateMemory(&allocation, out diagDumpMemory) != VkResult.Success ||
                    api.vkBindBufferMemory(diagDumpBuffer, diagDumpMemory, 0) != VkResult.Success)
                    return;
                void* mapped;
                if (api.vkMapMemory(diagDumpMemory, 0, requirements.size, 0, &mapped) != VkResult.Success)
                    return;
                diagDumpMapped = mapped;
            }
            diagDumpFrame = PresentedFrames;
            diagDumpWidth = width;
            diagDumpHeight = height;
            var region = new VkBufferImageCopy
            {
                bufferRowLength = (uint)width,
                imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                imageExtent = new VkExtent3D((uint)width, (uint)height, 1)
            };
            api.vkCmdCopyImageToBuffer(command, outputImage, VkImageLayout.TransferSrcOptimal, diagDumpBuffer, 1, &region);
            var toHost = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &toHost };
            api.vkCmdPipelineBarrier2(command, &dependency);
            diagDumpRecorded = true;
        }

        // Called after the presentation's submission.
        private void DiagWriteFrameDump()
        {
            if (!diagDumpRecorded)
                return;
            diagDumpRecorded = false;
            api.vkDeviceWaitIdle();
            try
            {
                string root = Path.Combine(Environment.CurrentDirectory, "dumps");
                Directory.CreateDirectory(root);
                using var file = File.Create(Path.Combine(root, $"frame_{diagDumpFrame}.ppm"));
                byte[] header = System.Text.Encoding.ASCII.GetBytes($"P6\n{diagDumpWidth} {diagDumpHeight}\n255\n");
                file.Write(header);
                byte* pixels = (byte*)diagDumpMapped;
                byte[] row = new byte[diagDumpWidth * 3];
                for (int y = 0; y < diagDumpHeight; y++)
                {
                    byte* source = pixels + (long)y * diagDumpWidth * 4;
                    for (int x = 0; x < diagDumpWidth; x++)
                    {
                        row[x * 3] = source[x * 4];
                        row[x * 3 + 1] = source[x * 4 + 1];
                        row[x * 3 + 2] = source[x * 4 + 2];
                    }
                    file.Write(row);
                }
            }
            catch { }
        }
    }
}
