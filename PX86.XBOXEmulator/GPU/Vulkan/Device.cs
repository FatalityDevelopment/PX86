using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;
namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan
    {
        private int CreateInstance()
        {
            using var extensions = new VkStringArray(new List<string> { "VK_KHR_surface", "VK_KHR_win32_surface" });
            fixed (byte* name = "PX86 Xbox NV2A\0"u8)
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

        private bool graphicsPipelineLibrary, unrestrictedTopology;
        private bool dynamicBlendEnable, dynamicBlendEquation, dynamicColorMask, dynamicLogicEnable, dynamicLogicOp;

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

                instanceApi.vkEnumerateDeviceExtensionProperties(candidate, out uint extCount);
                var extProps = new VkExtensionProperties[extCount];
                instanceApi.vkEnumerateDeviceExtensionProperties(candidate, extProps);
                bool eds2 = false, eds3 = false, gpl = false, pipelineLibrary = false;
                foreach (VkExtensionProperties ext in extProps)
                {
                    string name = VkStringInterop.ConvertToManaged(ext.extensionName);
                    eds2 |= name == "VK_EXT_extended_dynamic_state2";
                    eds3 |= name == "VK_EXT_extended_dynamic_state3";
                    gpl |= name == "VK_EXT_graphics_pipeline_library";
                    pipelineLibrary |= name == "VK_KHR_pipeline_library";
                }
                var library = new VkPhysicalDeviceGraphicsPipelineLibraryFeaturesEXT();
                void* optional = gpl && pipelineLibrary ? &library : null;
                var dynamic3 = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT { pNext = optional };
                if (eds3) optional = &dynamic3;
                var dynamic2 = new VkPhysicalDeviceExtendedDynamicState2FeaturesEXT { pNext = optional };
                if (eds2) optional = &dynamic2;
                var enabled13 = new VkPhysicalDeviceVulkan13Features { pNext = optional };
                var enabled12 = new VkPhysicalDeviceVulkan12Features { pNext = &enabled13 };
                var available = new VkPhysicalDeviceFeatures2 { pNext = &enabled12 };
                instanceApi.vkGetPhysicalDeviceFeatures2(candidate, &available);

                if (!enabled12.timelineSemaphore || !enabled13.dynamicRendering || !enabled13.synchronization2 || !enabled13.maintenance4 ||
                    !enabled13.shaderDemoteToHelperInvocation ||
                    !available.features.logicOp || !available.features.occlusionQueryPrecise ||
                    !available.features.shaderSampledImageArrayDynamicIndexing)
                    continue;

                instanceApi.vkGetPhysicalDeviceFormatProperties(candidate, VkFormat.B8G8R8A8Unorm, out VkFormatProperties format);
                if ((format.optimalTilingFeatures & (VkFormatFeatureFlags.BlitSrc | VkFormatFeatureFlags.BlitDst)) != (VkFormatFeatureFlags.BlitSrc | VkFormatFeatureFlags.BlitDst))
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
                    dynamicBlendEnable = eds3 && dynamic3.extendedDynamicState3ColorBlendEnable;
                    dynamicBlendEquation = eds3 && dynamic3.extendedDynamicState3ColorBlendEquation;
                    dynamicColorMask = eds3 && dynamic3.extendedDynamicState3ColorWriteMask;
                    dynamicLogicEnable = eds3 && dynamic3.extendedDynamicState3LogicOpEnable;
                    dynamicLogicOp = eds2 && dynamic2.extendedDynamicState2LogicOp;
                    graphicsPipelineLibrary = gpl && pipelineLibrary && library.graphicsPipelineLibrary;
                    unrestrictedTopology = false;
                    if (eds3 && (dynamicBlendEnable || dynamicBlendEquation || dynamicColorMask || dynamicLogicEnable))
                    {
                        var stateProperties = new VkPhysicalDeviceExtendedDynamicState3PropertiesEXT();
                        var properties2 = new VkPhysicalDeviceProperties2 { pNext = &stateProperties };
                        instanceApi.vkGetPhysicalDeviceProperties2(candidate, &properties2);
                        unrestrictedTopology = stateProperties.dynamicPrimitiveTopologyUnrestricted;
                    }
                }
            }

            if (bestScore < 0)
            {
                ErrorContext = "No Vulkan 1.3 adapter supports the required graphics/compute queue, presentation, timeline semaphores, dynamic rendering, synchronization2, maintenance4, shader demote to helper invocation, logic operations and precise occlusion queries.";
                return -2;
            }

            float priority = 1;
            var queueInfo = new VkDeviceQueueCreateInfo
            {
                queueFamilyIndex = queueFamily,
                queueCount = 1,
                pQueuePriorities = &priority,
            };
            bool useDynamic3 = dynamicBlendEnable || dynamicBlendEquation || dynamicColorMask || dynamicLogicEnable;
            var libraryFeatures = new VkPhysicalDeviceGraphicsPipelineLibraryFeaturesEXT { graphicsPipelineLibrary = graphicsPipelineLibrary };
            void* optionalFeatures = graphicsPipelineLibrary ? &libraryFeatures : null;
            var dynamic3Features = new VkPhysicalDeviceExtendedDynamicState3FeaturesEXT
            {
                pNext = optionalFeatures,
                extendedDynamicState3ColorBlendEnable = dynamicBlendEnable, extendedDynamicState3ColorBlendEquation = dynamicBlendEquation,
                extendedDynamicState3ColorWriteMask = dynamicColorMask, extendedDynamicState3LogicOpEnable = dynamicLogicEnable
            };
            if (useDynamic3) optionalFeatures = &dynamic3Features;
            var dynamic2Features = new VkPhysicalDeviceExtendedDynamicState2FeaturesEXT
            {
                pNext = optionalFeatures, extendedDynamicState2LogicOp = dynamicLogicOp
            };
            if (dynamicLogicOp) optionalFeatures = &dynamic2Features;
            var features13 = new VkPhysicalDeviceVulkan13Features { pNext = optionalFeatures, dynamicRendering = true, synchronization2 = true, maintenance4 = true, shaderDemoteToHelperInvocation = true };
            var features12 = new VkPhysicalDeviceVulkan12Features { timelineSemaphore = true, pNext = &features13 };
            var features = new VkPhysicalDeviceFeatures2
            {
                pNext = &features12,
                features = new VkPhysicalDeviceFeatures { robustBufferAccess = true, logicOp = true, occlusionQueryPrecise = true, shaderSampledImageArrayDynamicIndexing = true }
            };
            var deviceExtensions = new List<string> { "VK_KHR_swapchain" };
            if (dynamicLogicOp) deviceExtensions.Add("VK_EXT_extended_dynamic_state2");
            if (useDynamic3) deviceExtensions.Add("VK_EXT_extended_dynamic_state3");
            if (graphicsPipelineLibrary)
            {
                deviceExtensions.Add("VK_KHR_pipeline_library");
                deviceExtensions.Add("VK_EXT_graphics_pipeline_library");
            }
            using var extensions = new VkStringArray(deviceExtensions);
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
            ConsoleOutput.PrintLine(ConsoleColor.Green, $"[XBOX] NV2A dynamic output states: blend enable={dynamicBlendEnable}, equation={dynamicBlendEquation}, mask={dynamicColorMask}, logic enable={dynamicLogicEnable}, operation={dynamicLogicOp}, graphics pipeline library={graphicsPipelineLibrary}, unrestricted topology={unrestrictedTopology}.");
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
