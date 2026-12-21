using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;
namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private readonly PX86.VulkanCapture gameplayCapture = new();
        private int CreateSwapchain()
        {
            instanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);
            // The VI field is converted from YUYV in compute and blitted into the window.
            // Rendering needs only TransferDst. PX86 adds TransferSrc for capture when supported.
            VkImageUsageFlags required = VkImageUsageFlags.TransferDst;
            if ((caps.supportedUsageFlags & required) != required)
            {
                ErrorContext = $"GameCube surface image usages unavailable: requested {required}, supported {caps.supportedUsageFlags}.";
                return -2;
            }

            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out uint formatCount);
            if (formatCount == 0)
            {
                ErrorContext = "GameCube window surface has no Vulkan presentation formats.";
                return -2;
            }

            var formats = new VkSurfaceFormatKHR[formatCount];
            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, formats);
            VkSurfaceFormatKHR chosen = default;
            bool found = false;
            foreach (VkSurfaceFormatKHR format in formats)
            {
                if (format.format != VkFormat.B8G8R8A8Unorm && format.format != VkFormat.Undefined)
                    continue;

                chosen = format;
                found = true;
                break;
            }

            if (!found)
            {
                ErrorContext = "GameCube window surface does not advertise BGRA8 UNORM; cannot use PX86's tested presentation format.";
                return -2;
            }

            // VK_FORMAT_UNDEFINED means this surface permits the application
            // to select its preferred presentation format.
            if (chosen.format == VkFormat.Undefined)
                chosen.format = VkFormat.B8G8R8A8Unorm;

            if ((caps.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) == 0)
            {
                ErrorContext = "GameCube window surface does not support opaque presentation.";
                return -2;
            }

            VkExtent2D extent = caps.currentExtent;
            if (extent.width == uint.MaxValue)
            {
                extent.width = Math.Clamp(640u, caps.minImageExtent.width, caps.maxImageExtent.width);
                extent.height = Math.Clamp(480u, caps.minImageExtent.height, caps.maxImageExtent.height);
            }

            if (extent.width == 0 || extent.height == 0)
            {
                ErrorContext = "GameCube window has zero-sized Vulkan presentation surface.";
                return -2;
            }

            instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, out uint modeCount);
            var modes = new VkPresentModeKHR[modeCount];
            instanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(physicalDevice, surface, modes);
            VkPresentModeKHR presentMode = VkPresentModeKHR.Fifo;
            foreach (VkPresentModeKHR mode in modes)
            {
                if (mode == VkPresentModeKHR.Mailbox)
                    presentMode = mode;
            }

            uint count = Math.Max(caps.minImageCount + 1, 3);
            if (caps.maxImageCount != 0)
                count = Math.Min(count, caps.maxImageCount);

            var info = new VkSwapchainCreateInfoKHR
            {
                surface = surface,
                minImageCount = count,
                imageFormat = chosen.format,
                imageColorSpace = chosen.colorSpace,
                imageExtent = extent,
                imageArrayLayers = 1,
                imageUsage = gameplayCapture.Configure(instanceApi, physicalDevice, api, caps, chosen.format, extent, required),
                imageSharingMode = VkSharingMode.Exclusive,
                preTransform = caps.currentTransform,
                compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
                presentMode = presentMode,
                clipped = true,
                oldSwapchain = swapchain
            };

            VkResult created = api.vkCreateSwapchainKHR(in info, out VkSwapchainKHR newSwapchain);
            if (created != VkResult.Success)
            {
                ErrorContext = $"GameCube vkCreateSwapchainKHR failed: {created}; " +
                    $"format={chosen.format}, colorSpace={chosen.colorSpace}, usage={required}, " +
                    $"size={extent.width}x{extent.height}, presentMode={presentMode}, " +
                    $"minImages={count}, surfaceUsage={caps.supportedUsageFlags}.";
                return -2;
            }

            DestroySwapchain();
            swapchain = newSwapchain;

            api.vkGetSwapchainImagesKHR(swapchain, out uint imageCount);
            images = new VkImage[imageCount];
            api.vkGetSwapchainImagesKHR(swapchain, images);
            presentSemaphores = new VkSemaphore[imageCount];

            for (int i = 0; i < images.Length; i++)
            {
                VkResult semaphoreResult = api.vkCreateSemaphore(out presentSemaphores[i]);
                if (semaphoreResult != VkResult.Success)
                {
                    ErrorContext = $"GameCube present semaphore creation failed for image {i}: {semaphoreResult}.";
                    return -2;
                }
            }

            width = (int)extent.width;
            height = (int)extent.height;
            dirty = false;
            return 0;
        }

        private void Transition(VkCommandBuffer command, VkImage image, VkImageLayout before, VkImageLayout after,
            VkPipelineStageFlags2 sourceStage, VkAccessFlags2 sourceAccess,
            VkPipelineStageFlags2 destinationStage, VkAccessFlags2 destinationAccess)
        {
            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = sourceStage,
                srcAccessMask = sourceAccess,
                dstStageMask = destinationStage,
                dstAccessMask = destinationAccess,
                oldLayout = before,
                newLayout = after,
                srcQueueFamilyIndex = uint.MaxValue,
                dstQueueFamilyIndex = uint.MaxValue,
                image = image,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
            api.vkCmdPipelineBarrier2(command, &dependency);
        }

        public void Resize()
        {
            dirty = true;
        }

        private int Present()
        {
            if (device == VkDevice.Null || swapchain == VkSwapchainKHR.Null)
            {
                ErrorContext = "GameCube Vulkan device or swapchain is unavailable during presentation.";
                return -2;
            }

            if (dirty)
            {
                VkResult waitIdle = api.vkDeviceWaitIdle();
                if (waitIdle != VkResult.Success)
                {
                    ErrorContext = $"vkDeviceWaitIdle during GameCube resize failed: {waitIdle}.";
                    return -2;
                }

                if (CreateSwapchain() != 0)
                    return -2;

            }

            int slot = (int)(submittedFrames % FrameCount);
            if (submittedFrames >= FrameCount)
            {
                ulong completed = submittedFrames - FrameCount + 1;
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &completed };
                VkResult waitFrames = api.vkWaitSemaphores(&wait, ulong.MaxValue);
                if (waitFrames != VkResult.Success)
                {
                    ErrorContext = $"vkWaitSemaphores for GameCube frame failed: {waitFrames}.";
                    return -2;
                }
            }

            VkResult acquired = api.vkAcquireNextImageKHR(swapchain, 16_000_000, acquireSemaphores[slot], VkFence.Null, out uint imageIndex);
            if (acquired == VkResult.ErrorOutOfDateKHR)
            {
                dirty = true;
                return 1;
            }

            if (acquired == VkResult.Timeout || acquired == VkResult.NotReady)
                return 1;

            if (acquired != VkResult.Success && acquired != VkResult.SuboptimalKHR)
            {
                ErrorContext = $"vkAcquireNextImageKHR for GameCube frame failed: {acquired}.";
                return -2;
            }

            if (acquired == VkResult.SuboptimalKHR)
                dirty = true;

            VkResult resetPool = api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None);
            if (resetPool != VkResult.Success)
            {
                ErrorContext = $"vkResetCommandPool for GameCube frame {slot} failed: {resetPool}.";
                return -2;
            }
            VkCommandBuffer command = commands[slot];
            VkResult beginCommands = api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (beginCommands != VkResult.Success)
            {
                ErrorContext = $"vkBeginCommandBuffer for GameCube frame failed: {beginCommands}.";
                return -2;
            }

            RecordGPU(command, slot, imageIndex);

            VkResult endCommands = api.vkEndCommandBuffer(command);
            if (endCommands != VkResult.Success)
            {
                ErrorContext = $"vkEndCommandBuffer for GameCube frame failed: {endCommands}.";
                return -2;
            }

            ulong nextValue = submittedFrames + 1;
            var acquireWait = new VkSemaphoreSubmitInfo
            {
                semaphore = acquireSemaphores[slot],
                stageMask = VkPipelineStageFlags2.AllTransfer,
            };
            var signals = stackalloc VkSemaphoreSubmitInfo[2];
            signals[0] = new VkSemaphoreSubmitInfo
            {
                semaphore = presentSemaphores[imageIndex],
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            signals[1] = new VkSemaphoreSubmitInfo
            {
                semaphore = timeline,
                value = nextValue,
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            var commandInfo = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var submit = new VkSubmitInfo2
            {
                waitSemaphoreInfoCount = 1,
                pWaitSemaphoreInfos = &acquireWait,
                commandBufferInfoCount = 1,
                pCommandBufferInfos = &commandInfo,
                signalSemaphoreInfoCount = 2,
                pSignalSemaphoreInfos = signals,
            };
            VkResult submitCommands = gameplayCapture.Submit(api, queue, submit, VkFence.Null);
            if (submitCommands != VkResult.Success)
            {
                ErrorContext = $"vkQueueSubmit2 for GameCube frame failed: {submitCommands}.";
                return -2;
            }
            submittedFrames = nextValue;

            VkResult result = api.vkQueuePresentKHR(queue, presentSemaphores[imageIndex], swapchain, imageIndex);
            if (result is VkResult.ErrorOutOfDateKHR or VkResult.SuboptimalKHR)
                dirty = true;
            else if (result != VkResult.Success)
            {
                ErrorContext = $"vkQueuePresentKHR for GameCube frame failed: {result}.";
                return -2;
            }

            return 0;
        }

        private void DestroySwapchain()
        {
            if (device == VkDevice.Null)
                return;

            foreach (VkSemaphore semaphore in presentSemaphores)
            {
                if (semaphore != VkSemaphore.Null)
                    api.vkDestroySemaphore(semaphore);
            }

            presentSemaphores = Array.Empty<VkSemaphore>();
            images = Array.Empty<VkImage>();

            if (swapchain != VkSwapchainKHR.Null)
                api.vkDestroySwapchainKHR(swapchain);

            swapchain = VkSwapchainKHR.Null;
        }

        public void Dispose()
        {
            lock (renderSync)
            {
                HWController.VI.FrameReady = null;
                stopped = true;
                frameQueued = false;
                ReleaseVulkan();
            }
        }

        private void ReleaseVulkan()
        {
            if (device != VkDevice.Null)
            {
                api.vkDeviceWaitIdle();
                DestroySwapchain();
                ReleaseCopies();
                ReleaseDraw();
                ReleaseGPU();

                for (int i = 0; i < FrameCount; i++)
                {
                    if (commandPools[i] != VkCommandPool.Null)
                        api.vkDestroyCommandPool(commandPools[i]);
                    if (acquireSemaphores[i] != VkSemaphore.Null)
                        api.vkDestroySemaphore(acquireSemaphores[i]);
                }

                if (timeline != VkSemaphore.Null)
                    api.vkDestroySemaphore(timeline);

                gameplayCapture.Dispose();
                api.vkDestroyDevice();
                device = VkDevice.Null;
            }

            if (instance != VkInstance.Null)
            {
                if (surface != VkSurfaceKHR.Null)
                    instanceApi.vkDestroySurfaceKHR(surface);

                instanceApi.vkDestroyInstance();
                surface = VkSurfaceKHR.Null;
                instance = VkInstance.Null;
            }

        }
    }
}


