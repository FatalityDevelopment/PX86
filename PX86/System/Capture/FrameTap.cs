using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using Vortice.Vulkan;

namespace PX86;

// Presented frames for readers outside the renderer (the CDP game view, Media.Frames). While nobody
// reads, presenting costs one counter check. A reader gets the newest completed frame; a frame not
// taken in time is replaced by the next, so a slow reader never holds the renderer back.
public sealed unsafe partial class VulkanCapture
{
    private const int FrameSlots = 3;
    private sealed class FrameSlot
    {
        internal VkBuffer Buffer;
        internal VkDeviceMemory Memory;
        internal byte* Mapped;
        internal VkFence Fence;
        internal int State; // 0 free, 1 copy recorded, 2 submitted
        internal ulong Frame;
        internal uint Width, Height;
    }
    private readonly FrameSlot[] frameSlots = Enumerable.Range(0, FrameSlots).Select(_ => new FrameSlot()).ToArray();
    private volatile int frameReaders;
    private VkExtent2D tapExtent;
    private VkFormat tapFormat;
    private bool tapUsable;
    private uint tapBytes;
    private int tapRecorded = -1;
    private VkPhysicalDeviceMemoryProperties tapMemory;
    private readonly object tapLock = new();
    private byte[] latest = [];
    private ulong latestFrame;
    private uint latestWidth, latestHeight;
    private readonly SemaphoreSlim frameReady = new(0, int.MaxValue);
    private int frameWaiters;

    // The active renderer's capture (it registers itself on every present).
    public static VulkanCapture? Current => GameConsole.Recorder.Source;

    private void ConfigureFrameTap(VkInstanceApi instance, VkPhysicalDevice physical, VkDeviceApi api, VkExtent2D extent, VkFormat format, bool usable)
    {
        instance.vkGetPhysicalDeviceMemoryProperties(physical, out tapMemory);
        tapExtent = extent;
        tapFormat = format;
        tapUsable = usable && format is VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb or VkFormat.R8G8B8A8Unorm or VkFormat.R8G8B8A8Srgb;
    }

    // Frame advance: the console pauses once this many more frames have been presented.
    private int pauseFrames;
    public ulong Presented => Volatile.Read(ref presentedAll);
    private ulong presentedAll;
    public void PauseAfter(int frames) => Volatile.Write(ref pauseFrames, frames);
    private void CountPresent()
    {
        Interlocked.Increment(ref presentedAll);
        if (Volatile.Read(ref pauseFrames) > 0 && Interlocked.Decrement(ref pauseFrames) == 0)
            CrossThreadCMD.SendGame(CrossThreadCMD.CMD.Pause);
    }

    public void AddFrameReader() => Interlocked.Increment(ref frameReaders);
    public void RemoveFrameReader() => Interlocked.Decrement(ref frameReaders);

