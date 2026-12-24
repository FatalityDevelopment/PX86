using PX86.GCEmulator.Memory;
using Vortice.Vulkan;
using TextureKey = (uint Image, uint Even, uint Odd, uint Address, uint Palette, uint Mode, uint Lod, bool Enabled);

namespace PX86.GCEmulator.GX
{
    // Above native size every EFB copy has two results: the encoded native-size
    // words for main RAM (DisplayCopy.cs), and an image of the same content at
    // the internal resolution. While main RAM still holds what the copy wrote,
    // a texture or the VI picture that reads those bytes uses the image.
    public sealed unsafe partial class GCVulkan
    {
        private sealed class EnhancedCopy
        {
            public readonly TextureImage Image = new();
            public readonly VkDescriptorSet[] Sets = new VkDescriptorSet[2];    // per EFB plane read
            public ulong PresentedFrame;    // last presentation that reads the image
            // The bytes the copy wrote: Rows rows of RowBytes, Stride apart.
            public uint Destination, Stride;
            public int RowBytes, Rows;
            public int NativeWidth, NativeHeight;
            public bool Display;
            public int Format;              // texture format that decodes the bytes as the image holds them
            public ulong Stamp;             // write epoch at which RAM was last known to hold the copy
            public ulong Sequence;          // its pending copy
            public ulong LastUsed;
            public bool Marking;            // unchanged by the copy being written, whose pages it shares
            // The copy's bytes in its first and last page, where other data can be written too.
            public uint[] Head = [], Tail = [];
            public int HeadBytes, TailBytes;
            public ulong End => Destination + (ulong)Stride * (uint)(Rows - 1) + (uint)RowBytes;
            public bool Contiguous => Rows == 1 || Stride == (uint)RowBytes;
        }

        // Copies main RAM may still hold, oldest first: where two overlap the newer one's bytes are in RAM.
        private readonly List<EnhancedCopy> enhancedCopies = new();
        // Images without a copy. The queue orders every use, so one is rewritten without a wait.
        private readonly List<EnhancedCopy> idleCopies = new();
        private long enhancedBytes;
        private ulong enhancedSerial;
        private uint enhancedStart = uint.MaxValue, enhancedEnd;
        private const int EnhancedCopyLimit = 192;
        private const long EnhancedCopyBudget = 256L * 1024 * 1024;
        private long EnhancedBudget => Math.Max(EnhancedCopyBudget, 12L * EfbWidth * EfbHeight * 4);

        private VkDescriptorSetLayout enhancedSetLayout;
        private VkDescriptorPool enhancedPool;
        private VkPipelineLayout enhancedPipelineLayout;
        private VkPipeline enhancedPipeline;

        // The texture format whose decode gives the channels a texture copy stores.
        private static int CopyTextureFormat(int format) => format switch
        {
            0 => 0, 2 => 2, 3 or 11 or 12 => 3, 4 => 4, 5 => 5, 6 => 6, _ => 1
        };

        private void UpdateEnhancedRange()
        {
            enhancedStart = uint.MaxValue;
            enhancedEnd = 0;
            foreach (EnhancedCopy copy in enhancedCopies)
            {
                enhancedStart = Math.Min(enhancedStart, copy.Destination);
                enhancedEnd = Math.Max(enhancedEnd, (uint)copy.End);
            }
        }

        private void DropEnhancedCopy(int index)
        {
            EnhancedCopy copy = enhancedCopies[index];
            enhancedCopies.RemoveAt(index);
            idleCopies.Add(copy);
            for (int i = presentRegions.Count - 1; i >= 0; i--)
                if (ReferenceEquals(presentRegions[i].Copy, copy)) { presentRegions.Clear(); break; }
            if (PendingCopyAlive(copy.Sequence, out _))
            {
                if (copy.HeadBytes != 0) CancelPendingFills(copy.Head);
                if (copy.TailBytes != 0) CancelPendingFills(copy.Tail);
            }
            UpdateEnhancedRange();
        }

        // RAM no longer holds this copy: what older copies left beneath it is unknown as well.
        private void InvalidateEnhancedCopy(int index)
        {
            EnhancedCopy copy = enhancedCopies[index];
            DropEnhancedCopy(index);
            for (int i = index - 1; i >= 0; i--)
                if (Overlaps(enhancedCopies[i], copy.Destination, copy.Stride, copy.RowBytes, copy.Rows)) DropEnhancedCopy(i);
        }

