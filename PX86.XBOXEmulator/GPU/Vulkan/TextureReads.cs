using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private readonly VkBufferCopy[] textureCopies = new VkBufferCopy[128 * (8 + 16)];
        private readonly Dictionary<ulong, uint> textureReadOffsets = new(128 * (8 + 16));
        private int textureCopyCount;
        private uint textureReadTail;

        // Only immutable ranges in this submission can be copied ahead of draws.
        // Render-to-texture and other ordered writes keep their original UMA address.
        private uint CacheTextureRead(uint address, uint length)
        {
            if (length == 0 || (ulong)address + length > RAM.SIZE_RAM) return address;
            uint first = address & ~3u, end = (address + length + 3u) & ~3u;
            // A resident render target is sampled from its optimal image when
            // compatible. Do not also stage the native mirror of that target.
            // If a draw cannot use the image, the unchanged UMA address remains valid.
            if (Enhanced)
            {
                if (retainedColorValid && first >= colorWatch.Start && end <= colorWatch.End) return address;
                for (int i = 0; i < enhancedColors.Length; i++)
                    if (enhancedColors[i].Valid && first >= enhancedColors[i].Watch.Start && end <= enhancedColors[i].Watch.End) return address;
            }
            ulong key = ((ulong)first << 32) | end;
            if (textureReadOffsets.TryGetValue(key, out uint cached)) return 0x80000000u | (cached + address - first);
            // Merged ranges are sorted by address. Binary search the first possible overlap.
            int lo = 0, hi = surfaceWriteRanges.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (surfaceWriteRanges[mid].End <= first) lo = mid + 1;
                else hi = mid;
            }
            if (lo < surfaceWriteRanges.Count && surfaceWriteRanges[lo].Start < end) return address;
            uint size = end - first;
            if (textureCopyCount == textureCopies.Length || (ulong)textureReadTail + size > NV2A.DrawDataWords * 4ul) return address;
            cached = textureReadTail;
            textureCopies[textureCopyCount++] = new VkBufferCopy { srcOffset = first, dstOffset = cached, size = size };
            textureReadOffsets.Add(key, cached);
            textureReadTail += size;
            return 0x80000000u | (cached + address - first);
        }

        private void PrepareTextureReads(ReadOnlySpan<NV2A.SurfaceTransfer> transfers, SurfaceSlot slot)
        {
            textureCopyCount = 0;
            if (surfaceRamDeviceLocal) return;
            textureReadOffsets.Clear();
            textureReadTail = (uint)BatchDrawData.Length * 4u;
            uint[] words = BatchDrawState;
            uint* upload = (uint*)slot.Mapped;
            foreach (ref readonly NV2A.SurfaceTransfer transfer in transfers)
            {
                if (transfer.Operation != 4) continue;
                int start = (int)transfer.Mask + NV2A.DrawTextures;
                for (int stage = 0; stage < 4; stage++)
                {
                    int e = start + stage * 16;
                    if (words[e + 5] == 0) continue;
                    uint address = words[e];
                    uint cached = CacheTextureRead(address, words[e + 5]);
                    if (cached != address) upload[e] = cached;
                    if (words[e + 4] == 0x0B)
                    {
                        address = words[e + 8];
                        cached = CacheTextureRead(address, words[e + 9] * 4u);
                        if (cached != address) upload[e + 8] = cached;
                    }
                }
            }
            // Indexed attributes are guest DMA ranges, just like texture reads.
            // Merge interleaved streams before staging so a vertex buffer is
            // not copied separately for each attribute. Keep original DrawState
            // addresses for all overlap/attachment checks. Only upload is patched.
            Span<SurfaceInterval> streams = stackalloc SurfaceInterval[16];
            foreach (ref readonly NV2A.SurfaceTransfer transfer in transfers)
            {
                if (transfer.Operation != 4) continue;
                int start = (int)transfer.Mask;
                if (words[start + 1] != 0) continue; // inline/immediate data already resident
                int count = 0;
                for (int attribute = 0; attribute < 16; attribute++)
                {
                    int entry = start + 16 + attribute * 4;
                    uint address = words[entry + 1], length = words[entry + 3];
                    if (length == 0 || (ulong)address + length > RAM.SIZE_RAM) continue;
                    uint first = address & ~3u, end = (address + length + 3u) & ~3u;
                    int at = count++;
                    while (at > 0 && streams[at - 1].Start > first)
                    { streams[at] = streams[at - 1]; at--; }
                    streams[at] = new SurfaceInterval(first, end);
                }
                for (int i = 0; i < count;)
                {
                    uint first = streams[i].Start, end = streams[i++].End;
                    while (i < count && streams[i].Start <= end)
                        end = Math.Max(end, streams[i++].End);
                    uint cached = CacheTextureRead(first, end - first);
                    if (cached == first) continue; // ordered UMA, or no remaining staging space
                    for (int attribute = 0; attribute < 16; attribute++)
                    {
                        int entry = start + 16 + attribute * 4;
                        uint address = words[entry + 1], length = words[entry + 3];
                        if (length != 0 && address >= first && (ulong)address + length <= end)
                            upload[entry + 1] = cached + address - first;
                    }
                }
            }
        }

        private void CopyTextureReads(SurfaceSlot slot)
        {
            if (textureCopyCount == 0) return;
            fixed (VkBufferCopy* copies = textureCopies)
                api.vkCmdCopyBuffer(surfaceCommand, surfaceBuffer, directKelvinDrawData ? slot.Upload : kelvinDrawBuffer,
                    (uint)textureCopyCount, copies);
            SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.VertexShader | VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderStorageRead);
        }
    }
}
