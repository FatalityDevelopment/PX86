using Vortice.Vulkan;

namespace PX86.SEGASaturnEmulator.GPU
{
    public sealed unsafe partial class SaturnVulkan
    {
        private void RecordScanout(VkCommandBuffer command)
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer,
                dstAccessMask = VkAccessFlags2.TransferWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (active.Reset)
            {
                api.vkCmdFillBuffer(command, gpuStateBuffers[0], 0, (ulong)GPUInputBytes, 0);
                if (Enhanced) api.vkCmdFillBuffer(command, scaledFramebuffer, 0, scaledFramebufferBytes, 0);
                scaledFramebufferSeed = false;
                api.vkCmdPipelineBarrier2(command, &dependency);
            }
            SeedScaledFramebuffer(command);
            Array.Sort(active.Indices, 0, active.Count);
            int position = 0;
            uint* values = stackalloc uint[16384];
            while (position < active.Count)
            {
                int index = active.Indices[position++];
                int count = 1;
                values[0] = active.Values[index];
                while (position < active.Count && count < 16384 && active.Indices[position] == index + count)
                    values[count++] = active.Values[active.Indices[position++]];
                api.vkCmdUpdateBuffer(command, gpuStateBuffers[0], (ulong)index * 4, (ulong)count * 4, values);
            }
            active.Clear();
            barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            api.vkCmdPipelineBarrier2(command, &dependency);
            uint* constants = stackalloc uint[7];
            constants[0] = (uint)activeFrameWidth;
            constants[1] = (uint)activeFrameHeight;
            constants[2] = 0;
            constants[3] = (uint)scaleNumerator;
            constants[4] = (uint)scaleDenominator;
            constants[5] = (uint)ScanoutWidth;
            constants[6] = (uint)ScanoutHeight;
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 28, constants);
            api.vkCmdDispatch(command, ((uint)ScanoutWidth + 15) / 16, ((uint)ScanoutHeight + 15) / 16, 1);
        }
    }
}