        private static bool Overlaps(EnhancedCopy copy, uint destination, uint stride, int rowBytes, int rows)
        {
            ulong end = destination + (ulong)stride * (uint)(rows - 1) + (uint)rowBytes;
            if (copy.Destination >= end || copy.End <= destination) return false;
            if (copy.Stride != stride || stride <= (uint)rowBytes || copy.Contiguous) return true;
            // Rows of one pitch: apart when their columns are.
            uint offset = (uint)((copy.Destination + (ulong)stride * 0x10000 - destination) % stride);
            return offset < (uint)rowBytes || offset + (uint)copy.RowBytes > stride;
        }

        private static bool Covers(EnhancedCopy copy, uint destination, uint stride, int rowBytes, int rows)
        {
            if (stride == (uint)rowBytes || rows == 1)
                return copy.Destination >= destination && copy.End <= destination + (ulong)rowBytes * (uint)rows;
            if (copy.Destination < destination || copy.Stride != stride) return false;
            uint offset = copy.Destination - destination;
            return offset % stride + (uint)copy.RowBytes <= (uint)rowBytes && offset / stride + (uint)copy.Rows <= (uint)rows;
        }

        // Whether main RAM (or a pending readback on its way there) still holds the copy.
        private bool EnhancedCopyCurrent(EnhancedCopy copy)
        {
            if (copy.Stamp == RAM.GX_RAM_WRITE_EPOCH) return true;
            uint first = copy.Destination >> 12, last = (uint)((copy.End - 1) >> 12);
            ReadOnlySpan<ulong> stamps = RAM.GX_RAM_PAGE_STAMP.AsSpan((int)first, (int)(last - first) + 1);
            if (!stamps.ContainsAnyExceptInRange(0UL, copy.Stamp)) return true;
            // A write to the bytes of a pending copy completes it first: until then
            // the newer stamps are other data on its pages.
            if (PendingCopyAlive(copy.Sequence, out _)) return true;
            if (!copy.Contiguous) return false;
            int head = copy.HeadBytes != 0 ? 1 : 0, tail = copy.TailBytes != 0 ? 1 : 0;
            if (stamps.Length > head + tail && stamps[head..^tail].ContainsAnyExceptInRange(0UL, copy.Stamp)) return false;
            if (head != 0 && stamps[0] > copy.Stamp &&
                !new Span<uint>(RAM.MAIN_RAM + copy.Destination / 4, copy.HeadBytes / 4).SequenceEqual(copy.Head.AsSpan(0, copy.HeadBytes / 4))) return false;
            if (tail != 0 && stamps[^1] > copy.Stamp &&
                !new Span<uint>(RAM.MAIN_RAM + (copy.End - (uint)copy.TailBytes) / 4, copy.TailBytes / 4).SequenceEqual(copy.Tail.AsSpan(0, copy.TailBytes / 4))) return false;
            copy.Stamp = RAM.GX_RAM_WRITE_EPOCH;
            return true;
        }

        // A copy is about to write these bytes. Copies it replaces go; those that
        // only share its pages, or stay visible around it, are checked first,
        // since the pages' next stamps are this copy's own (CompleteCopy).
        private void ReplaceEnhancedCopies(uint destination, uint stride, int rowBytes, int rows)
        {
            ulong end = destination + (ulong)stride * (uint)(rows - 1) + (uint)rowBytes;
            for (int i = enhancedCopies.Count - 1; i >= 0; i--)
            {
                if (i >= enhancedCopies.Count) continue;
                EnhancedCopy copy = enhancedCopies[i];
                if (copy.Destination >> 12 > (end - 1) >> 12 || (copy.End - 1) >> 12 < destination >> 12) continue;
                if (Covers(copy, destination, stride, rowBytes, rows)) DropEnhancedCopy(i);
                else if (EnhancedCopyCurrent(copy)) copy.Marking = true;
                else InvalidateEnhancedCopy(i);
            }
        }

