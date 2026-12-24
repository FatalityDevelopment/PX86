using PX86.N64Emulator.Memory;
using Vortice.Vulkan;

namespace PX86.N64Emulator.HWController
{
    // The enhanced images have a sample for every halfword of RDRAM, of which a game draws a
    // small part. Where the device can bind an image piece by piece, only the rows of blocks
    // that draws have reached have memory; the others read as zero, "nothing drawn here", as
    // cleared memory does.
    public sealed unsafe partial class RDPVulkan
    {
        private bool sparseImages;
        private bool enhancedSparse;
        private uint enhancedSide, enhancedRows;
        private uint blockWidth, blockHeight;
        private ulong blockBytes;
        // Rows of blocks in one layer, and which of all layers' have memory (one allocation
        // holds a row of both images).
        private uint blockRows;
        private bool[] blockRowBacked = [];
        private readonly System.Collections.Generic.List<VkDeviceMemory> blockMemory = [];
        private readonly System.Collections.Generic.List<uint> newBlockRows = [];
        private uint enhancedMemoryType;
        private VkBufferImageCopy[] blockClears = [];
        private VkBuffer zeroBuffer;
        private VkDeviceMemory zeroMemory;
        // The current batch's binding: its submission waits for it on the GPU.
        private readonly VkSemaphore[] bindSemaphores = new VkSemaphore[CommandSlots];
        private bool bindPending;

        // Whether the image can be backed row by row; its blocks' size and memory when it can.
        private bool SparseLayout(VkImage image, in VkMemoryRequirements requirements)
        {
            uint count = 0;
            api.vkGetImageSparseMemoryRequirements(image, &count, null);
            if (count != 1)
                return false;
            VkSparseImageMemoryRequirements layout;
            api.vkGetImageSparseMemoryRequirements(image, &count, &layout);
            VkExtent3D block = layout.formatProperties.imageGranularity;
            if (layout.formatProperties.aspectMask != VkImageAspectFlags.Color || layout.imageMipTailFirstLod == 0 ||
                block.width == 0 || block.height == 0 || requirements.alignment < (ulong)block.width * block.height * sizeof(uint))
                return false;
            blockWidth = block.width;
            blockHeight = block.height;
            blockBytes = requirements.alignment;
            blockRows = (enhancedRows + blockHeight - 1) / blockHeight;
            blockRowBacked = new bool[blockRows * enhancedLayers];
            return true;
        }

        private int CreateBlockClear(in VkPhysicalDeviceMemoryProperties memory)
        {
            if (zeroBuffer == VkBuffer.Null &&
                CreateDeviceBuffer(memory, (ulong)blockWidth * blockHeight * sizeof(uint),
                    VkBufferUsageFlags.TransferSrc | VkBufferUsageFlags.TransferDst, out zeroBuffer, out zeroMemory, "block clear") < 0)
                return -2;
            for (int i = 0; i < CommandSlots; i++)
            {
                if (bindSemaphores[i] != VkSemaphore.Null || api.vkCreateSemaphore(out bindSemaphores[i]) == VkResult.Success)
                    continue;
                ErrorContext = "N64 enhanced memory semaphore creation failed.";
                return -2;
            }
            return 0;
        }

        // Before a batch: memory for every row of blocks its draws may write, zeroed as the
        // rest of the image reads. Games reach a framebuffer for the first time rarely.
        private void BackEnhancedImages(int regionCount)
        {
            if (!enhancedSparse || renderScale == 1)
                return;
            newBlockRows.Clear();
            ulong samples = (ulong)(renderScale * renderScale);
            ulong rowSamples = (ulong)enhancedSide * blockHeight;
            ulong layerSamples = (ulong)enhancedSide * enhancedRows;
            for (int r = 0; r < regionCount; r++)
            {
                ulong first = (rdramWritebackRegions[r].srcOffset >> 1) * samples;
                ulong last = ((rdramWritebackRegions[r].srcOffset + rdramWritebackRegions[r].size + 1) >> 1) * samples - 1;
                uint row = (uint)(first / layerSamples * blockRows + first % layerSamples / rowSamples);
                uint end = (uint)(last / layerSamples * blockRows + last % layerSamples / rowSamples);
                for (end = Math.Min(end, (uint)blockRowBacked.Length - 1); row <= end; row++)
                {
                    if (blockRowBacked[row])
                        continue;
                    blockRowBacked[row] = true;
                    newBlockRows.Add(row);
                }
            }
            if (newBlockRows.Count != 0)
                BindNewBlockRows();
        }

