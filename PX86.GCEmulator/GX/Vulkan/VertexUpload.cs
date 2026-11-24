using PX86.GCEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // The GPU owns an address-identical RAM mirror for each in-flight draw batch.
        // Only pages potentially accessed by a draw's indexed arrays are synchronized.
        // Draw commands already recorded in this batch must retain their old RAM view:
        // transfer barriers order later mirror updates after those shader reads.
        private readonly ulong[,] vertexPageVersions = new ulong[DrawBatches, RAM.GX_RAM_PAGE_COUNT];
        private readonly bool[,] vertexPageValid = new bool[DrawBatches, RAM.GX_RAM_PAGE_COUNT];

        // Every CPU-written upload range has a unique offset within its batch.
        // Recording multiple copies from the same mutable staging address would
        // cause all copies to read its final contents at GPU execution time.
        // Staging storage is recycled only after the batch's completion fence.
        private readonly int[] vertexStagingUsed = new int[DrawBatches];
        private readonly bool[] vertexRangeChecked = new bool[DrawBatches];
        private readonly ulong[] vertexRangeRevision = new ulong[DrawBatches];
        private readonly ulong[] vertexRangeEpoch = new ulong[DrawBatches];
        private readonly int[] vertexRangeSlot = new int[DrawBatches];
        // Decode indexed-array bounds once per CP layout revision, not per draw.
        private readonly bool[] vertexLayoutRangeValid = new bool[8];
        private readonly ulong[] vertexLayoutRangeRevision = new ulong[8];
        private readonly int[] vertexLayoutRangeCount = new int[8];
        private readonly int[,] vertexLayoutFirstPage = new int[8, 23];
        private readonly int[,] vertexLayoutLastPage = new int[8, 23];

        private void RememberVertexRange(int batch, int slot)
        {
            vertexRangeChecked[batch] = true;
            vertexRangeRevision[batch] = HWController.CP.VertexArrayRevision;
            vertexRangeEpoch[batch] = RAM.GX_RAM_WRITE_EPOCH;
            vertexRangeSlot[batch] = slot;
        }

        // A draw may index any of 256 or 65536 entries. Conservatively cover
        // that array's address range; never read each guest vertex index on CPU.
        private int UploadVertexArrays(uint* registers, int slot)
        {
            int batch = drawBatch;
            // CP layouts change only on CP register writes or state restore;
            // guest RAM can change only across CPU slices or DMA write stamps.
            // After one successful check, the same layout in the same RAM epoch
            // needs no page traversal, copy, or Vulkan synchronization.
            if (vertexRangeChecked[batch] && vertexRangeSlot[batch] == slot &&
                vertexRangeRevision[batch] == HWController.CP.VertexArrayRevision &&
                vertexRangeEpoch[batch] == RAM.GX_RAM_WRITE_EPOCH)
                return 0;

            ulong revision = HWController.CP.VertexArrayRevision;
            if (!vertexLayoutRangeValid[slot] || vertexLayoutRangeRevision[slot] != revision)
            {
                uint attributeCount = registers[0x1181];
                if (attributeCount > 23)
                {
                    ErrorContext = "GX vertex layout has more than 23 attributes.";
                    return -2;
                }
                int* firstPages = stackalloc int[23];
                int* lastPages = stackalloc int[23];
                int count = 0;
                for (uint attribute = 0; attribute < attributeCount; attribute++)
                {
                    uint* descriptor = registers + 0x1190 + (int)attribute * 10;
                    uint mode = descriptor[6];
                    if (mode == 1) continue;
                    if (mode is not (2 or 3) || descriptor[0] + mode - 1 > RAM.GX_VERTEX_RECORD_BYTES)
                    {
                        ErrorContext = "GX indexed vertex attribute has an invalid FIFO index.";
                        return -2;
                    }
                    // 8-bit and 16-bit indices cover a fixed maximum source span.
                    // The GPU interprets individual indices; this bounds its RAM mirror.
                    ulong start = (ulong)descriptor[7] + descriptor[9];
                    ulong last = start + (mode == 2 ? 255UL : 65535UL) * descriptor[8]
                        + Math.Max(1u, descriptor[5]) - 1UL;
                    int first, end;
                    if (start > uint.MaxValue || last > uint.MaxValue)
                    {
                        first = 0;
                        end = RAM.GX_RAM_PAGE_COUNT - 1;
                    }
                    else
                    {
                        if (start >= RAM.SIZE_MAIN_RAM) continue;
                        first = (int)(start / RAM.GX_RAM_PAGE_SIZE);
                        end = (int)(Math.Min(last, RAM.SIZE_MAIN_RAM - 1UL) / RAM.GX_RAM_PAGE_SIZE);
                    }
                    int position = count++;
                    while (position > 0 && firstPages[position - 1] > first)
                    {
                        firstPages[position] = firstPages[position - 1];
                        lastPages[position] = lastPages[position - 1];
                        position--;
                    }
                    firstPages[position] = first;
                    lastPages[position] = end;
                }
                int combined = 0;
                for (int i = 0; i < count; i++)
                {
                    if (combined != 0 && firstPages[i] <= lastPages[combined - 1] + 1)
                    {
                        if (lastPages[i] > lastPages[combined - 1])
                            lastPages[combined - 1] = lastPages[i];
                    }
                    else
                    {
                        firstPages[combined] = firstPages[i];
                        lastPages[combined] = lastPages[i];
                        combined++;
                    }
                }
                vertexLayoutRangeCount[slot] = combined;
                for (int i = 0; i < combined; i++)
                {
                    vertexLayoutFirstPage[slot, i] = firstPages[i];
                    vertexLayoutLastPage[slot, i] = lastPages[i];
                }
                vertexLayoutRangeRevision[slot] = revision;
                vertexLayoutRangeValid[slot] = true;
            }
            int merged = vertexLayoutRangeCount[slot];
            if (merged == 0)
            {
                RememberVertexRange(batch, slot);
                return 0;
            }

            int requiredPages = 0;
            for (int i = 0; i < merged; i++)
            for (int page = vertexLayoutFirstPage[slot, i]; page <= vertexLayoutLastPage[slot, i]; page++)
                if (!vertexPageValid[batch, page] ||
                    vertexPageVersions[batch, page] != RAM.GX_RAM_PAGE_STAMP[page])
                    requiredPages++;
            if (requiredPages == 0)
            {
                RememberVertexRange(batch, slot);
                return 0;
            }

            if (SystemMetrics.Enabled) SystemMetrics.GxUploadedVertexPages += (ulong)requiredPages;

            // No upload bytes recorded for this batch can be reused until its
            // fence signals. Let Draw() submit and retry in the next slot.
            if ((long)vertexStagingUsed[batch] + (long)requiredPages * RAM.GX_RAM_PAGE_SIZE > ArrayBufferBytes)
                return 1;

            EndDrawRendering();
            if (!drawCommandsOpen)
            {
                VkResult begin = api.vkBeginCommandBuffer(drawCommand, VkCommandBufferUsageFlags.OneTimeSubmit);
                if (begin != VkResult.Success)
                {
                    ErrorContext = $"GX indexed RAM command begin: {begin}.";
                    return -2;
                }
                drawCommandsOpen = true;
            }
            // Previous indexed draws may have read the pages we're updating.
            // The barrier orders their vertex reads before these GPU copies.
            // Host writes to append-only staging become visible to transfers.
            VkBufferMemoryBarrier2* before = stackalloc VkBufferMemoryBarrier2[2];
            before[0] = new VkBufferMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer,
                dstAccessMask = VkAccessFlags2.TransferWrite,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                buffer = drawBuffers[5], offset = 0, size = RAM.SIZE_MAIN_RAM
            };
            before[1] = new VkBufferMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Host,
                srcAccessMask = VkAccessFlags2.HostWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer,
                dstAccessMask = VkAccessFlags2.TransferRead,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                buffer = drawBuffers[4], offset = (ulong)vertexStagingUsed[batch],
                size = (ulong)requiredPages * RAM.GX_RAM_PAGE_SIZE
            };
            var beforeDependency = new VkDependencyInfo
            {
                bufferMemoryBarrierCount = 2, pBufferMemoryBarriers = before
            };
            api.vkCmdPipelineBarrier2(drawCommand, &beforeDependency);

            int used = vertexStagingUsed[batch];
            int startPage = -1, startUpload = 0, previousPage = -1;
            fixed (uint* source = RAM.MAIN_RAM)
            {
                for (int i = 0; i < merged; i++)
                for (int page = vertexLayoutFirstPage[slot, i]; page <= vertexLayoutLastPage[slot, i]; page++)
                {
                    ulong version = RAM.GX_RAM_PAGE_STAMP[page];
                    if (vertexPageValid[batch, page] && vertexPageVersions[batch, page] == version)
                        continue;

                    if (startPage >= 0 && page != previousPage + 1)
                    {
                        var region = new VkBufferCopy
                        {
                            srcOffset = (ulong)startUpload,
                            dstOffset = (ulong)startPage * RAM.GX_RAM_PAGE_SIZE,
                            size = (ulong)(previousPage - startPage + 1) * RAM.GX_RAM_PAGE_SIZE
                        };
                        api.vkCmdCopyBuffer(drawCommand, drawBuffers[4], drawBuffers[5], 1, &region);
                        startPage = -1;
                    }
                    if (startPage < 0)
                    {
                        startPage = page;
                        startUpload = used;
                    }
                    int address = page * RAM.GX_RAM_PAGE_SIZE;
                    Buffer.MemoryCopy((byte*)source + address, (byte*)drawMapped[4] + used,
                        RAM.GX_RAM_PAGE_SIZE, RAM.GX_RAM_PAGE_SIZE);
                    used += RAM.GX_RAM_PAGE_SIZE;
                    previousPage = page;
                    vertexPageVersions[batch, page] = version;
                    vertexPageValid[batch, page] = true;
                }
            }
            if (startPage >= 0)
            {
                var region = new VkBufferCopy
                {
                    srcOffset = (ulong)startUpload,
                    dstOffset = (ulong)startPage * RAM.GX_RAM_PAGE_SIZE,
                    size = (ulong)(previousPage - startPage + 1) * RAM.GX_RAM_PAGE_SIZE
                };
                api.vkCmdCopyBuffer(drawCommand, drawBuffers[4], drawBuffers[5], 1, &region);
            }
            vertexStagingUsed[batch] = used;
            var after = new VkBufferMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.VertexShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                buffer = drawBuffers[5], offset = 0, size = RAM.SIZE_MAIN_RAM
            };
            var afterDependency = new VkDependencyInfo
            {
                bufferMemoryBarrierCount = 1, pBufferMemoryBarriers = &after
            };
            api.vkCmdPipelineBarrier2(drawCommand, &afterDependency);
            RememberVertexRange(batch, slot);
            return 0;
        }
    }
}
