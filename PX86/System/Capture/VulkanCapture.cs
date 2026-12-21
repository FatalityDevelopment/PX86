using Vortice.Vulkan;

namespace PX86;

// Owned by a single renderer. A capture never creates a second Vulkan device.
public sealed unsafe class VulkanCapture : IDisposable
{
    internal VideoSupport? Support { get; private set; }
    private VkInstanceApi instance = null!;
    private VkDeviceApi api = null!;
    private VkPhysicalDevice physical;
    private VkExtent2D extent;
    private VkFormat format;
    private volatile bool canCopy;
    private VideoEncoder? pending;
    private VideoEncoder? retired;
    private volatile CapturePipeline? pipeline;
    private int recording;
    internal bool Available => canCopy && Support != null && retired == null;

    public VkResult CreateDevice(VkInstanceApi api, VkPhysicalDevice gpu, in VkDeviceCreateInfo info, out VkDevice device)
    {
        Support = info.queueCreateInfoCount == 1 && info.pQueueCreateInfos->queueCount == 1
            ? VideoSupport.Probe(api, gpu, info.pQueueCreateInfos->queueFamilyIndex) : null;
        if (Support != null && Support.CreateDevice(api, gpu, info, out device) == VkResult.Success)
            return VkResult.Success;
        Support = null;
        return api.vkCreateDevice(gpu, in info, out device);
    }

    public VkImageUsageFlags Configure(VkInstanceApi instance, VkPhysicalDevice physical, VkDeviceApi api,
        VkSurfaceCapabilitiesKHR caps, VkFormat format, VkExtent2D extent, VkImageUsageFlags usage)
    {
        this.instance = instance;
        this.physical = physical;
        this.api = api;
        this.format = format;
        this.extent = extent;
        canCopy = false;
        if (Support == null || (caps.supportedUsageFlags & VkImageUsageFlags.TransferSrc) == 0) return usage;
        instance.vkGetPhysicalDeviceFormatProperties(physical, format, out VkFormatProperties src);
        instance.vkGetPhysicalDeviceFormatProperties(physical, VkFormat.R8G8B8A8Unorm, out VkFormatProperties dst);
        const VkFormatFeatureFlags read = VkFormatFeatureFlags.BlitSrc | VkFormatFeatureFlags.SampledImageFilterLinear;
        const VkFormatFeatureFlags write = VkFormatFeatureFlags.BlitDst | VkFormatFeatureFlags.StorageImage;
        canCopy = (src.optimalTilingFeatures & read) == read && (dst.optimalTilingFeatures & write) == write;
        return canCopy ? usage | VkImageUsageFlags.TransferSrc : usage;
    }

    internal VideoEncoder Attach(CapturePipeline owner, uint width, uint height, uint fps, ulong bitrate)
    {
        lock (this)
        {
            if (!Available || pipeline != null) throw new NotSupportedException("Vulkan H.264 encoding unavailable.");
            var encoder = new VideoEncoder(instance, physical, api, Support!, width, height, fps, bitrate);
            pipeline = owner;
            return encoder;
        }
    }

    internal void AwaitPresenter()
    {
        // Only the capture worker can wait for a renderer already inside Record.
        var spin = new SpinWait();
        while (Volatile.Read(ref recording) != 0) spin.SpinOnce();
    }

    // If a submission failed there may still be a graphics reference to the
    // images. Keep them until renderer teardown has quiesced the device.
    internal void Release(VideoEncoder encoder)
    {
        pipeline = null;
        AwaitPresenter();
        if (encoder.Busy) retired = encoder;
        else encoder.Dispose();
    }

    public bool TryPresent(VkCommandBuffer command, int index, VkImage source, bool colorAttachment = false)
    {
        var recorder = GameConsole.Recorder;
        if (recorder.Source != this) recorder.Source = this;
        if (pipeline == null || !canCopy) return false;
        return TryCapture(command, source, colorAttachment, GameConsole.Audio.CaptureTime, VkImageLayout.PresentSrcKHR);
    }

    internal bool TryCapture(VkCommandBuffer command, VkImage source, bool colorAttachment, long pts, VkImageLayout finalLayout)
    {
        Interlocked.Increment(ref recording);
        try
        {
            var owner = pipeline;
            if (owner?.Encoder is not VideoEncoder encoder || !owner.Due(pts)) return false;
            if (!encoder.Record(command, source, extent, format, colorAttachment, pts, owner.NeedsKey, finalLayout)) return false;
            pending = encoder;
            return true;
        }
        finally { Interlocked.Decrement(ref recording); }
    }

    public VkResult Submit(VkDeviceApi api, VkQueue queue, VkSubmitInfo2 submit, VkFence fence)
    {
        var encoder = pending;
        if (encoder == null) return api.vkQueueSubmit2(queue, submit, fence);
        pending = null;
        return encoder.Submit(queue, submit, fence);
    }

    // Called after the renderer has quiesced and before vkDestroyDevice.
    public void Dispose()
    {
        var recorder = GameConsole.Recorder;
        if (recorder.Source == this) recorder.Source = null;
        CapturePipeline? current;
        lock (this)
        {
            canCopy = false;
            current = pipeline;
        }
        current?.Stop();
        current?.Completion.GetAwaiter().GetResult();
        pending = null;
        retired?.Dispose();
        retired = null;
        Support = null;
    }
}
