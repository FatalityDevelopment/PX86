using System.Numerics;
using PX86.GCEmulator.Memory;

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        // Host metadata for indexed-array snapshots in each in-flight batch.
        // Guest page stamps identify changed sources; queued draws retain their
        // immutable payload and page-map root until the batch fence completes.
        private readonly ulong[,] vertexPageVersions = new ulong[DrawBatches, RAM.GX_RAM_PAGE_COUNT];
        private readonly bool[,] vertexPageValid = new bool[DrawBatches, RAM.GX_RAM_PAGE_COUNT];

        // Append-only source bytes in mapped buffer 4. Offsets are recycled only
        // after completion, so updates need no transfers or rendering barriers.
        private readonly int[] vertexArrayUsed = new int[DrawBatches];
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

        private readonly int[] vertexUploadPages = new int[RAM.GX_RAM_PAGE_COUNT];

        // Buffer 5 stores immutable two-level page maps, addressed in uint words.
        // Copy only changed 64-page leaves and the 96-entry root. An older state
        // slot keeps its own root and therefore its original source versions.
        private readonly uint[,] vertexPageOffsets = new uint[DrawBatches, RAM.GX_RAM_PAGE_COUNT];
        private readonly uint[,] vertexMapBlocks = new uint[DrawBatches, RAM.GX_RAM_PAGE_COUNT / 64];
        private readonly uint[] vertexMapRoot = new uint[DrawBatches];
        private readonly int[] vertexMapUsed = new int[DrawBatches];

        // Cover the index spans captured by CP, merging overlapping array ranges
        // once per layout revision. Attribute conversion remains on the GPU.
        private int UploadVertexArrays(int slot)
        {
            int batch = drawBatch;
            // CP revises layouts on register writes, index-span growth or restore;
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
                uint attributeCount = (uint)HWController.CP.vertexFormats[slot].Count;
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
                    ref HWController.CP.VertexAttribute op = ref HWController.CP.vertexAttributes[slot * 23 + (int)attribute];
                    uint mode = (uint)op.Mode;
                    if (mode == 1) continue;
                    if (mode is not (2 or 3) || (uint)op.Input + mode - 1 > RAM.GX_VERTEX_RECORD_BYTES)
                    {
                        ErrorContext = "GX indexed vertex attribute has an invalid FIFO index.";
                        return -2;
                    }
                    // The captured maximum bounds each array in 256-entry spans.
                    // Include the full attribute and preserve uint address wrapping.
                    ulong start = (ulong)RAM.GX_CP_REGS[0xA0 + op.Array] + (uint)op.ArrayOffset;
                    ulong last = start + (ulong)op.MaxIndex * RAM.GX_CP_REGS[0xB0 + op.Array]
                        + Math.Max(1u, (uint)op.Bytes) - 1UL;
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
                vertexRangeChecked[batch] = true;
                vertexRangeRevision[batch] = HWController.CP.VertexArrayRevision;
                vertexRangeEpoch[batch] = RAM.GX_RAM_WRITE_EPOCH;
                vertexRangeSlot[batch] = slot;
                return 0;
            }

            // A single draw can span all of RAM. When starting an
            // empty batch, make room for its full range before scanning.
            if (drawSlot == 0 && vertexArrayUsed[batch] != 0)
            {
                int pages = 0;
                for (int i = 0; i < merged; i++)
                    pages += vertexLayoutLastPage[slot, i] - vertexLayoutFirstPage[slot, i] + 1;
                if (pages * RAM.GX_RAM_PAGE_SIZE > ArrayBufferBytes - vertexArrayUsed[batch])
                {
                    vertexArrayUsed[batch] = vertexMapUsed[batch] = 0;
                    Array.Clear(vertexPageValid, batch * RAM.GX_RAM_PAGE_COUNT, RAM.GX_RAM_PAGE_COUNT);
                }
            }
            int requiredPages = 0;
            ulong changedLow = 0, changedHigh = 0;
            for (int i = 0; i < merged; i++)
            for (int page = vertexLayoutFirstPage[slot, i]; page <= vertexLayoutLastPage[slot, i]; page++)
                if (!vertexPageValid[batch, page] ||
                    vertexPageVersions[batch, page] != RAM.GX_RAM_PAGE_STAMP[page])
                {
                    vertexUploadPages[requiredPages++] = page;
                    int block = page >> 6;
                    if (block < 64) changedLow |= 1UL << block;
                    else changedHigh |= 1UL << (block - 64);
                }
            if (requiredPages == 0)
            {
                vertexRangeChecked[batch] = true;
                vertexRangeRevision[batch] = HWController.CP.VertexArrayRevision;
                vertexRangeEpoch[batch] = RAM.GX_RAM_WRITE_EPOCH;
                vertexRangeSlot[batch] = slot;
                return 0;
            }

            int mapWords = RAM.GX_RAM_PAGE_COUNT / 64 +
                (BitOperations.PopCount(changedLow) + BitOperations.PopCount(changedHigh)) * 64;
            if ((long)vertexArrayUsed[batch] + (long)requiredPages * RAM.GX_RAM_PAGE_SIZE > ArrayBufferBytes ||
                vertexMapUsed[batch] + mapWords > ArrayBufferBytes / 4) return 1;
            long started = SystemMetrics.Enabled ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
            int used = vertexArrayUsed[batch];
            uint* source = RAM.MAIN_RAM;
            for (int i = 0; i < requiredPages; i++)
            {
                int page = vertexUploadPages[i];
                RAM.ResolveGpuWrites((uint)page * RAM.GX_RAM_PAGE_SIZE, RAM.GX_RAM_PAGE_SIZE);
                Buffer.MemoryCopy((byte*)source + page * RAM.GX_RAM_PAGE_SIZE,
                    (byte*)drawMapped[4] + used, RAM.GX_RAM_PAGE_SIZE, RAM.GX_RAM_PAGE_SIZE);
                vertexPageOffsets[batch, page] = (uint)used / 4;
                used += RAM.GX_RAM_PAGE_SIZE;
                vertexPageVersions[batch, page] = RAM.GX_RAM_PAGE_STAMP[page];
                vertexPageValid[batch, page] = true;
            }
            int mapUsed = vertexMapUsed[batch];
            for (int half = 0; half < 2; half++)
            {
                ulong changed = half == 0 ? changedLow : changedHigh;
                while (changed != 0)
                {
                    int block = half * 64 + BitOperations.TrailingZeroCount(changed);
                    changed &= changed - 1;
                    fixed (uint* offsets = &vertexPageOffsets[batch, block * 64])
                        Buffer.MemoryCopy(offsets, (uint*)drawMapped[5] + mapUsed, 64 * sizeof(uint), 64 * sizeof(uint));
                    vertexMapBlocks[batch, block] = (uint)mapUsed;
                    mapUsed += 64;
                }
            }
            vertexMapRoot[batch] = (uint)mapUsed;
            fixed (uint* blocks = &vertexMapBlocks[batch, 0])
                Buffer.MemoryCopy(blocks, (uint*)drawMapped[5] + mapUsed,
                    RAM.GX_RAM_PAGE_COUNT / 64 * sizeof(uint), RAM.GX_RAM_PAGE_COUNT / 64 * sizeof(uint));
            vertexMapUsed[batch] = mapUsed + RAM.GX_RAM_PAGE_COUNT / 64;
            vertexArrayUsed[batch] = used;
            drawStateValid = false;
            if (started != 0)
            {
                SystemMetrics.GxVertexUploadTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;
                SystemMetrics.GxUploadedVertexPages += (ulong)requiredPages;
            }
            vertexRangeChecked[batch] = true;
            vertexRangeRevision[batch] = HWController.CP.VertexArrayRevision;
            vertexRangeEpoch[batch] = RAM.GX_RAM_WRITE_EPOCH;
            vertexRangeSlot[batch] = slot;
            return 0;
        }
    }
}
