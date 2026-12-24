using PX86.GCEmulator.Memory;
using Vortice.Vulkan;

namespace PX86.GCEmulator.GX
{
    // Internal resolution. The EFB is a color and a depth image of the scaled
    // size; the guest keeps seeing a 640x528 EFB. Copies into main RAM, pixel
    // reads and save states take the raster pixel at each EFB pixel's center.
    // The scaled counterparts of the game's EFB copies are in EnhancedCopies.cs.
    public sealed unsafe partial class GCVulkan
    {
        private const int MaximumRenderScale = 8;
        private volatile string requestedRenderSize = "Native (No Scaling)";
        // The active size's inputs: the setting and the shown picture's lines.
        private string activeRenderSize = "Native (No Scaling)";
        private int activeDisplayHeight = 480, displayHeight = 480;
        private int scaleNumerator = 1, scaleDenominator = 1;
        private float RenderScale = 1;
        private int EfbWidth = RAM.EFB_WIDTH, EfbHeight = RAM.EFB_HEIGHT;
        private bool Enhanced => scaleNumerator != scaleDenominator;
        // Native-size images between the scaled EFB and the guest's planes.
        private readonly VkImage[] bridgeImages = new VkImage[2];
        private readonly VkDeviceMemory[] bridgeMemory = new VkDeviceMemory[2];

        public void SetRenderSize(string? value) => requestedRenderSize = value ?? "Native (No Scaling)";

        private bool RenderScaleChanged =>
            !ReferenceEquals(requestedRenderSize, activeRenderSize) || displayHeight != activeDisplayHeight;

        // The first raster pixel whose center lies at or beyond an EFB coordinate.
        private int Scaled(int value) =>
            (int)((2L * value * scaleNumerator + scaleDenominator - 1) / (2L * scaleDenominator));
        // The raster pixel at an EFB pixel's center.
        private int ScaledCenter(int value) =>
            (int)((2L * value + 1) * scaleNumerator / (2L * scaleDenominator));

        private VkRect2D ScaledRect(int left, int top, int right, int bottom)
        {
            int x = Scaled(left), y = Scaled(top);
            return new VkRect2D(x, y, (uint)(Scaled(right) - x), (uint)(Scaled(bottom) - y));
        }

        // Between two pictures: the EFB moves to the selected size. Its content
        // goes through the guest's planes, as in a save state.
        private int UpdateRenderScale()
        {
            string size = requestedRenderSize;
            int lines = displayHeight;
            int numerator = 1, denominator = 1;
            int targetLines = PX86.Menus.ConsoleSettings.GameCube.RenderLinesOf(size);
            if (targetLines != 0) { numerator = targetLines; denominator = lines; }
            else
            {
                float factor = PX86.Menus.ConsoleSettings.GameCube.RenderScaleOf(size);
                if (factor > 1) { numerator = (int)(factor * 65536 + 0.5f); denominator = 65536; }
            }
            if (numerator < denominator) numerator = denominator = 1;
            if (numerator > MaximumRenderScale * denominator) { numerator = MaximumRenderScale; denominator = 1; }
            if ((long)numerator * scaleDenominator == (long)scaleNumerator * denominator)
            {
                activeRenderSize = size;
                activeDisplayHeight = lines;
                return 0;
            }
            lock (renderSync)
            {
                int result = FlushDraws(true);
                if (result < 0) return result;
                VkResult idle = api.vkDeviceWaitIdle();
                if (idle != VkResult.Success) { ErrorContext = $"GX render size change: {idle}."; return -2; }
                result = WaitAllDraws();
                if (result < 0) return result;
                ReleaseEnhancedCopies();
                ReleaseEfbImages();
                scaleNumerator = numerator;
                scaleDenominator = denominator;
                RenderScale = (float)((double)numerator / denominator);
                result = CreateEfbImages();
                if (result < 0) return result;
                UpdateCopyDescriptors();
                InvalidateCopyResults();
                EfbChanged = true;
                drawGraphicsStateValid = drawStateValid = false;
                activeRenderSize = size;
                activeDisplayHeight = lines;
                return 0;
            }
        }

