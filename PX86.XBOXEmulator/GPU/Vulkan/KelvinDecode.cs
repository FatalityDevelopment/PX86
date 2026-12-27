using System.Numerics;
using PX86.XBOXEmulator.CPU;
using PX86.XBOXEmulator.HWController;
using PX86.XBOXEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    // Hardware sampling of guest textures. Each texture a batch samples is
    // decoded by KelvinDecode.comp, which runs the identical texel code as the
    // software sampler, into an image with all stored levels (cube faces as
    // layers): RGBA16 for color formats, the guest Z value as R32F for depth
    // formats (the shader still filters, then compares, exactly as before).
    // Draws filter it with a sampler built from the same filter/address
    // registers, at the NV2A level of detail the shader already computes, so
    // per-pixel cost no longer depends on the guest format and scales with
    // resolution like ordinary hardware texturing. A texture no GPU write of
    // the batch touches is decoded at the batch start (CPU stores to it are held
    // by the GPU-source guard until the batch is published) and its contents
    // are kept across batches until its memory changes (CachedTexture). One that
    // the batch writes (render to texture, shadow maps) is decoded in command
    // order (above native size only) at the draw that uses it, after the resolves the software sampler
    // would have observed, and again only after a later GPU write that
    // overlaps its memory. A volume texture keeps its slices as layers and the
    // shader filters them (ExactVolumeType); 16-bit luminance textures and other
    // volumes keep the software sampler.
    public sealed unsafe partial class XboxVulkan
    {
        // Texture/sampler pairs one batch can bind (KelvinFragment.glsl declares
        // the same array; the index has 8 bits). Draws past it run the software
        // sampler per pixel, and those are a frame's last draws: the blended
        // full-screen layers, where that costs most.
        private const int DecodedEntries = 160, DecodedImageLimit = 1024;
        private const ulong DecodeScratchBytes = 32ul << 20; // scratch head, free at batch start
        private const VkFormat DecodedFormat = VkFormat.R16G16B16A16Unorm, DecodedDepthFormat = VkFormat.R32Sfloat;
        private bool depthDecodeLinear;
        private int staleOrderedDecodes; // ordered decodes awaiting (re)decode
        private long texturesDecoded, texturesReused; // metrics
        private VkDescriptorSetLayout decodedSetLayout;
        private VkDescriptorPool decodedDescriptorPool;
        private readonly VkDescriptorSet[] decodedSets = new VkDescriptorSet[NV2A.SurfaceSlots];
        private readonly bool[] decodedSetEmpty = new bool[NV2A.SurfaceSlots]; // holds the dummy image only
        private VkPipelineLayout decodePipelineLayout;
        private VkPipeline decodePipeline;
        private readonly VkSampler[] decodedSamplers = new VkSampler[72];
        private DecodedImage? dummyDecoded;
        private bool decodeAvailable;

        private sealed class DecodedImage
        {
            internal VkImage Image;
            internal VkDeviceMemory Memory;
            internal VkImageView Full, Base;
            internal uint Width, Height, Levels, Layers;
            internal VkFormat Format;
            internal ulong TexelBytes => Format == DecodedFormat ? 8ul : 4ul;
            internal ulong LastUse;
            internal bool InBatch, Cached; // Cached: owned by textureCache
            internal VkImageLayout Layout;
        }
        // Decoded contents kept across batches. Valid while every page of the
        // texture (and palette) is still watched and clean, and no batch GPU
        // write overlapped it; any CPU store or device DMA dirties the watch, and
        // releasing an overlapping attachment watch disarms it (both are seen as
        // a change). Textures overlapping a live attachment watch are not cached.
        private sealed class CachedTexture
        {
            internal DecodedImage Image = null!;
            internal uint Start, End, PaletteStart, PaletteEnd;
        }
        private readonly Dictionary<TextureKey, CachedTexture> textureCache = new();
        private ulong textureCacheBytes;
        private const ulong TextureCacheBudget = 512ul << 20;
        private readonly record struct TextureKey(uint Address, uint Length, uint Type, uint Width, uint Height,
            uint Depth, uint Pitch, uint Levels, uint FaceStride, uint Palette, uint PaletteEntries);
        private struct BatchDecode
        {
            internal DecodedImage Image;
            internal int DrawStart, Stage;
            internal ulong Scratch;
            internal uint Start, End, PaletteStart, PaletteEnd; // guest memory read
            internal bool Ordered; // the batch writes its memory: decode at use
            internal bool Stale; // ordered, not decoded since its memory was written
            internal bool Current; // cached contents still valid: no decode
        }
        private readonly List<DecodedImage> decodedImages = new(64);
        private readonly List<BatchDecode> batchDecodes = new(DecodedEntries);
        private readonly Dictionary<TextureKey, int> batchDecodeIndex = new(DecodedEntries);
        private readonly Dictionary<(int Texture, bool Base, int Sampler), int> decodedEntryIndex = new(DecodedEntries);
        private readonly (int Texture, bool Base, int Sampler)[] decodedEntries = new (int, bool, int)[DecodedEntries];
        private int decodedEntryCount;
        // Draw state offset -> four 16-bit stage entries (entry + 1, 0 = software).
        private readonly Dictionary<int, ulong> drawDecoded = new(1024);

        // Called before the Kelvin pipeline layout exists (set 2 of that layout).
        private int CreateDecodedSetLayout()
        {
            var binding = new VkDescriptorSetLayoutBinding { binding = 0, descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = DecodedEntries, stageFlags = VkShaderStageFlags.Fragment };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &binding };
            VkResult status = api.vkCreateDescriptorSetLayout(in layout, out decodedSetLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox decoded texture descriptor layout: {status}."; return -2; }
            return 0;
        }

        private int CreateDecodedTextureResources()
        {
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, DecodedFormat, out VkFormatProperties format);
            const VkFormatFeatureFlags required = VkFormatFeatureFlags.SampledImage | VkFormatFeatureFlags.SampledImageFilterLinear | VkFormatFeatureFlags.TransferDst;
            var count = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = DecodedEntries * NV2A.SurfaceSlots };
            var pool = new VkDescriptorPoolCreateInfo { maxSets = NV2A.SurfaceSlots, poolSizeCount = 1, pPoolSizes = &count };
            VkResult status = api.vkCreateDescriptorPool(in pool, out decodedDescriptorPool);
            if (status != VkResult.Success) { ErrorContext = $"Xbox decoded texture descriptor pool: {status}."; return -2; }
            VkDescriptorSetLayout setLayout = decodedSetLayout;
            var alloc = new VkDescriptorSetAllocateInfo { descriptorPool = decodedDescriptorPool, descriptorSetCount = 1, pSetLayouts = &setLayout };
            for (int i = 0; i < NV2A.SurfaceSlots; i++)
            {
                status = api.vkAllocateDescriptorSets(in alloc, out decodedSets[i]);
                decodedSetEmpty[i] = false;
                if (status != VkResult.Success) { ErrorContext = $"Xbox decoded texture descriptor set: {status}."; return -2; }
            }
            for (int index = 0; index < decodedSamplers.Length; index++)
            {
                int v = index % 3, u = index / 3 % 3, mip = index / 9 % 2, mag = index / 18 % 2, min = index / 36;
                static VkSamplerAddressMode Address(int mode) => mode switch
                { 0 => VkSamplerAddressMode.Repeat, 1 => VkSamplerAddressMode.MirroredRepeat, _ => VkSamplerAddressMode.ClampToEdge };
                var sampler = new VkSamplerCreateInfo
                {
                    magFilter = mag != 0 ? VkFilter.Linear : VkFilter.Nearest, minFilter = min != 0 ? VkFilter.Linear : VkFilter.Nearest,
                    mipmapMode = mip != 0 ? VkSamplerMipmapMode.Linear : VkSamplerMipmapMode.Nearest,
                    addressModeU = Address(u), addressModeV = Address(v), addressModeW = VkSamplerAddressMode.ClampToEdge,
                    minLod = 0, maxLod = 1000
                };
                status = api.vkCreateSampler(in sampler, out decodedSamplers[index]);
                if (status != VkResult.Success) { ErrorContext = $"Xbox decoded texture sampler: {status}."; return -2; }
            }
            if ((format.optimalTilingFeatures & required) != required) return 0; // software sampling only
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, DecodedDepthFormat, out VkFormatProperties depth);
            depthDecodeLinear = (depth.optimalTilingFeatures & required) == required;
            if (CreateDecodedImage(1, 1, 1, 1, DecodedFormat, out dummyDecoded) < 0) return -2;
            var push = new VkPushConstantRange { size = (uint)sizeof(KelvinRasterPush), stageFlags = VkShaderStageFlags.Compute };
            VkDescriptorSetLayout surfaceLayout = surfaceSetLayout;
            var layoutInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 1, pSetLayouts = &surfaceLayout, pushConstantRangeCount = 1, pPushConstantRanges = &push };
            status = api.vkCreatePipelineLayout(in layoutInfo, out decodePipelineLayout);
            if (status != VkResult.Success) { ErrorContext = $"Xbox texture decode layout: {status}."; return -2; }
            if (LoadKelvinShader("KelvinDecode.comp.spv", out VkShaderModule module) < 0) return -2;
            fixed (byte* entry = "main\0"u8)
            {
                var stage = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Compute, module = module, pName = entry };
                var info = new VkComputePipelineCreateInfo { stage = stage, layout = decodePipelineLayout };
                status = api.vkCreateComputePipeline(kelvinPipelineCache, info, out decodePipeline);
                ShaderBuild.Step();
            }
            api.vkDestroyShaderModule(module);
            if (status != VkResult.Success) { ErrorContext = $"Xbox texture decode pipeline: {status}."; return -2; }
            decodeAvailable = true;
            return 0;
        }

        private int CreateDecodedImage(uint width, uint height, uint levels, uint layers, VkFormat format, out DecodedImage? decoded)
        {
            decoded = null;
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = format, extent = new VkExtent3D(width, height, 1),
                mipLevels = levels, arrayLayers = layers, samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined
            };
            var image = new DecodedImage { Width = width, Height = height, Levels = levels, Layers = layers, Format = format };
            VkResult status = api.vkCreateImage(in info, out image.Image);
            if (status != VkResult.Success) { ErrorContext = $"Xbox decoded texture image: {status}."; return -2; }
            api.vkGetImageMemoryRequirements(image.Image, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (type < 0) { api.vkDestroyImage(image.Image); return type; }
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            status = api.vkAllocateMemory(&allocation, out image.Memory);
            if (status == VkResult.Success) status = api.vkBindImageMemory(image.Image, image.Memory, 0);
            if (status != VkResult.Success) { DestroyDecodedImage(image); ErrorContext = $"Xbox decoded texture memory: {status}."; return -2; }
            var view = new VkImageViewCreateInfo
            {
                image = image.Image, viewType = VkImageViewType.Image2DArray, format = format,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, levels, 0, layers)
            };
            status = api.vkCreateImageView(in view, out image.Full);
            view.subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, layers);
            if (status == VkResult.Success) status = api.vkCreateImageView(in view, out image.Base);
            if (status != VkResult.Success) { DestroyDecodedImage(image); ErrorContext = $"Xbox decoded texture view: {status}."; return -2; }
            decoded = image;
            return 0;
        }

        private void DestroyDecodedImage(DecodedImage image)
        {
            if (image.Base != VkImageView.Null) api.vkDestroyImageView(image.Base);
            if (image.Full != VkImageView.Null) api.vkDestroyImageView(image.Full);
            if (image.Image != VkImage.Null) api.vkDestroyImage(image.Image);
            if (image.Memory != VkDeviceMemory.Null) api.vkFreeMemory(image.Memory);
        }

        // A free image of these dimensions (its last batch retired), else a new one.
        private DecodedImage? AcquireDecodedImage(uint width, uint height, uint levels, uint layers, VkFormat format, ulong completed)
        {
            int idle = -1;
            for (int i = 0; i < decodedImages.Count; i++)
            {
                DecodedImage image = decodedImages[i];
                if (image.InBatch || image.Cached || image.LastUse > completed) continue;
                if (image.Width == width && image.Height == height && image.Levels == levels && image.Layers == layers && image.Format == format)
                { image.InBatch = true; return image; }
                idle = i;
            }
            if (decodedImages.Count >= DecodedImageLimit)
            {
                if (idle < 0) return null;
                DestroyDecodedImage(decodedImages[idle]);
                decodedImages.RemoveAt(idle);
            }
            if (CreateDecodedImage(width, height, levels, layers, format, out DecodedImage? created) < 0 || created == null) return null;
            created.InBatch = true;
            decodedImages.Add(created);
            return created;
        }

        private static ulong DecodedImageBytes(uint width, uint height, uint levels, uint layers, uint texel)
        {
            ulong bytes = 0;
            for (uint level = 0; level < levels; level++)
                bytes += (ulong)Math.Max(1u, width >> (int)level) * Math.Max(1u, height >> (int)level) * layers * texel;
            return bytes;
        }
        private static bool CachedTextureCurrent(CachedTexture cached) =>
            !JITx86_x86ia32.SurfacePagesChanged(cached.Start, cached.End) &&
            (cached.PaletteEnd <= cached.PaletteStart || !JITx86_x86ia32.SurfacePagesChanged(cached.PaletteStart, cached.PaletteEnd));
        private void DropCachedTexture(TextureKey key, CachedTexture cached)
        {
            textureCache.Remove(key);
            cached.Image.Cached = false; // back to the pool once its last batch retires
            textureCacheBytes -= DecodedImageBytes(cached.Image.Width, cached.Image.Height, cached.Image.Levels, cached.Image.Layers, (uint)cached.Image.TexelBytes);
        }
        private void EvictTextureCache(ulong completed)
        {
            List<TextureKey>? evict = null;
            ulong bytes = textureCacheBytes;
            foreach (var (key, cached) in textureCache)
            {
                if (bytes <= TextureCacheBudget) break;
                if (cached.Image.InBatch || cached.Image.LastUse > completed) continue;
                (evict ??= new()).Add(key);
                bytes -= DecodedImageBytes(cached.Image.Width, cached.Image.Height, cached.Image.Levels, cached.Image.Layers, (uint)cached.Image.TexelBytes);
            }
            if (evict != null) foreach (TextureKey key in evict) DropCachedTexture(key, textureCache[key]);
        }
        // A live render-target watch on any page of [start, end): such a texture
        // is not cached (re-arming would hide a store from the attachment).
        private bool AttachmentWatchesRange(uint start, uint end)
        {
            if (end <= start) return false;
            uint first = start >> 12, last = (end - 1) >> 12;
            bool Hits(in SurfaceInterval watch) => watch.End > watch.Start && (watch.Start >> 12) <= last && first <= ((watch.End - 1) >> 12);
            if (Hits(in colorWatch) || Hits(in depthWatch)) return true;
            for (int i = 0; i < enhancedColors.Length; i++) if (enhancedColors[i].Valid && Hits(in enhancedColors[i].Watch)) return true;
            for (uint format = 1; format <= 2; format++)
                for (int i = 0; i < DepthCacheCount; i++) if (enhancedDepth[format, i].Valid && Hits(in enhancedDepth[format, i].Watch)) return true;
            return false;
        }

        // Some write range has End > start and Start < end. The ranges are
        // sorted and merged (MergeIntervals): the first with End > start has
        // the lowest Start of those.
        private bool IntersectsBatchWrites(uint start, uint end)
        {
            int lo = 0, hi = surfaceWriteRanges.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (surfaceWriteRanges[mid].End <= start) lo = mid + 1;
                else hi = mid;
            }
            return lo < surfaceWriteRanges.Count && surfaceWriteRanges[lo].Start < end;
        }

        private bool OverlapsBatchWrites(uint address, uint length)
        {
            if (length == 0) return false;
            uint first = address & ~3u;
            ulong end = ((ulong)address + length + 3) & ~3ul;
            int lo = 0, hi = surfaceWriteRanges.Count;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (surfaceWriteRanges[mid].End <= first) lo = mid + 1;
                else hi = mid;
            }
            return lo < surfaceWriteRanges.Count && surfaceWriteRanges[lo].Start < end;
        }

        private static int DecodedSamplerIndex(bool linearMin, bool linearMag, bool linearMip, uint u, uint v)
        {
            static int Address(uint mode) => mode == 1 ? 0 : mode == 2 ? 1 : 2;
            return ((((linearMin ? 1 : 0) * 2 + (linearMag ? 1 : 0)) * 2 + (linearMip ? 1 : 0)) * 3 + Address(u)) * 3 + Address(v);
        }

        // Formats whose channels RGBA16 holds exactly (1, 4 and 8 bits).
        private const uint MaximumSlices = 256;
        private static bool ExactVolumeType(uint type) => type is 0x00 or 0x01 or 0x04 or 0x06 or 0x07 or 0x0B or 0x19 or 0x1A or 0x3A or 0x3B or 0x3C;

        // Worker, before recording: choose the decoded textures of this batch.
        private void PrepareDecodedTextures(ReadOnlySpan<NV2A.SurfaceTransfer> transfers, SurfaceSlot slot)
        {
            batchDecodes.Clear(); batchDecodeIndex.Clear(); decodedEntryIndex.Clear(); drawDecoded.Clear();
            decodedEntryCount = 0; staleOrderedDecodes = 0;
            if (!decodeAvailable) return;
            foreach (DecodedImage image in decodedImages) image.InBatch = false;
            ulong completed = 0;
            if (api.vkGetSemaphoreCounterValue(timeline, &completed) != VkResult.Success) return;
            // This batch's GPU writes end the cached contents they overlap (the
            // textures it samples there are decoded in order, see Ordered).
            if (surfaceWriteRanges.Count != 0 && textureCache.Count != 0)
            {
                List<TextureKey>? stale = null;
                foreach (var (key, cached) in textureCache)
                    if (IntersectsBatchWrites(cached.Start, cached.End) || IntersectsBatchWrites(cached.PaletteStart, cached.PaletteEnd))
                        (stale ??= new()).Add(key);
                if (stale != null) foreach (TextureKey key in stale) DropCachedTexture(key, textureCache[key]);
            }
            uint[] words = BatchDrawState;
            ulong scratch = 0;
            foreach (ref readonly NV2A.SurfaceTransfer transfer in transfers)
            {
                if (transfer.Operation != 4) continue;
                int start = (int)transfer.Mask;
                int registers = start + NV2A.DrawRasterRegisters - 0x1800 / 4;
                uint stages = words[registers + 0x199C / 4];
                ulong packed = 0;
                for (int stage = 0; stage < 4; stage++)
                {
                    uint mode = (stages >> (stage * 5)) & 31;
                    if (mode is 0 or 4 or 5 or 10 or 17 || (words[registers + 0x19CC / 4 + stage] & 0x40000000) == 0) continue;
                    int e = start + NV2A.DrawTextures + stage * 16;
                    uint type = words[e + 4], length = words[e + 5], width = words[e + 1], height = words[e + 2], pitch = words[e + 3];
                    if (length == 0 || type is >= 0x32 and <= 0x36 || words[e + 15] != 0 ||
                        width == 0 || height == 0 || width > 4096 || height > 4096) continue;
                    bool depth = type is >= 0x2A and <= 0x31;
                    bool cube = words[e + 11] != 0;
                    uint slices = words[e + 10];
                    if (slices != 1 && (slices is 0 or > MaximumSlices || cube || pitch != 0 || !ExactVolumeType(type))) continue;
                    uint address = words[registers + 0x19BC / 4 + stage], u = cube ? 3 : address & 7, v = cube ? 3 : (address >> 8) & 7;
                    bool ordered = OverlapsBatchWrites(words[e], length) || OverlapsBatchWrites(words[e + 8], words[e + 9] * 4);
                    // A texture the batch writes is decoded at its use only above
                    // native size (at native size the per-batch decode outweighs
                    // the sampling it saves). Where the scaled attachment serves it
                    // at that draw, its ordered decode is skipped (RecordOrderedDecodes);
                    // otherwise the draw samples the decoded image, not the software path.
                    if (ordered && !Enhanced) continue;
                    uint filter = words[registers + 0x19F4 / 4 + stage];
                    uint minFilter = (filter >> 16) & 63, magFilter = (filter >> 24) & 15;
                    uint storedLevels = Math.Clamp(words[e + 6], 1u, 15u);
                    bool mipmapped = pitch == 0 && storedLevels > 1 && minFilter >= 3;
                    bool linearMin = mipmapped ? minFilter is 4 or 6 : minFilter == 2;
                    bool linearMag = mipmapped ? linearMin : magFilter == 2;
                    // Border addressing reads the decoded levels with the
                    // software sampler's taps (the shader's decodedBorder).
                    if (depth && !depthDecodeLinear && (linearMin || linearMag || (mipmapped && minFilter is 5 or 6))) continue;
                    int sampler = DecodedSamplerIndex(linearMin, linearMag, mipmapped && minFilter is 5 or 6, u, v);
                    if (slices != 1 && storedLevels > (uint)BitOperations.Log2(Math.Max(width, height)) + 1) continue;
                    uint levels = pitch != 0 ? 1 : Math.Min(storedLevels, (uint)BitOperations.Log2(Math.Max(width, height)) + 1);
                    uint layers = cube ? 6u : slices;
                    var key = new TextureKey(words[e], length, type, width, height, slices, pitch, levels, words[e + 11], words[e + 8], words[e + 9]);
                    if (!batchDecodeIndex.TryGetValue(key, out int texture))
                    {
                        // No descriptor entry left for a new texture: the draw uses the software sampler.
                        if (decodedEntryCount == DecodedEntries) continue;
                        uint textureStart = words[e], textureEnd = words[e] + length;
                        uint paletteStart = words[e + 8], paletteEnd = words[e + 8] + words[e + 9] * 4;
                        textureCache.TryGetValue(key, out CachedTexture? cached);
                        if (!ordered && cached != null && CachedTextureCurrent(cached))
                        {
                            // Decoded by an earlier batch, unchanged since: no decode.
                            cached.Image.InBatch = true;
                            texturesReused++;
                            texture = batchDecodes.Count;
                            batchDecodes.Add(new BatchDecode { Image = cached.Image, DrawStart = start, Stage = stage, Current = true,
                                Start = textureStart, End = textureEnd, PaletteStart = paletteStart, PaletteEnd = paletteEnd });
                            batchDecodeIndex.Add(key, texture);
                        }
                        else
                        {
                            ulong bytes = DecodedImageBytes(width, height, levels, layers, depth ? 4u : 8u);
                            if (scratch + bytes > DecodeScratchBytes) continue;
                            bool cache = !ordered && !AttachmentWatchesRange(textureStart, textureEnd) && !AttachmentWatchesRange(paletteStart, paletteEnd);
                            DecodedImage? image;
                            if (cached != null && cache) { image = cached.Image; image.InBatch = true; }
                            else
                            {
                                if (cached != null) DropCachedTexture(key, cached);
                                image = AcquireDecodedImage(width, height, levels, layers, depth ? DecodedDepthFormat : DecodedFormat, completed);
                                if (image == null) continue;
                                if (cache)
                                {
                                    image.Cached = true;
                                    textureCache.Add(key, new CachedTexture { Image = image, Start = textureStart, End = textureEnd, PaletteStart = paletteStart, PaletteEnd = paletteEnd });
                                    textureCacheBytes += bytes;
                                    if (textureCacheBytes > TextureCacheBudget) EvictTextureCache(completed);
                                }
                            }
                            // Watch before the decode reads the texture: any later store is seen.
                            if (cache)
                            {
                                JITx86_x86ia32.RearmSurfacePages(textureStart, textureEnd);
                                JITx86_x86ia32.RearmSurfacePages(paletteStart, paletteEnd);
                            }
                            texture = batchDecodes.Count;
                            batchDecodes.Add(new BatchDecode { Image = image, DrawStart = start, Stage = stage, Scratch = scratch, Ordered = ordered, Stale = ordered,
                                Start = textureStart, End = textureEnd, PaletteStart = paletteStart, PaletteEnd = paletteEnd });
                            if (ordered) staleOrderedDecodes++;
                            else texturesDecoded++;
                            batchDecodeIndex.Add(key, texture);
                            scratch += bytes;
                        }
                    }
                    var entryKey = (texture, !mipmapped, sampler);
                    if (!decodedEntryIndex.TryGetValue(entryKey, out int entry))
                    {
                        if (decodedEntryCount == DecodedEntries) continue;
                        entry = decodedEntryCount++;
                        decodedEntries[entry] = entryKey;
                        decodedEntryIndex.Add(entryKey, entry);
                    }
                    packed |= (ulong)(entry + 1) << (stage * 16);
                }
                if (packed != 0) drawDecoded[start] = packed;
            }
            // Every draw binds the set, also in a batch that decodes nothing: it must not be
            // unwritten, nor keep an earlier batch's images, which may be destroyed by now.
            if (decodedEntryCount == 0 && decodedSetEmpty[slot.Index]) return;
            decodedSetEmpty[slot.Index] = decodedEntryCount == 0;
            var images = stackalloc VkDescriptorImageInfo[DecodedEntries];
            for (int i = 0; i < DecodedEntries; i++)
            {
                if (i < decodedEntryCount)
                {
                    var (texture, baseLevel, sampler) = decodedEntries[i];
                    DecodedImage image = batchDecodes[texture].Image;
                    images[i] = new VkDescriptorImageInfo { sampler = decodedSamplers[sampler], imageView = baseLevel ? image.Base : image.Full, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
                }
                else images[i] = new VkDescriptorImageInfo { sampler = decodedSamplers[0], imageView = dummyDecoded!.Full, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
            }
            var write = new VkWriteDescriptorSet { dstSet = decodedSets[slot.Index], dstBinding = 0, descriptorCount = DecodedEntries,
                descriptorType = VkDescriptorType.CombinedImageSampler, pImageInfo = images };
            api.vkUpdateDescriptorSets(1, &write, 0, null);
        }

        private void ImageLayoutBarrier(DecodedImage image, VkImageLayout layout)
        {
            var source = KelvinImageAccess(image.Layout);
            var destination = KelvinImageAccess(layout);
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = source.Stage, srcAccessMask = source.Access, dstStageMask = destination.Stage, dstAccessMask = destination.Access,
                oldLayout = image.Layout == VkImageLayout.ShaderReadOnlyOptimal && layout == VkImageLayout.TransferDstOptimal ? VkImageLayout.Undefined : image.Layout,
                newLayout = layout, srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = image.Image,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, image.Levels, 0, image.Layers)
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(surfaceCommand, &dependency);
            image.Layout = layout;
        }

        // Recorded at the start of the batch, after the staging copies: every
        // texture the batch does not write.
        private void RecordTextureDecodes(SurfaceSlot slot)
        {
            if (dummyDecoded != null && dummyDecoded.Layout != VkImageLayout.ShaderReadOnlyOptimal)
                ImageLayoutBarrier(dummyDecoded, VkImageLayout.ShaderReadOnlyOptimal);
            int[] pending = new int[batchDecodes.Count];
            int count = 0;
            for (int i = 0; i < batchDecodes.Count; i++)
            {
                if (!batchDecodes[i].Ordered && !batchDecodes[i].Current) pending[count++] = i;
                // An ordered decode is skipped when an attachment serves its draw; the image
                // stays bound all the same, so a new one needs its layout before any draw.
                else if (batchDecodes[i].Image.Layout == VkImageLayout.Undefined)
                    ImageLayoutBarrier(batchDecodes[i].Image, VkImageLayout.ShaderReadOnlyOptimal);
            }
            RecordDecodes(pending.AsSpan(0, count));
        }

        // Before a draw that samples textures the batch writes: decode those not
        // decoded since the last GPU write to guest memory. Caller has ended the
        // rendering scope and flushed every attachment the draw depends on.
        private bool OrderedDecodePending(int start, bool useColor)
        {
            if (staleOrderedDecodes == 0 || !drawDecoded.TryGetValue(start, out ulong packed)) return false;
            for (int stage = 0; stage < 4; stage++)
            {
                uint entry = (uint)(packed >> (stage * 16)) & 0xFFFF;
                if (entry == 0 || AttachmentServes(start, stage, useColor)) continue;
                if (batchDecodes[decodedEntries[entry - 1].Texture].Stale) return true;
            }
            return false;
        }
        // A GPU write to guest memory [start, end) inside the batch.
        private void GuestMemoryWritten(uint start, uint end)
        {
            if (batchDecodes.Count == 0 || end <= start) return;
            for (int i = 0; i < batchDecodes.Count; i++)
            {
                BatchDecode decode = batchDecodes[i];
                if (!decode.Ordered || decode.Stale) continue;
                if ((decode.Start < end && start < decode.End) || (decode.PaletteStart < end && start < decode.PaletteEnd))
                {
                    decode.Stale = true;
                    batchDecodes[i] = decode;
                    staleOrderedDecodes++;
                }
            }
        }
        // The scaled attachment serves this stage (it wins over a decoded image).
        private bool AttachmentServes(int start, int stage, bool useColor) =>
            AnyEnhancedColor && EnhancedTexture(start, stage, useColor, out _, out _, out _);
        private void RecordOrderedDecodes(int start, bool useColor)
        {
            if (staleOrderedDecodes == 0 || !drawDecoded.TryGetValue(start, out ulong packed)) return;
            Span<int> pending = stackalloc int[4];
            int count = 0;
            for (int stage = 0; stage < 4; stage++)
            {
                uint entry = (uint)(packed >> (stage * 16)) & 0xFFFF;
                if (entry == 0 || AttachmentServes(start, stage, useColor)) continue;
                int texture = decodedEntries[entry - 1].Texture;
                BatchDecode decode = batchDecodes[texture];
                if (!decode.Stale) continue;
                decode.Stale = false;
                batchDecodes[texture] = decode;
                staleOrderedDecodes--;
                pending[count++] = texture;
            }
            RecordDecodes(pending[..count]);
        }

        private void RecordDecodes(ReadOnlySpan<int> textures)
        {
            if (textures.IsEmpty) return;
            SurfaceBarrier(VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite);
            api.vkCmdBindPipeline(surfaceCommand, VkPipelineBindPoint.Compute, decodePipeline);
            VkDescriptorSet set = surfaceSlots[surfaceProducer].Descriptor;
            api.vkCmdBindDescriptorSets(surfaceCommand, VkPipelineBindPoint.Compute, decodePipelineLayout, 0, 1, &set, 0, null);
            surfaceComputeBound = false;
            foreach (int texture in textures)
            {
                BatchDecode decode = batchDecodes[texture];
                DecodedImage image = decode.Image;
                ulong offset = decode.Scratch;
                bool depth = image.Format == DecodedDepthFormat;
                for (uint level = 0; level < image.Levels; level++)
                {
                    uint width = Math.Max(1u, image.Width >> (int)level), height = Math.Max(1u, image.Height >> (int)level);
                    var push = new KelvinRasterPush();
                    push.Transfer.Operation = level; push.Transfer.Width = width; push.Transfer.Height = height;
                    push.Transfer.Mask = (uint)decode.DrawStart; push.Transfer.Value = (uint)decode.Stage | (depth ? 0x100u : 0u);
                    push.Transfer.Alpha = (uint)(offset / 4);
                    api.vkCmdPushConstants(surfaceCommand, decodePipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(KelvinRasterPush), &push);
                    api.vkCmdDispatch(surfaceCommand, (width + 7) / 8, (height + 7) / 8, image.Layers);
                    offset += (ulong)width * height * image.Layers * image.TexelBytes;
                }
            }
            SurfaceBarrier(VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
            var regions = stackalloc VkBufferImageCopy[15];
            foreach (int texture in textures)
            {
                BatchDecode decode = batchDecodes[texture];
                DecodedImage image = decode.Image;
                ImageLayoutBarrier(image, VkImageLayout.TransferDstOptimal);
                ulong offset = decode.Scratch;
                for (uint level = 0; level < image.Levels; level++)
                {
                    uint width = Math.Max(1u, image.Width >> (int)level), height = Math.Max(1u, image.Height >> (int)level);
                    regions[level] = new VkBufferImageCopy
                    {
                        bufferOffset = offset,
                        imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, level, 0, image.Layers),
                        imageExtent = new VkExtent3D(width, height, 1)
                    };
                    offset += (ulong)width * height * image.Layers * image.TexelBytes;
                }
                api.vkCmdCopyBufferToImage(surfaceCommand, surfaceScratch, image.Image, VkImageLayout.TransferDstOptimal, image.Levels, regions);
                ImageLayoutBarrier(image, VkImageLayout.ShaderReadOnlyOptimal);
            }
            // The scratch head is free again for blits and resolves.
            SurfaceBarrier(VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
        }

        // After submission: the images are in use until this batch retires.
        private void FinishDecodedTextures(ulong submitted)
        {
            foreach (BatchDecode decode in batchDecodes) { decode.Image.LastUse = submitted; decode.Image.InBatch = false; }
        }

        // After the attachment capture: a stage still pointing at a stale ordered
        // decode (not recorded for this draw) samples guest memory instead.
        private void DropStaleDecodes(KelvinRasterPush* push, int start)
        {
            if (staleOrderedDecodes == 0 || !drawDecoded.TryGetValue(start, out ulong packed)) return;
            for (int stage = 0; stage < 4; stage++)
            {
                uint entry = (uint)(packed >> (stage * 16)) & 0xFFFF;
                if (entry == 0 || (push->Index[stage] & 255) != 0 || (push->Index[stage] >> 8) != entry) continue;
                if (batchDecodes[decodedEntries[entry - 1].Texture].Stale) push->Index[stage] = 0;
            }
        }
        private void CaptureDecodedTextures(KelvinRasterPush* push, int start)
        {
            if (drawDecoded.Count == 0 || !drawDecoded.TryGetValue(start, out ulong packed)) return;
            for (int stage = 0; stage < 4; stage++)
            {
                uint entry = (uint)(packed >> (stage * 16)) & 0xFFFF;
                if (entry != 0) push->Index[stage] = entry << 8;
            }
        }

        private void ReleaseDecodedTextureResources()
        {
            foreach (DecodedImage image in decodedImages) DestroyDecodedImage(image);
            decodedImages.Clear();
            if (dummyDecoded != null) { DestroyDecodedImage(dummyDecoded); dummyDecoded = null; }
            foreach (VkSampler sampler in decodedSamplers) if (sampler != VkSampler.Null) api.vkDestroySampler(sampler);
            Array.Clear(decodedSamplers);
            if (decodePipeline != VkPipeline.Null) api.vkDestroyPipeline(decodePipeline);
            if (decodePipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(decodePipelineLayout);
            if (decodedDescriptorPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(decodedDescriptorPool);
            if (decodedSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(decodedSetLayout);
            decodePipeline = VkPipeline.Null; decodePipelineLayout = VkPipelineLayout.Null;
            decodedDescriptorPool = VkDescriptorPool.Null; decodedSetLayout = VkDescriptorSetLayout.Null;
            decodeAvailable = false;
        }
    }
}
