using Vortice.Vulkan;

namespace PX86;

internal sealed unsafe partial class VideoEncoder : IDisposable
{
    private readonly VkDeviceApi api;
    private readonly VideoSupport support;
    private readonly VkPhysicalDeviceMemoryProperties memory;
    private readonly uint height, fps;
    private readonly VkExtent2D coded;
    private readonly ulong bitrate, capacity;
    private readonly List<VkDeviceMemory> allocations = [];
    private VkImage rgba, input, dpb;
    private VkImageView rgbaView, inputView, dpbView;
    private VkBuffer packed, bitstream, cursorPixels;
    private VkDeviceMemory output;
    private void* bytes;
    private VkQueue queue;
    private VkCommandPool pool;
    private VkCommandBuffer command;
    private VkSemaphore ready;
    private VkFence complete;
    private int state; // 0 free, 1 recording, 2 submitted, 3 failed
    private long timestamp;
    private bool keyframe;
    internal bool Busy => Volatile.Read(ref state) != 0;
    internal long Dropped;
    internal uint Width => coded.width;
    internal uint Height => height;

    // Constructed by the capture worker, never on a draw or audio callback.
    internal VideoEncoder(VkInstanceApi instance, VkPhysicalDevice gpu, VkDeviceApi api, VideoSupport support,
        uint width, uint height, uint fps, ulong bitrate)
    {
        this.api = api;
        this.support = support;
        this.height = height;
        this.fps = fps;
        this.bitrate = Math.Min(bitrate, support.Encode.maxBitrate);
        coded = new(width, (height + 15) & ~15u);
        if (width % 16 != 0 || height % 2 != 0 || !support.Fits(width, coded.height))
            throw new NotSupportedException("Unsupported video dimensions.");
        ulong alignment = Math.Max(1ul, support.Caps.minBitstreamBufferSizeAlignment);
        capacity = (width * coded.height * 4ul + alignment - 1) / alignment * alignment;
        instance.vkGetPhysicalDeviceMemoryProperties(gpu, out memory);
        try
        {
            api.vkGetDeviceQueue(support.EncodeFamily, support.QueueIndex, out queue);
            var h264 = new VkVideoEncodeH264ProfileInfoKHR { stdProfileIdc = support.Profile };
            var profile = VideoSupport.VideoProfile(&h264);
            var list = new VkVideoProfileListInfoKHR { profileCount = 1, pProfiles = &profile };
            CreateSession(&profile);
            Image(VkFormat.R8G8B8A8Unorm, VkImageUsageFlags.Storage | VkImageUsageFlags.TransferDst, 1, null, out rgba, out rgbaView);
            Image(VideoSupport.Nv12, VideoSupport.InputUsage, 1, &list, out input, out inputView);
            Image(VideoSupport.Nv12, VkImageUsageFlags.VideoEncodeDpbKHR, 2, &list, out dpb, out dpbView);
            Buffer(width * coded.height * 3ul / 2, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferSrc, null, out packed);
            Buffer(CaptureCursor.Size * CaptureCursor.Size * 4, VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst, null, out cursorPixels);
            output = Buffer(capacity, VkBufferUsageFlags.VideoEncodeDstKHR, &list, out bitstream);
            void* mapped;
            Check(api.vkMapMemory(output, 0, capacity, 0, &mapped));
            bytes = mapped;
            Check(api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, support.EncodeFamily, out pool));
            Check(api.vkAllocateCommandBuffer(pool, out command));
            Check(api.vkCreateSemaphore(out ready));
            var fenceInfo = new VkFenceCreateInfo();
            Check(api.vkCreateFence(&fenceInfo, out complete));
            CreateConversion();
        }
        catch { Dispose(); throw; }
    }

    private static void Check(VkResult result, [System.Runtime.CompilerServices.CallerArgumentExpression(nameof(result))] string? call = null)
    {
        if (result != VkResult.Success) throw new InvalidOperationException($"{call}: {result}");
    }

    private VkDeviceMemory Allocate(VkMemoryRequirements r, VkMemoryPropertyFlags flags)
    {
        for (int i = 0; i < memory.memoryTypeCount; i++)
        {
            if ((r.memoryTypeBits & (1u << i)) == 0 || (memory.memoryTypes[i].propertyFlags & flags) != flags) continue;
            var info = new VkMemoryAllocateInfo { allocationSize = r.size, memoryTypeIndex = (uint)i };
            Check(api.vkAllocateMemory(&info, out VkDeviceMemory block));
            allocations.Add(block);
            return block;
        }
        throw new NotSupportedException("No compatible Vulkan Video memory.");
    }

    private VkDeviceMemory Buffer(ulong size, VkBufferUsageFlags usage, void* profile, out VkBuffer buffer)
    {
        var info = new VkBufferCreateInfo { size = size, usage = usage, pNext = profile };
        Check(api.vkCreateBuffer(in info, out buffer));
        api.vkGetBufferMemoryRequirements(buffer, out VkMemoryRequirements r);
        var block = Allocate(r, profile == null ? VkMemoryPropertyFlags.DeviceLocal :
            VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
        Check(api.vkBindBufferMemory(buffer, block, 0));
        return block;
    }

    private void Image(VkFormat format, VkImageUsageFlags usage, uint layers, void* profile, out VkImage image, out VkImageView view)
    {
        uint* families = stackalloc uint[2] { support.RenderFamily, support.EncodeFamily };
        var info = new VkImageCreateInfo
        {
            imageType = VkImageType.Image2D, format = format, pNext = profile,
            extent = new VkExtent3D(coded.width, coded.height, 1), mipLevels = 1, arrayLayers = layers,
            samples = VkSampleCountFlags.Count1, tiling = VkImageTiling.Optimal, usage = usage
        };
        if (usage == VideoSupport.InputUsage && families[0] != families[1])
        {
            info.sharingMode = VkSharingMode.Concurrent;
            info.queueFamilyIndexCount = 2;
            info.pQueueFamilyIndices = families;
        }
        Check(api.vkCreateImage(in info, out image));
        api.vkGetImageMemoryRequirements(image, out VkMemoryRequirements r);
        Check(api.vkBindImageMemory(image, Allocate(r, VkMemoryPropertyFlags.DeviceLocal), 0));
        var vi = new VkImageViewCreateInfo
        {
            image = image, viewType = layers == 1 ? VkImageViewType.Image2D : VkImageViewType.Image2DArray,
            format = format, subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, layers)
        };
        Check(api.vkCreateImageView(in vi, out view));
    }

    internal bool Record(VkCommandBuffer graphics, VkImage source, VkExtent2D extent, VkFormat format,
        bool attachment, long pts, bool forceKey, VkImageLayout finalLayout = VkImageLayout.PresentSrcKHR, CaptureCursor cursor = default)
    {
        if (Interlocked.CompareExchange(ref state, 1, 0) != 0) { Interlocked.Increment(ref Dropped); return false; }
        timestamp = pts;
        keyframe = forceKey || !initialized || frameNumber >= 2 * fps;
        Convert(graphics, source, extent, format, attachment, finalLayout, cursor);
        return true;
    }

    // Reuse the present submission's timeline. Backends with only binary
    // present semaphores signal a separate binary semaphore for the video queue.
    internal VkResult Submit(VkQueue graphics, VkSubmitInfo2 submit, VkFence fence)
    {
        var wait = new VkSemaphoreSubmitInfo { stageMask = VkPipelineStageFlags2.AllCommands };
        for (int i = 0; i < submit.signalSemaphoreInfoCount; i++)
        {
            var signal = submit.pSignalSemaphoreInfos[i];
            if (signal.value == 0 || signal.stageMask != VkPipelineStageFlags2.AllCommands) continue;
            wait.semaphore = signal.semaphore;
            wait.value = signal.value;
            break;
        }
        if (wait.semaphore == VkSemaphore.Null)
        {
            int n = (int)submit.signalSemaphoreInfoCount;
            var signals = stackalloc VkSemaphoreSubmitInfo[n + 1];
            for (int i = 0; i < n; i++) signals[i] = submit.pSignalSemaphoreInfos[i];
            wait.semaphore = ready;
            signals[n] = wait;
            submit.pSignalSemaphoreInfos = signals;
            submit.signalSemaphoreInfoCount++;
        }
        VkResult result = api.vkQueueSubmit2(graphics, submit, fence);
        if (result != VkResult.Success) { Volatile.Write(ref state, 3); return result; }
        try
        {
            Check(api.vkResetCommandPool(pool, 0));
            Check(api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit));
            Encode(command, keyframe);
            Check(api.vkEndCommandBuffer(command));
            var cmd = new VkCommandBufferSubmitInfo { commandBuffer = command };
            var encode = new VkSubmitInfo2 { waitSemaphoreInfoCount = 1, pWaitSemaphoreInfos = &wait,
                commandBufferInfoCount = 1, pCommandBufferInfos = &cmd };
            Check(api.vkQueueSubmit2(queue, encode, complete));
            Volatile.Write(ref state, 2);
        }
        catch (Exception ex) { Failure = ex; Volatile.Write(ref state, 3); }
        return result;
    }

    internal Exception? Failure { get; private set; }
    internal bool Read(out byte[] packet, out long pts, out bool idr)
    {
        packet = [];
        pts = 0;
        idr = false;
        int status = Volatile.Read(ref state);
        if (status == 3) throw Failure ?? new IOException("Capture submission failed.");
        if (status != 2) return false;
        var result = api.vkGetFenceStatus(complete);
        if (result == VkResult.NotReady) return false;
        Check(result);
        uint* data = stackalloc uint[2];
        Check(api.vkGetQueryPoolResults(feedback, 0, 1, 8, data, 8, 0));
        if (data[1] == 0 || (ulong)data[0] + data[1] > capacity) throw new IOException("Invalid encoder output size.");
        packet = new ReadOnlySpan<byte>((byte*)bytes + data[0], checked((int)data[1])).ToArray();
        pts = timestamp;
        idr = keyframe;
        Check(api.vkResetFences(complete));
        Volatile.Write(ref state, 0);
        return true;
    }

    public void Dispose()
    {
        if (bytes != null) api.vkUnmapMemory(output);
        if (pool != VkCommandPool.Null) api.vkDestroyCommandPool(pool);
        if (ready != VkSemaphore.Null) api.vkDestroySemaphore(ready);
        if (complete != VkFence.Null) api.vkDestroyFence(complete);
        if (feedback != VkQueryPool.Null) api.vkDestroyQueryPool(feedback);
        if (parameters != VkVideoSessionParametersKHR.Null) api.vkDestroyVideoSessionParametersKHR(parameters);
        if (session != VkVideoSessionKHR.Null) api.vkDestroyVideoSessionKHR(session);
        if (pipeline != VkPipeline.Null) api.vkDestroyPipeline(pipeline);
        if (layout != VkPipelineLayout.Null) api.vkDestroyPipelineLayout(layout);
        if (descriptorPool != VkDescriptorPool.Null) api.vkDestroyDescriptorPool(descriptorPool);
        if (descriptorLayout != VkDescriptorSetLayout.Null) api.vkDestroyDescriptorSetLayout(descriptorLayout);
        if (packed != VkBuffer.Null) api.vkDestroyBuffer(packed);
        if (cursorPixels != VkBuffer.Null) api.vkDestroyBuffer(cursorPixels);
        if (bitstream != VkBuffer.Null) api.vkDestroyBuffer(bitstream);
        foreach (var view in new[] { rgbaView, inputView, dpbView }) if (view != VkImageView.Null) api.vkDestroyImageView(view);
        foreach (var image in new[] { rgba, input, dpb }) if (image != VkImage.Null) api.vkDestroyImage(image);
        foreach (var block in allocations) api.vkFreeMemory(block);
    }
}
