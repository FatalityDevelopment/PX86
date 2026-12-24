using System.Runtime.InteropServices;
using PX86.N64Emulator.Memory;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.N64Emulator.HWController
{
    public sealed unsafe partial class RDPVulkan
    {
        private int CreateInstance()
        {
            using var extensions = new VkStringArray(["VK_KHR_surface", "VK_KHR_win32_surface"]);
            fixed (byte* name = "PX86 N64\0"u8)
            {
                var application = new VkApplicationInfo
                {
                    pApplicationName = name, pEngineName = name,
                    apiVersion = VkVersion.Version_1_3
                };
                var info = new VkInstanceCreateInfo
                {
                    pApplicationInfo = &application,
                    enabledExtensionCount = extensions.Length,
                    ppEnabledExtensionNames = extensions
                };
                VkResult result = vkCreateInstance(in info, out instance);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"N64 vkCreateInstance failed: {result}.";
                    return -2;
                }
            }
            instanceApi = new VkInstanceApi(instance);

            var surfaceInfo = new VkWin32SurfaceCreateInfoKHR
            {
                hinstance = graphics.HInstance,
                hwnd = graphics.WindowHandle
            };
            VkResult created = instanceApi.vkCreateWin32SurfaceKHR(in surfaceInfo, out surface);
            if (created != VkResult.Success)
            {
                ErrorContext = $"N64 vkCreateWin32SurfaceKHR failed: {created}.";
                return -2;
            }
            return 0;
        }

        private int CreateDevice()
        {
            instanceApi.vkEnumeratePhysicalDevices(out uint count);
            var candidates = new VkPhysicalDevice[count];
            instanceApi.vkEnumeratePhysicalDevices(candidates);
            int bestScore = -1;

            foreach (VkPhysicalDevice candidate in candidates)
            {
                var properties = instanceApi.vkGetPhysicalDeviceProperties(candidate);
                if (properties.apiVersion < VkVersion.Version_1_3)
                    continue;

                instanceApi.vkEnumerateDeviceExtensionProperties(candidate, out uint extensionCount);
                var extensions = new VkExtensionProperties[extensionCount];
                instanceApi.vkEnumerateDeviceExtensionProperties(candidate, extensions);
                bool hostImport = false, presentation = false;
                foreach (VkExtensionProperties extension in extensions)
                {
                    string? name = Marshal.PtrToStringUTF8((IntPtr)extension.extensionName);
                    hostImport |= name == "VK_EXT_external_memory_host";
                    presentation |= name == "VK_KHR_swapchain";
                }
                if (!hostImport || !presentation)
                    continue;

                var host = new VkPhysicalDeviceExternalMemoryHostPropertiesEXT();
                var extended = new VkPhysicalDeviceProperties2 { pNext = &host };
                instanceApi.vkGetPhysicalDeviceProperties2(candidate, &extended);
                ulong alignment = host.minImportedHostPointerAlignment;
                if (alignment == 0 || (ulong)RAM.RDRAMPtr % alignment != 0 || RAM.RDRAMSize % alignment != 0)
                    continue;

                var features13 = new VkPhysicalDeviceVulkan13Features();
                var available = new VkPhysicalDeviceFeatures2 { pNext = &features13 };
                instanceApi.vkGetPhysicalDeviceFeatures2(candidate, &available);
                if (!features13.synchronization2)
                    continue;

                var bufferInfo = new VkPhysicalDeviceExternalBufferInfo
                {
                    usage = VkBufferUsageFlags.StorageBuffer,
                    handleType = VkExternalMemoryHandleTypeFlags.HostAllocationEXT
                };
                var bufferProperties = new VkExternalBufferProperties();
                instanceApi.vkGetPhysicalDeviceExternalBufferProperties(candidate, &bufferInfo, &bufferProperties);
                if ((bufferProperties.externalMemoryProperties.externalMemoryFeatures & VkExternalMemoryFeatureFlags.Importable) == 0)
                    continue;

                instanceApi.vkGetPhysicalDeviceFormatProperties(candidate, VkFormat.R8G8B8A8Unorm, out VkFormatProperties format);
                const VkFormatFeatureFlags required = VkFormatFeatureFlags.StorageImage | VkFormatFeatureFlags.BlitSrc;
                if ((format.optimalTilingFeatures & required) != required)
                    continue;

                instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, out uint familyCount);
                var families = new VkQueueFamilyProperties[familyCount];
                instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, families);
                for (uint family = 0; family < familyCount; family++)
                {
                    const VkQueueFlags requiredQueue = VkQueueFlags.Graphics | VkQueueFlags.Compute;
                    if ((families[family].queueFlags & requiredQueue) != requiredQueue)
                        continue;
                    instanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(candidate, family, surface, out VkBool32 present);
                    if (!present)
                        continue;

                    int score = properties.deviceType == VkPhysicalDeviceType.DiscreteGpu ? 2 : 1;
                    if (score <= bestScore)
                        continue;
                    bestScore = score;
                    physicalDevice = candidate;
                    queueFamily = family;
                }
            }
            if (bestScore < 0)
            {
                ErrorContext = "N64 requires Vulkan 1.3, synchronization2, compute/presentation, RGBA8 storage/blits, and aligned VK_EXT_external_memory_host RDRAM import.";
                return -2;
            }

            float priority = 1;
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = queueFamily, queueCount = 1, pQueuePriorities = &priority
            };
            // The tile shaders run one workgroup per tile and walk its operations serially, so
            // their speed is the latency of one instruction stream: wave32 issues each vector
            // instruction in one pass where wave64 takes two, and a 64-invocation tile becomes
            // two waves on two SIMDs. Request it where the device can fix the subgroup size.
            var supported13 = new VkPhysicalDeviceVulkan13Features();
            var supportedFeatures = new VkPhysicalDeviceFeatures2 { pNext = &supported13 };
            instanceApi.vkGetPhysicalDeviceFeatures2(physicalDevice, &supportedFeatures);
            var properties13 = new VkPhysicalDeviceVulkan13Properties();
            var properties2 = new VkPhysicalDeviceProperties2 { pNext = &properties13 };
            instanceApi.vkGetPhysicalDeviceProperties2(physicalDevice, &properties2);
            tileSubgroupSize = supported13.subgroupSizeControl &&
                (properties13.requiredSubgroupSizeStages & VkShaderStageFlags.Compute) != 0 &&
                properties13.minSubgroupSize <= 32 && 32 <= properties13.maxSubgroupSize ? 32u : 0u;
            var enabled13 = new VkPhysicalDeviceVulkan13Features
            {
                synchronization2 = true,
                subgroupSizeControl = tileSubgroupSize != 0
            };
            // Images with memory only where games draw (GPU.EnhancedMemory.cs).
            VkPhysicalDeviceProperties limits = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice);
            instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, out uint queueFamilies);
            var queues = new VkQueueFamilyProperties[queueFamilies];
            instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, queues);
            sparseImages = supportedFeatures.features.sparseBinding && supportedFeatures.features.sparseResidencyImage2D &&
                limits.sparseProperties.residencyNonResidentStrict &&
                (queues[queueFamily].queueFlags & VkQueueFlags.SparseBinding) != 0;
            var enabledFeatures = new VkPhysicalDeviceFeatures
            {
                sparseBinding = sparseImages, sparseResidencyImage2D = sparseImages
            };
            using var deviceExtensions = new VkStringArray(["VK_KHR_swapchain", "VK_EXT_external_memory_host"]);
            var deviceInfo = new VkDeviceCreateInfo
            {
                pNext = &enabled13, pEnabledFeatures = &enabledFeatures,
                queueCreateInfoCount = 1, pQueueCreateInfos = &queueInfo,
                enabledExtensionCount = deviceExtensions.Length,
                ppEnabledExtensionNames = deviceExtensions
            };
            VkResult created = gameplayCapture.CreateDevice(instanceApi, physicalDevice, in deviceInfo, out device);
            if (created != VkResult.Success)
            {
                ErrorContext = $"N64 vkCreateDevice failed: {created}.";
                return -2;
            }
            api = new VkDeviceApi(instanceApi, device);
            api.vkGetDeviceQueue(queueFamily, 0, out queue);
            return 0;
        }

        private int CreateCommands()
        {
            // Fences start signaled: every slot is free.
            var fenceInfo = new VkFenceCreateInfo { flags = VkFenceCreateFlags.Signaled };
            VkResult result = VkResult.Success;
            for (int i = 0; i < CommandSlots && result == VkResult.Success; i++)
            {
                result = api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, queueFamily, out commandPools[i]);
                if (result == VkResult.Success)
                    result = api.vkAllocateCommandBuffer(commandPools[i], out commandBuffers[i]);
                if (result == VkResult.Success)
                    result = api.vkCreateFence(&fenceInfo, out fences[i]);
                if (result == VkResult.Success)
                    result = api.vkCreateSemaphore(out acquireSemaphores[i]);
            }
            if (result == VkResult.Success)
            {
                SelectSlot(0);
                return 0;
            }

            ErrorContext = $"N64 Vulkan command/synchronization allocation failed: {result}.";
            return -2;
        }

        // Return 1 for a minimized surface. GPU resources remain allocated.
        private int CreateSwapchain()
        {
            int revision = Volatile.Read(ref surfaceRevision);
            VkResult result = instanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan surface query failed: {result}.";
                return -2;
            }
            VkExtent2D extent = caps.currentExtent;
            if (extent.width == uint.MaxValue)
            {
                extent.width = Math.Clamp(640u, caps.minImageExtent.width, caps.maxImageExtent.width);
                extent.height = Math.Clamp(480u, caps.minImageExtent.height, caps.maxImageExtent.height);
            }
            if (extent.width == 0 || extent.height == 0)
                return 1;
            if ((caps.supportedUsageFlags & VkImageUsageFlags.TransferDst) == 0)
            {
                ErrorContext = "N64 Vulkan surface does not support transfer destinations.";
                return -2;
            }

            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out uint formatCount);
            var formats = new VkSurfaceFormatKHR[formatCount];
            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, formats);
            VkSurfaceFormatKHR chosen = default;
            int bestScore = -1;
            foreach (VkSurfaceFormatKHR advertised in formats)
            {
                VkSurfaceFormatKHR format = advertised;
                if (format.format == VkFormat.Undefined)
                    format.format = VkFormat.B8G8R8A8Unorm;
                if (format.colorSpace != VkColorSpaceKHR.SrgbNonLinear)
                    continue;
                int score = format.format switch
                {
                    VkFormat.B8G8R8A8Unorm => 4,
                    VkFormat.R8G8B8A8Unorm => 3,
                    VkFormat.B8G8R8A8Srgb => 2,
                    VkFormat.R8G8B8A8Srgb => 1,
                    _ => -1
                };
                if (score <= bestScore)
                    continue;
                instanceApi.vkGetPhysicalDeviceFormatProperties(physicalDevice, format.format, out VkFormatProperties properties);
                if ((properties.optimalTilingFeatures & VkFormatFeatureFlags.BlitDst) == 0)
                    continue;
                chosen = format;
                bestScore = score;
            }
            if (bestScore < 0)
            {
                ErrorContext = "N64 Vulkan surface has no supported RGBA8/BGRA8 blit presentation format.";
                return -2;
            }

            instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, out uint modeCount);
            var modes = new VkPresentModeKHR[modeCount];
            instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, modes);
            VkPresentModeKHR presentMode = VkPresentModeKHR.Fifo;
            foreach (VkPresentModeKHR mode in modes)
                if (mode == VkPresentModeKHR.Mailbox) presentMode = mode;

            uint count = Math.Max(caps.minImageCount, 3u);
            if (caps.maxImageCount != 0) count = Math.Min(count, caps.maxImageCount);
            uint alpha = (uint)caps.supportedCompositeAlpha;
            alpha &= unchecked(0u - alpha);
            var info = new VkSwapchainCreateInfoKHR
            {
                surface = surface, minImageCount = count,
                imageFormat = chosen.format, imageColorSpace = chosen.colorSpace,
                imageExtent = extent, imageArrayLayers = 1,
                imageUsage = gameplayCapture.Configure(instanceApi, physicalDevice, api, caps, chosen.format, extent, VkImageUsageFlags.TransferDst),
                imageSharingMode = VkSharingMode.Exclusive,
                preTransform = caps.currentTransform,
                compositeAlpha = (VkCompositeAlphaFlagsKHR)alpha,
                presentMode = presentMode, clipped = true,
                oldSwapchain = swapchain
            };
            result = api.vkCreateSwapchainKHR(in info, out VkSwapchainKHR replacement);
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 vkCreateSwapchainKHR failed: {result}; format={chosen.format}, colorSpace={chosen.colorSpace}, size={extent.width}x{extent.height}, mode={presentMode}.";
                return -2;
            }

            DestroySwapchain();
            swapchain = replacement;
            api.vkGetSwapchainImagesKHR(swapchain, out uint imageCount);
            images = new VkImage[imageCount];
            api.vkGetSwapchainImagesKHR(swapchain, images);
            presentSemaphores = new VkSemaphore[imageCount];
            for (int i = 0; i < presentSemaphores.Length; i++)
            {
                result = api.vkCreateSemaphore(out presentSemaphores[i]);
                if (result == VkResult.Success)
                    continue;
                ErrorContext = $"N64 Vulkan presentation semaphore allocation failed: {result}.";
                DestroySwapchain();
                return -2;
            }
            width = (int)extent.width;
            height = (int)extent.height;
            srgbPresentation = chosen.format is VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Srgb;
            swapchainRevision = revision;
            return 0;
        }

        private void DestroySwapchain()
        {
            foreach (VkSemaphore semaphore in presentSemaphores)
                if (semaphore != VkSemaphore.Null) api.vkDestroySemaphore(semaphore);
            presentSemaphores = [];
            images = [];
            if (swapchain != VkSwapchainKHR.Null) api.vkDestroySwapchainKHR(swapchain);
            swapchain = VkSwapchainKHR.Null;
            swapchainRevision = -1;
        }
    }
}
