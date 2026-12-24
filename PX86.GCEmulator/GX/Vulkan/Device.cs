using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;
namespace PX86.GCEmulator.GX
{
    public sealed unsafe partial class GCVulkan
    {
        private int CreateInstance()
        {
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_surface", "VK_KHR_win32_surface" });
            fixed (byte* name = "PX86 GameCube\0"u8)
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

                if (!enabled12.timelineSemaphore || !enabled13.dynamicRendering || !enabled13.synchronization2 || !enabled13.shaderDemoteToHelperInvocation)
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
                ErrorContext = "No Vulkan 1.3 adapter supports the required graphics/compute queue, presentation, timeline semaphores, dynamic rendering, synchronization2 and shader demote.";
                return -2;
            }

            float priority = 1;
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = queueFamily,
                queueCount = 1,
                pQueuePriorities = &priority,
            };
            var features13 = new VkPhysicalDeviceVulkan13Features { dynamicRendering = true, synchronization2 = true, shaderDemoteToHelperInvocation = true };
            var features12 = new VkPhysicalDeviceVulkan12Features { timelineSemaphore = true, pNext = &features13 };
            instanceApi.vkGetPhysicalDeviceFeatures(physicalDevice, out VkPhysicalDeviceFeatures supported);
            var features = new VkPhysicalDeviceFeatures2
            {
                pNext = &features12, features = new VkPhysicalDeviceFeatures
                {
                    logicOp = supported.logicOp,
                    dualSrcBlend = supported.dualSrcBlend,
                    multiDrawIndirect = supported.multiDrawIndirect && supported.drawIndirectFirstInstance,
                    drawIndirectFirstInstance = supported.multiDrawIndirect && supported.drawIndirectFirstInstance
                }
            };
            var subgroup = new VkPhysicalDeviceSubgroupProperties();
            var subgroupQuery = new VkPhysicalDeviceProperties2 { pNext = &subgroup };
            instanceApi.vkGetPhysicalDeviceProperties2(physicalDevice, &subgroupQuery);
            subgroupState = (subgroup.supportedStages & VkShaderStageFlags.Fragment) != 0 &&
                (subgroup.supportedOperations & (VkSubgroupFeatureFlags.Ballot | VkSubgroupFeatureFlags.Vote)) ==
                (VkSubgroupFeatureFlags.Ballot | VkSubgroupFeatureFlags.Vote);
            logicOperations = supported.logicOp;
            // The blender's source alpha is the TEV alpha even when the PE
            // constant alpha replaces the alpha written to the EFB.
            dualSourceBlend = supported.dualSrcBlend;
            // Indirect draws carry each draw's state slot in firstInstance.
            multiDrawIndirect = supported.multiDrawIndirect && supported.drawIndirectFirstInstance;
            var selectedLimits = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice).limits;
            indirectRunLimit = (int)Math.Max(1u, Math.Min((uint)IndirectCapacity, selectedLimits.maxDrawIndirectCount));
            var names = new List<string> { "VK_KHR_swapchain" };
            instanceApi.vkEnumerateDeviceExtensionProperties(physicalDevice, out uint extensionCount);
            var deviceExtensions = new VkExtensionProperties[extensionCount];
            instanceApi.vkEnumerateDeviceExtensionProperties(physicalDevice, deviceExtensions);
            var blendFeatures = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT();
            dynamicBlend = false;
            foreach (VkExtensionProperties extension in deviceExtensions)
            {
                if (VkStringInterop.ConvertToManaged(extension.extensionName) != "VK_EXT_extended_dynamic_state3") continue;

                // As in GS, use dynamic blend state only when all three
                // attachment controls are available on this adapter.
                var probe = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT();
                var available = new VkPhysicalDeviceFeatures2 { pNext = &probe };
                instanceApi.vkGetPhysicalDeviceFeatures2(physicalDevice, &available);
                dynamicBlend = probe.extendedDynamicState3ColorBlendEnable &&
                    probe.extendedDynamicState3ColorBlendEquation && probe.extendedDynamicState3ColorWriteMask;
                if (dynamicBlend)
                {
                    names.Add("VK_EXT_extended_dynamic_state3");
                    blendFeatures.extendedDynamicState3ColorBlendEnable = true;
                    blendFeatures.extendedDynamicState3ColorBlendEquation = true;
                    blendFeatures.extendedDynamicState3ColorWriteMask = true;
                    features13.pNext = &blendFeatures;
                }
                break;
            }
            using var extensions = new VkStringArray(names);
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

    }
}
