using Vortice.Vulkan;

namespace PX86
{
    public sealed unsafe partial class VulkanScanout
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
                api.vkCmdPipelineBarrier2(command, &dependency);
            }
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
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            api.vkCmdPipelineBarrier2(command, &dependency);
            uint* constants = stackalloc uint[3];
            constants[0] = (uint)activeFrameWidth;
            constants[1] = (uint)activeFrameHeight;
            constants[2] = 0;
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 12, constants);
            api.vkCmdDispatch(command, ((uint)activeFrameWidth + 15) / 16, ((uint)activeFrameHeight + 15) / 16, 1);
        }
    }
}
