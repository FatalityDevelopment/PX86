using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private void RecordGPU(VkCommandBuffer command, int slot, uint imageIndex)
        {
            // An unprogrammed VI presents a cleared host frame without
            // dispatching stale XFB data from a previous session.
            // Display copies at the internal resolution that make up the whole
            // picture replace the words in main RAM.
            bool native = pendingWidth > 0 && pendingHeight > 0 && (presentRegions.Count == 0 || !presentCovered);
            if (native)
            {
                // vkCmdUpdateBuffer copies the snapshot during recording.
                fixed (uint* source = pendingWords)
                {
                    for (int offset = 0; offset < GPUInputBytes; offset += 65536)
                    {
                        uint bytes = (uint)Math.Min(65536, GPUInputBytes - offset);
                        api.vkCmdUpdateBuffer(command, gpuStateBuffers[slot], (ulong)offset, bytes, (byte*)source + offset);
                    }
                }
                // Rows of a still-pending EFB copy: from its slot, on the GPU.
                if (xfbSlotSequence != 0 && PendingCopyAlive(xfbSlotSequence, out _) && xfbSlotRegions.Count != 0)
                {
                    var order = new VkMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                        srcAccessMask = VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite,
                        dstStageMask = VkPipelineStageFlags2.AllTransfer,
                        dstAccessMask = VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite
                    };
                    var orderDependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &order };
                    api.vkCmdPipelineBarrier2(command, &orderDependency);
                    int count = xfbSlotRegions.Count;
                    VkBufferCopy* regions = stackalloc VkBufferCopy[count];
                    for (int i = 0; i < count; i++)
                        regions[i] = new VkBufferCopy { srcOffset = xfbSlotRegions[i].Source, dstOffset = xfbSlotRegions[i].Target, size = (ulong)xfbSlotRowBytes };
                    api.vkCmdCopyBuffer(command, copyOutput, gpuStateBuffers[slot], (uint)count, regions);
                }
                var inputBarrier = new VkBufferMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllTransfer,
                    srcAccessMask = VkAccessFlags2.TransferWrite,
                    dstStageMask = VkPipelineStageFlags2.ComputeShader,
                    dstAccessMask = VkAccessFlags2.ShaderStorageRead,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    buffer = gpuStateBuffers[slot],
                    offset = 0,
                    size = GPUInputBytes
                };
                var inputDependency = new VkDependencyInfo { bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &inputBarrier };
                api.vkCmdPipelineBarrier2(command, &inputDependency);
                Transition(command, gpuOutput, gpuOutputLayout, VkImageLayout.General,
                    gpuOutputLayout == VkImageLayout.Undefined ? VkPipelineStageFlags2.None : VkPipelineStageFlags2.AllTransfer,
                    gpuOutputLayout == VkImageLayout.Undefined ? VkAccessFlags2.None : VkAccessFlags2.TransferRead,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite);

                api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, gpuPipeline);
                VkDescriptorSet set = gpuSets[slot];
                api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, gpuPipelineLayout, 0, 1, &set, 0, null);
                int* size = stackalloc int[2] { pendingWidth, pendingHeight };
                api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 8, size);
                api.vkCmdDispatch(command, (NativeWidth + 15) / 16, (NativeHeight + 15) / 16, 1);
                Transition(command, gpuOutput, VkImageLayout.General, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
                gpuOutputLayout = VkImageLayout.TransferSrcOptimal;
            }
            // Present waits for acquisition at AllTransfer. Include that stage
            // in the transition's source scope before discarding the old image.
            Transition(command, images[imageIndex], VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.None,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
            var black = new VkClearColorValue();
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            api.vkCmdClearColorImage(command, images[imageIndex], VkImageLayout.TransferDstOptimal, &black, 1, &range);
            Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
            // A field is presented at the console's 4:3 display aspect. Interlaced
            // XFB fields are displayed individually; motion-adaptive deinterlacing
            // and VI filter coefficients are not part of this initial scanout path.
            graphics.FitPicture(pendingWidth, pendingHeight, Math.Max(pendingWidth, pendingHeight * 4 / 3), Math.Max(pendingWidth, pendingHeight * 4 / 3) * 3 / 4);
            int outputWidth = Math.Min(width, height * 4 / 3);
            int outputHeight = Math.Min(height, width * 3 / 4);
            int x = (width - outputWidth) / 2;
            int y = (height - outputHeight) / 2;
            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = new VkOffset3D(0, 0, 0),
                SourceEnd = new VkOffset3D(Math.Max(1, pendingWidth), Math.Max(1, pendingHeight), 1),
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                DestinationStart = new VkOffset3D(x, y, 0),
                DestinationEnd = new VkOffset3D(x + outputWidth, y + outputHeight, 1)
            };
            if (native)
                api.vkCmdBlitImage(command, gpuOutput, VkImageLayout.TransferSrcOptimal,
                    images[imageIndex], VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region, VkFilter.Nearest);
            if (pendingWidth > 0 && presentRegions.Count != 0)
                RecordPresentRegions(command, images[imageIndex], x, y, outputWidth, outputHeight);
            if (gameplayCapture.TryPresent(command, slot, images[imageIndex])) return;
            Transition(command, images[imageIndex], VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.None, VkAccessFlags2.None);
        }
    }
}
