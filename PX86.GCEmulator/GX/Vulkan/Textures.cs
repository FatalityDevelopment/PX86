using PX86.GCEmulator.Memory;
using Vortice.Vulkan;
using TextureKey = (uint Image, uint Even, uint Odd, uint Address, uint Palette, uint Mode, uint Lod, bool Enabled);

namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private sealed class TextureImage
        {
            public VkImage Image;
            public VkImageView View;
            public HeapSlot Memory;
            public VkSampler Sampler;
            public VkBuffer Upload;
            public HeapSlot UploadMemory;
            public VkBuffer Decoded;
            public HeapSlot DecodedMemory;
            public VkDescriptorSet DecodeSet;
            public ulong MainRamStamp, TmemRevision;
            public long Bytes;
            public long TemporaryBytes;
            public ulong LastUsed;
            public int Width, Height, Levels, ReferencedBatches;
            public ulong UploadCapacity, DecodedCapacity;
            // Host cache of the encoded main-RAM source, rawBytes bytes across
            // all mip levels in upload order. No guest mapping or decoded pixels.
            // Only dirty page intersections are compared against this snapshot.
            public uint[] Source = [];
            // TMEM palette (TLUT) bytes the image was decoded with. Any TMEM
            // load advances TextureSourceRevision; a paletted main-RAM texture
            // whose own palette bytes are unchanged keeps its image.
            public uint[] PaletteSource = [];
        }

        // Temporary decode storage is released by the completion fence, not by
        // texture identity. Keeping completed allocations avoids allocating two
        // buffers and two VkDeviceMemory objects on every texture update.
        private sealed class TextureScratch
        {
            public VkBuffer Upload, Decoded;
            public HeapSlot UploadMemory, DecodedMemory;
            public VkDescriptorSet DecodeSet;
            public ulong UploadCapacity, DecodedCapacity;
            public long Bytes => (long)(UploadCapacity + DecodedCapacity);
        }

        // Decoded Vulkan images, indexed by the complete texture/sampler state.
        // RAM page write stamps select source ranges requiring validation.
        // Replaced images remain alive until their submitted draws have completed.
        private readonly Dictionary<TextureKey, TextureImage> textures = new();
        private readonly Dictionary<(uint Mode, uint Lod, int Levels), VkSampler> textureSamplers = new();
        private readonly List<TextureImage> retiredTextures = new();
        private readonly List<TextureScratch> completedTextureScratch = new();
        private long completedTextureScratchBytes;
        private const long TextureScratchBudget = 64L * 1024 * 1024;
        private const int TextureScratchLimit = 128;
        // One list per in-flight draw batch.
        private static List<TextureImage>[] NewBatchLists()
        {
            var lists = new List<TextureImage>[DrawBatches];
            for (int i = 0; i < lists.Length; i++) lists[i] = new List<TextureImage>();
            return lists;
        }
        private readonly List<TextureImage>[] referencedTextures = NewBatchLists();
        private readonly List<TextureImage>[] decodingTextures = NewBatchLists();
        private long textureBytes;
        private const long TextureBudget = 256L * 1024 * 1024;
        private ulong textureUsageSerial;
        private ulong boundAdvance = ulong.MaxValue, boundStateRevision, boundSourceRevision, boundRamEpoch;
        private readonly VkDescriptorImageInfo[] boundTextureImages = new VkDescriptorImageInfo[8];
        // Texture descriptor sets written in the current batch, by content.
        private const int TextureSetCacheEntries = 16;
        private readonly VkDescriptorSet[] textureSetCache = new VkDescriptorSet[TextureSetCacheEntries];
        private readonly VkDescriptorImageInfo[] textureSetCacheImages = new VkDescriptorImageInfo[TextureSetCacheEntries * 8];
        private int textureSetCacheCount, textureSetCacheNext;
        private int FindTextureSet(VkDescriptorImageInfo* images)
        {
            for (int entry = 0; entry < textureSetCacheCount; entry++)
            {
                int i = 0;
                for (; i < 8; i++)
                {
                    ref VkDescriptorImageInfo cached = ref textureSetCacheImages[entry * 8 + i];
                    if (cached.imageView != images[i].imageView || cached.sampler != images[i].sampler) break;
                }
                if (i == 8) return entry;
            }
            return -1;
        }
        // Only RAM pages used by the currently bound textures can invalidate
        // their immutable Vulkan images. FIFO writes to unrelated pages must
        // not force a texture rebinding and a new GPU register snapshot.
        private readonly int[] textureDependencyPages = new int[RAM.GX_RAM_PAGE_COUNT];
        private readonly ulong[] textureDependencyStamps = new ulong[RAM.GX_RAM_PAGE_COUNT];
        private readonly int[] textureDependencyGeneration = new int[RAM.GX_RAM_PAGE_COUNT];
        private int textureDependencyCount, textureGeneration;

        private void BeginTextureDependencies()
        {
            textureDependencyCount = 0;
            if (++textureGeneration == int.MaxValue)
            {
                Array.Clear(textureDependencyGeneration);
                textureGeneration = 1;
            }
        }

        private void RecordTextureDependency(int page)
        {
            if (textureDependencyGeneration[page] == textureGeneration) return;
            textureDependencyGeneration[page] = textureGeneration;
            textureDependencyPages[textureDependencyCount] = page;
            textureDependencyStamps[textureDependencyCount++] = RAM.GX_RAM_PAGE_STAMP[page];
        }

        private bool TextureSourcesUnchanged()
        {
            if (boundRamEpoch == RAM.GX_RAM_WRITE_EPOCH) return true;
            for (int i = 0; i < textureDependencyCount; i++)
                if (RAM.GX_RAM_PAGE_STAMP[textureDependencyPages[i]] != textureDependencyStamps[i])
                    return false;
            // The write epoch changed, but no texture source did.
            boundRamEpoch = RAM.GX_RAM_WRITE_EPOCH;
            return true;
        }

        private TextureScratch? RentTextureScratch(ulong rawBytes, ulong decodedBytes)
        {
            // Prefer the tightest completed pair. Oversized buffers are valid
            // storage buffers, but retain more memory than the workload needs.
            int selected = -1;
            ulong smallest = ulong.MaxValue;
            for (int i = 0; i < completedTextureScratch.Count; i++)
            {
                TextureScratch candidate = completedTextureScratch[i];
                if (candidate.UploadCapacity < rawBytes || candidate.DecodedCapacity < decodedBytes)
                    continue;
                ulong bytes = candidate.UploadCapacity + candidate.DecodedCapacity;
                if (bytes < smallest) { smallest = bytes; selected = i; }
            }
            if (selected < 0) return null;
            TextureScratch scratch = completedTextureScratch[selected];
            completedTextureScratch.RemoveAt(selected);
            completedTextureScratchBytes -= scratch.Bytes;
            if (SystemMetrics.Enabled) SystemMetrics.GxScratchReused++;
            return scratch;
        }

        private int FreeTextureScratch(TextureScratch scratch)
        {
            if (scratch.DecodeSet != VkDescriptorSet.Null)
            {
                VkDescriptorSet set = scratch.DecodeSet;
                VkResult result = api.vkFreeDescriptorSets(textureDecodePool, 1, &set);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"GX texture scratch descriptor release: {result}.";
                    return -2;
                }
                textureDescriptorCount--;
            }
            if (scratch.Upload != VkBuffer.Null) api.vkDestroyBuffer(scratch.Upload);
            HeapFree(ref scratch.UploadMemory);
            if (scratch.Decoded != VkBuffer.Null) api.vkDestroyBuffer(scratch.Decoded);
            HeapFree(ref scratch.DecodedMemory);
            return 0;
        }

        private int TrimTextureScratch()
        {
            // Already completed: no fence waits or command buffer submission.
            while (completedTextureScratch.Count != 0 &&
                (completedTextureScratchBytes > TextureScratchBudget ||
                 textureBytes + completedTextureScratchBytes >= TextureBudget ||
                 textureDescriptorCount >= TextureDescriptorCapacity - 16))
            {
                int last = completedTextureScratch.Count - 1;
                TextureScratch scratch = completedTextureScratch[last];
                completedTextureScratch.RemoveAt(last);
                completedTextureScratchBytes -= scratch.Bytes;
                int freed = FreeTextureScratch(scratch);
                if (freed < 0) return freed;
            }
            return 0;
        }

        private void MarkTextureReference(TextureImage texture)
        {
            int bit = 1 << drawBatch;
            if ((texture.ReferencedBatches & bit) != 0) return;
            texture.ReferencedBatches |= bit;
            referencedTextures[drawBatch].Add(texture);
        }

        private void CompleteTextureReferences(int batch)
        {
            int clear = ~(1 << batch);
            foreach (TextureImage texture in referencedTextures[batch])
                texture.ReferencedBatches &= clear;
            referencedTextures[batch].Clear();
        }

        private TextureImage? RentRetiredImage(int width, int height, int levels)
        {
            for (int i = retiredTextures.Count - 1; i >= 0; i--)
            {
                TextureImage candidate = retiredTextures[i];
                if (candidate.ReferencedBatches != 0 || candidate.TemporaryBytes != 0 ||
                    candidate.Width != width || candidate.Height != height || candidate.Levels != levels)
                    continue;
                retiredTextures.RemoveAt(i);
                return candidate;
            }
            return null;
        }

        private int BindTextures()
        {
            if (SystemMetrics.Enabled) SystemMetrics.GxTextureBindings++;
            if (boundAdvance == textureUsageSerial && boundStateRevision == HWController.PE.TextureStateRevision &&
                boundSourceRevision == HWController.PE.TextureSourceRevision &&
                TextureSourcesUnchanged())
            {
                // (The RAM write epoch also advances for FIFO bursts; the bound
                // textures' own source pages are what must be unchanged.)
                // The set written for these textures earlier in this batch
                // still holds them (drawTextureSet); state slots are dynamic.
                return 0;
            }
            uint used = 0;
            uint stages = ((RAM.GX_BP_REGS[0] >> 10) & 15) + 1;
            for (uint stage = 0; stage < stages; stage++)
            {
                uint order = RAM.GX_BP_REGS[0x28 + stage / 2] >> (int)((stage & 1) * 12);
                if ((order & 64) != 0) used |= 1u << (int)(order & 7);
            }
            uint indirectStages = Math.Min((RAM.GX_BP_REGS[0] >> 16) & 7u, 4u);
            for (uint stage = 0; stage < stages; stage++)
            {
                uint control = RAM.GX_BP_REGS[0x10 + stage];
                uint index = control & 3u;
                if (index >= indirectStages || (control & 0x780) == 0) continue;
                uint map = (RAM.GX_BP_REGS[0x27] >> (int)(index * 6)) & 7u;
                used |= 1u << (int)map;
            }
            // Reclaim only cold textures, after completing submitted work.
            // Never destroy an image needed by the draw currently being bound.
            // Retired image count alone is not a memory-pressure condition.
            // Forcing all in-flight batches to finish every 64 revisions causes
            // host stalls even when the cache still has ample capacity.
            int trimmed = TrimTextureScratch();
            if (trimmed < 0) return trimmed;
            if (textureBytes + completedTextureScratchBytes >= TextureBudget ||
                textureDescriptorCount >= TextureDescriptorCapacity - 16)
            {
                int reclaimed = ReclaimTextures(used);
                if (reclaimed < 0) return reclaimed;
            }
            BeginTextureDependencies();
            ulong usage = ++textureUsageSerial;
            Span<int> starts = stackalloc int[11];
            Span<int> sizes = stackalloc int[11];
            Span<int> sources = stackalloc int[11];
            Span<int> oddSources = stackalloc int[11];
            var imageInfos = stackalloc VkDescriptorImageInfo[8];
            var copies = stackalloc VkBufferImageCopy[11];
            TextureImage? fallback = null;
            for (int unit = -1; unit < 8; unit++)
            {
                if (unit >= 0 && (used & (1u << unit)) == 0)
                {
                    imageInfos[unit] = new VkDescriptorImageInfo
                    {
                        imageView = fallback!.View, sampler = fallback.Sampler, imageLayout = VkImageLayout.ShaderReadOnlyOptimal
                    };
                    continue;
                }
                int bank = unit < 0 ? 0 : (unit & 3) + (unit / 4) * 32;
                TextureKey key = unit < 0 ? default : (RAM.GX_BP_REGS[0x88 + bank], RAM.GX_BP_REGS[0x8C + bank],
                    RAM.GX_BP_REGS[0x90 + bank], RAM.GX_BP_REGS[0x94 + bank], RAM.GX_BP_REGS[0x98 + bank],
                    RAM.GX_BP_REGS[0x80 + bank], RAM.GX_BP_REGS[0x84 + bank], true);
                // Automatic textures read main RAM. Their TMEM cache placement
                // does not select source bytes; rotating those cache regions
                // must not allocate another Vulkan image for the same texture.
                if ((key.Even & 0x200000) == 0) key.Even = key.Odd = 0;
                int width = unit < 0 ? 1 : (int)(key.Image & 1023) + 1;
                int height = unit < 0 ? 1 : (int)(key.Image >> 10 & 1023) + 1;
                int format = unit < 0 ? 6 : (int)(key.Image >> 20 & 15);
                if (format is not (0 or 1 or 2 or 3 or 4 or 5 or 6 or 8 or 9 or 10 or 14))
                {
                    ErrorContext = $"GX texture {unit} has invalid format {format}.";
                    return Gekko.Gekko.HardwareUnavailable;
                }
                int blockWidth = format is 0 or 1 or 2 or 8 or 9 or 14 ? 8 : 4;
                int blockHeight = format is 0 or 8 or 14 ? 8 : 4;
                int blockBytes = format == 6 ? 64 : 32;
                int levels = 1;
                if ((key.Mode & 96) != 0)
                {
                    int maximum = ((int)(key.Lod >> 8 & 255) + 15) / 16;
                    for (int dimension = Math.Max(width, height); dimension > 1 && levels <= maximum; dimension >>= 1) levels++;
                }
                bool manual = (key.Even & 0x200000) != 0;
                bool split = manual && format == 6;
                uint[] backing = manual ? RAM.GX_TMEM : RAM.MAIN_RAM;
                int source = manual ? (int)(key.Even & 32767) * 32 : (int)(key.Address & 0x1FFFFF) * 32;
                int odd = (int)(key.Odd & 32767) * 32;
                int rawBytes = 0, decodedBytes = 0;
                for (int level = 0; level < levels; level++)
                {
                    int w = Math.Max(1, width >> level), h = Math.Max(1, height >> level);
                    int bytes = ((w + blockWidth - 1) / blockWidth) * ((h + blockHeight - 1) / blockHeight) * blockBytes;
                    starts[level] = rawBytes; sizes[level] = bytes;
                    sources[level] = manual && !split && (level & 1) != 0 ? odd : source;
                    oddSources[level] = odd;
                    int sourceBytes = split ? bytes / 2 : bytes;
                    if (unit >= 0 && ((ulong)sources[level] + (uint)sourceBytes > (ulong)backing.Length * 4 ||
                        (split && (ulong)odd + (uint)sourceBytes > RAM.SIZE_GX_TMEM)))
                    {
                        ErrorContext = $"GX texture {unit} level {level} exceeds its {(manual ? "TMEM" : "main RAM")} backing.";
                        return Gekko.Gekko.HardwareUnavailable;
                    }
                    if (split) { source += sourceBytes; odd += sourceBytes; }
                    else if (manual && (level & 1) != 0) odd += bytes;
                    else source += bytes;
                    rawBytes += bytes;
                    copies[level] = new VkBufferImageCopy
                    {
                        bufferOffset = (ulong)decodedBytes,
                        imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, (uint)level, 0, 1),
                        imageExtent = new VkExtent3D((uint)w, (uint)h, 1)
                    };
                    decodedBytes += w * h * 4;
                }
                int paletteBytes = format switch { 8 => 32, 9 => 512, 10 => 32768, _ => 0 };
                int paletteAddress = (int)(key.Palette & 1023) * 512;
                int paletteFormat = (int)(key.Palette >> 10 & 3);
                if (paletteBytes != 0 && (paletteFormat == 3 || paletteAddress + paletteBytes > RAM.SIZE_GX_TMEM))
                {
                    ErrorContext = $"GX texture {unit} has an invalid palette format or range.";
                    return Gekko.Gekko.HardwareUnavailable;
                }
                // Vulkan's compute decoder consumes the raw texture bytes.
                // Unchanged page versions need no source comparison. A dirty
                // page may contain writes outside the texture's actual range.
                ulong sourceStamp = 0;
                // Source bytes a pending EFB copy will write come from its
                // readback slot on the GPU, without waiting for that copy.
                int slotCopy = -1;
                if (!manual && unit >= 0 && RAM.GpuPendingCopies != 0)
                {
                    slotCopy = CoveringPendingCopy(sources[..levels], sizes[..levels]);
                    if (slotCopy == -2)
                    {
                        int resolved = ResolvePendingCopy();
                        if (resolved < 0) return resolved;
                        slotCopy = -1;
                    }
                }
                if (!manual && unit >= 0)
                {
                    for (int level = 0; level < levels; level++)
                    {
                        int firstPage = sources[level] >> 12;
                        int lastPage = (sources[level] + sizes[level] - 1) >> 12;
                        for (int page = firstPage; page <= lastPage; page++)
                        {
                            RecordTextureDependency(page);
                            if (RAM.GX_RAM_PAGE_STAMP[page] > sourceStamp)
                                sourceStamp = RAM.GX_RAM_PAGE_STAMP[page];
                        }
                    }
                }
                bool needsTmem = manual || paletteBytes != 0;
                ulong tmemRevision = needsTmem ? HWController.PE.TextureSourceRevision : 0;
                textures.TryGetValue(key, out TextureImage? texture);
                bool tmemMatches = texture != null && (texture.TmemRevision == tmemRevision ||
                    (!manual && unit >= 0 && paletteBytes != 0 && texture.PaletteSource.Length == paletteBytes / 4 &&
                     RAM.GX_TMEM.AsSpan(paletteAddress / 4, paletteBytes / 4).SequenceEqual(texture.PaletteSource)));
                if (tmemMatches) texture!.TmemRevision = tmemRevision;
                bool matches = tmemMatches && texture!.MainRamStamp == sourceStamp;
                if (!matches && texture != null && !manual && unit >= 0 && slotCopy < 0 &&
                    tmemMatches && texture.Source.Length == rawBytes / 4)
                {
                    matches = true;
                    for (int level = 0; level < levels && matches; level++)
                    {
                        int start = sources[level], end = start + sizes[level];
                        for (int page = start >> 12; page <= (end - 1) >> 12; page++)
                        {
                            if (RAM.GX_RAM_PAGE_STAMP[page] <= texture.MainRamStamp) continue;
                            int first = Math.Max(start, page * RAM.GX_RAM_PAGE_SIZE);
                            int last = Math.Min(end, (page + 1) * RAM.GX_RAM_PAGE_SIZE);
                            if (!RAM.MAIN_RAM.AsSpan(first / 4, (last - first) / 4).SequenceEqual(
                                texture.Source.AsSpan((starts[level] + first - start) / 4, (last - first) / 4)))
                            {
                                matches = false;
                                break;
                            }
                        }
                    }
                    if (matches) texture.MainRamStamp = sourceStamp;
                }
                if (!matches)
                {
                    if (SystemMetrics.Enabled) SystemMetrics.GxNewTextures++;
                    if (texture != null) retiredTextures.Add(texture);
                    TextureImage? recycled = RentRetiredImage(width, height, levels);
                    if (recycled != null && SystemMetrics.Enabled) SystemMetrics.GxImagesRecycled++;
                    texture = recycled ?? new TextureImage();
                    texture.MainRamStamp = sourceStamp;
                    texture.TmemRevision = tmemRevision;
                    texture.Width = width;
                    texture.Height = height;
                    texture.Levels = levels;
                    texture.LastUsed = 0;
                    // Image and source snapshot remain accounted while retired.
                    // A recycled image can have a different encoded source size.
                    if (recycled == null) textureBytes += decodedBytes;
                    int sourceBytes = !manual && unit >= 0 ? rawBytes : 0;
                    textureBytes += sourceBytes - texture.Source.Length * 4L;
                    if (texture.Source.Length != sourceBytes / 4)
                        texture.Source = sourceBytes == 0 ? [] : new uint[sourceBytes / 4];
                    texture.Bytes = decodedBytes + sourceBytes;
                    if (sourceBytes != 0)
                        for (int level = 0; level < levels; level++)
                        {
                            if (slotCopy >= 0)
                                AddPendingFill(slotCopy, texture.Source, starts[level], (uint)sources[level], sizes[level]);
                            else
                                RAM.MAIN_RAM.AsSpan(sources[level] / 4, sizes[level] / 4).CopyTo(
                                    texture.Source.AsSpan(starts[level] / 4));
                        }
                    int paletteSnapshot = !manual && unit >= 0 ? paletteBytes : 0;
                    textureBytes += paletteSnapshot - texture.PaletteSource.Length * 4L;
                    if (texture.PaletteSource.Length != paletteSnapshot / 4)
                        texture.PaletteSource = paletteSnapshot == 0 ? [] : new uint[paletteSnapshot / 4];
                    if (paletteSnapshot != 0)
                        RAM.GX_TMEM.AsSpan(paletteAddress / 4, paletteSnapshot / 4).CopyTo(texture.PaletteSource);
                    texture.Bytes += paletteSnapshot;
                    textures[key] = texture;
                    VkResult result;
                    var view = new VkImageViewCreateInfo
                    {
                        image = texture.Image, viewType = VkImageViewType.Image2D, format = VkFormat.R8G8B8A8Unorm,
                        subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, (uint)levels, 0, 1)
                    };
                    VkMemoryRequirements requirements;
                    int allocated;
                    if (recycled == null)
                    {
                        var image = new VkImageCreateInfo
                        {
                            imageType = VkImageType.Image2D, format = VkFormat.R8G8B8A8Unorm,
                            extent = new VkExtent3D((uint)width, (uint)height, 1), mipLevels = (uint)levels, arrayLayers = 1,
                            samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                            usage = VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled, sharingMode = VkSharingMode.Exclusive
                        };
                        result = api.vkCreateImage(in image, out texture.Image);
                        if (result != VkResult.Success) { ErrorContext = $"GX texture image: {result}."; return -2; }
                        api.vkGetImageMemoryRequirements(texture.Image, out requirements);
                        allocated = HeapAllocate(requirements, VkMemoryPropertyFlags.DeviceLocal, true, out texture.Memory);
                        if (allocated < 0) return allocated;
                        result = api.vkBindImageMemory(texture.Image, texture.Memory.Memory, texture.Memory.Offset);
                        if (result != VkResult.Success) { ErrorContext = $"GX texture binding: {result}."; return -2; }
                        view.image = texture.Image;
                        result = api.vkCreateImageView(in view, out texture.View);
                        if (result != VkResult.Success) { ErrorContext = $"GX texture view: {result}."; return -2; }
                    }
                    var sampler = new VkSamplerCreateInfo
                    {
                        magFilter = (key.Mode & 16) != 0 ? VkFilter.Linear : VkFilter.Nearest,
                        minFilter = (key.Mode & 128) != 0 ? VkFilter.Linear : VkFilter.Nearest,
                        mipmapMode = (key.Mode & 64) != 0 ? VkSamplerMipmapMode.Linear : VkSamplerMipmapMode.Nearest,
                        addressModeU = (key.Mode & 3) switch { 1 => VkSamplerAddressMode.Repeat, 2 => VkSamplerAddressMode.MirroredRepeat, _ => VkSamplerAddressMode.ClampToEdge },
                        addressModeV = (key.Mode >> 2 & 3) switch { 1 => VkSamplerAddressMode.Repeat, 2 => VkSamplerAddressMode.MirroredRepeat, _ => VkSamplerAddressMode.ClampToEdge },
                        addressModeW = VkSamplerAddressMode.ClampToEdge,
                        mipLodBias = (sbyte)(key.Mode >> 9) / 32f,
                        minLod = (key.Mode & 96) == 0 ? 0 : Math.Min((key.Lod & 255) / 16f, levels - 1),
                        maxLod = (key.Mode & 96) == 0 ? 0 : Math.Min((key.Lod >> 8 & 255) / 16f, levels - 1)
                    };
                    sampler.minLod = Math.Min(sampler.minLod, sampler.maxLod);
                    var samplerKey = (key.Mode, key.Lod, levels);
                    if (!textureSamplers.TryGetValue(samplerKey, out VkSampler sharedSampler))
                    {
                        result = api.vkCreateSampler(in sampler, out sharedSampler);
                        if (result != VkResult.Success) { ErrorContext = $"GX texture sampler: {result}."; return -2; }
                        textureSamplers.Add(samplerKey, sharedSampler);
                    }
                    texture.Sampler = sharedSampler;
                    TextureScratch? scratch = RentTextureScratch((ulong)(rawBytes + paletteBytes), (ulong)decodedBytes);
                    if (scratch != null)
                    {
                        texture.Upload = scratch.Upload;
                        texture.UploadMemory = scratch.UploadMemory;
                        texture.Decoded = scratch.Decoded;
                        texture.DecodedMemory = scratch.DecodedMemory;
                        texture.DecodeSet = scratch.DecodeSet;
                        texture.UploadCapacity = scratch.UploadCapacity;
                        texture.DecodedCapacity = scratch.DecodedCapacity;
                    }
                    else
                    {
                        if (SystemMetrics.Enabled) SystemMetrics.GxScratchCreated++;
                        var buffer = new VkBufferCreateInfo
                        {
                            size = (ulong)(rawBytes + paletteBytes), usage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst,
                            sharingMode = VkSharingMode.Exclusive
                        };
                        result = api.vkCreateBuffer(in buffer, out texture.Upload);
                        if (result != VkResult.Success) { ErrorContext = $"GX texture upload: {result}."; return -2; }
                        api.vkGetBufferMemoryRequirements(texture.Upload, out requirements);
                        allocated = HeapAllocate(requirements, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent, false, out texture.UploadMemory);
                        if (allocated < 0) return allocated;
                        result = api.vkBindBufferMemory(texture.Upload, texture.UploadMemory.Memory, texture.UploadMemory.Offset);
                        if (result != VkResult.Success) { ErrorContext = $"GX texture upload binding: {result}."; return -2; }
                        texture.UploadCapacity = (ulong)(rawBytes + paletteBytes);
                        texture.DecodedCapacity = (ulong)decodedBytes;
                    }
                    texture.TemporaryBytes = (long)(texture.UploadCapacity + texture.DecodedCapacity);
                    texture.Bytes += texture.TemporaryBytes;
                    textureBytes += texture.TemporaryBytes;
                    // Upload memory is persistently mapped (host-coherent).
                    uint* upload = (uint*)texture.UploadMemory.Mapped;
                    if (unit < 0)
                    {
                        for (int word = 0; word < (rawBytes + paletteBytes) / 4; word++)
                            upload[word] = uint.MaxValue;
                    }
                    else
                    {
                        fixed (uint* raw = backing)
                        fixed (uint* tmem = RAM.GX_TMEM)
                        {
                            for (int level = 0; level < levels && slotCopy < 0; level++)
                            {
                                int words = sizes[level] / 4;
                                if (split) words /= 2;
                                Buffer.MemoryCopy(raw + sources[level] / 4, upload + starts[level] / 4,
                                    rawBytes + paletteBytes - starts[level], words * 4L);
                                if (split)
                                    Buffer.MemoryCopy(raw + oddSources[level] / 4,
                                        upload + starts[level] / 4 + words,
                                        rawBytes + paletteBytes - starts[level] - words * 4, words * 4L);
                            }
                            if (paletteBytes != 0)
                                Buffer.MemoryCopy(tmem + paletteAddress / 4, upload + rawBytes / 4,
                                    paletteBytes, paletteBytes);
                        }
                    }

                    if (scratch == null)
                    {
                        var buffer = new VkBufferCreateInfo
                        {
                            size = (ulong)decodedBytes,
                            usage = VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc,
                            sharingMode = VkSharingMode.Exclusive
                        };
                        result = api.vkCreateBuffer(in buffer, out texture.Decoded);
                        if (result != VkResult.Success) { ErrorContext = $"GX decoded texture buffer: {result}."; return -2; }
                        api.vkGetBufferMemoryRequirements(texture.Decoded, out requirements);
                        allocated = HeapAllocate(requirements, VkMemoryPropertyFlags.DeviceLocal, false, out texture.DecodedMemory);
                        if (allocated < 0) return allocated;
                        result = api.vkBindBufferMemory(texture.Decoded, texture.DecodedMemory.Memory, texture.DecodedMemory.Offset);
                        if (result != VkResult.Success) { ErrorContext = $"GX decoded texture binding: {result}."; return -2; }
                    }

                    // Recorded into this part's decode command buffer, which runs
                    // ahead of its draws (see BeginTextureDecodes).
                    int begun = BeginTextureDecodes();
                    if (begun < 0) return begun;
                    if (slotCopy >= 0)
                    {
                        RecordPendingCopyBarrier(decodeCommand);
                        for (int level = 0; level < levels; level++)
                            RecordPendingCopyRead(decodeCommand, slotCopy, (uint)sources[level], sizes[level],
                                texture.Upload, (ulong)starts[level]);
                        RecordDecodeSourceBarrier();
                    }
                    int decoded = DecodeTexture(decodeCommand, texture, rawBytes, paletteBytes, format,
                        paletteFormat, width, height, levels, split, starts[..levels], sizes[..levels], copies);
                    if (decoded < 0) return decoded;
                    decodeJobs.Add((texture.Image, texture.Decoded, levels, decodeRegions.Count));
                    for (int level = 0; level < levels; level++) decodeRegions.Add(copies[level]);
                    // The decode descriptors and intermediate buffers live until
                    // the fence for this batch, not for the lifetime of the image.
                    decodingTextures[drawBatch].Add(texture);
                }
                texture!.LastUsed = usage;
                MarkTextureReference(texture);
                if (unit < 0) fallback = texture;
                else imageInfos[unit] = new VkDescriptorImageInfo
                {
                    imageView = texture!.View, sampler = texture.Sampler, imageLayout = VkImageLayout.ShaderReadOnlyOptimal
                };
            }
            // A set this batch already wrote with the same eight image/sampler
            // pairs is reused (sets are never rewritten while their batch is
            // live); otherwise this slot's own set, which no draw uses yet.
            int cached = FindTextureSet(imageInfos);
            if (cached >= 0) drawTextureSet = textureSetCache[cached];
            else
            {
                drawTextureSet = drawSets[drawBatch * DrawSlots + drawSlot];
                var write = new VkWriteDescriptorSet
                {
                    dstSet = drawTextureSet, dstBinding = 1, descriptorCount = 8,
                    descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = imageInfos
                };
                api.vkUpdateDescriptorSets(1, &write, 0, null);
                int entry = textureSetCacheNext;
                textureSetCacheNext = (entry + 1) % TextureSetCacheEntries;
                textureSetCacheCount = Math.Min(textureSetCacheCount + 1, TextureSetCacheEntries);
                textureSetCache[entry] = drawTextureSet;
                for (int i = 0; i < 8; i++) textureSetCacheImages[entry * 8 + i] = imageInfos[i];
            }
            for (int i = 0; i < 8; i++) boundTextureImages[i] = imageInfos[i];
            boundAdvance = textureUsageSerial;
            boundStateRevision = HWController.PE.TextureStateRevision;
            boundSourceRevision = HWController.PE.TextureSourceRevision;
            boundRamEpoch = RAM.GX_RAM_WRITE_EPOCH;
            return 0;
        }

        private int ReleaseCompletedTextureData(int batch)
        {
            List<TextureImage> completed = decodingTextures[batch];
            foreach (TextureImage texture in completed)
            {
                if (texture.TemporaryBytes == 0) continue;
                TextureScratch scratch = new()
                {
                    Upload = texture.Upload, UploadMemory = texture.UploadMemory,
                    Decoded = texture.Decoded, DecodedMemory = texture.DecodedMemory,
                    DecodeSet = texture.DecodeSet,
                    UploadCapacity = texture.UploadCapacity, DecodedCapacity = texture.DecodedCapacity
                };
                // No command buffer may still reference these buffers or the
                // descriptor set: this function executes after the batch fence.
                if (completedTextureScratch.Count < TextureScratchLimit &&
                    completedTextureScratchBytes + scratch.Bytes <= TextureScratchBudget)
                {
                    completedTextureScratch.Add(scratch);
                    completedTextureScratchBytes += scratch.Bytes;
                }
                else
                {
                    int freed = FreeTextureScratch(scratch);
                    if (freed < 0) return freed;
                }
                texture.Upload = texture.Decoded = VkBuffer.Null;
                texture.UploadMemory = texture.DecodedMemory = default;
                texture.DecodeSet = VkDescriptorSet.Null;
                texture.UploadCapacity = texture.DecodedCapacity = 0;
                texture.Bytes -= texture.TemporaryBytes;
                textureBytes -= texture.TemporaryBytes;
                texture.TemporaryBytes = 0;
            }
            completed.Clear();
            return 0;
        }

        // The draw which caused reclaim has not been recorded yet.  Keep its
        // currently enabled texture keys, even when they are otherwise cold.
        private static bool IsSelectedTexture(TextureKey key, uint used)
        {
            if (!key.Enabled) return true; // the permanent 1x1 fallback
            for (int unit = 0; unit < 8; unit++)
            {
                if ((used & (1u << unit)) == 0) continue;
                int bank = (unit & 3) + (unit / 4) * 32;
                TextureKey selected = (RAM.GX_BP_REGS[0x88 + bank], RAM.GX_BP_REGS[0x8C + bank],
                    RAM.GX_BP_REGS[0x90 + bank], RAM.GX_BP_REGS[0x94 + bank],
                    RAM.GX_BP_REGS[0x98 + bank], RAM.GX_BP_REGS[0x80 + bank],
                    RAM.GX_BP_REGS[0x84 + bank], true);
                if ((selected.Even & 0x200000) == 0) selected.Even = selected.Odd = 0;
                if (key.Equals(selected)) return true;
            }
            return false;
        }

        private int ReclaimTextures(uint used)
        {
            List<TextureKey> cold = new(textures.Count);
            foreach (KeyValuePair<TextureKey, TextureImage> pair in textures)
                if (!IsSelectedTexture(pair.Key, used)) cold.Add(pair.Key);
            cold.Sort((first, second) => textures[first].LastUsed.CompareTo(textures[second].LastUsed));

            // Reclaim to the low-water mark, not just below the budget. Freeing
            // one retired image and returning at the high-water mark forced
            // another flush and allocation on the next texture update.
            long targetBytes = TextureBudget * 3 / 4;
            int targetDescriptors = TextureDescriptorCapacity * 3 / 4;
            for (int pass = 0; pass < 2; pass++)
            {
                // Completed resources can be reclaimed without submitting or
                // waiting. Keep in-flight images and their decode storage alive.
                for (int i = retiredTextures.Count - 1; i >= 0; i--)
                {
                    if (textureBytes + completedTextureScratchBytes <= targetBytes &&
                        textureDescriptorCount <= targetDescriptors) return 0;
                    TextureImage retired = retiredTextures[i];
                    if (retired.ReferencedBatches != 0 || retired.TemporaryBytes != 0) continue;
                    int released = DestroyTexture(retired, true);
                    if (released < 0) return released;
                    retiredTextures.RemoveAt(i);
                }
                int trimmed = TrimTextureScratch();
                if (trimmed < 0) return trimmed;
                foreach (TextureKey key in cold)
                {
                    if (textureBytes + completedTextureScratchBytes <= targetBytes &&
                        textureDescriptorCount <= targetDescriptors) return 0;
                    if (!textures.TryGetValue(key, out TextureImage? texture) ||
                        texture.ReferencedBatches != 0 || texture.TemporaryBytes != 0) continue;
                    int released = DestroyTexture(texture, true);
                    if (released < 0) return released;
                    textures.Remove(key);
                }
                // Only pressure that cannot be relieved from completed images
                // requires finishing the current batches. Revisit the same cold
                // keys after their references and decode storage are released.
                if (pass == 0 && (textureBytes + completedTextureScratchBytes > targetBytes ||
                    textureDescriptorCount > targetDescriptors))
                {
                    int submitted = FlushDraws(false);
                    if (submitted < 0) return submitted;
                    int completed = WaitAllDraws();
                    if (completed < 0) return completed;
                }
            }
            return 0;
        }

        private int DestroyTexture(TextureImage texture, bool freeDescriptor)
        {
            if (freeDescriptor && texture.DecodeSet != VkDescriptorSet.Null)
            {
                VkDescriptorSet set = texture.DecodeSet;
                VkResult freed = api.vkFreeDescriptorSets(textureDecodePool, 1, &set);
                if (freed != VkResult.Success)
                {
                    ErrorContext = $"GX texture descriptor release: {freed}.";
                    return -2;
                }
                textureDescriptorCount--;
            }
            if (texture.View != VkImageView.Null) api.vkDestroyImageView(texture.View);
            if (texture.Image != VkImage.Null) api.vkDestroyImage(texture.Image);
            HeapFree(ref texture.Memory);
            if (texture.Upload != VkBuffer.Null) api.vkDestroyBuffer(texture.Upload);
            HeapFree(ref texture.UploadMemory);
            if (texture.Decoded != VkBuffer.Null) api.vkDestroyBuffer(texture.Decoded);
            HeapFree(ref texture.DecodedMemory);
            textureBytes -= texture.Bytes;
            return 0;
        }

        private void ReleaseTextures()
        {
            boundAdvance = ulong.MaxValue;
            textureSetCacheCount = textureSetCacheNext = 0;    // images may be gone
            foreach (TextureImage texture in textures.Values) DestroyTexture(texture, false);
            foreach (TextureImage texture in retiredTextures) DestroyTexture(texture, false);
            foreach (TextureScratch scratch in completedTextureScratch) FreeTextureScratch(scratch);
            completedTextureScratch.Clear();
            completedTextureScratchBytes = 0;
            for (int batch = 0; batch < referencedTextures.Length; batch++)
            {
                referencedTextures[batch].Clear();
                decodingTextures[batch].Clear();
            }
            foreach (VkSampler sampler in textureSamplers.Values) api.vkDestroySampler(sampler);
            textureSamplers.Clear();
            textures.Clear();
            retiredTextures.Clear();
            textureBytes = 0;
            decodeJobs.Clear();
            decodeRegions.Clear();
            decodeOpen = false;
            HeapReset();
            if (textureDecodePool != VkDescriptorPool.Null)
                api.vkResetDescriptorPool(textureDecodePool, VkDescriptorPoolResetFlags.None);
            textureDescriptorCount = 0;
            textureUsageSerial = 0;
        }
    }
}
