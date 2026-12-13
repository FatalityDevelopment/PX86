using Vortice.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private readonly VkImage[] scanoutImages = new VkImage[FrameCount];
        private readonly VkDeviceMemory[] scanoutMemory = new VkDeviceMemory[FrameCount];
        private readonly int[] scanoutWidth = new int[FrameCount], scanoutHeight = new int[FrameCount];
        private readonly VkFormat[] scanoutFormat = new VkFormat[FrameCount];

        private int FindMemoryType(uint bits, VkMemoryPropertyFlags required)
        {
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties memory);
            for (int i = 0; i < memory.memoryTypeCount; i++)
                if ((bits & (1u << i)) != 0 && (memory.memoryTypes[i].propertyFlags & required) == required) return i;
            ErrorContext = $"Xbox NV2A no compatible memory type: {required}.";
            return -2;
        }
        private int PrepareScanout(int slot)
        {
            VkFormat format = frame.BytesPerPixel == 4 ? VkFormat.B8G8R8A8Unorm : VkFormat.R5G6B5UnormPack16;
            if (scanoutWidth[slot] != frame.Width || scanoutHeight[slot] != frame.Height || scanoutFormat[slot] != format)
            {
                // This slot was retired on the renderer thread before reuse.
                if (scanoutImages[slot] != VkImage.Null) api.vkDestroyImage(scanoutImages[slot]);
                if (scanoutMemory[slot] != VkDeviceMemory.Null) api.vkFreeMemory(scanoutMemory[slot]);
                scanoutImages[slot] = VkImage.Null; scanoutMemory[slot] = VkDeviceMemory.Null;
                instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, format, out VkFormatProperties properties);
                if ((properties.optimalTilingFeatures & VkFormatFeatureFlags.BlitSrc) == 0)
                { ErrorContext = $"Xbox NV2A scanout format {format} cannot be blitted."; return -2; }
                var imageInfo = new VkImageCreateInfo
                {
                    imageType = VkImageType.Image2D, format = format,
                    extent = new VkExtent3D((uint)frame.Width, (uint)frame.Height, 1), mipLevels = 1, arrayLayers = 1,
                    samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal,
                    usage = VkImageUsageFlags.TransferDst | VkImageUsageFlags.TransferSrc,
                    sharingMode = VkSharingMode.Exclusive, initialLayout = VkImageLayout.Undefined
                };
                VkResult status = api.vkCreateImage(in imageInfo, out scanoutImages[slot]);
                if (status != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout image: {status}."; return -2; }
                api.vkGetImageMemoryRequirements(scanoutImages[slot], out VkMemoryRequirements requirements);
                int type = FindMemoryType(requirements.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
                if (type < 0) return type;
                var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = (uint)type };
                status = api.vkAllocateMemory(&allocation, out scanoutMemory[slot]);
                if (status != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout allocation: {status}."; return -2; }
                status = api.vkBindImageMemory(scanoutImages[slot], scanoutMemory[slot], 0);
                if (status != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout binding: {status}."; return -2; }
                scanoutWidth[slot] = frame.Width; scanoutHeight[slot] = frame.Height; scanoutFormat[slot] = format;
            }
            return 0;
        }
        private void ReleaseScanout(int slot)
        {
            if (scanoutImages[slot] != VkImage.Null) api.vkDestroyImage(scanoutImages[slot]);
            if (scanoutMemory[slot] != VkDeviceMemory.Null) api.vkFreeMemory(scanoutMemory[slot]);
            scanoutImages[slot] = VkImage.Null; scanoutMemory[slot] = VkDeviceMemory.Null;
            scanoutWidth[slot] = scanoutHeight[slot] = 0; scanoutFormat[slot] = VkFormat.Undefined;
        }
    }
}
