using System.Runtime.InteropServices;
using Vortice.Vulkan;

namespace PX86;

// Capabilities belong to the physical device selected by the renderer. They
// must never affect adapter selection or prevent a game from starting.
internal sealed unsafe class VideoSupport
{
    internal const VkFormat Nv12 = VkFormat.G8B8R82Plane420Unorm;
    internal const VkImageUsageFlags InputUsage = VkImageUsageFlags.VideoEncodeSrcKHR | VkImageUsageFlags.TransferDst;
    internal const VkVideoEncodeFeedbackFlagsKHR Feedback =
        VkVideoEncodeFeedbackFlagsKHR.BitstreamBytesWritten | VkVideoEncodeFeedbackFlagsKHR.BitstreamBufferOffset;
    internal readonly uint RenderFamily, EncodeFamily, QueueIndex;
    internal readonly StdVideoH264ProfileIdc Profile;
    internal readonly VkVideoCapabilitiesKHR Caps;
    internal readonly VkVideoEncodeCapabilitiesKHR Encode;
    internal readonly VkVideoEncodeH264CapabilitiesKHR H264;
    private static readonly string[] Extensions = ["VK_KHR_video_queue", "VK_KHR_video_encode_queue", "VK_KHR_video_encode_h264"];

    private VideoSupport(uint render, uint encode, StdVideoH264ProfileIdc profile,
        VkVideoCapabilitiesKHR caps, VkVideoEncodeCapabilitiesKHR video, VkVideoEncodeH264CapabilitiesKHR h264)
    {
        RenderFamily = render;
        EncodeFamily = encode;
        QueueIndex = render == encode ? 1u : 0;
        Profile = profile;
        caps.pNext = video.pNext = h264.pNext = null;
        Caps = caps;
        Encode = video;
        H264 = h264;
    }

    internal bool Fits(uint w, uint h) =>
        w >= Caps.minCodedExtent.width && h >= Caps.minCodedExtent.height &&
        w <= Caps.maxCodedExtent.width && h <= Caps.maxCodedExtent.height;

    internal static VkVideoProfileInfoKHR VideoProfile(VkVideoEncodeH264ProfileInfoKHR* profile) => new()
    {
        pNext = profile,
        videoCodecOperation = VkVideoCodecOperationFlagsKHR.EncodeH264,
        chromaSubsampling = VkVideoChromaSubsamplingFlagsKHR.Subsampling420,
        lumaBitDepth = VkVideoComponentBitDepthFlagsKHR.Depth8,
        chromaBitDepth = VkVideoComponentBitDepthFlagsKHR.Depth8
    };

    private static bool HasFormat(VkInstanceApi api, VkPhysicalDevice gpu, VkVideoProfileInfoKHR* profile, VkImageUsageFlags usage)
    {
        var list = new VkVideoProfileListInfoKHR { profileCount = 1, pProfiles = profile };
        var info = new VkPhysicalDeviceVideoFormatInfoKHR { pNext = &list, imageUsage = usage };
        uint count = 0;
        if (api.vkGetPhysicalDeviceVideoFormatPropertiesKHR(gpu, &info, &count, null) != VkResult.Success || count == 0)
            return false;
        var formats = new VkVideoFormatPropertiesKHR[count];
        for (int i = 0; i < count; i++) formats[i] = new();
        fixed (VkVideoFormatPropertiesKHR* p = formats)
            if (api.vkGetPhysicalDeviceVideoFormatPropertiesKHR(gpu, &info, &count, p) != VkResult.Success) return false;
        return formats.Any(f => f.format == Nv12 && f.imageTiling == VkImageTiling.Optimal &&
            f.imageType == VkImageType.Image2D && (f.imageUsageFlags & usage) == usage);
    }