        // The copy's RAM pages have been stamped.
        public void CompleteCopy()
        {
            if (enhancedCopies.Count == 0) return;
            foreach (EnhancedCopy copy in enhancedCopies)
            {
                if (!copy.Marking) continue;
                copy.Marking = false;
                copy.Stamp = RAM.GX_RAM_WRITE_EPOCH;
            }
        }

        // The copy whose bytes the same copy of an unchanged EFB would write again.
        private bool RepeatsEnhancedCopy(uint destination, uint stride, int rowBytes, int rows)
        {
            for (int i = enhancedCopies.Count - 1; i >= 0; i--)
            {
                EnhancedCopy copy = enhancedCopies[i];
                if (!Overlaps(copy, destination, stride, rowBytes, rows)) continue;
                if (copy.Destination != destination || copy.Stride != stride || copy.RowBytes != rowBytes ||
                    copy.Rows != rows || !ReferenceEquals(copy, lastEnhancedCopy) || !EnhancedCopyCurrent(copy)) return false;
                copy.Marking = true;
                return true;
            }
            return false;
        }
        private EnhancedCopy? lastEnhancedCopy;

        // An image of the copy's scaled size: an idle one, or a new one.
        private int RentEnhancedCopy(int imageWidth, int imageHeight, out EnhancedCopy copy)
        {
            copy = null!;
            for (int i = idleCopies.Count - 1; i >= 0; i--)
            {
                EnhancedCopy idle = idleCopies[i];
                if (idle.Image.Width != imageWidth || idle.Image.Height != imageHeight) continue;
                idleCopies.RemoveAt(i);
                copy = idle;
                return 0;
            }
            long bytes = (long)imageWidth * imageHeight * 4;
            // Least recently used images make room, once nothing in flight reads them.
            ulong presented = 0;
            for (int i = 0; i < idleCopies.Count && (enhancedBytes + bytes > EnhancedBudget || idleCopies.Count + enhancedCopies.Count >= EnhancedCopyLimit);)
            {
                EnhancedCopy idle = idleCopies[i];
                if (idle.PresentedFrame > presented)
                {
                    ulong completed;
                    if (api.vkGetSemaphoreCounterValue(timeline, &completed) == VkResult.Success) presented = completed;
                }
                if (idle.Image.ReferencedBatches != 0 || idle.PresentedFrame > presented) { i++; continue; }
                idleCopies.RemoveAt(i);
                DestroyEnhancedCopy(idle);
            }
            if (enhancedBytes + bytes > EnhancedBudget || idleCopies.Count + enhancedCopies.Count >= EnhancedCopyLimit)
            {
                int coldest = -1;
                for (int i = 0; i < enhancedCopies.Count; i++)
                    if (coldest < 0 || enhancedCopies[i].LastUsed < enhancedCopies[coldest].LastUsed) coldest = i;
                // Its image is free for the next request, after its last use.
                if (coldest >= 0) InvalidateEnhancedCopy(coldest);
            }
            var created = new EnhancedCopy();
            TextureImage image = created.Image;
            image.Width = imageWidth;
            image.Height = imageHeight;
            image.Levels = 1;
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = VkFormat.R8G8B8A8Unorm,
                extent = new VkExtent3D((uint)imageWidth, (uint)imageHeight, 1), mipLevels = 1, arrayLayers = 1,
                samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                usage = VkImageUsageFlags.Storage | VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferSrc,
                sharingMode = VkSharingMode.Exclusive
            };
            VkResult result = api.vkCreateImage(in info, out image.Image);
            if (result != VkResult.Success) { ErrorContext = $"GX scaled copy image {imageWidth}x{imageHeight}: {result}."; return -2; }
            api.vkGetImageMemoryRequirements(image.Image, out VkMemoryRequirements requirements);
            int allocated = HeapAllocate(requirements, VkMemoryPropertyFlags.DeviceLocal, true, out image.Memory);
            if (allocated < 0) return allocated;
            result = api.vkBindImageMemory(image.Image, image.Memory.Memory, image.Memory.Offset);
            if (result != VkResult.Success) { ErrorContext = $"GX scaled copy binding: {result}."; return -2; }
            var view = new VkImageViewCreateInfo
            {
                image = image.Image, viewType = VkImageViewType.Image2D, format = VkFormat.R8G8B8A8Unorm,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            result = api.vkCreateImageView(in view, out image.View);
            if (result != VkResult.Success) { ErrorContext = $"GX scaled copy view: {result}."; return -2; }
            VkDescriptorSetLayout layout = enhancedSetLayout;
            var allocation = new VkDescriptorSetAllocateInfo { descriptorPool = enhancedPool, descriptorSetCount = 1, pSetLayouts = &layout };
            var storage = new VkDescriptorImageInfo { imageView = image.View, imageLayout = VkImageLayout.General };
            for (int plane = 0; plane < 2; plane++)
            {
                result = api.vkAllocateDescriptorSets(in allocation, out created.Sets[plane]);
                if (result != VkResult.Success) { ErrorContext = $"GX scaled copy descriptors: {result}."; return -2; }
                WriteEfbDescriptor(created.Sets[plane], plane);
                var write = new VkWriteDescriptorSet
                {
                    dstSet = created.Sets[plane], dstBinding = 1, descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageImage, pImageInfo = &storage
                };
                api.vkUpdateDescriptorSets(1, &write, 0, null);
            }
            image.Bytes = bytes;
            enhancedBytes += bytes;
            copy = created;
            return 0;
        }

