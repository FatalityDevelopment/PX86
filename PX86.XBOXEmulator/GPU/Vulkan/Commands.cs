using System.Runtime.InteropServices;
using PX86.XBOXEmulator.HWController;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct BlitRegion
        {
            public VkImageSubresourceLayers Source;
            public VkOffset3D SourceStart, SourceEnd;
            public VkImageSubresourceLayers Destination;
            public VkOffset3D DestinationStart, DestinationEnd;
        }
        private void RecordGPU(VkCommandBuffer command, int slot, uint imageIndex)
        {
            recordedColorRevision = 0;
            recordedResidentChanged = false;
            VkImage target = images[imageIndex];
            Transition(command, target, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.None, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
            var black = new VkClearColorValue();
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1);
            api.vkCmdClearColorImage(command, target, VkImageLayout.TransferDstOptimal, &black, 1, &range);
            if (frame.Width == 0)
            {
                if (gameplayCapture.TryPresent(command, slot, target)) return;
                Transition(command, target, VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.None, VkAccessFlags2.None);
                return;
            }
            VkImage source;
            VkOffset3D sourceStart, sourceEnd;
            bool enhancedScanout = RetainedScanout(command, out source, out sourceStart, out sourceEnd);
            if (enhancedScanout && recordedColorRevision != 0)
            {
                recordedResidentChanged = recordedColorRevision != presentedColorRevision ||
                    frame.Address != presentedColorScanout.Address || frame.Pitch != presentedColorScanout.Pitch ||
                    frame.Width != presentedColorScanout.Width || frame.Height != presentedColorScanout.Height ||
                    frame.BytesPerPixel != presentedColorScanout.BytesPerPixel;
            }
            else
            {
                // Native scanout only: compare the actual source before copying.
                // Resident scanout is identified by the attachment revision instead.
                // Another address is another picture, also when it looks like the last one.
                MemoryBarrier(command, VkPipelineStageFlags2.Host | VkPipelineStageFlags2.AllCommands,
                    VkAccessFlags2.HostWrite | VkAccessFlags2.MemoryWrite, VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer,
                    VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferRead | VkAccessFlags2.TransferWrite);
                api.vkCmdFillBuffer(command, scanoutFlags, (ulong)slot * 4, 4, 0);
                MemoryBarrier(command, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                    VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
                var parameters = new NV2A.SurfaceTransfer
                {
                    Operation = 13, Width = (uint)frame.Width, Height = (uint)frame.Height,
                    Mask = !scanoutCompared || lastComparedScanout.Address != frame.Address || lastComparedScanout.Width != frame.Width ||
                        lastComparedScanout.Height != frame.Height || lastComparedScanout.BytesPerPixel != frame.BytesPerPixel ? 1u : 0u,
                    Alpha = (uint)slot,
                    Source = new NV2A.Surface { Address = frame.Address, Pitch = (uint)frame.Pitch, Bytes = (uint)frame.BytesPerPixel }
                };
                api.vkCmdBindPipeline(command, VkPipelineBindPoint.Compute, scanoutComparePipeline);
                VkDescriptorSet set = surfaceSet;
                api.vkCmdBindDescriptorSets(command, VkPipelineBindPoint.Compute, surfacePipelineLayout, 0, 1, &set, 0, null);
                api.vkCmdPushConstants(command, surfacePipelineLayout, VkShaderStageFlags.Compute | VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment, 0, (uint)sizeof(NV2A.SurfaceTransfer), &parameters);
                api.vkCmdDispatch(command, (parameters.Width + 7) / 8, (parameters.Height + 7) / 8, 1);
                MemoryBarrier(command, VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                    VkPipelineStageFlags2.Host | VkPipelineStageFlags2.ComputeShader,
                    VkAccessFlags2.HostRead | VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            }
            if (!enhancedScanout)
            {
                RecordScanoutExtent((uint)frame.Width, (uint)frame.Height, false);
                sourceStart = new VkOffset3D(0, 0, 0);
                sourceEnd = new VkOffset3D(frame.Width, frame.Height, 1);
                source = scanoutImages[slot];
                Transition(command, source, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
                var copy = new VkBufferImageCopy
                {
                    bufferOffset = frame.Address,
                    bufferRowLength = (uint)(frame.Pitch / frame.BytesPerPixel),
                    imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    imageExtent = new VkExtent3D((uint)frame.Width, (uint)frame.Height, 1)
                };
                api.vkCmdCopyBufferToImage(command, surfaceBuffer, source, VkImageLayout.TransferDstOptimal, 1, &copy);
                Transition(command, source, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            }
            Transition(command, target, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
            graphics.FitPicture(frame.Width, frame.Height, frame.Width, frame.Height);
            int outputWidth = Math.Max(1, Math.Min(width, (int)((long)height * frame.Width / frame.Height)));
            int outputHeight = Math.Max(1, Math.Min(height, (int)((long)width * frame.Height / frame.Width)));
            int x = (width - outputWidth) / 2, y = (height - outputHeight) / 2;
            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                SourceStart = sourceStart, SourceEnd = sourceEnd,
                Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                DestinationStart = new VkOffset3D(x, y, 0), DestinationEnd = new VkOffset3D(x + outputWidth, y + outputHeight, 1)
            };
            api.vkCmdBlitImage(command, source, VkImageLayout.TransferSrcOptimal, target, VkImageLayout.TransferDstOptimal, 1, (VkImageBlit*)&region, enhancedScanout && kelvinColorLinearFilter ? VkFilter.Linear : VkFilter.Nearest);
            if (enhancedScanout) RestoreEnhancedScanout(command, source);
            if (gameplayCapture.TryPresent(command, slot, target)) return;
            Transition(command, target, VkImageLayout.TransferDstOptimal, VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.None, VkAccessFlags2.None);
        }
    }
}
