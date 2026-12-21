using PX86;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

static void Check(bool ok, string message)
{
    if (!ok) throw new InvalidOperationException(message);
}

Check(StreamDestination.Create("rtmps://example.org/live/", "key")?.Server == "rtmps://example.org/live", "Valid server rejected.");
foreach (string url in new[] { "", "https://example.org/live", "rtmp://", "rtmp://host/", "rtmp://host/bad key", "rtmp://host/live?key=123" })
    Check(StreamDestination.Create(url, "key") == null, "Invalid server accepted.");
foreach (string key in new[] { "", "bad key", "key\noption=value", new string('a', 1000) })
    Check(StreamDestination.Create("rtmp://host/live", key) == null, "Invalid key accepted.");

// Ring reads can overlap while playback is priming. Never double a sample,
// amplify the game mix or interpolate across missing audio.
var ring = new PcmRing();
var samples = new int[16];
Array.Fill(samples, (ushort)16384 | (-16384 << 16));
ring.Write(samples, 0, 8, 48000, 0, .5f / 32768);
ring.Write(samples, 2, 12, 48000, 0, 0);
ring.Write(samples, 0, 4, 24000, 24, 1f / 32768);
var block = new float[64];
ring.Read(block, 0);
for (int i = 0; i < 32; i++)
{
    float expected = i < 8 ? .25f : i < 24 ? 0 : .5f;
    Check(block[2 * i] == expected && block[2 * i + 1] == -expected, "PCM gain, silence or rate transition");
}

unsafe
{
    Check(vkInitialize() == VkResult.Success, "No Vulkan loader");
    var app = new VkApplicationInfo { apiVersion = VkVersion.Version_1_3 };
    var create = new VkInstanceCreateInfo { pApplicationInfo = &app };
    Check(vkCreateInstance(in create, out var instance) == VkResult.Success, "Instance creation");
    var api = new VkInstanceApi(instance);
    api.vkEnumeratePhysicalDevices(out uint n);
    var devices = new VkPhysicalDevice[n];
    api.vkEnumeratePhysicalDevices(devices);
    foreach (var gpu in devices)
    {
        api.vkGetPhysicalDeviceQueueFamilyProperties(gpu, out uint count);
        var queues = new VkQueueFamilyProperties[count];
        api.vkGetPhysicalDeviceQueueFamilyProperties(gpu, queues);
        int render = Array.FindIndex(queues, q => (q.queueFlags & VkQueueFlags.Compute) != 0);
        if (render < 0) continue;
        float priority = 1;
        var queue = new VkDeviceQueueCreateInfo { queueFamilyIndex = (uint)render, queueCount = 1, pQueuePriorities = &priority };
        var features13 = new VkPhysicalDeviceVulkan13Features { synchronization2 = true };
        var features12 = new VkPhysicalDeviceVulkan12Features { pNext = &features13, timelineSemaphore = true };
        var info = new VkDeviceCreateInfo { queueCreateInfoCount = 1, pQueueCreateInfos = &queue, pNext = &features12 };
        var capture = new VulkanCapture();
        Check(capture.CreateDevice(api, gpu, in info, out var device) == VkResult.Success, "Device creation");
        var d = new VkDeviceApi(api, device);
        try
        {
            if (capture.Support is not VideoSupport support) { Console.WriteLine("Vulkan Video unavailable. Rendering still supported."); continue; }
            Console.WriteLine($"H.264 {support.Profile} available.");
            Run(api, gpu, d, capture, support, args.Contains("--1080") ? 1080u : 720u, args.Contains("--long") ? 36000 : 180, args.Contains("--loopback"), args.Contains("--split"));
        }
        finally { capture.Dispose(); d.vkDestroyDevice(); }
    }
    api.vkDestroyInstance();
}