        private void DestroyEnhancedCopy(EnhancedCopy copy)
        {
            foreach (VkDescriptorSet allocated in copy.Sets)
            {
                VkDescriptorSet set = allocated;
                if (set != VkDescriptorSet.Null) api.vkFreeDescriptorSets(enhancedPool, 1, &set);
            }
            if (copy.Image.View != VkImageView.Null) api.vkDestroyImageView(copy.Image.View);
            if (copy.Image.Image != VkImage.Null) api.vkDestroyImage(copy.Image.Image);
            HeapFree(ref copy.Image.Memory);
            enhancedBytes -= copy.Image.Bytes;
        }

        // Records the scaled result next to the native one: the same filter,
        // gamma and channel conversion over raster pixels instead of EFB pixels.
        private int RecordEnhancedCopy(in CopyParameters native, uint destination, uint stride, int rowBytes, int rows)
        {
            bool display = native.Mode == 0;
            int nativeWidth = display ? native.Width : native.Columns * native.TileWidth;
            int nativeHeight = display ? native.Height : native.Rows * native.TileHeight;
            int scale = display ? 1 : native.Scale;
            int rented = RentEnhancedCopy(Scaled(nativeWidth), Scaled(nativeHeight), out EnhancedCopy copy);
            if (rented < 0) return rented;
            copy.Destination = destination;
            copy.Stride = stride;
            copy.RowBytes = rowBytes;
            copy.Rows = rows;
            copy.NativeWidth = nativeWidth;
            copy.NativeHeight = nativeHeight;
            copy.Display = display;
            copy.Format = display ? -1 : CopyTextureFormat(native.DestinationFormat);
            copy.LastUsed = ++enhancedSerial;
            copy.Marking = true;
            enhancedCopies.Add(copy);
            lastEnhancedCopy = copy;
            UpdateEnhancedRange();
            // The bound textures may name this image for its previous content.
            boundAdvance = ulong.MaxValue;
            drawStateValid = false;

            CopyParameters parameters = native;
            parameters.RenderScale = 1;
            parameters.Scale = scale;
            parameters.Left = Scaled(native.Left);
            parameters.Top = Scaled(native.Top);
            parameters.Width = copy.Image.Width;
            parameters.Height = copy.Image.Height;
            parameters.FirstRow = Scaled(native.FirstRow);
            parameters.LastRow = Scaled(native.LastRow + 1) - 1;
            parameters.Columns = Math.Min(Scaled(native.Left + nativeWidth * scale), EfbWidth);
            parameters.Rows = Math.Min(Scaled(native.Top + nativeHeight * scale), EfbHeight);

            var image = new VkImageMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.None,
                dstStageMask = VkPipelineStageFlags2.ComputeShader, dstAccessMask = VkAccessFlags2.ShaderStorageWrite,
                oldLayout = VkImageLayout.Undefined, newLayout = VkImageLayout.General,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = copy.Image.Image,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &image };
            api.vkCmdPipelineBarrier2(drawCommand, &dependency);
            api.vkCmdBindPipeline(drawCommand, VkPipelineBindPoint.Compute, enhancedPipeline);
            VkDescriptorSet set = copy.Sets[CopyPlane(native)];
            api.vkCmdBindDescriptorSets(drawCommand, VkPipelineBindPoint.Compute, enhancedPipelineLayout, 0, 1, &set, 0, null);
            api.vkCmdPushConstants(drawCommand, enhancedPipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(CopyParameters), &parameters);
            api.vkCmdDispatch(drawCommand, (uint)((parameters.Width + 7) / 8), (uint)((parameters.Height + 7) / 8), 1);
            image.srcStageMask = VkPipelineStageFlags2.ComputeShader;
            image.srcAccessMask = VkAccessFlags2.ShaderStorageWrite;
            image.dstStageMask = VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.AllTransfer;
            image.dstAccessMask = VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.TransferRead;
            image.oldLayout = VkImageLayout.General;
            image.newLayout = VkImageLayout.ShaderReadOnlyOptimal;
            api.vkCmdPipelineBarrier2(drawCommand, &dependency);
            MarkTextureReference(copy.Image);
            return 0;
        }

