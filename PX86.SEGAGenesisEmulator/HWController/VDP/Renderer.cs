using System;
using System.Collections.Generic;
using System.Threading;
using System.Diagnostics;
using PX86.SEGAGenesisEmulator.Memory;

using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.SEGAGenesisEmulator.HWController
{
    // VDP timing, native-resolution rendering and Vulkan presentation belong here.
    public sealed unsafe partial class VDPVulkan : IDisposable
    {
        private readonly PX86.VulkanCapture gameplayCapture = new();
        private const int FrameCount = 2;
        private const int NativeWidth = 320;
        private const int NativeHeight = 240;
        private readonly AutoResetEvent frameSignal = new(false);
        private readonly object renderSync = new();
        private readonly object frameSync = new();
        private readonly ManualResetEventSlim readySignal = new(false);
        private Thread renderThread = null!;
        private volatile bool renderRunning;
        private volatile bool stopped;
        public ulong VBlankStartCount => vdp.Frames;
        private int renderError;
        public int Result => Volatile.Read(ref renderError);
        public string ErrorContext = string.Empty;

        private readonly GraphicsSystem graphics;
        private readonly VDP vdp;
        private VkInstance instance;
        private VkInstanceApi instanceApi = null!;
        private VkPhysicalDevice physicalDevice;
        private VkSurfaceKHR surface;
        private VkDevice device;
        private VkDeviceApi api = null!;
        private VkQueue queue;
        private uint queueFamily;
        private VkSwapchainKHR swapchain;
        private VkImage[] images = Array.Empty<VkImage>();
        private VkSemaphore[] presentSemaphores = Array.Empty<VkSemaphore>();
        private readonly VkCommandPool[] commandPools = new VkCommandPool[FrameCount];
        private readonly VkCommandBuffer[] commands = new VkCommandBuffer[FrameCount];
        private readonly VkSemaphore[] acquireSemaphores = new VkSemaphore[FrameCount];
        private VkSemaphore timeline;
        private ulong submittedFrames;
        private ulong presentedFrames;
        public ulong PresentedFrames => Volatile.Read(ref presentedFrames);
        private int width;
        private int height;
        private volatile bool dirty;
        // The window has no surface to present to. Frames go undrawn until it is resized.
        private bool minimized;
        // Presentation size is independent of emulated video resolution.
        private int graphicsMode;
        private int outputHalfScale;

        public void SetGraphicsMode(string? value)
        {
            int mode = value switch
            {
                "Bilinear" or "Smooth" => 1,
                "Sharp Bilinear" => 2,
                "Bicubic (Mitchell)" => 3,
                "Bicubic (Catmull-Rom)" => 4,
                "Lanczos 2" => 5,
                "Lanczos 3" => 6,
                "Edge-Aware" => 7,
                "Adaptive Sharpen" => 8,
                _ => 0
            };
            Volatile.Write(ref graphicsMode, mode);
        }

        public void SetOutputSize(string? value)
        {
            int halfScale = 0;
            if (!string.IsNullOrEmpty(value) && value != "Fit to Window")
            {
                halfScale = 2;
                int start = value.LastIndexOf('(');
                int end = value.LastIndexOf('x');
                if (start >= 0 && end > start)
                {
                    if (float.TryParse(value.AsSpan(start + 1, end - start - 1),
                        System.Globalization.NumberStyles.AllowDecimalPoint,
                        System.Globalization.CultureInfo.InvariantCulture, out float factor) &&
                        factor >= 1f && factor <= 40f && factor * 2 == (int)(factor * 2))
                        halfScale = (int)(factor * 2);
                    else
                        halfScale = 0;
                }
            }
            Volatile.Write(ref outputHalfScale, halfScale);
        }



        private void GetGenesisViewport(out int x, out int y, out int w, out int h)
        {
            int displayHeight = activeFrameHeight > NativeHeight ? activeFrameHeight / 2 : activeFrameHeight;
            graphics.FitPicture(activeFrameWidth, activeFrameHeight, NativeWidth, displayHeight);
            w = width;
            h = height;
            if ((long)width * displayHeight > (long)height * NativeWidth)
                w = Math.Max(1, (int)((long)height * NativeWidth / displayHeight));
            else
                h = Math.Max(1, (int)((long)width * displayHeight / NativeWidth));
            int halfScale = Volatile.Read(ref outputHalfScale);
            if (halfScale >= 2)
            {
                int selectedWidth = NativeWidth * halfScale / 2;
                int selectedHeight = displayHeight * halfScale / 2;
                if (selectedWidth <= width && selectedHeight <= height)
                {
                    w = selectedWidth;
                    h = selectedHeight;
                }
            }
            x = (width - w) / 2;
            y = (height - h) / 2;
        }

        // Mouse and the Vulkan blit use one authoritative viewport calculation.
        public VDPVulkan(GraphicsSystem graphics, VDP vdp)
        {
            this.graphics = graphics;
            this.vdp = vdp;
            vdp.FrameReady = QueueFrame;
        }
        public void Reset()
        {
            stopped = false;
            lock (frameSync)
            {
                pendingCommandCount = 0;
            }
        }
        public void Stop()
        {
            lock (renderSync)
            {
                stopped = true;
                lock (frameSync)
                {
                    pendingCommandCount = 0;
                }

                if (device != VkDevice.Null)
                {
                    VkResult idle = api.vkDeviceWaitIdle();
                    if (idle == VkResult.Success)
                    {
                        for (int i = 0; i < FrameCount; i++)
                        {
                            VkResult reset = api.vkResetCommandPool(commandPools[i], VkCommandPoolResetFlags.ReleaseResources);
                            if (reset == VkResult.Success)
                                continue;
                            ErrorContext = $"Genesis Vulkan command pool reset at stop failed: {reset}.";
                            Volatile.Write(ref renderError, -2);
                            break;
                        }
                    }
                    else
                    {
                        ErrorContext = $"Genesis Vulkan device wait at stop failed: {idle}.";
                        Volatile.Write(ref renderError, -2);
                    }
                    DestroySwapchain();
                }
            }
        }

        // Only the active console may own the shared game-window swapchain.
        // Compute resources are initialized in Init(), but presentation is acquired at Start().
        public int Activate()
        {
            lock (renderSync)
            {
                if (device == VkDevice.Null)
                {
                    ErrorContext = "SEGA Genesis Vulkan device has not been initialized.";
                    return -2;
                }

                if (swapchain == VkSwapchainKHR.Null)
                {
                    int result = CreateSwapchain();
                    if (result < 0)
                        return result;
                }

                stopped = false;
                if (minimized) dirty = true;
                return 0;
            }
        }
        public int Init()
        {
            if (graphics == null || vdp == null)
            {
                ErrorContext = "GraphicsSystem or SEGA Genesis VDP was not initialized.";
                return -2;
            }

            renderRunning = true;
            renderThread = new Thread(RenderLoop)
            {
                Name = "SEGA Genesis Vulkan",
                IsBackground = true
            };
            renderThread.Start();
            readySignal.Wait();
            return Volatile.Read(ref renderError);
        }

        private int InitializeVulkan()
        {
            if (vkInitialize() != VkResult.Success)
            {
                ErrorContext = "Vulkan loader initialization failed.";
                return -2;
            }

            int result = CreateInstance();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan instance creation failed.";
                return result;
            }

            result = CreateDevice();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan device creation failed.";
                return result;
            }

            result = CreateFrames();
            if (result < 0)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = "Vulkan frame synchronization initialization failed.";
                return result;
            }

            result = InitializeGPU();
            if (result < 0 && ErrorContext.Length == 0)
                ErrorContext = "Vulkan GPU pipeline initialization failed.";

            return result;
        }

        private void QueueFrame()
        {
            if (stopped)
                return;

            // CPU/VDP thread must never wait for GPU presentation or semaphores.
            lock (frameSync)
            {
                if (stopped)
                    return;
                // If presentation is delayed (for example by minimization), retain
                // the latest pending memory writes without queuing obsolete draws.
                // The current frame keeps its complete write/draw ordering.
                if (pendingCommandCount != 0)
                {
                    int latestCount = 0;
                    bool reset = false;
                    for (int i = 0; i < pendingCommandCount; i++)
                    {
                        VDP.GPUCommand entry = pendingCommands[i];
                        if (entry.Address == uint.MaxValue)
                        {
                            for (int j = 0; j < latestCount; j++) latestDirty[latestIndices[j]] = false;
                            latestCount = 0;
                            reset = true;
                        }
                        else if (entry.Address < VDP.GPUBytes)
                        {
                            int index = (int)(entry.Address >> 2);
                            latestWords[index] = entry.Value;
                            if (!latestDirty[index])
                            {
                                latestDirty[index] = true;
                                latestIndices[latestCount++] = index;
                            }
                        }
                    }
                    pendingCommandCount = 0;
                    if (reset) pendingCommands[pendingCommandCount++] = new VDP.GPUCommand(uint.MaxValue, 0);
                    for (int i = 0; i < latestCount; i++)
                    {
                        int index = latestIndices[i];
                        pendingCommands[pendingCommandCount++] = new VDP.GPUCommand((uint)(index * 4), latestWords[index]);
                        latestDirty[index] = false;
                    }
                }
                pendingCommandCount = vdp.TakeFrame(pendingCommands, pendingCommandCount);
                pendingFrameWidth = (vdp.Registers[12] & 1) != 0 ? 320 : 256;
                pendingFrameHeight = vdp.VisibleLines * ((vdp.Registers[12] & 6) == 6 ? 2 : 1);
            }

            frameSignal.Set();
        }

        private void RenderLoop()
        {
            try
            {
                int result = InitializeVulkan();
                Volatile.Write(ref renderError, result);
                readySignal.Set();
    
                if (result == 0)
                {
                    while (renderRunning)
                    {
                        frameSignal.WaitOne();
                        if (!renderRunning)
                            break;
    
                        lock (renderSync)
                        {
                            lock (frameSync)
                            {
                                if (pendingCommandCount == 0)
                                    continue;
                            }
    
                            result = Present();
                        }
                        if (result < 0)
                        {
                            if (ErrorContext.Length == 0)
                                ErrorContext = "Vulkan frame presentation failed.";
                            Volatile.Write(ref renderError, result);
                            break;
                        }
    
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorContext = ex.Message;
                Volatile.Write(ref renderError, -2);
            }
            finally
            {
                readySignal.Set();
                ReleaseVulkan();
            }
        }

        private int CreateInstance()
        {
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_surface", "VK_KHR_win32_surface" });
            fixed (byte* name = "PX86 SEGA Genesis\0"u8)
            {
                var application = new VkApplicationInfo
                {
                    pApplicationName = name,
                    pEngineName = name,
                    apiVersion = VkVersion.Version_1_3,
                };
                var info = new VkInstanceCreateInfo
                {
                    pApplicationInfo = &application,
                    enabledExtensionCount = extensions.Length,
                    ppEnabledExtensionNames = extensions,
                };
                VkResult createInstance = vkCreateInstance(in info, out instance);
                if (createInstance != VkResult.Success)
                {
                    ErrorContext = $"vkCreateInstance failed: {createInstance}.";
                    return -2;
                }
                instanceApi = new VkInstanceApi(instance);
            }

            var surfaceInfo = new VkWin32SurfaceCreateInfoKHR
            {
                hinstance = graphics.HInstance,
                hwnd = graphics.WindowHandle,
            };
            VkResult createSurface = instanceApi.vkCreateWin32SurfaceKHR(in surfaceInfo, out surface);
            if (createSurface != VkResult.Success)
            {
                ErrorContext = $"vkCreateWin32SurfaceKHR failed: {createSurface}.";
                return -2;
            }

            return 0;
        }

        private int CreateDevice()
        {
            instanceApi.vkEnumeratePhysicalDevices(out uint count);
            if (count == 0)
            {
                ErrorContext = "No Vulkan physical devices were found.";
                return -2;
            }

            var candidates = new VkPhysicalDevice[count];
            instanceApi.vkEnumeratePhysicalDevices(candidates);
            int bestScore = -1;

            foreach (VkPhysicalDevice candidate in candidates)
            {
                var properties = instanceApi.vkGetPhysicalDeviceProperties(candidate);
                if (properties.apiVersion < VkVersion.Version_1_3)
                    continue;

                var enabled13 = new VkPhysicalDeviceVulkan13Features();
                var enabled12 = new VkPhysicalDeviceVulkan12Features { pNext = &enabled13 };
                var available = new VkPhysicalDeviceFeatures2 { pNext = &enabled12 };
                instanceApi.vkGetPhysicalDeviceFeatures2(candidate, &available);

                if (!enabled12.timelineSemaphore || !enabled13.dynamicRendering || !enabled13.synchronization2)
                    continue;

                instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, out uint familyCount);
                var families = new VkQueueFamilyProperties[familyCount];
                instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, families);

                for (uint family = 0; family < familyCount; family++)
                {
                    if ((families[family].queueFlags & (VkQueueFlags.Graphics | VkQueueFlags.Compute)) != (VkQueueFlags.Graphics | VkQueueFlags.Compute))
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
                ErrorContext = "No Vulkan 1.3 adapter supports the required graphics/compute queue, presentation, timeline semaphores, dynamic rendering and synchronization2.";
                return -2;
            }

            float priority = 1;
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = queueFamily,
                queueCount = 1,
                pQueuePriorities = &priority,
            };
            var features13 = new VkPhysicalDeviceVulkan13Features { dynamicRendering = true, synchronization2 = true };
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
            VkResult createDevice = gameplayCapture.CreateDevice(instanceApi, physicalDevice, in deviceInfo, out device);
            if (createDevice != VkResult.Success)
            {
                ErrorContext = $"vkCreateDevice failed: {createDevice}.";
                return -2;
            }
            api = new VkDeviceApi(instanceApi, device);
            api.vkGetDeviceQueue(queueFamily, 0, out queue);
            return 0;
        }

        private int CreateFrames()
        {
            for (int i = 0; i < FrameCount; i++)
            {
                VkResult createPool = api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, queueFamily, out commandPools[i]);
                if (createPool != VkResult.Success)
                {
                    ErrorContext = $"vkCreateCommandPool failed for frame {i}: {createPool}.";
                    return -2;
                }

                VkResult allocateCommands = api.vkAllocateCommandBuffer(commandPools[i], out commands[i]);
                if (allocateCommands != VkResult.Success)
                {
                    ErrorContext = $"vkAllocateCommandBuffer failed for frame {i}: {allocateCommands}.";
                    return -2;
                }

                VkResult createSemaphore = api.vkCreateSemaphore(out acquireSemaphores[i]);
                if (createSemaphore != VkResult.Success)
                {
                    ErrorContext = $"vkCreateSemaphore failed for frame {i}: {createSemaphore}.";
                    return -2;
                }
            }

            var semaphoreType = new VkSemaphoreTypeCreateInfo
            {
                semaphoreType = VkSemaphoreType.Timeline,
                initialValue = 0,
            };
            var semaphoreInfo = new VkSemaphoreCreateInfo { pNext = &semaphoreType };
            VkResult createTimeline = api.vkCreateSemaphore(in semaphoreInfo, out timeline);
            if (createTimeline != VkResult.Success)
            {
                ErrorContext = $"vkCreateSemaphore (timeline) failed: {createTimeline}.";
                return -2;
            }

            return 0;
        }

        private int CreateSwapchain()
        {
            instanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(physicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);
            // The compute output is rendered at 320x240 and blitted into the window.
            // Rendering needs only TransferDst. PX86 adds TransferSrc for capture when supported.
            VkImageUsageFlags required = VkImageUsageFlags.TransferDst;
            if ((caps.supportedUsageFlags & required) != required)
            {
                ErrorContext = $"SEGA Genesis surface image usages unavailable: requested {required}, supported {caps.supportedUsageFlags}.";
                return -2;
            }

            instanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(physicalDevice, surface, out uint formatCount);
            if (formatCount == 0)
            {
                ErrorContext = "SEGA Genesis window surface has no Vulkan presentation formats.";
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
                ErrorContext = "SEGA Genesis window surface does not advertise BGRA8 UNORM; cannot use PX86's tested presentation format.";
                return -2;
            }

            // VK_FORMAT_UNDEFINED means this surface permits the application
            // to select its preferred presentation format.
            if (chosen.format == VkFormat.Undefined)
                chosen.format = VkFormat.B8G8R8A8Unorm;

            if ((caps.supportedCompositeAlpha & VkCompositeAlphaFlagsKHR.Opaque) == 0)
            {
                ErrorContext = "SEGA Genesis window surface does not support opaque presentation.";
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
                minimized = true;
                return 1;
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
                ErrorContext = $"SEGA Genesis vkCreateSwapchainKHR failed: {created}; " +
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
                    ErrorContext = $"SEGA Genesis present semaphore creation failed for image {i}: {semaphoreResult}.";
                    return -2;
                }
            }

            width = (int)extent.width;
            height = (int)extent.height;
            dirty = false;
            minimized = false;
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
            if (device == VkDevice.Null || (swapchain == VkSwapchainKHR.Null && !dirty && !minimized))
            {
                ErrorContext = "SEGA Genesis Vulkan device or swapchain is unavailable during presentation.";
                return -2;
            }

            if (dirty)
            {
                dirty = false;
                VkResult waitIdle = api.vkDeviceWaitIdle();
                if (waitIdle != VkResult.Success)
                {
                    ErrorContext = $"vkDeviceWaitIdle during SEGA Genesis resize failed: {waitIdle}.";
                    return -2;
                }

                if (CreateSwapchain() < 0)
                    return -2;
            }

            if (minimized)
                return 0;

            int mode = Volatile.Read(ref graphicsMode);
            if (mode >= 2 && upscaledPipeline == VkPipeline.Null)
            {
                int upscaleResult = InitializeUpscaling();
                if (upscaleResult < 0)
                    return upscaleResult;
            }

            int slot = (int)(submittedFrames % FrameCount);
            if (submittedFrames >= FrameCount)
            {
                ulong completed = submittedFrames - FrameCount + 1;
                VkSemaphore semaphore = timeline;
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &completed };
                VkResult waitFrames = api.vkWaitSemaphores(&wait, 250_000_000);
                if (waitFrames != VkResult.Success)
                {
                    ErrorContext = $"vkWaitSemaphores for SEGA Genesis frame failed: {waitFrames}.";
                    return -2;
                }
            }

            VkResult acquired = api.vkAcquireNextImageKHR(swapchain, 0, acquireSemaphores[slot], VkFence.Null, out uint imageIndex);
            if (acquired == VkResult.ErrorOutOfDateKHR)
            {
                dirty = true;
                return 0;
            }

            if (acquired == VkResult.Timeout || acquired == VkResult.NotReady)
                return 0;

            if (acquired != VkResult.Success && acquired != VkResult.SuboptimalKHR)
            {
                ErrorContext = $"vkAcquireNextImageKHR for SEGA Genesis frame failed: {acquired}.";
                return -2;
            }

            if (acquired == VkResult.SuboptimalKHR)
                dirty = true;

            VkResult resetPool = api.vkResetCommandPool(commandPools[slot], VkCommandPoolResetFlags.None);
            if (resetPool != VkResult.Success)
            {
                ErrorContext = $"vkResetCommandPool for SEGA Genesis frame {slot} failed: {resetPool}.";
                return -2;
            }
            VkCommandBuffer command = commands[slot];
            VkResult beginCommands = api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (beginCommands != VkResult.Success)
            {
                ErrorContext = $"vkBeginCommandBuffer for SEGA Genesis frame failed: {beginCommands}.";
                return -2;
            }

            int previousFrameWidth = activeFrameWidth;
            int previousFrameHeight = activeFrameHeight;
            lock (frameSync)
            {
                activeCommandCount = 0;
                (activeCommands, pendingCommands) = (pendingCommands, activeCommands);
                activeCommandCount = pendingCommandCount;
                if (activeCommandCount != 0)
                {
                    activeFrameWidth = pendingFrameWidth;
                    activeFrameHeight = pendingFrameHeight;
                }
                pendingCommandCount = 0;
            }
            RecordGPU(command, slot, imageIndex, previousFrameWidth != activeFrameWidth || previousFrameHeight != activeFrameHeight, mode);

            VkResult endCommands = api.vkEndCommandBuffer(command);
            if (endCommands != VkResult.Success)
            {
                ErrorContext = $"vkEndCommandBuffer for SEGA Genesis frame failed: {endCommands}.";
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
                ErrorContext = $"vkQueueSubmit2 for SEGA Genesis frame failed: {submitCommands}.";
                return -2;
            }
            submittedFrames = nextValue;

            VkResult result = api.vkQueuePresentKHR(queue, presentSemaphores[imageIndex], swapchain, imageIndex);
            if (result is VkResult.ErrorOutOfDateKHR or VkResult.SuboptimalKHR)
                dirty = true;
            else if (result != VkResult.Success)
            {
                ErrorContext = $"vkQueuePresentKHR for SEGA Genesis frame failed: {result}.";
                return -2;
            }

            if (result is VkResult.Success or VkResult.SuboptimalKHR)
                Volatile.Write(ref presentedFrames, presentedFrames + 1);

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
            vdp.FrameReady = null;
            renderRunning = false;
            frameSignal.Set();

            if (renderThread != null && renderThread.IsAlive)
                renderThread.Join();

            frameSignal.Dispose();
            readySignal.Dispose();
        }

        private void ReleaseVulkan()
        {
            if (device != VkDevice.Null)
            {
                api.vkDeviceWaitIdle();
                DestroySwapchain();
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