static unsafe void Run(VkInstanceApi instance, VkPhysicalDevice gpu, VkDeviceApi api, VulkanCapture capture, VideoSupport support, uint height, int frames, bool loopback, bool split)
{
    var extent = new VkExtent2D(height * 16 / 9, height);
    api.vkGetDeviceQueue(support.RenderFamily, 0, out VkQueue queue);
    var ci = new VkImageCreateInfo
    {
        imageType = VkImageType.Image2D, extent = new(extent.width, extent.height, 1), arrayLayers = 1, mipLevels = 1,
        format = VkFormat.R8G8B8A8Unorm, samples = VkSampleCountFlags.Count1,
        usage = VkImageUsageFlags.TransferSrc | VkImageUsageFlags.TransferDst
    };
    Check(api.vkCreateImage(in ci, out VkImage source) == VkResult.Success, "test image");
    api.vkGetImageMemoryRequirements(source, out VkMemoryRequirements req);
    var alloc = new VkMemoryAllocateInfo { memoryTypeIndex = (uint)System.Numerics.BitOperations.TrailingZeroCount(req.memoryTypeBits), allocationSize = req.size };
    Check(api.vkAllocateMemory(&alloc, out VkDeviceMemory memory) == VkResult.Success, "test image memory");
    Check(api.vkBindImageMemory(source, memory, 0) == VkResult.Success, "test image bind");
    Check(api.vkCreateCommandPool(VkCommandPoolCreateFlags.Transient, support.RenderFamily, out VkCommandPool pool) == VkResult.Success, "test pool");
    Check(api.vkAllocateCommandBuffer(pool, out VkCommandBuffer cmd) == VkResult.Success, "test command");
    var semaphoreType = new VkSemaphoreTypeCreateInfo { semaphoreType = VkSemaphoreType.Timeline };
    var semaphoreInfo = new VkSemaphoreCreateInfo { pNext = &semaphoreType };
    Check(api.vkCreateSemaphore(in semaphoreInfo, out VkSemaphore timeline) == VkResult.Success, "timeline");
    var caps = new VkSurfaceCapabilitiesKHR { supportedUsageFlags = ci.usage };
    capture.Configure(instance, gpu, api, caps, ci.format, extent, ci.usage);
    var output = new OutputCheck();
    var pipeline = new CapturePipeline(output, capture, (int)height, 60, 6000000);
    pipeline.Completion = Task.Factory.StartNew(pipeline.Run, TaskCreationOptions.LongRunning);
    try
    {
        byte[] config = pipeline.Configuration.Task.GetAwaiter().GetResult() ?? throw new InvalidOperationException("configuration");
        var encoder = pipeline.Encoder!;
        string path = Path.Combine(AppContext.BaseDirectory, $"video-{height}-{Guid.NewGuid():N}.mp4");
        Console.WriteLine(path);
        using (var movie = output.Movie = new Mp4Writer(path, (int)extent.width, (int)height, 60, config))
        {
            int[] pcm = new int[8192];
            using var sink = loopback ? new Receiver() : null;
            if (sink != null)
            {
                var live = output.Live = new CaptureSession("Capture", sink.Destination, () => { });
                if (split) output.StreamFrames = frames / 2;
                live.Completion = Task.Factory.StartNew(() => live.Run(pipeline), TaskCreationOptions.LongRunning);
                Check(SpinWait.SpinUntil(() => live.NeedsKey || live.Completion.IsCompleted, 5000) && live.NeedsKey,
                    "RTMP session did not start");
            }
            long allocated = 0;
            for (int i = 0; i < frames; i++)
            {
                // A 44.1 kHz guest delivering 735 stereo samples per video frame.
                int start = i * 735;
                for (int j = start; j < start + 735; j++)
                {
                    double phase = (j % 44100) * Math.Tau / 44100;
                    pcm[j & 8191] = (ushort)(short)(9800 * Math.Sin(440 * phase)) |
                        ((int)(6500 * Math.Sin(660 * phase)) << 16);
                }
                pipeline.Audio(pcm, start, start + 735, 44100, 0, 1f / 32768);
                api.vkResetCommandPool(pool, 0);
                api.vkBeginCommandBuffer(cmd, VkCommandBufferUsageFlags.OneTimeSubmit);
                var barrier = new VkImageMemoryBarrier2
                {
                    image = source, oldLayout = VkImageLayout.Undefined, newLayout = VkImageLayout.TransferDstOptimal,
                    srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                    dstAccessMask = VkAccessFlags2.TransferWrite, dstStageMask = VkPipelineStageFlags2.AllTransfer,
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1)
                };
                var dep = new VkDependencyInfo { imageMemoryBarrierCount = 1, pImageMemoryBarriers = &barrier };
                api.vkCmdPipelineBarrier2(cmd, &dep);
                var color = new VkClearColorValue((i % 180) / 180f, 0.1f, 1f - (i % 180) / 180f, 1f);
                api.vkCmdClearColorImage(cmd, source, VkImageLayout.TransferDstOptimal, &color, 1, &barrier.subresourceRange);
                long before = GC.GetAllocatedBytesForCurrentThread();
                Check(capture.TryCapture(cmd, source, false, i * 800, VkImageLayout.TransferDstOptimal), "record");
                Check(!encoder.Record(cmd, source, extent, ci.format, false, 0, false), "overwrote busy encoder");
                Check(api.vkEndCommandBuffer(cmd) == VkResult.Success, "end commands");
                var command = new VkCommandBufferSubmitInfo { commandBuffer = cmd };
                var submit = new VkSubmitInfo2 { commandBufferInfoCount = 1, pCommandBufferInfos = &command };
                var signal = new VkSemaphoreSubmitInfo
                {
                    semaphore = timeline, value = (ulong)i + 1, stageMask = VkPipelineStageFlags2.AllCommands
                };
                if ((i & 1) == 0)
                {
                    submit.signalSemaphoreInfoCount = 1;
                    submit.pSignalSemaphoreInfos = &signal;
                }
                Check(capture.Submit(api, queue, submit, VkFence.Null) == VkResult.Success, "submit");
                if (i >= 30) allocated += GC.GetAllocatedBytesForCurrentThread() - before;
                // This test reuses a single offscreen image and command pool.
                // Stop immediately after the final submit to exercise the drain.
                if (i == frames - 1) break;
                long timeout = Environment.TickCount64 + 5000;
                while (encoder.Busy)
                {
                    if (pipeline.Completion.IsCompleted) pipeline.Completion.GetAwaiter().GetResult();
                    Check(Environment.TickCount64 < timeout, "Timed out waiting for encoder");
                    Thread.Yield();
                }
            }
            pipeline.Stop();
            pipeline.Completion.GetAwaiter().GetResult();
            Check(encoder.Dropped == frames, "Drop count");
            Check(allocated == 0, $"Capture allocated {allocated} bytes on the submit thread after warm-up");
            Console.WriteLine($"Counted {encoder.Dropped} busy drops. Zero managed bytes on the warmed-up submission path.");
            Check(output.Video == frames && output.Audio == (frames * 800 + 1023) / 1024, "Incomplete capture");
            if (output.Live != null)
            {
                if (!split) output.Live.Stop();
                Check(output.Live.Completion.Wait(5000), "RTMP session did not stop");
                int sent = split ? frames / 2 : frames;
                sink!.Verify(sent, (sent * 800 + 1023) / 1024);
                Console.WriteLine($"Verified RTMP session with {sent} frames.");
            }
        }
        MovieCheck.Verify(path, frames, output.Audio);
        Console.WriteLine($"Verified {frames} H.264 frames and {output.Audio} AAC units, duration difference {output.Audio * 1024 - frames * 800} samples.");
    }
    finally
    {
        output.Live?.Stop();
        pipeline.Stop();
        try { pipeline.Completion.GetAwaiter().GetResult(); }
        finally { api.vkDeviceWaitIdle(); }
        api.vkDestroySemaphore(timeline);
        api.vkDestroyCommandPool(pool);
        api.vkDestroyImage(source);
        api.vkFreeMemory(memory);
    }
}