        private void BindNewBlockRows()
        {
            int count = newBlockRows.Count;
            uint columns = (enhancedSide + blockWidth - 1) / blockWidth;
            ulong rowBytes = columns * blockBytes;
            var binds = new VkSparseImageMemoryBind[count * 2];
            var allocation = new VkMemoryAllocateInfo { allocationSize = rowBytes * 2 * (ulong)count, memoryTypeIndex = enhancedMemoryType };
            VkResult result = api.vkAllocateMemory(&allocation, out VkDeviceMemory memory);
            if (result == VkResult.Success)
            {
                blockMemory.Add(memory);
                for (int i = 0; i < count * 2; i++)
                {
                    uint row = newBlockRows[i / 2];
                    uint y = row % blockRows * blockHeight;
                    binds[(i & 1) * count + i / 2] = new VkSparseImageMemoryBind
                    {
                        subresource = new VkImageSubresource { aspectMask = VkImageAspectFlags.Color, arrayLayer = row / blockRows },
                        offset = new VkOffset3D(0, (int)y, 0),
                        extent = new VkExtent3D(enhancedSide, Math.Min(blockHeight, enhancedRows - y), 1),
                        memory = memory, memoryOffset = rowBytes * (ulong)i
                    };
                }
                // No earlier batch may still read these rows as unbacked.
                if (lastFence != VkFence.Null)
                    result = api.vkWaitForFences(lastFence, true, ulong.MaxValue);
                fixed (VkSparseImageMemoryBind* bind = binds)
                {
                    var images = stackalloc VkSparseImageMemoryBindInfo[2];
                    images[0] = new VkSparseImageMemoryBindInfo { image = enhancedImage, bindCount = (uint)count, pBinds = bind };
                    images[1] = new VkSparseImageMemoryBindInfo { image = enhancedDepthImage, bindCount = (uint)count, pBinds = bind + count };
                    VkSemaphore bound = bindSemaphores[slot];
                    var info = new VkBindSparseInfo
                    {
                        imageBindCount = 2, pImageBinds = images,
                        signalSemaphoreCount = 1, pSignalSemaphores = &bound
                    };
                    if (result == VkResult.Success)
                        result = api.vkQueueBindSparse(queue, 1, &info, VkFence.Null);
                    bindPending = result == VkResult.Success;
                }
            }
            if (result != VkResult.Success)
            {
                // Draws there keep their native result, which RDRAM holds.
                ConsoleOutput.PrintLine(ConsoleColor.Red, $"N64 enhanced image memory failed: {result}.");
                return;
            }

            EnsureEnhancedReady();
            api.vkCmdFillBuffer(command, zeroBuffer, 0, (ulong)blockWidth * blockHeight * sizeof(uint), 0);
            var filled = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = VkAccessFlags2.TransferRead
            };
            var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &filled };
            api.vkCmdPipelineBarrier2(command, &dependency);
            if (blockClears.Length != columns)
                blockClears = new VkBufferImageCopy[columns];
            foreach (uint row in newBlockRows)
            {
                uint y = row % blockRows * blockHeight;
                for (uint column = 0; column < columns; column++)
                    blockClears[column] = new VkBufferImageCopy
                    {
                        bufferRowLength = blockWidth,
                        imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, row / blockRows, 1),
                        imageOffset = new VkOffset3D((int)(column * blockWidth), (int)y, 0),
                        imageExtent = new VkExtent3D(Math.Min(blockWidth, enhancedSide - column * blockWidth),
                            Math.Min(blockHeight, enhancedRows - y), 1)
                    };
                fixed (VkBufferImageCopy* clears = blockClears)
                {
                    api.vkCmdCopyBufferToImage(command, zeroBuffer, enhancedImage, VkImageLayout.General, columns, clears);
                    api.vkCmdCopyBufferToImage(command, zeroBuffer, enhancedDepthImage, VkImageLayout.General, columns, clears);
                }
            }
        }

        // After the images are gone.
        private void ReleaseBlockRows()
        {
            foreach (VkDeviceMemory memory in blockMemory)
                api.vkFreeMemory(memory);
            blockMemory.Clear();
            blockRowBacked = [];
            enhancedSparse = false;
        }

        private void ReleaseBlockClear()
        {
            if (zeroBuffer != VkBuffer.Null) api.vkDestroyBuffer(zeroBuffer);
            if (zeroMemory != VkDeviceMemory.Null) api.vkFreeMemory(zeroMemory);
            for (int i = 0; i < CommandSlots; i++)
            {
                if (bindSemaphores[i] != VkSemaphore.Null) api.vkDestroySemaphore(bindSemaphores[i]);
                bindSemaphores[i] = VkSemaphore.Null;
            }
            zeroBuffer = VkBuffer.Null;
            zeroMemory = VkDeviceMemory.Null;
        }
    }
}
