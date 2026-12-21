using Vortice.Vulkan;

namespace PX86.SEGADreamcastEmulator.PVR
{
    public sealed unsafe partial class DreamcastVulkan
    {
        private void RecordScanout(VkCommandBuffer command)
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
            uint* constants = stackalloc uint[7];
            constants[0] = (uint)activeFrameWidth;
            constants[1] = (uint)activeFrameHeight;
            constants[2] = 0;
            constants[3] = 1;
            constants[4] = 1;
            constants[5] = (uint)ScanoutWidth;
            constants[6] = (uint)ScanoutHeight;
            api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 28, constants);
            api.vkCmdDispatch(command, ((uint)ScanoutWidth + 15) / 16, ((uint)ScanoutHeight + 15) / 16, 1);
        }
    }
}