    internal static VideoSupport? Probe(VkInstanceApi api, VkPhysicalDevice gpu, uint render)
    {
        if (api.vkEnumerateDeviceExtensionProperties(gpu, out uint n) != VkResult.Success) return null;
        var extensions = new VkExtensionProperties[n];
        if (api.vkEnumerateDeviceExtensionProperties(gpu, extensions) != VkResult.Success) return null;
        var names = new HashSet<string?>();
        foreach (var e in extensions) names.Add(Marshal.PtrToStringUTF8((nint)e.extensionName));
        if (!Extensions.All(names.Contains)) return null;

        api.vkGetPhysicalDeviceQueueFamilyProperties2(gpu, out uint count);
        if (count <= render) return null;
        var families = new VkQueueFamilyProperties2[count];
        var codecs = new VkQueueFamilyVideoPropertiesKHR[count];
        uint encode = uint.MaxValue;
        fixed (VkQueueFamilyVideoPropertiesKHR* codec = codecs)
        {
            for (int i = 0; i < count; i++)
            {
                codecs[i] = new();
                families[i] = new() { pNext = codec + i };
            }
            api.vkGetPhysicalDeviceQueueFamilyProperties2(gpu, families);
            if ((families[render].queueFamilyProperties.queueFlags & VkQueueFlags.Compute) == 0) return null;
            for (uint i = 0; i < count; i++)
            {
                var q = families[i].queueFamilyProperties;
                if ((q.queueFlags & VkQueueFlags.VideoEncodeKHR) == 0 ||
                    (codecs[i].videoCodecOperations & VkVideoCodecOperationFlagsKHR.EncodeH264) == 0 ||
                    q.queueCount <= (i == render ? 1u : 0)) continue;
                encode = i;
                if (i != render) break;
            }
        }
        if (encode == uint.MaxValue) return null;
        foreach (var id in new[] { StdVideoH264ProfileIdc.High, StdVideoH264ProfileIdc.Main, StdVideoH264ProfileIdc.Baseline })
        {
            var h = new VkVideoEncodeH264ProfileInfoKHR { stdProfileIdc = id };
            var profile = VideoProfile(&h);
            var h264 = new VkVideoEncodeH264CapabilitiesKHR();
            var video = new VkVideoEncodeCapabilitiesKHR { pNext = &h264 };
            var caps = new VkVideoCapabilitiesKHR { pNext = &video };
            if (api.vkGetPhysicalDeviceVideoCapabilitiesKHR(gpu, &profile, &caps) != VkResult.Success ||
                (video.supportedEncodeFeedbackFlags & Feedback) != Feedback ||
                caps.maxDpbSlots < 2 || caps.maxActiveReferencePictures < 1 || h264.maxPPictureL0ReferenceCount < 1 ||
                !HasFormat(api, gpu, &profile, InputUsage) || !HasFormat(api, gpu, &profile, VkImageUsageFlags.VideoEncodeDpbKHR))
                continue;
            return new VideoSupport(render, encode, id, caps, video, h264);
        }
        return null;
    }

    internal VkResult CreateDevice(VkInstanceApi api, VkPhysicalDevice gpu, VkDeviceCreateInfo info, out VkDevice device)
    {
        var names = new List<string>(Extensions);
        for (int i = 0; i < info.enabledExtensionCount; i++)
            names.Add(Marshal.PtrToStringUTF8((nint)info.ppEnabledExtensionNames[i])!);
        using var extensions = new VkStringArray(names);
        info.ppEnabledExtensionNames = extensions;
        info.enabledExtensionCount = extensions.Length;
        var queues = stackalloc VkDeviceQueueCreateInfo[2];
        float* priorities = stackalloc float[2] { info.pQueueCreateInfos->pQueuePriorities[0], 0.5f };
        queues[0] = info.pQueueCreateInfos[0];
        queues[0].pQueuePriorities = priorities;
        if (EncodeFamily == RenderFamily)
            queues[0].queueCount = 2;
        else
        {
            queues[1] = new VkDeviceQueueCreateInfo { queueFamilyIndex = EncodeFamily, queueCount = 1, pQueuePriorities = priorities + 1 };
            info.queueCreateInfoCount = 2;
        }
        info.pQueueCreateInfos = queues;
        return api.vkCreateDevice(gpu, in info, out device);
    }
}