        private static VkFormat EfbFormat(int plane) => plane == 0 ? VkFormat.R8G8B8A8Unorm : VkFormat.D32Sfloat;
        private static VkImageAspectFlags EfbAspect(int plane) => plane == 0 ? VkImageAspectFlags.Color : VkImageAspectFlags.Depth;

        private int CreateEfbImages()
        {
            EfbWidth = Scaled(RAM.EFB_WIDTH);
            EfbHeight = Scaled(RAM.EFB_HEIGHT);
            for (int i = 0; i < efbImages.Length; i++)
            {
                VkFormat format = EfbFormat(i);
                int created = CreateEfbImage(format, EfbWidth, EfbHeight,
                    VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst | VkImageUsageFlags.Sampled |
                    (i == 0 ? VkImageUsageFlags.ColorAttachment : VkImageUsageFlags.DepthStencilAttachment),
                    out efbImages[i], out efbMemory[i]);
                if (created < 0) return created;
                efbLayouts[i] = VkImageLayout.Undefined;
                var view = new VkImageViewCreateInfo
                {
                    image = efbImages[i], viewType = VkImageViewType.Image2D, format = format,
                    subresourceRange = new VkImageSubresourceRange(EfbAspect(i), 0, 1, 0, 1)
                };
                VkResult result = api.vkCreateImageView(in view, out efbViews[i]);
                if (result != VkResult.Success) { ErrorContext = $"GX EFB view {i}: {result}."; return -2; }
                if (!Enhanced) continue;
                instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, format, out VkFormatProperties properties);
                const VkFormatFeatureFlags required = VkFormatFeatureFlags.BlitSrc | VkFormatFeatureFlags.BlitDst;
                if ((properties.optimalTilingFeatures & required) != required)
                {
                    ErrorContext = $"Vulkan adapter cannot scale {format}; select the native render size.";
                    return -2;
                }
                created = CreateEfbImage(format, RAM.EFB_WIDTH, RAM.EFB_HEIGHT,
                    VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst, out bridgeImages[i], out bridgeMemory[i]);
                if (created < 0) return created;
            }
            return 0;
        }

