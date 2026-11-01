using Vortice.Vulkan;

namespace PX86.NESEmulator.HWController
{
    public sealed unsafe partial class PPUVulkan
    {
        private void RecordLines(VkCommandBuffer command)
        {
            // The device buffer persists across frames. Transfer only words changed
            // by the emulated bus, in order before the scanline that consumes them.
            uint* values = stackalloc uint[16384];
            int position = 0;
            while (position < activeCommandCount)
            {
                PPU.GPUCommand next = activeCommands[position++];
                var beforeWrite = new VkMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.AllCommands,
                    srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                    dstStageMask = VkPipelineStageFlags2.AllTransfer,
                    dstAccessMask = VkAccessFlags2.TransferWrite
                };
                var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &beforeWrite };
                if (next.Address == uint.MaxValue)
                {
                    api.vkCmdPipelineBarrier2(command, &dependency);
                    api.vkCmdFillBuffer(command, gpuStateBuffers[0], 0, GPUInputBytes, 0);
                }
                else if (next.Address < GPUInputBytes)
                {
                    int count = 1;
                    values[0] = next.Value;
                    while (position < activeCommandCount && count < 16384
                        && activeCommands[position].Address == next.Address + count * 4)
                        values[count++] = activeCommands[position++].Value;
                    api.vkCmdPipelineBarrier2(command, &dependency);
                    api.vkCmdUpdateBuffer(command, gpuStateBuffers[0], next.Address, (ulong)(count * 4), values);
                }
                else
                {
                    var beforeDraw = new VkMemoryBarrier2
                    {
                        srcStageMask = VkPipelineStageFlags2.AllTransfer | VkPipelineStageFlags2.ComputeShader,
                        srcAccessMask = VkAccessFlags2.TransferWrite | VkAccessFlags2.ShaderStorageWrite,
                        dstStageMask = VkPipelineStageFlags2.ComputeShader,
                        dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
                    };
                    dependency.pMemoryBarriers = &beforeDraw;
                    api.vkCmdPipelineBarrier2(command, &dependency);
                    uint* span = stackalloc uint[3];
                    span[0] = next.Value & 0xFFFF;
                    span[1] = next.Address & 0x3FF;
                    span[2] = next.Value >> 16;
                    api.vkCmdPushConstants(command, gpuPipelineLayout, VkShaderStageFlags.Compute, 0, 12, span);
                    api.vkCmdDispatch(command, (span[2] - span[1] + 15) / 16, 1, 1);
                }
            }
            activeCommandCount = 0;
        }
    }
}