        // The newest copy's bytes in the pages it shares with other data arrive with its readback.
        private void SnapshotEnhancedCopy()
        {
            EnhancedCopy copy = lastEnhancedCopy!;
            int index = (pendingHead + pendingCount - 1) % CopySlots;
            copy.Sequence = pendingCopies[index].Sequence;
            copy.HeadBytes = copy.TailBytes = 0;
            if (!copy.Contiguous) return;
            uint first = copy.Destination, end = (uint)copy.End;
            if ((first & 4095) != 0 || end - first < 4096) copy.HeadBytes = (int)Math.Min(4096 - (first & 4095), end - first);
            if ((end & 4095) != 0 && first >> 12 != (end - 1) >> 12) copy.TailBytes = (int)(end & 4095);
            if (copy.HeadBytes != 0)
            {
                if (copy.Head.Length == 0) copy.Head = new uint[1024];
                AddPendingFill(index, copy.Head, 0, first, copy.HeadBytes);
            }
            if (copy.TailBytes != 0)
            {
                if (copy.Tail.Length == 0) copy.Tail = new uint[1024];
                AddPendingFill(index, copy.Tail, 0, end - (uint)copy.TailBytes, copy.TailBytes);
            }
        }

        // A main-RAM texture that is exactly one current copy samples its image.
        private bool BindEnhancedCopy(in TextureKey key, ulong usage, out VkDescriptorImageInfo info)
        {
            info = default;
            uint start = (key.Address & 0x1FFFFF) * 32;
            if (start >= enhancedEnd) return false;
            int width = (int)(key.Image & 1023) + 1, height = (int)(key.Image >> 10 & 1023) + 1;
            int format = (int)(key.Image >> 20 & 15);
            int blockWidth = format is 0 or 1 or 2 or 8 or 9 or 14 ? 8 : 4, blockHeight = format is 0 or 8 or 14 ? 8 : 4;
            int rowBytes = (width + blockWidth - 1) / blockWidth * (format == 6 ? 64 : 32);
            uint end = start + (uint)(rowBytes * ((height + blockHeight - 1) / blockHeight));
            if (end <= enhancedStart) return false;
            for (int i = enhancedCopies.Count - 1; i >= 0; i--)
            {
                if (i >= enhancedCopies.Count) continue;
                EnhancedCopy copy = enhancedCopies[i];
                if (copy.Destination >= end || copy.End <= start) continue;
                if (!EnhancedCopyCurrent(copy)) { InvalidateEnhancedCopy(i); continue; }
                if (copy.Destination != start || copy.Format != format || copy.RowBytes != rowBytes || !copy.Contiguous ||
                    copy.NativeWidth != width || copy.NativeHeight != height || TextureLevels(key, width, height) != 1) return false;
                copy.LastUsed = ++enhancedSerial;
                MarkTextureReference(copy.Image);
                int first = (int)(start >> 12), count = (int)((end - 1) >> 12) - first + 1;
                textureDependencies[textureDependencyCount++] = (first, count);
                RAM.GX_RAM_PAGE_STAMP.AsSpan(first, count).CopyTo(textureDependencyStamps.AsSpan(first, count));
                if (TextureSampler(key, 1, out VkSampler sampler) < 0) return false;
                info = new VkDescriptorImageInfo { imageView = copy.Image.View, sampler = sampler, imageLayout = VkImageLayout.ShaderReadOnlyOptimal };
                return true;
            }
            return false;
        }

