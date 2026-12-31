using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.CompilerServices;
using System.Threading;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.PS2Emulator.GS.Vulkan
{
    internal sealed unsafe class VkGsDevice : IDisposable
    {
        private readonly PX86.VulkanCapture gameplayCapture = new();
        public const int FramesInFlight = 2;

        public string FailureReason { get; private set; }

        public VkInstance Instance { get; private set; }
        public VkInstanceApi InstanceApi { get; private set; }
        public VkPhysicalDevice PhysicalDevice { get; private set; }
        public VkDevice Device { get; private set; }
        public VkDeviceApi Api { get; private set; }
        public VkQueue Queue { get; private set; }
        public uint QueueFamily { get; private set; }
        public string DeviceName { get; private set; } = string.Empty;
        public string DriverName { get; private set; } = string.Empty;
        private const uint VendorNvidia = 0x10DEu, VendorAmd = 0x1002u, VendorIntel = 0x8086u;
        private uint vendorId;
        // Recorded work goes to the card in multiples of this. A submission costs the processor
        // far more in NVIDIA's driver, and a readback there hardly waits for one.
        public long SubmitUnitTicks { get; private set; } = FastClock.Frequency / 2000;
        public string PipelineCacheKey { get; private set; } = string.Empty;
        private byte[] pipelineCacheHeader = Array.Empty<byte>();

        internal bool IsCompatiblePipelineCache(byte[] data) =>
            pipelineCacheHeader.Length == 32 && data.Length >= 32 &&
            data.AsSpan(0, 32).SequenceEqual(pipelineCacheHeader);

        // Optional-extension capability flags (the DATE/feedback tier ladder).
        public bool HasFragmentShaderInterlock { get; private set; }
        public bool HasExtendedDynamicState3BlendState { get; private set; }
        public bool HasAttachmentFeedbackLoopLayout { get; private set; }
        // Core Vulkan 1.2: framebuffers that bind their image views at render-pass begin
        // (the feedback render pass uses one per attachment size, never per view).
        public bool HasImagelessFramebuffer { get; private set; }
        public bool HasBresenhamLines { get; private set; }
        // Dual-source blending: every GS blend equation is fixed-function (the shader
        // supplies the destination factor as its second output).
        public bool HasDualSrcBlend { get; private set; }

        public VkFormat SwapchainFormat { get; private set; }
        public int SwapchainWidth { get; private set; }
        public int SwapchainHeight { get; private set; }
        public ulong UboOffsetAlignment { get; private set; } = 256;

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
        // Points wider than one pixel can be drawn (VkPhysicalDeviceFeatures.largePoints).
        public bool LargePoints;
        // Lines wider than one pixel can be drawn (VkPhysicalDeviceFeatures.wideLines), up to
        // MaxLineWidth.
        public bool WideLines;
        public float MaxLineWidth = 1f;

        // Per frame-in-flight resources.
        private readonly VkCommandPool[] commandPools = new VkCommandPool[FramesInFlight];
        private readonly VkCommandBuffer[] commandBuffers = new VkCommandBuffer[FramesInFlight];
        // Every command buffer a frame slot has handed out (index 0 = the slot's first);
        // commandBuffers[slot] is the one being recorded. All come from the slot's pool, so
        // the slot's vkResetCommandPool recycles them together.
        // 32 was reached around the middle of a heavy frame (~50 overlap submits a
        // frame): from there the frame's work stayed unsubmitted until the next readback or
        // present, which then waited for all of it on the GPU.
        public const int MaxSubmitsPerSlot = 256;
        private readonly VkCommandBuffer[,] slotCommandBuffers = new VkCommandBuffer[FramesInFlight, MaxSubmitsPerSlot];
        private int slotSubmitIndex;

        private VkFence acquireFence;
        private bool acquirePending;
        private VkSemaphore frameTimeline;
        // Signalled by the submissions that carry a GS readback, one value each.
        private VkSemaphore readbackTimeline;
        private ulong readbackSubmits;
        private ulong submittedFrameCount;
        private int frameSlot;
        private uint acquiredImageIndex;
        private bool frameOpen;
        private bool imageAcquired;

        public VkCommandBuffer CurrentCommandBuffer => commandBuffers[frameSlot];
        public VkImage CurrentSwapchainImage => swapchainImages[acquiredImageIndex];
        public VkImageView CurrentSwapchainView => swapchainViews[acquiredImageIndex];
        public uint CurrentSwapchainIndex => acquiredImageIndex;
        internal VkImage[] SwapchainImages => swapchainImages;
        internal VkImageView[] SwapchainViews => swapchainViews;
        public int CurrentFrameSlot => frameSlot;
        public bool FrameOpen => frameOpen;
        public bool ImageAcquired => imageAcquired;
        public ulong SubmittedFrameCount => submittedFrameCount;
        // Bumped by every vkBeginCommandBuffer: command-buffer state (dynamic state) does
        // not survive into a new recording even when the handle is the same.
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

        private static void CheckResult(VkResult result, string what)
        {
            if (result == VkResult.Success)
                return;
            if (result == VkResult.ErrorDeviceLost)
                throw new VkDeviceLostException(what);
            throw new InvalidOperationException($"{what} failed: {result}");
        }

        private void CreateInstance()
        {
            var extensions = new List<string> { "VK_KHR_surface", VulkanSurface.Extension };
            var layers = new List<string>();
            using var extensionNames = new VkStringArray(extensions);
            using var layerNames = new VkStringArray(layers);
            fixed (byte* appName = "PS2Emulator\0"u8)
            fixed (byte* engineName = "PS2Emulator GS\0"u8)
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
            CheckResult(VulkanSurface.Create(InstanceApi, hwnd, out surface), "Creating the Vulkan surface");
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

            var bestProps = InstanceApi.vkGetPhysicalDeviceProperties(PhysicalDevice);
            PipelineCacheKey = $"{bestProps.vendorID:X8}-{bestProps.deviceID:X8}-{bestProps.driverVersion:X8}-" +
                Convert.ToHexString(new ReadOnlySpan<byte>(bestProps.pipelineCacheUUID, 16));
            vendorId = bestProps.vendorID;
            if (vendorId == VendorNvidia)
                SubmitUnitTicks = FastClock.Frequency / 1000;
            var driver = new VkPhysicalDeviceDriverProperties();
            var props2 = new VkPhysicalDeviceProperties2 { pNext = &driver };
            InstanceApi.vkGetPhysicalDeviceProperties2(PhysicalDevice, &props2);
            DriverName = (VkStringInterop.ConvertToManaged(driver.driverName) + " " + VkStringInterop.ConvertToManaged(driver.driverInfo)).Trim();
            pipelineCacheHeader = new byte[32];
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pipelineCacheHeader, 32);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pipelineCacheHeader.AsSpan(4), 1);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pipelineCacheHeader.AsSpan(8), bestProps.vendorID);
            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(pipelineCacheHeader.AsSpan(12), bestProps.deviceID);
            new ReadOnlySpan<byte>(bestProps.pipelineCacheUUID, 16).CopyTo(pipelineCacheHeader.AsSpan(16));
            UboOffsetAlignment = Math.Max(16, bestProps.limits.minUniformBufferOffsetAlignment);
            MaxLineWidth = Math.Max(1f, bestProps.limits.lineWidthRange[1]);
        }

        private int FindQueueFamily(VkPhysicalDevice candidate)
        {
            InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, out uint familyCount);
            var families = new VkQueueFamilyProperties[familyCount];
            InstanceApi.vkGetPhysicalDeviceQueueFamilyProperties(candidate, families);
            for (uint i = 0; i < familyCount; i++)
            {
                if ((families[i].queueFlags & VkQueueFlags.Graphics) == 0)
                    continue;
                InstanceApi.vkGetPhysicalDeviceSurfaceSupportKHR(candidate, i, surface, out VkBool32 presentSupport);
                if (presentSupport)
                    return (int)i;
            }
            return -1;
        }

        private bool HasDeviceExtension(HashSet<string> available, string name) => available.Contains(name);

        private void CreateDevice()
        {
            QueueFamily = (uint)FindQueueFamily(PhysicalDevice);

            InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, out uint extCount);
            var extProps = new VkExtensionProperties[extCount];
            InstanceApi.vkEnumerateDeviceExtensionProperties(PhysicalDevice, extProps);
            var available = new HashSet<string>(StringComparer.Ordinal);
            for (int i = 0; i < extProps.Length; i++)
            {
                VkExtensionProperties ext = extProps[i];
                available.Add(VkStringInterop.ConvertToManaged(ext.extensionName));
            }

            var extensions = new List<string> { "VK_KHR_swapchain" };

            // Probe the full supported feature set, then enable exactly what we use.
            // Chains are built back-to-front so each optional struct is only linked in
            // when its extension is exposed by the driver.
            bool extInterlock = HasDeviceExtension(available, "VK_EXT_fragment_shader_interlock");
            bool extEds3 = HasDeviceExtension(available, "VK_EXT_extended_dynamic_state3");
            bool extFeedback = HasDeviceExtension(available, "VK_EXT_attachment_feedback_loop_layout");
            bool extLineRaster = HasDeviceExtension(available, "VK_EXT_line_rasterization");

            var probeInterlock = new VkPhysicalDeviceFragmentShaderInterlockFeaturesEXT();
            var probeEds3 = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT();
            var probeFeedback = new VkPhysicalDeviceAttachmentFeedbackLoopLayoutFeaturesEXT();
            var probeLineRaster = new VkPhysicalDeviceLineRasterizationFeatures();
            var probe13 = new VkPhysicalDeviceVulkan13Features();
            var probe12 = new VkPhysicalDeviceVulkan12Features();
            var probe2 = new VkPhysicalDeviceFeatures2();
            {
                void* next = null;
                if (extLineRaster) { probeLineRaster.pNext = next; next = &probeLineRaster; }
                if (extFeedback) { probeFeedback.pNext = next; next = &probeFeedback; }
                if (extEds3) { probeEds3.pNext = next; next = &probeEds3; }
                if (extInterlock) { probeInterlock.pNext = next; next = &probeInterlock; }
                probe13.pNext = next;
                probe12.pNext = &probe13;
                probe2.pNext = &probe12;
            }
            InstanceApi.vkGetPhysicalDeviceFeatures2(PhysicalDevice, &probe2);

            if (!probe13.dynamicRendering || !probe13.synchronization2 || !probe12.timelineSemaphore)
                throw new InvalidOperationException($"Vulkan 1.3 core features missing on '{DeviceName}' (dynamicRendering={probe13.dynamicRendering} synchronization2={probe13.synchronization2} timelineSemaphore={probe12.timelineSemaphore}).");

            // Required core features for the GS pixel pipeline.
            var enable = new VkPhysicalDeviceFeatures
            {
                fragmentStoresAndAtomics = probe2.features.fragmentStoresAndAtomics,
                dualSrcBlend = probe2.features.dualSrcBlend,
                // A GS point is one GS pixel: above native scale that is wider than one.
                largePoints = probe2.features.largePoints,
                // A GS line is one GS pixel wide: above native scale that is wider than one.
                wideLines = probe2.features.wideLines,
                geometryShader = false,
            };
            LargePoints = probe2.features.largePoints;
            WideLines = probe2.features.wideLines;
            var enable12 = new VkPhysicalDeviceVulkan12Features
            {
                timelineSemaphore = true,
                scalarBlockLayout = probe12.scalarBlockLayout,
                imagelessFramebuffer = probe12.imagelessFramebuffer,
            };
            HasImagelessFramebuffer = probe12.imagelessFramebuffer;
            var enable13 = new VkPhysicalDeviceVulkan13Features
            {
                dynamicRendering = true,
                synchronization2 = true,
                maintenance4 = probe13.maintenance4,
                // shaderc compiles GLSL `discard` to OpDemoteToHelperInvocation when
                // targeting Vulkan 1.3 (mandatory feature there, so probe==true always).
                shaderDemoteToHelperInvocation = probe13.shaderDemoteToHelperInvocation,
            };

            var enableInterlock = new VkPhysicalDeviceFragmentShaderInterlockFeaturesEXT
            {
                fragmentShaderPixelInterlock = probeInterlock.fragmentShaderPixelInterlock,
            };
            var enableEds3 = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT
            {
                extendedDynamicState3ColorBlendEnable = probeEds3.extendedDynamicState3ColorBlendEnable,
                extendedDynamicState3ColorBlendEquation = probeEds3.extendedDynamicState3ColorBlendEquation,
                extendedDynamicState3ColorWriteMask = probeEds3.extendedDynamicState3ColorWriteMask,
            };
            var enableFeedback = new VkPhysicalDeviceAttachmentFeedbackLoopLayoutFeaturesEXT
            {
                attachmentFeedbackLoopLayout = probeFeedback.attachmentFeedbackLoopLayout,
            };
            var enableLineRaster = new VkPhysicalDeviceLineRasterizationFeatures
            {
                bresenhamLines = probeLineRaster.bresenhamLines,
            };

            HasFragmentShaderInterlock = enableInterlock.fragmentShaderPixelInterlock;
            HasExtendedDynamicState3BlendState = enableEds3.extendedDynamicState3ColorBlendEnable && enableEds3.extendedDynamicState3ColorBlendEquation && enableEds3.extendedDynamicState3ColorWriteMask;
            HasAttachmentFeedbackLoopLayout = enableFeedback.attachmentFeedbackLoopLayout;
            HasBresenhamLines = enableLineRaster.bresenhamLines;
            HasDualSrcBlend = enable.dualSrcBlend;

            var features2 = new VkPhysicalDeviceFeatures2 { features = enable };
            {
                void* next = null;
                if (HasBresenhamLines)
                {
                    extensions.Add("VK_EXT_line_rasterization");
                    enableLineRaster.pNext = next; next = &enableLineRaster;
                }
                if (HasAttachmentFeedbackLoopLayout)
                {
                    extensions.Add("VK_EXT_attachment_feedback_loop_layout");
                    enableFeedback.pNext = next; next = &enableFeedback;
                }
                if (HasExtendedDynamicState3BlendState)
                {
                    extensions.Add("VK_EXT_extended_dynamic_state3");
                    enableEds3.pNext = next; next = &enableEds3;
                }
                if (HasFragmentShaderInterlock)
                {
                    extensions.Add("VK_EXT_fragment_shader_interlock");
                    enableInterlock.pNext = next; next = &enableInterlock;
                }
                enable13.pNext = next;
                enable12.pNext = &enable13;
                features2.pNext = &enable12;
            }

            float priority = 1.0f;
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = QueueFamily,
                queueCount = 1,
                pQueuePriorities = &priority,
            };

            using var extensionNames = new VkStringArray(extensions);
            var deviceInfo = new VkDeviceCreateInfo
            {
                pNext = &features2,
                queueCreateInfoCount = 1,
                pQueueCreateInfos = &queueInfo,
                enabledExtensionCount = extensionNames.Length,
                ppEnabledExtensionNames = extensionNames,
            };
            CheckResult(gameplayCapture.CreateDevice(InstanceApi, PhysicalDevice, in deviceInfo, out VkDevice device), "vkCreateDevice");
            Device = device;
            Api = new VkDeviceApi(InstanceApi, device);
            Api.vkGetDeviceQueue(QueueFamily, 0, out VkQueue queue);
            Queue = queue;

            PrintCard();
        }

        private void PrintCard()
        {
            string vendor = vendorId switch
            {
                VendorNvidia => "NVIDIA",
                VendorAmd => "AMD",
                VendorIntel => "Intel",
                _ => $"vendor {vendorId:X4}",
            };
            var used = new List<string>();
            if (HasDualSrcBlend)
                used.Add("two-source blending");
            if (HasFragmentShaderInterlock)
                used.Add("ordered pixel blending");
            if (HasAttachmentFeedbackLoopLayout)
                used.Add("draws reading their own target");
            if (vendorId == VendorNvidia)
                used.Add("fewer submissions (NVIDIA)");
            PX86.ConsoleOutput.PrintLine(ConsoleColor.Green, $"[VULKAN] Card: {DeviceName} ({vendor}) | Driver: {DriverName}");
            PX86.ConsoleOutput.PrintLine(ConsoleColor.Green,
                $"[VULKAN] Optimizations for this card: {(used.Count == 0 ? "none" : string.Join(", ", used))}");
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
                if (f.format == VulkanSurface.Format && f.colorSpace == VkColorSpaceKHR.SrgbNonLinear)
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

            uint w = (uint)Math.Clamp(width, (int)caps.minImageExtent.width, (int)caps.maxImageExtent.width);
            uint h = (uint)Math.Clamp(height, (int)caps.minImageExtent.height, (int)caps.maxImageExtent.height);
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
                preTransform = VkSurfaceTransformFlagsKHR.Identity,
                compositeAlpha = VulkanSurface.Alpha,
                presentMode = presentMode,
                clipped = true,
                oldSwapchain = swapchain,
            };
            CheckResult(Api.vkCreateSwapchainKHR(in swapchainInfo, out VkSwapchainKHR newSwapchain), "vkCreateSwapchainKHR");
            if (acquirePending)
            {
                CheckResult(GraphicsWait.Fence(Api, acquireFence), "vkWaitForFences(acquire)");
                acquirePending = false;
            }
            // Views of the old swapchain images must be destroyed BEFORE the
            // swapchain itself. UI and PS2 both retain the device across mode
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
        // GS worker after all pending GPU jobs and presentation have retired.
        // Device, surface, GPU VRAM and renderer caches remain initialized.
        public void ReleasePresentation()
        {
            if (Device == VkDevice.Null || swapchain == VkSwapchainKHR.Null)
                return;

            if (acquirePending)
            {
                CheckResult(GraphicsWait.Fence(Api, acquireFence), "vkWaitForFences(acquire)");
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
            for (int i = 0; i < FramesInFlight; i++)
            {
                CheckResult(Api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, QueueFamily, out commandPools[i]), "vkCreateCommandPool");
                CheckResult(Api.vkAllocateCommandBuffer(commandPools[i], out commandBuffers[i]), "vkAllocateCommandBuffer");
                slotCommandBuffers[i, 0] = commandBuffers[i];
            }
            CheckResult(Api.vkCreateFence(out acquireFence), "vkCreateFence(acquire)");

            var timelineType = new VkSemaphoreTypeCreateInfo
            {
                semaphoreType = VkSemaphoreType.Timeline,
                initialValue = 0,
            };
            var semInfo = new VkSemaphoreCreateInfo { pNext = &timelineType };
            CheckResult(Api.vkCreateSemaphore(in semInfo, out frameTimeline), "vkCreateSemaphore(timeline)");
            CheckResult(Api.vkCreateSemaphore(in semInfo, out readbackTimeline), "vkCreateSemaphore(readback timeline)");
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

        // Opens this frame slot's command buffer for recording GS work (draws, uploads).
        // No swapchain interaction happens here — the image is acquired lazily at present
        // time by AcquireSwapchainImage(), so GS draws can record all frame long.
        // Title-bar breakdown of the GPU worker: time blocked on the GPU finishing an
        // older submission before its slot can be reused, and the submission count.
        internal static long FenceWaitTicks;
        internal static long SubmitCount;
        // Command counts for the title-bar breakdown: every pipeline barrier, compute
        // dispatch and render-pass begin recorded, whichever path records it.
        internal static long CmdBarrierCount, CmdDispatchCount, CmdRenderPassCount;
        // The stream written through a CPU copy (VkStreamBuffer cpuShadow): copied out before
        // every queue submission.
        internal VkStreamBuffer ShadowedStream, ShadowedStream2;
        // What the dispatches/barriers are for: CLUT loads, CLUT snapshot copies,
        // texture decodes and host->GS image uploads (title bar, per second).
        internal static long ClutLoadCount, ClutSnapshotCount, DecodeCount, UploadCount;
        // GS local->host readbacks (title bar RB/s) and the EE time blocked in them (RBW ms/s).
        internal static long ReadbackCount, ReadbackWaitTicks;
        internal static void CountBarrier()
        {
            CmdBarrierCount++;
        }

        public bool BeginRecording()
        {
            if (frameOpen)
                return true;

            frameSlot = (int)(submittedFrameCount % FramesInFlight);
            
            if (submittedFrameCount >= FramesInFlight)
            {
                ulong waitValue = submittedFrameCount - (FramesInFlight - 1);
                long fenceStart = System.Diagnostics.Stopwatch.GetTimestamp();
                CheckResult(GraphicsWait.Semaphore(Api, frameTimeline, waitValue), "vkWaitSemaphores(frame timeline)");
                long waited = System.Diagnostics.Stopwatch.GetTimestamp() - fenceStart;
                FenceWaitTicks += waited;
            }

            DrainDeferredDestroys();
            // The wait above retired this slot's previous frame (a first use has no pairs).

            Api.vkResetCommandPool(commandPools[frameSlot], VkCommandPoolResetFlags.None);
            slotSubmitIndex = 0;
            commandBuffers[frameSlot] = slotCommandBuffers[frameSlot, 0];
            recordingSerial++;
            CheckResult(Api.vkBeginCommandBuffer(commandBuffers[frameSlot], VkCommandBufferUsageFlags.OneTimeSubmit), "vkBeginCommandBuffer");
            
            frameOpen = true;
            imageAcquired = false;
            return true;
        }

        // Acquires a swapchain image for the present blit. Returns false when the
        // swapchain is momentarily unusable (minimized/resize race) — the frame is then
        // submitted without presenting.
        public bool AcquireSwapchainImage(int width, int height)
        {
            if (!frameOpen)
                return false;
            if (imageAcquired)
                return true;

            if (width <= 0 || height <= 0)
                return false;

            if (swapchain == VkSwapchainKHR.Null || swapchainDirty ||
                width != swapchainRequestedWidth || height != swapchainRequestedHeight)
            {
                if (SurfaceMinimized())
                    return false;
                Api.vkDeviceWaitIdle();
                CreateSwapchain(width, height);
            }

            if (!acquirePending)
                AcquireImage();
            // A busy compositor is not a broken swapchain. Submit GS work without
            // scanout and try the next host present; never rebuild or wait here.
            if (!acquirePending || Api.vkGetFenceStatus(acquireFence) != VkResult.Success)
                return false;

            acquirePending = false;
            imageAcquired = true;
            return true;
        }

        // Asks for the next image. The display may still show it: it is drawn to once the
        // fence says it is free, so neither the console nor the GPU waits for the display.
        private void AcquireImage()
        {
            CheckResult(Api.vkResetFences(acquireFence), "vkResetFences(acquire)");
            VkResult acquire = Api.vkAcquireNextImageKHR(swapchain, 0, VkSemaphore.Null, acquireFence, out acquiredImageIndex);
            if (MustRecreateBeforeAcquireRetry(acquire))
            {
                swapchainDirty = true;
                return;
            }
            if (IsAcquireUnavailable(acquire))
                return;
            if (acquire != VkResult.Success && acquire != VkResult.SuboptimalKHR)
            {
                NoteAcquireFailure(acquire);
                return;
            }
            if (acquire == VkResult.SuboptimalKHR)
                swapchainDirty = true;

            lastAcquireFailure = VkResult.Success;
            acquirePending = true;
        }

        internal static bool MustRecreateBeforeAcquireRetry(VkResult result) => result == VkResult.ErrorOutOfDateKHR;
        internal static bool IsAcquireUnavailable(VkResult result) =>
            result == VkResult.NotReady || result == VkResult.Timeout;

        public void TransitionSwapchainForRendering()
        {
            ImageBarrier(CurrentSwapchainImage,
                VkImageLayout.Undefined, VkImageLayout.ColorAttachmentOptimal,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.None,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);
        }

        public void TransitionSwapchainForPresent()
        {
            BeginRecording();
            if (gameplayCapture.TryPresent(CurrentCommandBuffer, frameSlot, CurrentSwapchainImage, colorAttachment: true)) return;
            ImageBarrier(CurrentSwapchainImage,
                VkImageLayout.ColorAttachmentOptimal, VkImageLayout.PresentSrcKHR,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.None, VkAccessFlags2.None);
        }

        public void ImageBarrier(VkImage image, VkImageLayout oldLayout, VkImageLayout newLayout,
            VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
            VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess,
            VkImageAspectFlags aspect = VkImageAspectFlags.Color){
            // vkCmdPipelineBarrier2 returns void -- there is no VkResult to catch if this
            // records into a command buffer that isn't actually open (e.g. target-creation
            // code in VkSurfaceCache.cs calling this directly on a freshly-created image with
            // no BeginRecording() first). Recording into an already-ended/submitted buffer is
            // undefined behavior with no managed exception: a silent native crash.
            // BeginRecording() is idempotent (no-op if a frame is already open).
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
            SubmitCount++;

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
            ShadowedStream?.FlushShadow(); ShadowedStream2?.FlushShadow();
            CheckResult(Api.vkQueueSubmit2(Queue, submit, VkFence.Null),
                "vkQueueSubmit2(mid-frame)");
        }

        // Ends the command buffer and submits it, signaling the frame timeline. When a
        // swapchain image was acquired this frame, the submit waits on the acquire
        // semaphore, signals the per-image release semaphore, and presents.

        public void EndFrameAndPresent()
        {
            if (!frameOpen)
                return;
            frameOpen = false;

            VkCommandBuffer cmd = commandBuffers[frameSlot];
            CheckResult(Api.vkEndCommandBuffer(cmd), "vkEndCommandBuffer");

            submittedFrameCount++;
            SubmitCount++;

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
            ShadowedStream?.FlushShadow(); ShadowedStream2?.FlushShadow();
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
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[VULKAN] vkQueuePresentKHR: {present}");
                imageAcquired = false;
                if (present == VkResult.Success)
                    AcquireImage();
            }
        }

        internal static bool IsSuccessfulPresent(VkResult result) =>
            result == VkResult.Success || result == VkResult.SuboptimalKHR;

        // ---- Memory / resource helpers (few, large, long-lived allocations; VMA can
        // replace this if the allocation count ever grows) ----

        public uint FindMemoryType(uint typeBits, VkMemoryPropertyFlags required, VkMemoryPropertyFlags preferred = 0)
        {
            InstanceApi.vkGetPhysicalDeviceMemoryProperties(PhysicalDevice, out VkPhysicalDeviceMemoryProperties memProps);
            // A type that also has the preferred flags first (HostCached for buffers the CPU
            // reads), then any type with the required ones.
            if (preferred != 0)
                for (int i = 0; i < memProps.memoryTypeCount; i++)
                    if ((typeBits & (1u << i)) != 0 &&
                        (memProps.memoryTypes[i].propertyFlags & (required | preferred)) == (required | preferred))
                        return (uint)i;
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
            => CreateBuffer(size, usage, memoryFlags, 0, out memory, out mapped);

        public VkBuffer CreateBuffer(ulong size, VkBufferUsageFlags usage, VkMemoryPropertyFlags memoryFlags,
            VkMemoryPropertyFlags preferredFlags, out VkDeviceMemory memory, out void* mapped)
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
                memoryTypeIndex = FindMemoryType(req.memoryTypeBits, memoryFlags, preferredFlags),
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

        // An image drawn to as an attachment and also written by shaders as a storage image
        // (the interlocked draws' target) lists a second, integer view format, so the driver
        // does not compress it. Without it, whole 8x4 blocks came out as garbage at whole-number
        // render scales (512, 1024, 1536, 2048 wide), whatever the barriers around the writes.
        internal const VkFormat UncompressedViewFormat = VkFormat.R32Uint;

        internal static bool KeepsUncompressed(VkImageUsageFlags usage) =>
            (usage & VkImageUsageFlags.Storage) != 0 && (usage & VkImageUsageFlags.ColorAttachment) != 0;

        public VkImage CreateImage2D(VkFormat format, int width, int height, VkImageUsageFlags usage, out VkDeviceMemory memory)
        {
            // The image's view formats: an imageless framebuffer matches its attachment image
            // infos against exactly this list.
            bool uncompressed = KeepsUncompressed(usage);
            VkFormat* viewFormats = stackalloc VkFormat[2] { format, UncompressedViewFormat };
            var formatList = new VkImageFormatListCreateInfo { viewFormatCount = uncompressed ? 2u : 1u, pViewFormats = viewFormats };
            var imageInfo = new VkImageCreateInfo
            {
                pNext = &formatList,
                flags = uncompressed ? VkImageCreateFlags.MutableFormat : 0,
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
            if (req.size <= ImageSubAllocMaxBytes &&
                TrySubAllocate(memoryType, req.size, req.alignment, out VkDeviceMemory block, out ulong offset, out int blockIndex))
            {
                CheckResult(Api.vkBindImageMemory(image, block, offset), "vkBindImageMemory(sub)");
                lock (subAllocLock)
                    imageSubAllocs[image] = new ImageSubAlloc { Block = blockIndex, Offset = offset, Size = req.size };
                // No memory of its own: the owner's vkFreeMemory(Null) is a no-op and
                // DestroyImage returns the range.
                memory = VkDeviceMemory.Null;
                return image;
            }
            var allocInfo = new VkMemoryAllocateInfo
            {
                allocationSize = req.size,
                memoryTypeIndex = memoryType,
            };
            CheckResult(Api.vkAllocateMemory(&allocInfo, out memory), "vkAllocateMemory(image)");
            CheckResult(Api.vkBindImageMemory(image, memory, 0), "vkBindImageMemory");
            return image;
        }

        // Image memory sub-allocation. A dedicated vkAllocateMemory/vkFreeMemory per image
        // is a WDDM kernel round trip each way (allocation, VA map/unmap, a CPU wait on a
        // paging fence): scenes that create and retire decoded textures and small
        // targets continuously, and those calls took ~64% of the GS worker (20 VBS).
        // Small images go into 64 MiB device-local blocks instead; big ones (full
        // internal-resolution targets) keep their own allocation.
        private const ulong ImageSubAllocBlockBytes = 64ul << 20;
        private const ulong ImageSubAllocMaxBytes = 16ul << 20;

        private struct ImageSubAlloc { public int Block; public ulong Offset, Size; }

        private sealed class SubAllocBlock
        {
            public VkDeviceMemory Memory;
            public uint MemoryType;
            // Free ranges sorted by offset, coalesced.
            public readonly List<(ulong Offset, ulong Size)> Free = new();
        }

        private readonly object subAllocLock = new();
        private readonly List<SubAllocBlock> subAllocBlocks = new();
        private readonly Dictionary<VkImage, ImageSubAlloc> imageSubAllocs = new();

        private bool TrySubAllocate(uint memoryType, ulong size, ulong alignment, out VkDeviceMemory memory,
            out ulong offset, out int blockIndex)
        {
            if (alignment == 0) alignment = 1;
            lock (subAllocLock)
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    for (int b = 0; b < subAllocBlocks.Count; b++)
                    {
                        SubAllocBlock block = subAllocBlocks[b];
                        if (block.MemoryType != memoryType)
                            continue;
                        List<(ulong Offset, ulong Size)> free = block.Free;
                        for (int i = 0; i < free.Count; i++)
                        {
                            (ulong fo, ulong fs) = free[i];
                            ulong aligned = (fo + alignment - 1) / alignment * alignment;
                            ulong pad = aligned - fo;
                            if (pad + size > fs)
                                continue;
                            // [fo, aligned) stays free, [aligned, aligned + size) is taken,
                            // the rest stays free.
                            ulong tail = fs - pad - size;
                            free.RemoveAt(i);
                            if (tail != 0) free.Insert(i, (aligned + size, tail));
                            if (pad != 0) free.Insert(i, (fo, pad));
                            memory = block.Memory;
                            offset = aligned;
                            blockIndex = b;
                            return true;
                        }
                    }
                    if (pass == 1)
                        break;
                    var allocInfo = new VkMemoryAllocateInfo
                    {
                        allocationSize = ImageSubAllocBlockBytes,
                        memoryTypeIndex = memoryType,
                    };
                    if (Api.vkAllocateMemory(&allocInfo, out VkDeviceMemory blockMemory) != VkResult.Success)
                        break;
                    var nb = new SubAllocBlock { Memory = blockMemory, MemoryType = memoryType };
                    nb.Free.Add((0ul, ImageSubAllocBlockBytes));
                    subAllocBlocks.Add(nb);
                }
            }
            memory = VkDeviceMemory.Null;
            offset = 0;
            blockIndex = -1;
            return false;
        }

        // Destroys an image made by CreateImage2D, returning a sub-allocated range.
        public void DestroyImage(VkImage image)
        {
            if (image == VkImage.Null)
                return;
            Api.vkDestroyImage(image);
            lock (subAllocLock)
            {
                if (!imageSubAllocs.Remove(image, out ImageSubAlloc a))
                    return;
                List<(ulong Offset, ulong Size)> free = subAllocBlocks[a.Block].Free;
                int i = 0;
                while (i < free.Count && free[i].Offset < a.Offset)
                    i++;
                ulong o = a.Offset, s = a.Size;
                // Coalesce with the following and the preceding free range.
                if (i < free.Count && o + s == free[i].Offset)
                {
                    s += free[i].Size;
                    free.RemoveAt(i);
                }
                if (i > 0 && free[i - 1].Offset + free[i - 1].Size == o)
                {
                    o = free[i - 1].Offset;
                    s += free[i - 1].Size;
                    free.RemoveAt(i - 1);
                    i--;
                }
                free.Insert(i, (o, s));
            }
        }

        private void FreeSubAllocBlocks()
        {
            lock (subAllocLock)
            {
                foreach (SubAllocBlock b in subAllocBlocks)
                    Api.vkFreeMemory(b.Memory);
                subAllocBlocks.Clear();
                imageSubAllocs.Clear();
            }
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
        public void GlobalMemoryBarrier(){
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.AllCommands,
                srcAccessMask = VkAccessFlags2.MemoryWrite,
                dstStageMask = VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            CountBarrier();
            Api.vkCmdPipelineBarrier2(commandBuffers[frameSlot], &dep);
        }

        // Bare color-image copy; the caller owns all hazard barriers.
        public void ImageCopyRaw(VkImage src, VkImage dst, int width, int height) =>
            ImageCopyRect(src, dst, 0, 0, width, height);

        // Rect-limited variant (same offset in both images).
        public void ImageCopyRect(VkImage src, VkImage dst, int x, int y, int width, int height)
        {
            var region = new VkImageCopy
            {
                srcSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                dstSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                srcOffset = new VkOffset3D(x, y, 0),
                dstOffset = new VkOffset3D(x, y, 0),
                extent = new VkExtent3D((uint)width, (uint)height, 1),
            };
            Api.vkCmdCopyImage(commandBuffers[frameSlot], src, VkImageLayout.General, dst, VkImageLayout.General, 1, &region);
        }

        // Copies the overlapping region between two GENERAL-layout color images,
        // with the barriers the copy itself needs (used when a target grows).
        public void ImageCopy(VkImage src, VkImage dst, int width, int height){
            VkCommandBuffer cmd = commandBuffers[frameSlot];
            var barriers = stackalloc VkImageMemoryBarrier2[2];
            barriers[0] = MakeImageBarrier(src, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead, VkImageAspectFlags.Color);
            barriers[1] = MakeImageBarrier(dst, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, VkImageAspectFlags.Color);
            var dep = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = barriers };
            CountBarrier();
            Api.vkCmdPipelineBarrier2(cmd, &dep);

            var region = new VkImageCopy
            {
                srcSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                dstSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
                extent = new VkExtent3D((uint)width, (uint)height, 1),
            };
            Api.vkCmdCopyImage(cmd, src, VkImageLayout.General, dst, VkImageLayout.General, 1, &region);

            barriers[0] = MakeImageBarrier(dst, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, VkImageAspectFlags.Color);
            dep = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = barriers };
            CountBarrier();
            Api.vkCmdPipelineBarrier2(cmd, &dep);
        }

        // Preserves the overlapping portion of a depth/stencil target when its host
        // backing grows. Both images remain in GENERAL for the renderer lifetime.
        public void ImageCopyDepthStencil(VkImage src, VkImage dst, int width, int height){
            VkCommandBuffer cmd = commandBuffers[frameSlot];
            const VkImageAspectFlags aspects = VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil;

            var barriers = stackalloc VkImageMemoryBarrier2[2];
            barriers[0] = MakeImageBarrier(src, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead, aspects);
            barriers[1] = MakeImageBarrier(dst, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.None, VkAccessFlags2.None,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite, aspects);
            var dep = new VkDependencyInfo { imageMemoryBarrierCount = 2, pImageMemoryBarriers = barriers };
            CountBarrier();
            Api.vkCmdPipelineBarrier2(cmd, &dep);

            var region = new VkImageCopy
            {
                srcSubresource = new VkImageSubresourceLayers(aspects, 0, 0, 1),
                dstSubresource = new VkImageSubresourceLayers(aspects, 0, 0, 1),
                extent = new VkExtent3D((uint)width, (uint)height, 1),
            };
            Api.vkCmdCopyImage(cmd, src, VkImageLayout.General, dst, VkImageLayout.General, 1, &region);

            barriers[0] = MakeImageBarrier(dst, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite, aspects);
            dep = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = barriers };
            CountBarrier();
            Api.vkCmdPipelineBarrier2(cmd, &dep);
        }

        // ---- Deferred destruction: resources referenced by in-flight (or currently
        // recording) command buffers are queued and destroyed once the GPU is provably
        // past them. Drained at BeginRecording after the frame-timeline wait. ----

        private struct DeferredDestroy
        {
            public ulong SafeAfterFrame;
            public VkImage Image;
            public VkImageView View1;
            public VkImageView View2;
            public VkDeviceMemory Memory;
            public VkDescriptorPool SetPool;
            public VkDescriptorSet Set;
        }

        private readonly Queue<DeferredDestroy> deferredDestroys = new();

        // A descriptor set that names this image (e.g. a decode set) dies with it: freeing
        // it while a submitted -- or still recording -- command buffer uses it is invalid,
        // and a reallocated set rewritten for another image redirects that pending work.
        public void DeferDestroyImage(VkImage image, VkImageView view1, VkImageView view2, VkDeviceMemory memory,
            VkDescriptorPool setPool = default, VkDescriptorSet set = default)
        {
            // Conservative: current recording frame submits as submittedFrameCount+1;
            // +FramesInFlight more guarantees the timeline wait has covered it.
            deferredDestroys.Enqueue(new DeferredDestroy
            {
                SafeAfterFrame = submittedFrameCount + 1 + FramesInFlight,
                Image = image,
                View1 = view1,
                View2 = view2,
                Memory = memory,
                SetPool = setPool,
                Set = set,
            });
        }

        private void DrainDeferredDestroys(bool force = false)
        {
            while (deferredDestroys.Count > 0 &&
                   (force || deferredDestroys.Peek().SafeAfterFrame <= submittedFrameCount))
            {
                DeferredDestroy d = deferredDestroys.Dequeue();
                if (d.Set != VkDescriptorSet.Null) { VkDescriptorSet set = d.Set; Api.vkFreeDescriptorSets(d.SetPool, 1, &set); }
                if (d.View1 != VkImageView.Null) Api.vkDestroyImageView(d.View1);
                if (d.View2 != VkImageView.Null) Api.vkDestroyImageView(d.View2);
                if (d.Image != VkImage.Null) DestroyImage(d.Image);
                if (d.Memory != VkDeviceMemory.Null) Api.vkFreeMemory(d.Memory);
            }
        }

        // The device outlives each console renderer. Its deferred image records can
        // reference that renderer's descriptor pool, so they MUST be retired before
        // the renderer destroys the pool. Waiting for an idle device makes every
        // record safe regardless of the normal frame-count retirement threshold.
        public void FlushDeferredDestroysAfterIdle()
        {
            if (frameOpen)
                throw new InvalidOperationException("Cannot release deferred Vulkan resources while a frame is recording.");

            WaitIdle();
            DrainDeferredDestroys(force: true);
        }

        private VkImageMemoryBarrier2 MakeImageBarrier(VkImage image, VkImageLayout oldLayout, VkImageLayout newLayout,
            VkPipelineStageFlags2 srcStage, VkAccessFlags2 srcAccess,
            VkPipelineStageFlags2 dstStage, VkAccessFlags2 dstAccess, VkImageAspectFlags aspect)
        {
            return new VkImageMemoryBarrier2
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
                subresourceRange = new VkImageSubresourceRange(aspect, 0, 1, 0, 1),
            };
        }

        // Synchronous EE readback boundary: submits the recorded work, waits for it to
        // retire, and reopens the SAME frame slot's command buffer. After the wait this
        // slot's command buffer and everything it referenced are idle, so staying in the
        // slot avoids the per-slot transient resets a rollover triggers. The count advances
        // by FramesInFlight so frameSlot == submittedFrameCount % FramesInFlight still holds
        // and BeginRecording's slot-reuse waits stay exact (timeline values only increase).
        public void SubmitRecordedWorkAndWaitInPlace()
        {
            if (!frameOpen)
                return;
            if (imageAcquired)
                throw new InvalidOperationException(
                    "SubmitRecordedWorkAndWaitInPlace cannot consume an acquired swapchain image.");

            VkCommandBuffer cmd = commandBuffers[frameSlot];
            CheckResult(Api.vkEndCommandBuffer(cmd), "vkEndCommandBuffer(readback)");
            submittedFrameCount += FramesInFlight;
            SubmitCount++;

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
            ShadowedStream?.FlushShadow(); ShadowedStream2?.FlushShadow();
            CheckResult(Api.vkQueueSubmit2(Queue, submit, VkFence.Null), "vkQueueSubmit2(readback)");
            WaitForSubmittedWork();
            // Everything has retired: the other slots hold the older work.

            Api.vkResetCommandPool(commandPools[frameSlot], VkCommandPoolResetFlags.None);
            slotSubmitIndex = 0;
            commandBuffers[frameSlot] = slotCommandBuffers[frameSlot, 0];
            recordingSerial++;
            CheckResult(Api.vkBeginCommandBuffer(commandBuffers[frameSlot], VkCommandBufferUsageFlags.OneTimeSubmit), "vkBeginCommandBuffer(readback)");
        }

        // Hands the work recorded so far to the GPU and keeps recording in the SAME frame
        // slot (next command buffer from the slot's pool), so the GPU executes GS work as it
        // arrives instead of only at present. No slot change: the slot's transient resources
        // stay valid and are released together at the slot's next reuse. Unsignalled -- the
        // next command buffer opens with the all-commands global barrier, so any later
        // signalled submission (present, readback) completes after this one.
        public bool SubmitRecordedWorkInSlot() => SubmitRecordedWorkInSlot(false, out _);

        // With `readback`, signalled on the readback timeline: WaitForReadback(serial).
        public bool SubmitRecordedWorkInSlot(bool readback, out ulong serial)
        {
            serial = 0;
            if (!frameOpen || imageAcquired || slotSubmitIndex + 1 >= MaxSubmitsPerSlot)
                return false;

            VkCommandBuffer cmd = commandBuffers[frameSlot];
            CheckResult(Api.vkEndCommandBuffer(cmd), "vkEndCommandBuffer(in-slot)");
            SubmitCount++;
            var cmdInfo = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
            var signal = new VkSemaphoreSubmitInfo
            {
                semaphore = readbackTimeline,
                value = readbackSubmits + 1,
                stageMask = VkPipelineStageFlags2.AllCommands,
            };
            var submit = new VkSubmitInfo2
            {
                commandBufferInfoCount = 1,
                pCommandBufferInfos = &cmdInfo,
                signalSemaphoreInfoCount = readback ? 1u : 0u,
                pSignalSemaphoreInfos = &signal,
            };
            ShadowedStream?.FlushShadow(); ShadowedStream2?.FlushShadow();
            CheckResult(Api.vkQueueSubmit2(Queue, submit, VkFence.Null), "vkQueueSubmit2(in-slot)");
            if (readback)
                serial = ++readbackSubmits;

            slotSubmitIndex++;
            VkCommandBuffer next = slotCommandBuffers[frameSlot, slotSubmitIndex];
            if (next == VkCommandBuffer.Null)
            {
                CheckResult(Api.vkAllocateCommandBuffer(commandPools[frameSlot], out next), "vkAllocateCommandBuffer(in-slot)");
                slotCommandBuffers[frameSlot, slotSubmitIndex] = next;
            }
            commandBuffers[frameSlot] = next;
            recordingSerial++;
            CheckResult(Api.vkBeginCommandBuffer(next, VkCommandBufferUsageFlags.OneTimeSubmit), "vkBeginCommandBuffer(in-slot)");
            return true;
        }

        // Whether readback `serial` has landed, and the wait for it. From any thread.
        public bool ReadbackLanded(ulong serial)
        {
            ulong value;
            return Api.vkGetSemaphoreCounterValue(readbackTimeline, &value) != VkResult.Success || value >= serial;
        }

        public void WaitForReadback(ulong serial)
        {
            // A lost device is the worker's to report; there is nothing left to wait for.
            GraphicsWait.Semaphore(Api, readbackTimeline, serial);
        }

        // Blocks until every submission so far has retired on the GPU (frame timeline). The
        // queue executes in order, so this covers all recorded GS work without
        // vkDeviceWaitIdle's wait on presentation.
        public void WaitForSubmittedWork()
        {
            if (submittedFrameCount == 0)
                return;
            ulong waitValue = submittedFrameCount;
            CheckResult(GraphicsWait.Semaphore(Api, frameTimeline, waitValue), "vkWaitSemaphores(readback)");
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
                DrainDeferredDestroys(force: true);
                for (int i = 0; i < FramesInFlight; i++)
                {
                    if (commandPools[i] != VkCommandPool.Null) Api.vkDestroyCommandPool(commandPools[i]);
                    commandPools[i] = VkCommandPool.Null;
                }
                if (acquirePending)
                {
                    CheckResult(GraphicsWait.Fence(Api, acquireFence), "vkWaitForFences(acquire)");
                    acquirePending = false;
                }
                if (acquireFence != VkFence.Null) { Api.vkDestroyFence(acquireFence); acquireFence = VkFence.Null; }
                if (frameTimeline != VkSemaphore.Null) { Api.vkDestroySemaphore(frameTimeline); frameTimeline = VkSemaphore.Null; }
                if (readbackTimeline != VkSemaphore.Null) { Api.vkDestroySemaphore(readbackTimeline); readbackTimeline = VkSemaphore.Null; }
                DestroySwapchainViews();
                if (swapchain != VkSwapchainKHR.Null) { Api.vkDestroySwapchainKHR(swapchain); swapchain = VkSwapchainKHR.Null; }
                FreeSubAllocBlocks();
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