        private int CreateEfbImage(VkFormat format, int imageWidth, int imageHeight, VkImageUsageFlags usage,
            out VkImage image, out VkDeviceMemory memory)
        {
            memory = VkDeviceMemory.Null;
            var info = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D, format = format,
                extent = new VkExtent3D((uint)imageWidth, (uint)imageHeight, 1), mipLevels = 1, arrayLayers = 1,
                samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                usage = usage, sharingMode = VkSharingMode.Exclusive, initialLayout = VkImageLayout.Undefined
            };
            VkResult result = api.vkCreateImage(in info, out image);
            if (result != VkResult.Success) { ErrorContext = $"GX EFB image {format} {imageWidth}x{imageHeight}: {result}."; return -2; }
            api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
            int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            if (type < 0) return type;
            var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
            result = api.vkAllocateMemory(&allocation, out memory);
            if (result != VkResult.Success) { ErrorContext = $"GX EFB allocation {format} {imageWidth}x{imageHeight}: {result}."; return -2; }
            result = api.vkBindImageMemory(image, memory, 0);
            if (result != VkResult.Success) { ErrorContext = $"GX EFB binding {format}: {result}."; return -2; }
            return 0;
        }

        private void ReleaseEfbImages()
        {
            for (int i = 0; i < efbImages.Length; i++)
            {
                if (efbViews[i] != VkImageView.Null) api.vkDestroyImageView(efbViews[i]);
                if (efbImages[i] != VkImage.Null) api.vkDestroyImage(efbImages[i]);
                if (efbMemory[i] != VkDeviceMemory.Null) api.vkFreeMemory(efbMemory[i]);
                if (bridgeImages[i] != VkImage.Null) api.vkDestroyImage(bridgeImages[i]);
                if (bridgeMemory[i] != VkDeviceMemory.Null) api.vkFreeMemory(bridgeMemory[i]);
                efbViews[i] = VkImageView.Null;
                efbImages[i] = bridgeImages[i] = VkImage.Null;
                efbMemory[i] = bridgeMemory[i] = VkDeviceMemory.Null;
                efbLayouts[i] = VkImageLayout.Undefined;
            }
        }

        private void EfbBarrier(VkImage image, int plane, VkImageLayout before, VkImageLayout after, VkAccessFlags2 access)
        {
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.AllTransfer, dstAccessMask = access,
                oldLayout = before, newLayout = after,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue, image = image,
                subresourceRange = new VkImageSubresourceRange(EfbAspect(plane), 0, 1, 0, 1)
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(drawCommand, &dependency);
        }

        // The EFB plane at native size, ready to be read by a transfer.
        private VkImage RecordNativeEfb(int plane)
        {
            EfbBarrier(efbImages[plane], plane, efbLayouts[plane], VkImageLayout.TransferSrcOptimal, VkAccessFlags2.TransferRead);
            efbLayouts[plane] = VkImageLayout.TransferSrcOptimal;
            if (!Enhanced) return efbImages[plane];
            EfbBarrier(bridgeImages[plane], plane, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal, VkAccessFlags2.TransferWrite);
            RecordEfbBlit(plane, efbImages[plane], EfbWidth, EfbHeight, bridgeImages[plane], RAM.EFB_WIDTH, RAM.EFB_HEIGHT);
            EfbBarrier(bridgeImages[plane], plane, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal, VkAccessFlags2.TransferRead);
            return bridgeImages[plane];
        }

        // The EFB plane from a native-size plane in the staging buffer.
        private void RecordEfbUpload(int plane, in VkBufferImageCopy copy)
        {
            EfbBarrier(efbImages[plane], plane, efbLayouts[plane], VkImageLayout.TransferDstOptimal, VkAccessFlags2.TransferWrite);
            efbLayouts[plane] = VkImageLayout.TransferDstOptimal;
            VkBufferImageCopy region = copy;
            if (!Enhanced)
            {
                api.vkCmdCopyBufferToImage(drawCommand, drawBuffers[3], efbImages[plane], VkImageLayout.TransferDstOptimal, 1, &region);
                return;
            }
            EfbBarrier(bridgeImages[plane], plane, VkImageLayout.Undefined, VkImageLayout.TransferDstOptimal, VkAccessFlags2.TransferWrite);
            api.vkCmdCopyBufferToImage(drawCommand, drawBuffers[3], bridgeImages[plane], VkImageLayout.TransferDstOptimal, 1, &region);
            EfbBarrier(bridgeImages[plane], plane, VkImageLayout.TransferDstOptimal, VkImageLayout.TransferSrcOptimal, VkAccessFlags2.TransferRead);
            RecordEfbBlit(plane, bridgeImages[plane], RAM.EFB_WIDTH, RAM.EFB_HEIGHT, efbImages[plane], EfbWidth, EfbHeight);
        }

        private void RecordEfbBlit(int plane, VkImage source, int sourceWidth, int sourceHeight,
            VkImage target, int targetWidth, int targetHeight)
        {
            var region = new BlitRegion
            {
                Source = new VkImageSubresourceLayers(EfbAspect(plane), 0, 0, 1),
                SourceEnd = new VkOffset3D(sourceWidth, sourceHeight, 1),
                Destination = new VkImageSubresourceLayers(EfbAspect(plane), 0, 0, 1),
                DestinationEnd = new VkOffset3D(targetWidth, targetHeight, 1)
            };
            api.vkCmdBlitImage(drawCommand, source, VkImageLayout.TransferSrcOptimal, target, VkImageLayout.TransferDstOptimal,
                1, (VkImageBlit*)&region, VkFilter.Nearest);
        }
    }
}
