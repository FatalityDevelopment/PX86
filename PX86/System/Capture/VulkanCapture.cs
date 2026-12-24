using Vortice.Vulkan;

namespace PX86;

// Owned by a single renderer. A capture never creates a second Vulkan device.
public sealed unsafe partial class VulkanCapture : IDisposable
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
        // Frame reads (FrameTap) copy the presented image whenever the surface allows it.
        ConfigureFrameTap(instance, physical, api, extent, format, (caps.supportedUsageFlags & VkImageUsageFlags.TransferSrc) != 0);
        if ((caps.supportedUsageFlags & VkImageUsageFlags.TransferSrc) != 0) usage |= VkImageUsageFlags.TransferSrc;
        usage |= ConfigureOverlay(caps.supportedUsageFlags);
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
        Volatile.Write(ref lastPresent, Environment.TickCount64);
        CountPresent();
        if (frameReaders != 0) RecordFrame(command, source, colorAttachment);
        // The overlay goes on last: a recording, a stream and the frame reads above show the game alone.
        bool overlay = PrepareOverlay();
        VkImageLayout layout = colorAttachment ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.TransferDstOptimal;
        bool captured = pipeline != null && canCopy && TryCapture(command, source, colorAttachment, GameConsole.Audio.CaptureTime,
            overlay ? layout : VkImageLayout.PresentSrcKHR, recorder.Cursor);
        if (overlay) RecordOverlay(command, source, layout, captured ? VkImageLayout.PresentSrcKHR : layout);
        return captured;
    }

    // The menus and PX86's own screen: they run on real time and are not a game's picture.
    internal bool TryPresentHost(VkCommandBuffer command, VkImage source, VkImageLayout finalLayout)
    {
        Volatile.Write(ref lastPresent, Environment.TickCount64);
        return pipeline != null && canCopy && TryCapture(command, source, true, CapturePipeline.WallClock, finalLayout);
    }

    private long lastPresent;
    // Something was presented this recently, in milliseconds.
    internal bool Presenting(int within) => Available && Environment.TickCount64 - Volatile.Read(ref lastPresent) < within;

    internal bool TryCapture(VkCommandBuffer command, VkImage source, bool colorAttachment, long pts, VkImageLayout finalLayout, Func<CaptureCursor>? cursor = null)
    {
        Interlocked.Increment(ref recording);
        try
        {
            var owner = pipeline;
            if (owner?.Encoder is not VideoEncoder encoder || !owner.Due(pts)) return false;
            if (!encoder.Record(command, source, extent, format, colorAttachment, pts, owner.NeedsKey, finalLayout, cursor?.Invoke() ?? default)) return false;
            pending = encoder;
            return true;
        }
        finally { Interlocked.Decrement(ref recording); }
    }

    public VkResult Submit(VkDeviceApi api, VkQueue queue, VkSubmitInfo2 submit, VkFence fence)
    {
        var encoder = pending;
        VkResult result;
        if (encoder == null) result = api.vkQueueSubmit2(queue, submit, fence);
        else
        {
            pending = null;
            result = encoder.Submit(queue, submit, fence);
        }
        if (result == VkResult.Success) SubmitFrame(queue);
        SubmitOverlay(queue, result == VkResult.Success);
        return result;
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
        ReleaseFrameTap();
        ReleaseOverlay();
        retired?.Dispose();
        retired = null;
        Support = null;
    }
}