        // The VI picture as parts of current display copies, in picture pixels.
        private struct PresentRegion
        {
            public EnhancedCopy Copy;
            public int SourceLeft, SourceTop, SourceRight, SourceBottom;    // raster pixels
            public int Left, Top, Right, Bottom, Lines;                     // picture pixels of Lines lines
        }
        private readonly List<PresentRegion> presentRegions = new();
        private bool presentCovered;

        private void SelectPresentRegions(uint top, uint bottom, bool interlaced, int stride, int imageWidth, int fieldHeight)
        {
            presentRegions.Clear();
            presentCovered = false;
            if (enhancedCopies.Count == 0) return;
            if (!interlaced) MapPresentRegions(top, stride, imageWidth, fieldHeight);
            else
            {
                // The two fields are the alternate lines of one picture, or two
                // pictures of half the lines, of which the later one is shown.
                if (Math.Abs((long)top - bottom) * 2 == stride)
                    MapPresentRegions(Math.Min(top, bottom), stride / 2, imageWidth, fieldHeight * 2);
                if (presentRegions.Count == 0)
                {
                    uint latest = top;
                    for (int i = enhancedCopies.Count - 1; i >= 0; i--)
                    {
                        uint destination = enhancedCopies[i].Destination;
                        if (destination != top && destination != bottom) continue;
                        latest = destination;
                        break;
                    }
                    MapPresentRegions(latest, stride, imageWidth, fieldHeight);
                }
            }
        }

        private void MapPresentRegions(uint origin, int stride, int imageWidth, int lines)
        {
            ulong end = origin + (ulong)(lines - 1) * (uint)stride + (uint)imageWidth * 2;
            for (int i = enhancedCopies.Count - 1; i >= 0; i--)
            {
                if (i >= enhancedCopies.Count) continue;
                EnhancedCopy copy = enhancedCopies[i];
                if (copy.Destination >= end || copy.End <= origin) continue;
                if (!EnhancedCopyCurrent(copy)) { InvalidateEnhancedCopy(i); continue; }
                // Bytes of another layout over the picture: only the native words show them.
                if (!copy.Display || (copy.Stride != (uint)stride && copy.Rows != 1)) { presentRegions.Clear(); return; }
                long offset = (long)copy.Destination - origin;
                int row = (int)Math.Floor((double)offset / stride);
                int column = (int)(offset - (long)row * stride);
                if (column + copy.RowBytes > stride) { row++; column -= stride; }
                column /= 2;
                int left = Math.Max(column, 0), right = Math.Min(column + copy.NativeWidth, imageWidth);
                int first = Math.Max(row, 0), last = Math.Min(row + copy.NativeHeight, lines);
                if (right <= left || last <= first) continue;
                copy.LastUsed = ++enhancedSerial;
                presentRegions.Insert(0, new PresentRegion
                {
                    Copy = copy, Left = left, Top = first, Right = right, Bottom = last, Lines = lines,
                    SourceLeft = Scaled(left - column), SourceTop = Scaled(first - row),
                    SourceRight = Scaled(right - column), SourceBottom = Scaled(last - row)
                });
                if (left == 0 && first == 0 && right == imageWidth && last == lines) { presentCovered = true; return; }
            }
        }

