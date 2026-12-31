using PX86.N64Emulator.Memory;
using System.Numerics;
using Vortice.Vulkan;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class RDPVulkan
    {
        private VkImage enhancedImage;
        private VkImage enhancedDepthImage;
        private VkImageView enhancedView;
        private VkImageView enhancedDepthView;
        private VkDeviceMemory enhancedMemory;
        private VkDeviceMemory enhancedDepthMemory;
        private bool enhancedReady;
        private uint enhancedLayers = 1;

        private int CreateEnhancedImage()
        {
            // Native RDP rendering does not use the enhanced image, but the
            // descriptor still requires a valid storage image at binding 6.
            ulong pixels = renderScale == 1 ? 1UL : (ulong)RAM.RDRAMSize / 2 * (uint)(renderScale * renderScale);
            VkPhysicalDeviceProperties properties = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice);
            uint limit = BitOperations.RoundUpToPowerOf2(properties.limits.maxImageDimension2D / 2 + 1);
            uint side = 1;
            while ((ulong)side * side < pixels && side < limit)
                side <<= 1;
            side = Math.Min(side, limit);
            ulong totalRows = (pixels + side - 1) / side;
            enhancedLayers = (uint)((totalRows + limit - 1) / limit);
            if (enhancedLayers > properties.limits.maxImageArrayLayers)
            {
                ErrorContext = $"N64 enhanced RDP requires {enhancedLayers} image layers; device supports {properties.limits.maxImageArrayLayers}.";
                return -2;
            }
            uint rows = enhancedLayers > 1 ? limit : (uint)totalRows;
            instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, VkFormat.R32Uint, out VkFormatProperties formats);
            if ((formats.optimalTilingFeatures & VkFormatFeatureFlags.StorageImage) == 0)
            {
                ErrorContext = "N64 true rendering requires GPU support for R32_UINT storage images.";
                return -2;
            }

            enhancedSide = side;
            enhancedShifts = (uint)(BitOperations.Log2(side) | (enhancedLayers > 1 ? BitOperations.Log2(side) + BitOperations.Log2(limit) : 32) << 5);
            enhancedRows = rows;
            enhancedSparse = sparseImages && renderScale > 1;

            // Color and depth must be independently resolved for every enhanced
            // subpixel. Sharing a native Z value across an entire native pixel
            // cannot correctly order overlapping high-resolution triangles.
            for (int target = 0; target < 2; target++)
            {
                var imageInfo = new VkImageCreateInfo
                {
                    flags = enhancedSparse ? VkImageCreateFlags.SparseBinding | VkImageCreateFlags.SparseResidency : 0,
                    imageType = VkImageType.Image2D,
                    format = VkFormat.R32Uint,
                    extent = new VkExtent3D(side, rows, 1),
                    mipLevels = 1, arrayLayers = enhancedLayers, samples = VkSampleCountFlags.Count1,
                    tiling = VkImageTiling.Optimal,
                    usage = VkImageUsageFlags.Storage | VkImageUsageFlags.TransferDst,
                    sharingMode = VkSharingMode.Exclusive,
                    initialLayout = VkImageLayout.Undefined
                };
                VkResult result = api.vkCreateImage(in imageInfo, out VkImage image);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"N64 enhanced {(target == 0 ? "color" : "depth")} image creation failed: {result}.";
                    return -2;
                }
                api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements requirements);
                instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);
                uint memoryType = uint.MaxValue;
                for (uint i = 0; i < memory.memoryTypeCount; i++)
                {
                    if ((requirements.memoryTypeBits & (1u << (int)i)) == 0 ||
                        (memory.memoryTypes[(int)i].propertyFlags & VkMemoryPropertyFlags.DeviceLocal) == 0)
                        continue;
                    memoryType = i;
                    break;
                }
                if (memoryType == uint.MaxValue)
                {
                    api.vkDestroyImage(image);
                    ErrorContext = "N64 enhanced RDP targets require device-local memory.";
                    return -2;
                }
                VkDeviceMemory deviceMemory = VkDeviceMemory.Null;
                if (enhancedSparse)
                {
                    if (!SparseLayout(image, requirements))
                    {
                        // Only the whole image can have memory: make both that way.
                        api.vkDestroyImage(image);
                        ReleaseEnhancedImage();
                        sparseImages = false;
                        return CreateEnhancedImage();
                    }
                    enhancedMemoryType = memoryType;
                    if (CreateBlockClear(memory) < 0)
                    {
                        api.vkDestroyImage(image);
                        return -2;
                    }
                }
                else
                {
                    var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = memoryType };
                    result = api.vkAllocateMemory(&allocation, out deviceMemory);
                    if (result == VkResult.Success)
                        result = api.vkBindImageMemory(image, deviceMemory, 0);
                }
                if (result != VkResult.Success)
                {
                    if (deviceMemory != VkDeviceMemory.Null) api.vkFreeMemory(deviceMemory);
                    api.vkDestroyImage(image);
                    ErrorContext = $"N64 enhanced {(target == 0 ? "color" : "depth")} allocation failed: {result}.";
                    return -2;
                }
                var viewInfo = new VkImageViewCreateInfo
                {
                    image = image, viewType = VkImageViewType.Image2DArray,
                    format = VkFormat.R32Uint,
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, enhancedLayers)
                };
                result = api.vkCreateImageView(in viewInfo, out VkImageView imageView);
                if (result != VkResult.Success)
                {
                    api.vkDestroyImage(image);
                    if (deviceMemory != VkDeviceMemory.Null) api.vkFreeMemory(deviceMemory);
                    ErrorContext = $"N64 enhanced {(target == 0 ? "color" : "depth")} image view failed: {result}.";
                    return -2;
                }
                if (target == 0)
                {
                    enhancedImage = image;
                    enhancedMemory = deviceMemory;
                    enhancedView = imageView;
                }
                else
                {
                    enhancedDepthImage = image;
                    enhancedDepthMemory = deviceMemory;
                    enhancedDepthView = imageView;
                }
            }
            enhancedReady = false;
            return 0;
        }

        private void EnsureEnhancedReady()
        {
            if (enhancedReady)
                return;
            var range = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, enhancedLayers);
            var transitions = stackalloc VkImageMemoryBarrier2[2];
            for (int i = 0; i < 2; i++)
            {
                transitions[i] = new VkImageMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.None,
                    srcAccessMask = VkAccessFlags2.None,
                    dstStageMask = VkPipelineStageFlags2.AllTransfer,
                    dstAccessMask = VkAccessFlags2.TransferWrite,
                    oldLayout = VkImageLayout.Undefined,
                    newLayout = VkImageLayout.General,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    image = i == 0 ? enhancedImage : enhancedDepthImage,
                    subresourceRange = range
                };
            }
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = transitions };
            api.vkCmdPipelineBarrier2(command, &dependency);
            // Rows of blocks are zeroed as they get memory (BindNewBlockRows).
            if (!enhancedSparse)
            {
                var clear = new VkClearColorValue(0, 0, 0, 0);
                api.vkCmdClearColorImage(command, enhancedImage, VkImageLayout.General, &clear, 1, &range);
                api.vkCmdClearColorImage(command, enhancedDepthImage, VkImageLayout.General, &clear, 1, &range);
            }
            var memory = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllTransfer,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite
            };
            dependency.imageMemoryBarrierCount = 0;
            dependency.pImageMemoryBarriers = null;
            dependency.memoryBarrierCount = 1;
            dependency.pMemoryBarriers = &memory;
            api.vkCmdPipelineBarrier2(command, &dependency);
            enhancedReady = true;
        }

        private int ReconfigureRenderSize()
        {
            VkResult idle = api.vkDeviceWaitIdle();
            if (idle != VkResult.Success)
            {
                ErrorContext = $"N64 render size change failed while waiting for Vulkan: {idle}.";
                return -2;
            }
            ReleaseRenderImages();
            pacer = default;
            renderScale = Volatile.Read(ref requestedRenderScale);
            renderFactor = Volatile.Read(ref requestedRenderFactor);
            if (CreateOutputImage() < 0 || CreateEnhancedImage() < 0)
                return -2;
            var output = new VkDescriptorImageInfo { imageView = outputView, imageLayout = VkImageLayout.General };
            var enhanced = new VkDescriptorImageInfo { imageView = enhancedView, imageLayout = VkImageLayout.General };
            var depth = new VkDescriptorImageInfo { imageView = enhancedDepthView, imageLayout = VkImageLayout.General };
            var writes = stackalloc VkWriteDescriptorSet[3];
            writes[0] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 1, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &output
            };
            writes[1] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 6, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &enhanced
            };
            writes[2] = new VkWriteDescriptorSet
            {
                dstSet = descriptorSet, dstBinding = 7, descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageImage, pImageInfo = &depth
            };
            // VI and RDP use separate descriptor sets when RDRAM is GPU-local.
            // Both sets refer to the enhanced images, which were just recreated.
            // Updating only the VI set leaves RDP accessing destroyed image views.
            for (int index = 0; index < (rdramLocalEnabled ? 2 : 1); index++)
            {
                VkDescriptorSet set = index == 0 ? descriptorSet : rdpDescriptorSet;
                writes[0].dstSet = set;
                writes[1].dstSet = set;
                writes[2].dstSet = set;
                api.vkUpdateDescriptorSets(3, writes, 0, null);
            }
            return 0;
        }

        private void ReleaseRenderImages()
        {
            ReleaseUpscaledImage();
            ReleaseEnhancedImage();
            if (outputView != VkImageView.Null) api.vkDestroyImageView(outputView);
            if (outputImage != VkImage.Null) api.vkDestroyImage(outputImage);
            if (outputMemory != VkDeviceMemory.Null) api.vkFreeMemory(outputMemory);
            outputView = VkImageView.Null;
            outputImage = VkImage.Null;
            outputMemory = VkDeviceMemory.Null;
            outputLayout = VkImageLayout.Undefined;
        }

        private void ReleaseEnhancedImage()
        {
            if (enhancedView != VkImageView.Null) api.vkDestroyImageView(enhancedView);
            if (enhancedDepthView != VkImageView.Null) api.vkDestroyImageView(enhancedDepthView);
            if (enhancedImage != VkImage.Null) api.vkDestroyImage(enhancedImage);
            if (enhancedDepthImage != VkImage.Null) api.vkDestroyImage(enhancedDepthImage);
            if (enhancedMemory != VkDeviceMemory.Null) api.vkFreeMemory(enhancedMemory);
            if (enhancedDepthMemory != VkDeviceMemory.Null) api.vkFreeMemory(enhancedDepthMemory);
            enhancedView = VkImageView.Null;
            enhancedDepthView = VkImageView.Null;
            enhancedImage = VkImage.Null;
            enhancedDepthImage = VkImage.Null;
            enhancedMemory = VkDeviceMemory.Null;
            enhancedDepthMemory = VkDeviceMemory.Null;
            ReleaseBlockRows();
            enhancedReady = false;
        }
    }
}
