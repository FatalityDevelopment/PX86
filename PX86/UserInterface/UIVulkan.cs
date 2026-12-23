using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86
{
    // Standalone Vulkan UI painter owned by PX86, independent of console hardware.
    internal sealed unsafe partial class UIVulkan : IDisposable
    {
        internal UIVulkan() { }

        private const int FrameCount = 2;

        private VkInstance instance;
        private VkInstanceApi instanceApi = null!;
        private VkPhysicalDevice physicalDevice;
        private VkSurfaceKHR surface;
        private VkDevice device;
        private VkDeviceApi api = null!;
        private VkQueue queue;
        private uint queueFamily;
        private VkSwapchainKHR swapchain;
        private VkImage[] swapchainImages = Array.Empty<VkImage>();
        private VkSemaphore[] presentSemaphores = Array.Empty<VkSemaphore>();
        private readonly VkCommandPool[] commandPools = new VkCommandPool[FrameCount];
        private readonly VkCommandBuffer[] commands = new VkCommandBuffer[FrameCount];
        private readonly VkSemaphore[] acquireSemaphores = new VkSemaphore[FrameCount];
        private readonly VkBuffer[] uploadBuffers = new VkBuffer[FrameCount];
        private readonly VkDeviceMemory[] uploadMemory = new VkDeviceMemory[FrameCount];
        private readonly IntPtr[] uploadPixels = new IntPtr[FrameCount];
        private VkSemaphore timeline;
        private ulong submittedFrames;
        private ulong uploadCapacity;
        private int width;
        private int height;
        private bool swapchainDirty;

        public string FailureReason = string.Empty;

        internal readonly VulkanCapture Capture = new();
        // Without a window: draws into images of its own, for capture only.
        private bool offscreen;
        private readonly VkDeviceMemory[] offscreenMemory = new VkDeviceMemory[FrameCount];

        internal bool CreateOffscreen(int width, int height)
        {
            offscreen = true;
            return Create(IntPtr.Zero, width, height);
        }

        public bool Create(IntPtr hwnd, int width, int height)
        {
            try
            {
                Check(vkInitialize(), "vkInitialize");
                CreateInstance();
                if (!offscreen)
                {
                    var surfaceInfo = new VkWin32SurfaceCreateInfoKHR { hinstance = Marshal.GetHINSTANCE(typeof(UIVulkan).Module), hwnd = hwnd };
                    Check(instanceApi.vkCreateWin32SurfaceKHR(in surfaceInfo, out surface), "vkCreateWin32SurfaceKHR");
                }
                CreateDevice();
                CreateFrames();
                if (offscreen) CreateOffscreenImages(width, height);
                else CreateSwapchain(width, height);
                CreateGraphics();
                if (!offscreen) GameConsole.Recorder.Library = Capture;
                return true;
            }
            catch (Exception ex)
            {
                FailureReason = ex.Message;
                Dispose();
                return false;
            }
        }

        private static void Check(VkResult result, string operation)
        {
            if (result != VkResult.Success)
                throw new InvalidOperationException(operation + ": " + result);
        }

        private void CreateInstance()
        {
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_surface", "VK_KHR_win32_surface" });
            fixed (byte* name = "PX86 UI\0"u8)
            {
                var application = new VkApplicationInfo { pApplicationName = name, pEngineName = name, apiVersion = VkVersion.Version_1_3 };
                var info = new VkInstanceCreateInfo { pApplicationInfo = &application, enabledExtensionCount = extensions.Length, ppEnabledExtensionNames = extensions };
                Check(vkCreateInstance(in info, out instance), "vkCreateInstance");
                instanceApi = new VkInstanceApi(instance);
            }
        }

        private int FindPresentQueue(VkPhysicalDevice candidate)
        {
            instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, out uint count);
            var families = new VkQueueFamilyProperties[count];
            instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, families);
            for (uint i = 0; i < count; i++)
            {
                if ((families[i].queueFlags & VkQueueFlags.Graphics) == 0) continue;
                if (offscreen) return (int)i;
                instanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(candidate, i, surface, out VkBool32 supported);
                if (supported) return (int)i;
            }
            return -1;
        }

        private void CreateDevice()
        {
            instanceApi.vkEnumeratePhysicalDevices(out uint count);
            if (count == 0) throw new InvalidOperationException("No Vulkan GPU was found for the UI.");
            var candidates = new VkPhysicalDevice[count];
            instanceApi.vkEnumeratePhysicalDevices(candidates);

            int score = -1;
            foreach (VkPhysicalDevice candidate in candidates)
            {
                var properties = instanceApi.vkGetPhysicalDeviceProperties(candidate);
                int family = FindPresentQueue(candidate);
                if (family < 0 || properties.apiVersion < VkVersion.Version_1_3) continue;

                var supported13 = new VkPhysicalDeviceVulkan13Features();
                var supported12 = new VkPhysicalDeviceVulkan12Features { pNext = &supported13 };
                var supported = new VkPhysicalDeviceFeatures2 { pNext = &supported12 };
                instanceApi.vkGetPhysicalDeviceFeatures2(candidate, &supported);
                if (!supported12.timelineSemaphore || !supported13.synchronization2 || !supported13.dynamicRendering) continue;

                int candidateScore = properties.deviceType == VkPhysicalDeviceType.DiscreteGpu ? 2 :
                    properties.deviceType == VkPhysicalDeviceType.IntegratedGpu ? 1 : 0;
                if (candidateScore <= score) continue;
                score = candidateScore;
                physicalDevice = candidate;
                queueFamily = (uint)family;
            }
            if (score < 0) throw new InvalidOperationException("No Vulkan 1.3 GPU supports independent UI rendering.");

            float priority = 1.0f;
            var queueInfo = new VkDeviceQueueCreateInfo { queueFamilyIndex = queueFamily, queueCount = 1, pQueuePriorities = &priority };
            var features13 = new VkPhysicalDeviceVulkan13Features { synchronization2 = true, dynamicRendering = true };
            var features12 = new VkPhysicalDeviceVulkan12Features { timelineSemaphore = true, pNext = &features13 };
            var features = new VkPhysicalDeviceFeatures2 { pNext = &features12 };
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_swapchain" });
            var deviceInfo = new VkDeviceCreateInfo
            {
                pNext = &features,
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queueInfo,
                enabledExtensionCount = extensions.Length,
                ppEnabledExtensionNames = extensions,
            };
            Check(Capture.CreateDevice(instanceApi, physicalDevice, in deviceInfo, out device), "vkCreateDevice(UI)");
            api = new VkDeviceApi(instanceApi, device);
            api.vkGetDeviceQueue(queueFamily, 0, out queue);
        }

        private void CreateFrames()
        {
            for (int i = 0; i < FrameCount; i++)
            {
                Check(api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, queueFamily, out commandPools[i]), "vkCreateCommandPool(UI)");
                Check(api.vkAllocateCommandBuffer(commandPools[i], out commands[i]), "vkAllocateCommandBuffer(UI)");
                Check(api.vkCreateSemaphore(out acquireSemaphores[i]), "vkCreateSemaphore(UI acquire)");
            }

            var semaphoreType = new VkSemaphoreTypeCreateInfo { semaphoreType = VkSemaphoreType.Timeline, initialValue = 0 };
            var semaphoreInfo = new VkSemaphoreCreateInfo { pNext = &semaphoreType };
            Check(api.vkCreateSemaphore(in semaphoreInfo, out timeline), "vkCreateSemaphore(UI timeline)");
        }

        private bool SurfaceMatches(int requestedWidth, int requestedHeight)
        {
            instanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);
            if (caps.currentExtent.width == uint.MaxValue) return requestedWidth > 0 && requestedHeight > 0;
            return caps.currentExtent.width == (uint)requestedWidth && caps.currentExtent.height == (uint)requestedHeight && requestedWidth > 0;
        }

        private void CreateSwapchain(int requestedWidth, int requestedHeight)
        {
            instanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);
            // UI draws to the swapchain and copies FROM it for frosted glass.
            // TransferDst is only used on the separately allocated atlas images.
            VkImageUsageFlags required = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.ColorAttachment;
            if ((caps.supportedUsageFlags & required) != required)
                throw new InvalidOperationException("The UI surface does not support Vulkan color-attachment rendering.");
            if ((caps.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) == 0)
                throw new InvalidOperationException("The UI surface does not support opaque Vulkan presentation.");

            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out uint formatCount);
            var formats = new VkSurfaceFormatKHR[formatCount];
            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, formats);
            VkSurfaceFormatKHR format = default;
            bool foundFormat = false;
            foreach (var candidate in formats)
            {
                if (candidate.format != VkFormat.B8G8R8A8Unorm) continue;
                format = candidate;
                foundFormat = true;
                break;
            }
            if (!foundFormat) throw new InvalidOperationException("The UI requires a BGRA8 Vulkan swapchain.");

            uint w = caps.currentExtent.width != uint.MaxValue ? caps.currentExtent.width :
                (uint)Math.Clamp(requestedWidth, (int)caps.minImageExtent.width, (int)caps.maxImageExtent.width);
            uint h = caps.currentExtent.height != uint.MaxValue ? caps.currentExtent.height :
                (uint)Math.Clamp(requestedHeight, (int)caps.minImageExtent.height, (int)caps.maxImageExtent.height);
            if (w != (uint)requestedWidth || h != (uint)requestedHeight)
                throw new InvalidOperationException("The UI client size does not match the Vulkan surface extent.");

            instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, out uint modeCount);
            var modes = new VkPresentModeKHR[modeCount];
            instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, modes);
            VkPresentModeKHR mode = VkPresentModeKHR.Fifo;
            foreach (VkPresentModeKHR candidate in modes)
                if (candidate == VkPresentModeKHR.Mailbox) mode = candidate;

            required = Capture.Configure(instanceApi, physicalDevice, api, caps, format.format, new VkExtent2D(w, h), required);

            uint imageCount = Math.Max(caps.minImageCount + 1, 3);
            if (caps.maxImageCount != 0) imageCount = Math.Min(imageCount, caps.maxImageCount);
            var info = new VkSwapchainCreateInfoKHR
            {
                surface = surface,
                minImageCount = imageCount,
                imageFormat = format.format,
                imageColorSpace = format.colorSpace,
                imageExtent = new VkExtent2D(w, h),
                imageArrayLayers = 1,
                imageUsage = required,
                imageSharingMode = VkSharingMode.Exclusive,
                preTransform = caps.currentTransform,
                compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
                presentMode = mode,
                clipped = true,
                oldSwapchain = swapchain,
            };
            Check(api.vkCreateSwapchainKHR(in info, out VkSwapchainKHR newSwapchain), "vkCreateSwapchainKHR(UI)");
            DestroyPresentationTargets();
            DestroySwapchain();
            swapchain = newSwapchain;
            api.vkGetSwapchainImagesKHR(swapchain, out uint actualCount);
            swapchainImages = new VkImage[actualCount];
            api.vkGetSwapchainImagesKHR(swapchain, swapchainImages);
            presentSemaphores = new VkSemaphore[actualCount];
            for (int i = 0; i < presentSemaphores.Length; i++)
                Check(api.vkCreateSemaphore(out presentSemaphores[i]), "vkCreateSemaphore(UI present)");

            width = (int)w;
            height = (int)h;
            CreateUploadBuffers(Math.Max(checked((ulong)width * (ulong)height * 4),
                checked((ulong)UIVulkanCanvas.TextureAtlasWidth * UIVulkanCanvas.TextureAtlasHeight * 4)));
            CreateGraphicsTargets();
            swapchainDirty = false;
        }

        private void CreateOffscreenImages(int requestedWidth, int requestedHeight)
        {
            width = requestedWidth;
            height = requestedHeight;
            VkImageUsageFlags usage = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.ColorAttachment;
            var caps = new VkSurfaceCapabilitiesKHR { supportedUsageFlags = usage };
            Capture.Configure(instanceApi, physicalDevice, api, caps, UIFormat, new VkExtent2D((uint)width, (uint)height), usage);
            swapchainImages = new VkImage[FrameCount];
            for (int i = 0; i < FrameCount; i++) swapchainImages[i] = CreateDrawImage(width, height, usage, out offscreenMemory[i]);
            CreateUploadBuffers(checked((ulong)UIVulkanCanvas.TextureAtlasWidth * UIVulkanCanvas.TextureAtlasHeight * 4));
        }

        private uint FindMemoryType(uint typeBits)
        {
            instanceApi.vkGetPhysicalDeviceMemoryProperties(physicalDevice, out VkPhysicalDeviceMemoryProperties props);
            VkMemoryPropertyFlags required = VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent;
            for (int i = 0; i < props.memoryTypeCount; i++)
                if ((typeBits & (1u << i)) != 0 && (props.memoryTypes[i].propertyFlags & required) == required)
                    return (uint)i;
            throw new InvalidOperationException("No host-coherent upload memory is available for the UI.");
        }

        private void CreateUploadBuffers(ulong bytes)
        {
            if (uploadCapacity >= bytes) return;
            DestroyUploadBuffers();
            for (int i = 0; i < FrameCount; i++)
            {
                var bufferInfo = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.TransferSrc, sharingMode = VkSharingMode.Exclusive };
                Check(api.vkCreateBuffer(in bufferInfo, out uploadBuffers[i]), "vkCreateBuffer(UI upload)");
                api.vkGetBufferMemoryRequirements(uploadBuffers[i], out VkMemoryRequirements requirements);
                var allocation = new VkMemoryAllocateInfo { allocationSize = requirements.size, memoryTypeIndex = FindMemoryType(requirements.memoryTypeBits) };
                Check(api.vkAllocateMemory(&allocation, out uploadMemory[i]), "vkAllocateMemory(UI upload)");
                Check(api.vkBindBufferMemory(uploadBuffers[i], uploadMemory[i], 0), "vkBindBufferMemory(UI upload)");
                void* mapped;
                Check(api.vkMapMemory(uploadMemory[i], 0, bytes, 0, &mapped), "vkMapMemory(UI upload)");
                uploadPixels[i] = (IntPtr)mapped;
            }
            uploadCapacity = bytes;
        }

        private void DestroyUploadBuffers()
        {
            if (device == VkDevice.Null) return;
            for (int i = 0; i < FrameCount; i++)
            {
                if (uploadPixels[i] != IntPtr.Zero) api.vkUnmapMemory(uploadMemory[i]);
                if (uploadBuffers[i] != VkBuffer.Null) api.vkDestroyBuffer(uploadBuffers[i]);
                if (uploadMemory[i] != VkDeviceMemory.Null) api.vkFreeMemory(uploadMemory[i]);
                uploadPixels[i] = IntPtr.Zero;
                uploadBuffers[i] = VkBuffer.Null;
                uploadMemory[i] = VkDeviceMemory.Null;
            }
            uploadCapacity = 0;
        }

        // On a shared host HWND, the console must be able to acquire its own
        // swapchain without destroying the UI's expensive, reusable resources.
        public void SuspendPresentation()
        {
            if (device == VkDevice.Null) return;
            // The image data is already uploaded. Do not keep last frame's
            // decoded CPU artwork alive while the UI is hidden for gameplay.
            Array.Clear(previousAtlasTextures, 0, previousAtlasCount);
            previousAtlasCount = 0;
            if (swapchain == VkSwapchainKHR.Null) return;
            Check(api.vkDeviceWaitIdle(), "vkDeviceWaitIdle(UI suspend)");
            DestroyPresentationTargets();
            DestroySwapchain();
        }

        public bool PresentationReady => swapchain != VkSwapchainKHR.Null;

        // The shared host swapchain may not become available immediately after
        // another Vulkan device releases it. Keep our UI device and resources,
        // and let the existing window loop retry instead of crashing its thread.
        public bool ResumePresentation(int requestedWidth, int requestedHeight)
        {
            if (device == VkDevice.Null) return false;
            if (swapchain != VkSwapchainKHR.Null) return true;
            try
            {
                CreateSwapchain(requestedWidth, requestedHeight);
                FailureReason = string.Empty;
                return true;
            }
            catch (InvalidOperationException ex)
            {
                FailureReason = ex.Message;
                return false;
            }
        }

        private void DestroySwapchain()
        {
            if (device == VkDevice.Null) return;
            foreach (VkSemaphore semaphore in presentSemaphores)
                if (semaphore != VkSemaphore.Null) api.vkDestroySemaphore(semaphore);
            presentSemaphores = Array.Empty<VkSemaphore>();
            if (offscreen)
                for (int i = 0; i < swapchainImages.Length; i++)
                {
                    if (swapchainImages[i] != VkImage.Null) api.vkDestroyImage(swapchainImages[i]);
                    if (offscreenMemory[i] != VkDeviceMemory.Null) api.vkFreeMemory(offscreenMemory[i]);
                    offscreenMemory[i] = VkDeviceMemory.Null;
                }
            swapchainImages = Array.Empty<VkImage>();
            if (swapchain != VkSwapchainKHR.Null) api.vkDestroySwapchainKHR(swapchain);
            swapchain = VkSwapchainKHR.Null;
        }

        private void ImageBarrier(VkCommandBuffer cmd, VkImage image, VkImageLayout oldLayout, VkImageLayout newLayout,
            VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess, VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess)
        {
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = srcStage,
                srcAccessMask = srcAccess,
                dstStageMask = dstStage,
                dstAccessMask = dstAccess,
                oldLayout = oldLayout,
                newLayout = newLayout,
                srcQueueFamilyIndex = uint.MaxValue,
                dstQueueFamilyIndex = uint.MaxValue,
                image = image,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(cmd, &dependency);
        }

        public void Dispose()
        {
            if (device != VkDevice.Null)
            {
                if (GameConsole.Recorder.Library == Capture) GameConsole.Recorder.Library = null;
                Capture.Dispose();
                api.vkDeviceWaitIdle();
                DestroyGraphics();
                DestroyUploadBuffers();
                DestroySwapchain();
                for (int i = 0; i < FrameCount; i++)
                {
                    if (commandPools[i] != VkCommandPool.Null) api.vkDestroyCommandPool(commandPools[i]);
                    if (acquireSemaphores[i] != VkSemaphore.Null) api.vkDestroySemaphore(acquireSemaphores[i]);
                    commandPools[i] = VkCommandPool.Null;
                    acquireSemaphores[i] = VkSemaphore.Null;
                }
                if (timeline != VkSemaphore.Null) api.vkDestroySemaphore(timeline);
                timeline = VkSemaphore.Null;
                api.vkDestroyDevice();
                device = VkDevice.Null;
            }
            if (instance != VkInstance.Null)
            {
                if (surface != VkSurfaceKHR.Null) instanceApi.vkDestroySurfaceKHR(surface);
                surface = VkSurfaceKHR.Null;
                instanceApi.vkDestroyInstance();
                instance = VkInstance.Null;
            }
        }
    }
}