        // The regions over the picture's window rectangle, in one filtered step from the raster.
        private void RecordPresentRegions(VkCommandBuffer command, VkImage target, int x, int y, int outputWidth, int outputHeight)
        {
            foreach (PresentRegion part in presentRegions)
            {
                VkImage source = part.Copy.Image.Image;
                Transition(command, source, VkImageLayout.ShaderReadOnlyOptimal, VkImageLayout.TransferSrcOptimal,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferRead);
                Transition(command, target, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferDstOptimal,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite, VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.TransferWrite);
                var region = new BlitRegion
                {
                    Source = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    SourceStart = new VkOffset3D(part.SourceLeft, part.SourceTop, 0),
                    SourceEnd = new VkOffset3D(part.SourceRight, part.SourceBottom, 1),
                    Destination = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                    DestinationStart = new VkOffset3D(x + part.Left * outputWidth / pendingWidth, y + part.Top * outputHeight / part.Lines, 0),
                    DestinationEnd = new VkOffset3D(x + part.Right * outputWidth / pendingWidth, y + part.Bottom * outputHeight / part.Lines, 1)
                };
                api.vkCmdBlitImage(command, source, VkImageLayout.TransferSrcOptimal, target, VkImageLayout.TransferDstOptimal,
                    1, (VkImageBlit*)&region, VkFilter.Linear);
                Transition(command, source, VkImageLayout.TransferSrcOptimal, VkImageLayout.ShaderReadOnlyOptimal,
                    VkPipelineStageFlags2.AllTransfer, VkAccessFlags2.None, VkPipelineStageFlags2.AllCommands, VkAccessFlags2.ShaderSampledRead);
                part.Copy.PresentedFrame = submittedFrames + 1;
            }
        }

        // The images, once nothing in flight reads them.
        private void ReleaseEnhancedCopies()
        {
            presentRegions.Clear();
            if (enhancedCopies.Count + idleCopies.Count == 0) return;
            api.vkDeviceWaitIdle();
            while (enhancedCopies.Count != 0) DropEnhancedCopy(enhancedCopies.Count - 1);
            foreach (EnhancedCopy copy in idleCopies)
            {
                foreach (List<TextureImage> referenced in referencedTextures) referenced.Remove(copy.Image);
                DestroyEnhancedCopy(copy);
            }
            idleCopies.Clear();
            lastEnhancedCopy = null;
            boundAdvance = ulong.MaxValue;
            drawStateValid = false;
        }

        // Clears that keep the alpha or the color channels: a triangle over the
        // scissor inside the EFB render pass. The color is the draws' push constant.
        private readonly VkPipeline[] clearPipelines = new VkPipeline[2];    // color, alpha
        private const string ClearVertexSource = """
            #version 450
            layout(push_constant) uniform Clear { uint color; } pc;
            layout(location = 0) flat out vec4 color;
            void main()
            {
                color = unpackUnorm4x8(pc.color);
                gl_Position = vec4(gl_VertexIndex == 1 ? 3.0 : -1.0, gl_VertexIndex == 2 ? 3.0 : -1.0, 0.0, 1.0);
            }
            """;
        private const string ClearFragmentSource = """
            #version 450
            layout(location = 0) flat in vec4 color;
            layout(location = 0) out vec4 target;
            void main() { target = color; }
            """;

