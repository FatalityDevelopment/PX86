using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.PS1Emulator.GPU.Vulkan
{
    internal sealed unsafe class VkGpuDevice : IDisposable
    {
        private readonly PX86.VulkanCapture gameplayCapture = new();
        public const int FramesInFlight = 2;

        public string FailureReason { get; private set; } = string.Empty;

        public VkInstance Instance { get; private set; }
        public VkInstanceApi InstanceApi { get; private set; }
        public VkPhysicalDevice PhysicalDevice { get; private set; }
        public VkDevice Device { get; private set; }
        public VkDeviceApi Api { get; private set; }
        public VkQueue Queue { get; private set; }
        public uint QueueFamily { get; private set; }
        public string DeviceName { get; private set; } = string.Empty;
        public VkFormat SwapchainFormat { get; private set; }
        public int SwapchainWidth { get; private set; }
        public int SwapchainHeight { get; private set; }

        private long renderedFrameCount;
        private long presentedFrameCount;
        public ulong RenderedFrameCount => unchecked((ulong)Interlocked.Read(ref renderedFrameCount));
        public ulong PresentedFrameCount => unchecked((ulong)Interlocked.Read(ref presentedFrameCount));

        private VkSurfaceKHR surface;
        private IntPtr hwnd;

        private VkSwapchainKHR swapchain;
        private VkImage[] swapchainImages = Array.Empty<VkImage>();
        private VkImageView[] swapchainViews = Array.Empty<VkImageView>();
        private VkSemaphore[] releaseSemaphores = Array.Empty<VkSemaphore>(); // per swapchain image
        private VkPresentModeKHR presentMode = VkPresentModeKHR.Mailbox;
        private volatile bool swapchainDirty;
        private VkResult lastAcquireFailure = VkResult.Success;
        private int swapchainRequestedWidth, swapchainRequestedHeight;

        // Separate guest and host recording slots. Host presentation cannot
        // consume a guest slot, even while the swapchain is busy.
        private readonly VkCommandPool[] commandPools = new VkCommandPool[FramesInFlight * 2];
        private readonly VkCommandBuffer[] commandBuffers = new VkCommandBuffer[FramesInFlight * 2];
        private readonly ulong[] slotSubmission = new ulong[FramesInFlight * 2];
        private int nextGuestSlot, nextPresentationSlot;

        private VkFence acquireFence;
        private bool acquirePending;
        private VkSemaphore frameTimeline;
        private ulong submittedFrameCount;
        private int frameSlot;
        private uint acquiredImageIndex;
        private bool frameOpen;
        private bool imageAcquired;

        public bool CapturePresent(VkImage target) => gameplayCapture.TryPresent(CurrentCommandBuffer, frameSlot, target);
        public VkCommandBuffer CurrentCommandBuffer => commandBuffers[frameSlot];
        public VkImage CurrentSwapchainImage => swapchainImages[acquiredImageIndex];
        public VkImageView CurrentSwapchainView => swapchainViews[acquiredImageIndex];
        public uint CurrentSwapchainIndex => acquiredImageIndex;
        internal VkImage[] SwapchainImages => swapchainImages;
        internal VkImageView[] SwapchainViews => swapchainViews;
        public int CurrentPresentationSlot => frameSlot - FramesInFlight;
        public bool FrameOpen => frameOpen;
        public bool ImageAcquired => imageAcquired;
        public ulong SubmittedFrameCount => submittedFrameCount;
        public ulong CompletedSubmissionCount()
        {
            ulong completed;
            CheckResult(Api.vkGetSemaphoreCounterValue(frameTimeline, &completed), "vkGetSemaphoreCounterValue (PS1)");
            return completed;
        }
        public ulong RecordingSerial => recordingSerial;
        private ulong recordingSerial;

        public bool Create(IntPtr hwnd, int width, int height)
        {
            this.hwnd = hwnd;
            try
            {
                CheckResult(vkInitialize(), "vkInitialize (is vulkan-1.dll present?)");
                CreateInstance();
                CreateSurface();
                PickPhysicalDevice();
                CreateDevice();
                // The PX86 UI owns the window's swapchain during console Init().
                // Initialize GPU resources now; acquire presentation at first present,
                // after the host has synchronously released UI presentation.
                swapchainDirty = true;
                CreateFrameResources();
                return true;
            }
            catch (Exception ex)
            {
                FailureReason = ex.Message;
                return false;
            }
        }

        // Raised only for VK_ERROR_DEVICE_LOST, which is terminal: the driver has reset
        // the device and every subsequent call on it fails the same way. It is a distinct
        // type so the GPU worker can stop rather than retry forever.
        internal sealed class VkDeviceLostException : InvalidOperationException
        {
            internal VkDeviceLostException(string what) : base($"{what} failed: ErrorDeviceLost") { }
        }

        internal static void CheckResult(VkResult result, string what)
        {
            if (result == VkResult.Success)
                return;
            if (result == VkResult.ErrorDeviceLost)
                throw new VkDeviceLostException(what);
            throw new InvalidOperationException($"{what} failed: {result}");
        }

        private void CreateInstance()
        {
            var extensions = new List<string> { "VK_KHR_surface", "VK_KHR_win32_surface" };
            var layers = new List<string>();
            using var extensionNames = new VkStringArray(extensions);
            using var layerNames = new VkStringArray(layers);
            fixed (byte* appName = "PS1Emulator\0"u8)
            fixed (byte* engineName = "PS1Emulator GPU\0"u8)
            {
                var appInfo = new VkApplicationInfo
                {
                    pApplicationName = appName,
                    pEngineName = engineName,
                    apiVersion = VkVersion.Version_1_3,
                };
                var createInfo = new VkInstanceCreateInfo
                {
                    pApplicationInfo = &appInfo,
                    enabledExtensionCount = extensionNames.Length,
                    ppEnabledExtensionNames = extensionNames,
                    enabledLayerCount = layerNames.Length,
                    ppEnabledLayerNames = layerNames,
                };
                CheckResult(vkCreateInstance(in createInfo, out VkInstance instance), "vkCreateInstance");
                Instance = instance;
                InstanceApi = new VkInstanceApi(instance);
            }

        }

        private void CreateSurface()
        {
            var surfaceInfo = new VkWin32SurfaceCreateInfoKHR
            {
                hinstance = Marshal.GetHINSTANCE(typeof(VkGpuDevice).Module),
                hwnd = hwnd,
            };
            CheckResult(InstanceApi.vkCreateWin32SurfaceKHR(in surfaceInfo, out surface), "vkCreateWin32SurfaceKHR");
        }

        private void PickPhysicalDevice()
        {
            InstanceApi.vkEnumeratePhysicalDevices(out uint count);
            if (count == 0)
                throw new InvalidOperationException("No Vulkan physical devices found.");
            var devices = new VkPhysicalDevice[count];
            InstanceApi.vkEnumeratePhysicalDevices(devices);

            VkPhysicalDevice best = default;
            int bestScore = -1;
            foreach (var candidate in devices)
            {
                var props = InstanceApi.vkGetPhysicalDeviceProperties(candidate);
                if (props.apiVersion < VkVersion.Version_1_3)
                    continue;
                if (FindQueueFamily(candidate) < 0)
                    continue;
                int score = props.deviceType == VkPhysicalDeviceType.DiscreteGpu ? 2
                          : props.deviceType == VkPhysicalDeviceType.IntegratedGpu ? 1 : 0;
                if (score > bestScore)
                {
                    bestScore = score;
                    best = candidate;
                    DeviceName = VkStringInterop.ConvertToManaged(props.deviceName);
                }
            }
            if (bestScore < 0)
                throw new InvalidOperationException("No Vulkan 1.3 device with a graphics+present queue found.");
            PhysicalDevice = best;


        }

        private int FindQueueFamily(VkPhysicalDevice candidate)
        {
            InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, out uint familyCount);
            var families = new VkQueueFamilyProperties[familyCount];
            InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, families);
            for (uint i = 0; i < familyCount; i++)
            {
                if ((families[i].queueFlags & (VkQueueFlags.Graphics | VkQueueFlags.Compute)) != (VkQueueFlags.Graphics | VkQueueFlags.Compute))
                    continue;
                InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(candidate, i, surface, out VkBool32 presentSupport);
                if (presentSupport)
                    return (int)i;
            }
            return -1;
        }

        private void CreateDevice()
        {
            QueueFamily = (uint)FindQueueFamily(PhysicalDevice);

            var features13 = new VkPhysicalDeviceVulkan13Features();
            var features12 = new VkPhysicalDeviceVulkan12Features { pNext = &features13 };
            var features = new VkPhysicalDeviceFeatures2 { pNext = &features12 };
            InstanceApi.vkGetPhysicalDeviceFeatures2(PhysicalDevice, &features);
            if (!features13.synchronization2 || !features12.timelineSemaphore)
                throw new InvalidOperationException("Vulkan synchronization2 and timeline semaphores are required.");

            features13 = new VkPhysicalDeviceVulkan13Features
            {
                synchronization2 = true,
                maintenance4 = features13.maintenance4
            };
            features12 = new VkPhysicalDeviceVulkan12Features
            {
                pNext = &features13,
                timelineSemaphore = true
            };
            features = new VkPhysicalDeviceFeatures2 { pNext = &features12 };

            float priority = 1.0f;
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = QueueFamily,
                queueCount = 1,
                pQueuePriorities = &priority
            };
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_swapchain" });
            var info = new VkDeviceCreateInfo
            {
                pNext = &features,
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queueInfo,
                enabledExtensionCount = extensions.Length,
                ppEnabledExtensionNames = extensions
            };
            CheckResult(gameplayCapture.CreateDevice(InstanceApi, PhysicalDevice, in info, out VkDevice device), "vkCreateDevice");
            Device = device;
            Api = new VkDeviceApi(InstanceApi, device);
            Api.vkGetDeviceQueue(QueueFamily, 0, out VkQueue queue);
            Queue = queue;
        }

        // No swapchain can be made for a minimized window.
        private bool SurfaceMinimized()
        {
            InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(PhysicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);
            return caps.maxImageExtent.width == 0 || caps.maxImageExtent.height == 0;
        }

        private void CreateSwapchain(int width, int height)
        {
            InstanceApi.vkGetPhysicalDeviceSurfaceCapabilitiesKHR(PhysicalDevice, surface, out VkSurfaceCapabilitiesKHR caps);

            InstanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(PhysicalDevice, surface, out uint formatCount);
            var formats = new VkSurfaceFormatKHR[formatCount];
            InstanceApi.vkGetPhysicalDeviceSurfaceFormatsKHR(PhysicalDevice, surface, formats);
            VkSurfaceFormatKHR chosenFormat = formats[0];
            foreach (var f in formats)
            {
                if (f.format == VkFormat.B8G8R8A8Unorm && f.colorSpace == VkColorSpaceKHR.SrgbNonLinear)
                {
                    chosenFormat = f;
                    break;
                }
            }

            InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(PhysicalDevice, surface, out uint modeCount);
            var modes = new VkPresentModeKHR[modeCount];
            InstanceApi.vkGetPhysicalDeviceSurfacePresentModesKHR(PhysicalDevice, surface, modes);
            presentMode = VkPresentModeKHR.Fifo; // always available
            foreach (var m in modes)
                if (m == VkPresentModeKHR.Mailbox)
                    presentMode = VkPresentModeKHR.Mailbox;

            uint w = caps.currentExtent.width != uint.MaxValue ? caps.currentExtent.width : (uint)Math.Clamp(width, (int)caps.minImageExtent.width, (int)caps.maxImageExtent.width);
            uint h = caps.currentExtent.height != uint.MaxValue ? caps.currentExtent.height : (uint)Math.Clamp(height, (int)caps.minImageExtent.height, (int)caps.maxImageExtent.height);
            uint imageCount = Math.Max(caps.minImageCount + 1, 3);
            if (caps.maxImageCount != 0)
                imageCount = Math.Min(imageCount, caps.maxImageCount);

            var swapchainInfo = new VkSwapchainCreateInfoKHR
            {
                surface = surface,
                minImageCount = imageCount,
                imageFormat = chosenFormat.format,
                imageColorSpace = chosenFormat.colorSpace,
                imageExtent = new VkExtent2D(w, h),
                imageArrayLayers = 1,
                imageUsage = gameplayCapture.Configure(InstanceApi, PhysicalDevice, Api, caps, chosenFormat.format, new VkExtent2D(w, h), VkImageUsageFlags.ColorAttachment | VkImageUsageFlags.TransferDst),
                imageSharingMode = VkSharingMode.Exclusive,
                preTransform = caps.currentTransform,
                compositeAlpha = VkCompositeAlphaFlagsKHR.Opaque,
                presentMode = presentMode,
                clipped = true,
                oldSwapchain = swapchain,
            };
            CheckResult(Api.vkCreateSwapchainKHR(in swapchainInfo, out VkSwapchainKHR newSwapchain), "vkCreateSwapchainKHR");
            // Views of the old swapchain images must be destroyed BEFORE the
            // swapchain itself. UI and PS1 both retain the device across mode
            // changes, so a later resize must not invalidate live image views.
            DestroySwapchainViews();
            if (swapchain != VkSwapchainKHR.Null)
                Api.vkDestroySwapchainKHR(swapchain);
            swapchain = newSwapchain;
            SwapchainFormat = chosenFormat.format;
            SwapchainWidth = (int)w;
            SwapchainHeight = (int)h;
            swapchainRequestedWidth = width;
            swapchainRequestedHeight = height;

            Api.vkGetSwapchainImagesKHR(swapchain, out uint actualCount);
            swapchainImages = new VkImage[actualCount];
            Api.vkGetSwapchainImagesKHR(swapchain, swapchainImages);
            swapchainViews = new VkImageView[actualCount];
            releaseSemaphores = new VkSemaphore[actualCount];
            for (int i = 0; i < actualCount; i++)
            {
                var viewInfo = new VkImageViewCreateInfo
                {
                    image = swapchainImages[i],
                    viewType = VkImageViewType.Image2D,
                    format = SwapchainFormat,
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                };
                CheckResult(Api.vkCreateImageView(in viewInfo, out swapchainViews[i]), "vkCreateImageView(swapchain)");
                CheckResult(Api.vkCreateSemaphore(out releaseSemaphores[i]), "vkCreateSemaphore(release)");
            }
            swapchainDirty = false;
        }

        // PX86 is returning presentation ownership to its UI. Called by the
        // GPU worker after all pending GPU jobs and presentation have retired.
        // Device, surface, GPU VRAM and renderer caches remain initialized.
        public void ReleasePresentation()
        {
            if (Device == VkDevice.Null || swapchain == VkSwapchainKHR.Null)
                return;

            // Only explicit lifecycle shutdown may wait for an outstanding WSI
            // acquisition. Normal guest rendering never waits on it.
            if (acquirePending)
            {
                CheckResult(Api.vkWaitForFences(acquireFence, true, ulong.MaxValue), "vkWaitForFences(acquire release)");
                acquirePending = false;
            }
            DestroySwapchainViews();
            Api.vkDestroySwapchainKHR(swapchain);
            swapchain = VkSwapchainKHR.Null;
            swapchainImages = Array.Empty<VkImage>();
            SwapchainWidth = 0;
            SwapchainHeight = 0;
            swapchainRequestedWidth = 0;
            swapchainRequestedHeight = 0;
            imageAcquired = false;
            swapchainDirty = true;
        }

        private void DestroySwapchainViews()
        {
            for (int i = 0; i < swapchainViews.Length; i++)
                if (swapchainViews[i] != VkImageView.Null)
                    Api.vkDestroyImageView(swapchainViews[i]);
            for (int i = 0; i < releaseSemaphores.Length; i++)
                if (releaseSemaphores[i] != VkSemaphore.Null)
                    Api.vkDestroySemaphore(releaseSemaphores[i]);
            swapchainViews = Array.Empty<VkImageView>();
            releaseSemaphores = Array.Empty<VkSemaphore>();
        }

        private void CreateFrameResources()
        {
            for (int i = 0; i < commandPools.Length; i++)
            {
                CheckResult(Api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, QueueFamily, out commandPools[i]), "vkCreateCommandPool");
                CheckResult(Api.vkAllocateCommandBuffer(commandPools[i], out commandBuffers[i]), "vkAllocateCommandBuffer");
            }

            CheckResult(Api.vkCreateFence(out acquireFence), "vkCreateFence(acquire)");
            var timelineType = new VkSemaphoreTypeCreateInfo
            {
                semaphoreType = VkSemaphoreType.Timeline,
                initialValue = 0,
            };
            var semInfo = new VkSemaphoreCreateInfo { pNext = &timelineType };
            CheckResult(Api.vkCreateSemaphore(in semInfo, out frameTimeline), "vkCreateSemaphore(timeline)");
        }

        public void NoteSurfaceResized() => swapchainDirty = true;

        private void NoteAcquireFailure(VkResult result)
        {
            swapchainDirty = true;
            if (lastAcquireFailure == result)
                return;

            lastAcquireFailure = result;
            PX86.ConsoleOutput.PrintLine(ConsoleColor.Yellow,
                $"[VULKAN] vkAcquireNextImageKHR: {result}; swapchain will retry.");
        }

        // Opens a command slot for guest work or a separate host presentation.
        // No swapchain interaction takes place in guest command recording.
        // Title-bar breakdown of the GPU worker: time blocked on the GPU finishing an
        // older submission before its slot can be reused, and the submission count.
        internal static long FenceWaitTicks, FenceWaitCount;
        internal static long SubmitCount;
        // Command counts for the title-bar breakdown: every pipeline barrier, compute
        // dispatch and render-pass begin recorded, whichever path records it.
        internal static long CmdBarrierCount, CmdDispatchCount, CmdRenderPassCount;
        internal static void CountBarrier()
        {
            Interlocked.Increment(ref CmdBarrierCount);
        }

        // A host presentation may only take an already available recording slot.
        // Guest command recording retains the existing lifetime synchronization.
        public bool PresentationSlotAvailable() => !frameOpen &&
            (slotSubmission[FramesInFlight + nextPresentationSlot] == 0 ||
                CompletedSubmissionCount() >= slotSubmission[FramesInFlight + nextPresentationSlot]);

        public void BeginPresentationRecording()
        {
            // The GPU worker alone owns these indices. The caller has already
            // verified retirement and successfully acquired an image.
            frameSlot = FramesInFlight + nextPresentationSlot;
            nextPresentationSlot = (nextPresentationSlot + 1) % FramesInFlight;
            CheckResult(Api.vkResetCommandPool(commandPools[frameSlot], VkCommandPoolResetFlags.None), "vkResetCommandPool(present)");
            recordingSerial++;
            CheckResult(Api.vkBeginCommandBuffer(commandBuffers[frameSlot], VkCommandBufferUsageFlags.OneTimeSubmit), "vkBeginCommandBuffer(present)");
            frameOpen = true;
        }

        public bool BeginRecording()
        {
            if (frameOpen)
                return true;

            frameSlot = nextGuestSlot;
            nextGuestSlot = (nextGuestSlot + 1) % FramesInFlight;
            ulong waitValue = slotSubmission[frameSlot];
            if (waitValue != 0 && CompletedSubmissionCount() < waitValue)
            {
                VkSemaphore timeline = frameTimeline;
                var waitInfo = new VkSemaphoreWaitInfo
                {
                    semaphoreCount = 1,
                    pSemaphores = &timeline,
                    pValues = &waitValue,
                };
                long fenceStart = System.Diagnostics.Stopwatch.GetTimestamp();
                CheckResult(Api.vkWaitSemaphores(&waitInfo, ulong.MaxValue), "vkWaitSemaphores(frame timeline)");
                long waited = System.Diagnostics.Stopwatch.GetTimestamp() - fenceStart;
                Interlocked.Add(ref FenceWaitTicks, waited);
                Interlocked.Increment(ref FenceWaitCount);
            }


            CheckResult(Api.vkResetCommandPool(commandPools[frameSlot], VkCommandPoolResetFlags.None), "vkResetCommandPool");
            recordingSerial++;
            CheckResult(Api.vkBeginCommandBuffer(commandBuffers[frameSlot], VkCommandBufferUsageFlags.OneTimeSubmit), "vkBeginCommandBuffer");
            
            frameOpen = true;
            return true;
        }

        // Acquires a swapchain image for the present blit. Returns false when the
        // swapchain is momentarily unusable (minimized/resize race) — the frame is then
        // submitted without presenting.
        public bool AcquireSwapchainImage(int width, int height)
        {
            if (imageAcquired)
                return true;

            if (width <= 0 || height <= 0)
                return false;

            if (acquirePending)
            {
                VkResult ready = Api.vkWaitForFences(acquireFence, true, 0);
                if (ready == VkResult.Timeout) return false;
                CheckResult(ready, "vkWaitForFences(acquire ready)");
                acquirePending = false;
                // Finish this acquired image even if it became suboptimal.
                // A resize/recreation can follow on the next presentation.
                imageAcquired = true;
                return true;
            }

            if (swapchain == VkSwapchainKHR.Null || swapchainDirty ||
                width != swapchainRequestedWidth || height != swapchainRequestedHeight)
            {
                if (SurfaceMinimized())
                    return false;
                CheckResult(Api.vkDeviceWaitIdle(), "vkDeviceWaitIdle (swapchain)");
                CreateSwapchain(width, height);
            }

            if (!PrimeSwapchainImage()) return false;
            VkResult acquired = Api.vkWaitForFences(acquireFence, true, 0);
            if (acquired == VkResult.Timeout) return false;
            CheckResult(acquired, "vkWaitForFences(acquire ready)");
            acquirePending = false;
            imageAcquired = true;
            return true;
        }

        private bool PrimeSwapchainImage()
        {
            CheckResult(Api.vkResetFences(acquireFence), "vkResetFences(acquire)");
            VkResult acquire = Api.vkAcquireNextImageKHR(swapchain, 0, VkSemaphore.Null, acquireFence, out acquiredImageIndex);
            if (MustRecreateBeforeAcquireRetry(acquire))
            {
                swapchainDirty = true;
                return false;
            }
            // A busy compositor is not a broken swapchain. Submit GPU work without
            // scanout and try the next host present; never rebuild or wait here.
            if (IsAcquireUnavailable(acquire))
                return false;
            if (acquire != VkResult.Success && acquire != VkResult.SuboptimalKHR)
            {
                NoteAcquireFailure(acquire);
                return false;
            }

            // SUBOPTIMAL acquired an image and scheduled the fence signal.
            // Present it before recreating the swapchain.
            if (acquire == VkResult.SuboptimalKHR)
                swapchainDirty = true;

            lastAcquireFailure = VkResult.Success;
            acquirePending = true;
            return true;
        }

        internal static bool MustRecreateBeforeAcquireRetry(VkResult result) => result == VkResult.ErrorOutOfDateKHR;
        internal static bool IsAcquireUnavailable(VkResult result) =>
            result == VkResult.NotReady || result == VkResult.Timeout;

        public void ImageBarrier(VkImage image, VkImageLayout oldLayout, VkImageLayout newLayout,
            VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
            VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess,
            VkImageAspectFlags aspect = VkImageAspectFlags.Color)
        {
            // Barriers must belong to an open command buffer.
            BeginRecording();

            var barrier = new VkImageMemoryBarrier2
            {
                srcStageMask = srcStage,
                srcAccessMask = srcAccess,
                dstStageMask = dstStage,
                dstAccessMask = dstAccess,
                oldLayout = oldLayout,
                newLayout = newLayout,
                srcQueueFamilyIndex = uint.MaxValue, // VK_QUEUE_FAMILY_IGNORED
                dstQueueFamilyIndex = uint.MaxValue,
                image = image,
                subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1),
            };
            var dep = new VkDependencyInfo
            {
                imageMemoryBarrierCount = 1,
                pImageMemoryBarriers = &barrier,
            };
            CountBarrier();
            Api.vkCmdPipelineBarrier2(commandBuffers[frameSlot], &dep);
        }

        // Mid-frame stream rollover. Ring pressure is a command submission boundary,
        // never a display/present boundary.
        public void SubmitRecordedWork()
        {
            if (!frameOpen)
                return;
            if (imageAcquired)
                throw new InvalidOperationException(
                    "SubmitRecordedWork cannot consume an acquired swapchain image.");

            frameOpen = false;
            VkCommandBuffer cmd = commandBuffers[frameSlot];
            CheckResult(Api.vkEndCommandBuffer(cmd), "vkEndCommandBuffer(mid-frame)");

            submittedFrameCount++;
            slotSubmission[frameSlot] = submittedFrameCount;
            Interlocked.Increment(ref SubmitCount);

            var signal = new VkSemaphoreSubmitInfo
            {
                semaphore = frameTimeline,
                value = submittedFrameCount,
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            var cmdInfo = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1,
                pCommandBufferInfos = &cmdInfo,
                signalSemaphoreInfoCount = 1,
                pSignalSemaphoreInfos = &signal,
            };
            CheckResult(Api.vkQueueSubmit2(Queue, submit, VkFence.Null),
                "vkQueueSubmit2(mid-frame)");
        }

        // End the host-only presentation command buffer. Acquisition has already
        // completed on the host; no WSI wait is attached to the GPU submission.

        public void EndFrameAndPresent()
        {
            if (!frameOpen)
                return;
            frameOpen = false;

            VkCommandBuffer cmd = commandBuffers[frameSlot];
            CheckResult(Api.vkEndCommandBuffer(cmd), "vkEndCommandBuffer");

            submittedFrameCount++;
            slotSubmission[frameSlot] = submittedFrameCount;
            Interlocked.Increment(ref SubmitCount);

            var signals = stackalloc VkSemaphoreSubmitInfo[2];
            int signalCount = 0;
            if (imageAcquired)
            {
                signals[signalCount++] = new VkSemaphoreSubmitInfo
                {
                    semaphore = releaseSemaphores[acquiredImageIndex],
                    stageMask = VkPipelineStageFlags2.AllCommands,
                };
            }
            signals[signalCount++] = new VkSemaphoreSubmitInfo
            {
                semaphore = frameTimeline,
                value = submittedFrameCount,
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            var cmdInfo = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1,
                pCommandBufferInfos = &cmdInfo,
                signalSemaphoreInfoCount = (uint)signalCount,
                pSignalSemaphoreInfos = signals,
            };
            CheckResult(gameplayCapture.Submit(Api, Queue, submit, VkFence.Null), "vkQueueSubmit2");

            if (imageAcquired)
            {
                Interlocked.Increment(ref renderedFrameCount);
                
                VkResult present = Api.vkQueuePresentKHR(Queue, releaseSemaphores[acquiredImageIndex], swapchain, acquiredImageIndex);
                
                if (IsSuccessfulPresent(present))
                    Interlocked.Increment(ref presentedFrameCount);
                if (present == VkResult.ErrorOutOfDateKHR || present == VkResult.SuboptimalKHR)
                    swapchainDirty = true;
                else if (present != VkResult.Success)
                    CheckResult(present, "vkQueuePresentKHR");
                imageAcquired = false;
                // Request the next image without waiting. Its fence is checked
                // later, independently of guest submissions and command slots.
                if (!swapchainDirty) PrimeSwapchainImage();
            }
        }

        internal static bool IsSuccessfulPresent(VkResult result) =>
            result == VkResult.Success || result == VkResult.SuboptimalKHR;

        // ---- Memory / resource helpers (few, large, long-lived allocations; VMA can
        // replace this if the allocation count ever grows) ----

        public uint FindMemoryType(uint typeBits, VkMemoryPropertyFlags required)
        {
            InstanceApi.vkGetPhysicalDeviceMemoryProperties(PhysicalDevice, out VkPhysicalDeviceMemoryProperties memProps);
            for (int i = 0; i < memProps.memoryTypeCount; i++)
            {
                if ((typeBits & (1u << i)) == 0)
                    continue;
                if ((memProps.memoryTypes[i].propertyFlags & required) == required)
                    return (uint)i;
            }
            throw new InvalidOperationException($"No Vulkan memory type matches bits 0x{typeBits:X} with {required}.");
        }

        public VkBuffer CreateBuffer(ulong size, VkBufferUsageFlags usage, VkMemoryPropertyFlags memoryFlags, out VkDeviceMemory memory, out void* mapped)
        {
            var bufferInfo = new VkBufferCreateInfo
            {
                size = size,
                usage = usage,
                sharingMode = VkSharingMode.Exclusive,
            };
            CheckResult(Api.vkCreateBuffer(in bufferInfo, out VkBuffer buffer), "vkCreateBuffer");
            Api.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements req);
            var allocInfo = new VkMemoryAllocateInfo
            {
                allocationSize = req.size,
                memoryTypeIndex = FindMemoryType(req.memoryTypeBits, memoryFlags),
            };
            CheckResult(Api.vkAllocateMemory(&allocInfo, out memory), "vkAllocateMemory(buffer)");
            CheckResult(Api.vkBindBufferMemory(buffer, memory, 0), "vkBindBufferMemory");
            mapped = null;
            if ((memoryFlags & VkMemoryPropertyFlags.HostVisible) != 0)
            {
                void* p;
                CheckResult(Api.vkMapMemory(memory, 0, size, 0, &p), "vkMapMemory");
                mapped = p;
            }
            return buffer;
        }

        public VkImage CreateImage2D(VkFormat format, int width, int height, VkImageUsageFlags usage, out VkDeviceMemory memory)
        {
            var imageInfo = new VkImageCreateInfo
            {
                imageType = VkImageType.Image2D,
                format = format,
                extent = new VkExtent3D((uint)width, (uint)height, 1),
                mipLevels = 1,
                arrayLayers = 1,
                samples = VkSampleCountFlags.Count1,
                tiling = VkImageTiling.Optimal,
                usage = usage,
                sharingMode = VkSharingMode.Exclusive,
                initialLayout = VkImageLayout.Undefined,
            };
            CheckResult(Api.vkCreateImage(in imageInfo, out VkImage image), "vkCreateImage");
            Api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements req);
            uint memoryType = FindMemoryType(req.memoryTypeBits, VkMemoryPropertyFlags.DeviceLocal);
            var allocInfo = new VkMemoryAllocateInfo
            {
                allocationSize = req.size,
                memoryTypeIndex = memoryType,
            };
            CheckResult(Api.vkAllocateMemory(&allocInfo, out memory), "vkAllocateMemory(image)");
            CheckResult(Api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory");
            return image;
        }

        public VkImageView CreateImageView(VkImage image, VkFormat format, VkImageAspectFlags aspect)
        {
            var viewInfo = new VkImageViewCreateInfo
            {
                image = image,
                viewType = VkImageViewType.Image2D,
                format = format,
                subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1),
            };
            CheckResult(Api.vkCreateImageView(in viewInfo, out VkImageView view), "vkCreateImageView");
            return view;
        }

        // Full memory barrier at the top of a new submission: commands in different
        // command buffers on the same queue overlap unless explicitly ordered, so the
        // previous frame's attachment/compute writes must be made visible once per
        // submission before this one touches the same targets/VRAM.
        public void GlobalMemoryBarrier()
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            CountBarrier();
            Api.vkCmdPipelineBarrier2(commandBuffers[frameSlot], &dep);
        }

        public void WaitForSubmittedWork()
        {
            if (submittedFrameCount == 0)
                return;
            ulong waitValue = submittedFrameCount;
            VkSemaphore timeline = frameTimeline;
            var waitInfo = new VkSemaphoreWaitInfo
            {
                semaphoreCount = 1,
                pSemaphores = &timeline,
                pValues = &waitValue,
            };
            CheckResult(Api.vkWaitSemaphores(&waitInfo, ulong.MaxValue), "vkWaitSemaphores(readback)");
        }

        public void WaitIdle()
        {
            if (Device != VkDevice.Null)
                Api.vkDeviceWaitIdle();
        }

        public void Dispose()
        {
            if (Device != VkDevice.Null)
            {
                Api.vkDeviceWaitIdle();
                for (int i = 0; i < commandPools.Length; i++)
                {
                    if (commandPools[i] != VkCommandPool.Null) Api.vkDestroyCommandPool(commandPools[i]);
                    commandPools[i] = VkCommandPool.Null;
                }
                if (acquireFence != VkFence.Null)
                {
                    if (acquirePending) Api.vkWaitForFences(acquireFence, true, ulong.MaxValue);
                    Api.vkDestroyFence(acquireFence);
                    acquireFence = VkFence.Null;
                    acquirePending = false;
                }
                if (frameTimeline != VkSemaphore.Null) { Api.vkDestroySemaphore(frameTimeline); frameTimeline = VkSemaphore.Null; }
                DestroySwapchainViews();
                if (swapchain != VkSwapchainKHR.Null) { Api.vkDestroySwapchainKHR(swapchain); swapchain = VkSwapchainKHR.Null; }
                gameplayCapture.Dispose();
                Api.vkDestroyDevice();
                Device = VkDevice.Null;
            }
            if (Instance != VkInstance.Null)
            {
                if (surface != VkSurfaceKHR.Null) { InstanceApi.vkDestroySurfaceKHR(surface); surface = VkSurfaceKHR.Null; }
                InstanceApi.vkDestroyInstance();
                Instance = VkInstance.Null;
            }
        }
    }
}