    // Renderer thread, inside the present command buffer. The image is left in the layout it came in.
    private void RecordFrame(VkCommandBuffer command, VkImage source, bool colorAttachment)
    {
        if (!tapUsable || tapRecorded >= 0) return;
        uint bytes = tapExtent.width * tapExtent.height * 4;
        if (bytes != tapBytes && !ResizeFrameSlots(bytes)) return;
        int index = Array.FindIndex(frameSlots, s => Volatile.Read(ref s.State) == 0);
        if (index < 0) return;
        FrameSlot slot = frameSlots[index];
        VkImageLayout layout = colorAttachment ? VkImageLayout.ColorAttachmentOptimal : VkImageLayout.TransferDstOptimal;
        TapBarrier(command, source, layout, VkImageLayout.TransferSrcOptimal);
        var region = new VkBufferImageCopy
        {
            imageSubresource = new VkImageSubresourceLayers(VkImageAspectFlags.Color, 0, 0, 1),
            imageExtent = new VkExtent3D(tapExtent.width, tapExtent.height, 1)
        };
        api.vkCmdCopyImageToBuffer(command, source, VkImageLayout.TransferSrcOptimal, slot.Buffer, 1, &region);
        TapBarrier(command, source, VkImageLayout.TransferSrcOptimal, layout);
        var host = new VkMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllTransfer, srcAccessMask = VkAccessFlags2.TransferWrite,
            dstStageMask = VkPipelineStageFlags2.Host, dstAccessMask = VkAccessFlags2.HostRead
        };
        var dependency = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &host };
        api.vkCmdPipelineBarrier2(command, &dependency);
        slot.Frame = Volatile.Read(ref presentedAll); // this present's number (CountPresent ran first)
        slot.Width = tapExtent.width;
        slot.Height = tapExtent.height;
        Volatile.Write(ref slot.State, 1);
        tapRecorded = index;
    }

    // Renderer thread, after the present submission: a fence behind it marks the copy complete.
    private void SubmitFrame(VkQueue queue)
    {
        int index = tapRecorded;
        if (index < 0) return;
        tapRecorded = -1;
        FrameSlot slot = frameSlots[index];
        var empty = new VkSubmitInfo2();
        if (api.vkQueueSubmit2(queue, empty, slot.Fence) != VkResult.Success) { Volatile.Write(ref slot.State, 0); return; }
        Volatile.Write(ref slot.State, 2);
        if (Volatile.Read(ref frameWaiters) != 0) frameReady.Release();
    }

    // Any thread: the newest frame completed after `after`, as RGBA8 in the caller's buffer, which is
    // replaced only when the picture changes size. False when there is none yet.
    public bool TryReadFrame(ulong after, ref byte[] rgba, out uint width, out uint height, out ulong frame)
    {
        lock (tapLock)
        {
            foreach (FrameSlot slot in frameSlots)
            {
                if (Volatile.Read(ref slot.State) != 2 || api.vkGetFenceStatus(slot.Fence) != VkResult.Success) continue;
                if (slot.Frame > latestFrame)
                {
                    int bytes = (int)(slot.Width * slot.Height * 4);
                    if (latest.Length != bytes) latest = new byte[bytes];
                    ToRgba(new ReadOnlySpan<byte>(slot.Mapped, bytes), latest, tapFormat is VkFormat.B8G8R8A8Unorm or VkFormat.B8G8R8A8Srgb);
                    latestFrame = slot.Frame;
                    latestWidth = slot.Width;
                    latestHeight = slot.Height;
                }
                VkFence fence = slot.Fence;
                api.vkResetFences(1, &fence);
                Volatile.Write(ref slot.State, 0);
            }
            frame = latestFrame;
            width = latestWidth;
            height = latestHeight;
            if (latestFrame <= after) return false;
            if (rgba.Length != latest.Length) rgba = new byte[latest.Length];
            latest.CopyTo(rgba, 0);
            return true;
        }
    }

    private static void ToRgba(ReadOnlySpan<byte> source, Span<byte> rgba, bool swap)
    {
        var order = swap ? Vector128.Create((byte)2, 1, 0, 3, 6, 5, 4, 7, 10, 9, 8, 11, 14, 13, 12, 15) : Vector128<byte>.Indices;
        var opaque = Vector128.Create(0xFF000000u).AsByte();
        var from = MemoryMarshal.Cast<byte, Vector128<byte>>(source);
        var to = MemoryMarshal.Cast<byte, Vector128<byte>>(rgba);
        for (int i = 0; i < to.Length; i++) to[i] = Vector128.Shuffle(from[i], order) | opaque;
        for (int i = to.Length * 16; i < rgba.Length; i += 4)
        {
            rgba[i] = source[swap ? i + 2 : i];
            rgba[i + 1] = source[i + 1];
            rgba[i + 2] = source[swap ? i : i + 2];
            rgba[i + 3] = 255;
        }
    }

    // Waits up to the timeout for a newly submitted frame.
    public Task WaitFrame(TimeSpan timeout, CancellationToken cancel) =>
        FrameWait.Wait(frameReady, () => Interlocked.Increment(ref frameWaiters), () => Interlocked.Decrement(ref frameWaiters), timeout, cancel);

    private bool ResizeFrameSlots(uint bytes)
    {
        // Only once no copy is in flight; until then this present is skipped.
        lock (tapLock)
        {
            foreach (FrameSlot slot in frameSlots)
                if (Volatile.Read(ref slot.State) == 1 ||
                    Volatile.Read(ref slot.State) == 2 && api.vkGetFenceStatus(slot.Fence) != VkResult.Success) return false;
            FreeFrameSlots();
            foreach (FrameSlot slot in frameSlots)
            {
                var info = new VkBufferCreateInfo { size = bytes, usage = VkBufferUsageFlags.TransferDst, sharingMode = VkSharingMode.Exclusive };
                if (api.vkCreateBuffer(&info, null, out slot.Buffer) != VkResult.Success) { FreeFrameSlots(); return false; }
                api.vkGetBufferMemoryRequirements(slot.Buffer, out VkMemoryRequirements needs);
                int type = TapMemoryType(needs.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent | VkMemoryPropertyFlags.HostCached);
                if (type < 0) type = TapMemoryType(needs.memoryTypeBits, VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent);
                var allocate = new VkMemoryAllocateInfo { allocationSize = needs.size, memoryTypeIndex = (uint)Math.Max(type, 0) };
                if (type < 0 || api.vkAllocateMemory(&allocate, null, out slot.Memory) != VkResult.Success) { FreeFrameSlots(); return false; }
                api.vkBindBufferMemory(slot.Buffer, slot.Memory, 0);
                void* mapped;
                api.vkMapMemory(slot.Memory, 0, needs.size, 0, &mapped);
                slot.Mapped = (byte*)mapped;
                var fenceInfo = new VkFenceCreateInfo();
                api.vkCreateFence(&fenceInfo, null, out slot.Fence);
                slot.State = 0;
            }
            tapBytes = bytes;
            return true;
        }
    }

    private int TapMemoryType(uint bits, VkMemoryPropertyFlags wanted)
    {
        for (int i = 0; i < tapMemory.memoryTypeCount; i++)
            if ((bits & (1u << i)) != 0 && (tapMemory.memoryTypes[i].propertyFlags & wanted) == wanted) return i;
        return -1;
    }

    private void FreeFrameSlots()
    {
        foreach (FrameSlot slot in frameSlots)
        {
            if (slot.Fence != VkFence.Null) api.vkDestroyFence(slot.Fence, null);
            if (slot.Buffer != VkBuffer.Null) api.vkDestroyBuffer(slot.Buffer, null);
            if (slot.Memory != VkDeviceMemory.Null) api.vkFreeMemory(slot.Memory, null);
            slot.Fence = VkFence.Null; slot.Buffer = VkBuffer.Null; slot.Memory = VkDeviceMemory.Null;
            slot.Mapped = null; slot.State = 0;
        }
        tapBytes = 0;
    }

    // After the renderer has quiesced (Dispose).
    private void ReleaseFrameTap()
    {
        lock (tapLock) if (api != null) FreeFrameSlots();
        tapRecorded = -1;
        tapUsable = false;
    }

    private void TapBarrier(VkCommandBuffer command, VkImage image, VkImageLayout from, VkImageLayout to)
    {
        var barrier = new VkImageMemoryBarrier2
        {
            srcStageMask = VkPipelineStageFlags2.AllCommands, srcAccessMask = VkAccessFlags2.MemoryWrite,
            dstStageMask = VkPipelineStageFlags2.AllCommands, dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            oldLayout = from, newLayout = to, image = image,
            subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
        };
        var dependency = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
        api.vkCmdPipelineBarrier2(command, &dependency);
    }
}

// Outside the unsafe capture class: awaiting is not allowed in an unsafe context.
internal static class FrameWait
{
    internal static async Task Wait(SemaphoreSlim ready, Action enter, Action leave, TimeSpan timeout, CancellationToken cancel)
    {
        enter();
        try { await ready.WaitAsync(timeout, cancel); }
        finally { leave(); }
    }
}