        private int BuildClearPipelines()
        {
            var modules = stackalloc VkShaderModule[2];
            for (int i = 0; i < 2; i++)
            {
                if (ShaderCompiler.Compile(i == 0 ? ClearVertexSource : ClearFragmentSource, i == 0 ? "gc_clear_vertex" : "gc_clear_fragment",
                    i == 0 ? ShaderKind.Vertex : ShaderKind.Fragment, false, out byte[] bytes, out string error) < 0)
                {
                    ErrorContext = error;
                    return -2;
                }
                fixed (byte* code = bytes)
                {
                    var info = new VkShaderModuleCreateInfo { codeSize = (nuint)bytes.Length, pCode = (uint*)code };
                    VkResult created = api.vkCreateShaderModule(in info, out modules[i]);
                    if (created != VkResult.Success) { ErrorContext = $"GX clear shader: {created}."; return -2; }
                }
            }
            VkResult result = VkResult.Success;
            fixed (byte* entry = "main\0"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = modules[0], pName = entry };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = modules[1], pName = entry };
                var input = new VkPipelineVertexInputStateCreateInfo();
                var assembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                var viewport = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                var rasterization = new VkPipelineRasterizationStateCreateInfo { polygonMode = VkPolygonMode.Fill, lineWidth = 1 };
                var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                var depth = new VkPipelineDepthStencilStateCreateInfo { maxDepthBounds = 1 };
                var states = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                var dynamic = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = states };
                VkFormat format = EfbFormat(0);
                var rendering = new VkPipelineRenderingCreateInfo
                {
                    colorAttachmentCount = 1, pColorAttachmentFormats = &format, depthAttachmentFormat = EfbFormat(1)
                };
                for (int i = 0; i < 2 && result == VkResult.Success; i++)
                {
                    var attachment = new VkPipelineColorBlendAttachmentState
                    {
                        colorWriteMask = i == 0 ? VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B : VkColorComponentFlags.A
                    };
                    var blend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &attachment };
                    var info = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &rendering, stageCount = 2, pStages = stages,
                        pVertexInputState = &input, pInputAssemblyState = &assembly, pViewportState = &viewport,
                        pRasterizationState = &rasterization, pMultisampleState = &multisample,
                        pDepthStencilState = &depth, pColorBlendState = &blend, pDynamicState = &dynamic,
                        layout = drawPipelineLayout
                    };
                    result = api.vkCreateGraphicsPipeline(drawPipelineCache, info, out clearPipelines[i]);
                    ShaderBuild.Step();
                }
            }
            for (int i = 0; i < 2; i++) api.vkDestroyShaderModule(modules[i]);
            if (result != VkResult.Success) { ErrorContext = $"GX clear pipeline: {result}."; return -2; }
            return 0;
        }

        private int InitializeEnhancedCopies()
        {
            var bindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (int i = 0; i < 2; i++)
                bindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = (uint)i, descriptorCount = 1, stageFlags = VkShaderStageFlags.Compute,
                    descriptorType = i == 1 ? VkDescriptorType.StorageImage : VkDescriptorType.CombinedImageSampler
                };
            var layout = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = bindings };
            VkResult result = api.vkCreateDescriptorSetLayout(in layout, out enhancedSetLayout);
            if (result != VkResult.Success) { ErrorContext = $"GX scaled copy descriptor layout: {result}."; return -2; }
            VkDescriptorSetLayout setLayout = enhancedSetLayout;
            var push = new VkPushConstantRange { size = (uint)sizeof(CopyParameters), stageFlags = VkShaderStageFlags.Compute };
            var pipelineLayout = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1, pSetLayouts = &setLayout, pushConstantRangeCount = 1, pPushConstantRanges = &push
            };
            result = api.vkCreatePipelineLayout(in pipelineLayout, out enhancedPipelineLayout);
            if (result != VkResult.Success) { ErrorContext = $"GX scaled copy pipeline layout: {result}."; return -2; }
            var sizes = stackalloc VkDescriptorPoolSize[2];
            sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = EnhancedPoolSets };
            sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = EnhancedPoolSets };
            var pool = new VkDescriptorPoolCreateInfo
            {
                flags = VkDescriptorPoolCreateFlags.FreeDescriptorSet, maxSets = EnhancedPoolSets, poolSizeCount = 2, pPoolSizes = sizes
            };
            result = api.vkCreateDescriptorPool(in pool, out enhancedPool);
            if (result != VkResult.Success) { ErrorContext = $"GX scaled copy descriptor pool: {result}."; return -2; }
            int built = BuildCopyPipeline(EnhancedCopySource, "efb_enhanced_copy", enhancedPipelineLayout, out enhancedPipeline);
            return built < 0 ? built : BuildClearPipelines();
        }
        // Images over the limit exist only until the uses in flight complete.
        private const int EnhancedPoolSets = EnhancedCopyLimit * 4 * 2;

        private void ReleaseEnhancedPipelines()
        {
            for (int i = 0; i < 2; i++)
            {
                if (clearPipelines[i] != VkPipeline.Null) api.vkDestroyPipeline(clearPipelines[i]);
                clearPipelines[i] = VkPipeline.Null;
            }
            if (enhancedPipeline != VkPipeline.Null) api.vkDestroyPipeline(enhancedPipeline);
            if (enhancedPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(enhancedPool);
            if (enhancedPipelineLayout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(enhancedPipelineLayout);
            if (enhancedSetLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(enhancedSetLayout);
            enhancedPipeline = VkPipeline.Null;
            enhancedPool = VkDescriptorPool.Null;
            enhancedPipelineLayout = VkPipelineLayout.Null;
            enhancedSetLayout = VkDescriptorSetLayout.Null;
        }
    }
}
