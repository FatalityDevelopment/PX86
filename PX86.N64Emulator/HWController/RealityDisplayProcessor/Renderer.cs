using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.N64Emulator.HWController
{
    // Owns Vulkan resources, not the PX86 window. Calls run on the emulation
    // thread; Resize only records the window thread's notification.
    public sealed unsafe partial class RDPVulkan : IDisposable
    {
        private readonly PX86.VulkanCapture gameplayCapture = new();
        private readonly GraphicsSystem graphics;
        private readonly VI vi;
        private readonly DPC dpc;
        private readonly MI mi;
        private VkInstance instance;
        private VkInstanceApi instanceApi = null!;
        private VkPhysicalDevice physicalDevice;
        private VkSurfaceKHR surface;
        private VkDevice device;
        private VkDeviceApi api = null!;
        private VkQueue queue;
        private uint queueFamily;
        // Command slots: the GPU runs up to CommandSlots submissions behind the
        // emulation thread. A slot is reused (and its staging operations
        // rewritten) only after its fence signals.
        private const int CommandSlots = 16;
        private readonly VkCommandPool[] commandPools = new VkCommandPool[CommandSlots];
        private readonly VkCommandBuffer[] commandBuffers = new VkCommandBuffer[CommandSlots];
        private readonly VkFence[] fences = new VkFence[CommandSlots];
        // Only a slot with a submitted command buffer needs a reuse fence wait.
        private readonly bool[] submittedSlots = new bool[CommandSlots];
        private readonly VkSemaphore[] acquireSemaphores = new VkSemaphore[CommandSlots];
        private int slot;
        // The fence of the newest submission; it also covers every earlier one.
        private VkFence lastFence;
        // The current slot's objects (SelectSlot).
        private VkCommandPool commandPool;
        private VkCommandBuffer command;
        private VkFence frameFence;
        private VkSemaphore acquireSemaphore;
        // GPU timestamps measure actual RDP execution, separately from CPU fence waits.
        // Each existing fenced slot owns four ordered GPU timestamps; no new waits or polling.
        // Query 0 = batch start; 1 = uploads complete; 2 = draw/load passes complete;
        // 3 = GPU-local writeback complete. The timestamps are collected after the
        // existing slot/full-sync fences; profiling does not schedule guest events.
        private const uint RdpGpuBatchTimestamps = 4;
        // Low-frequency dispatch samples identify whether load, enhanced,
        // native, or fill work dominates the existing draw/load GPU timer.
        // These timestamps are recorded only every 32nd measured RDP batch.
        // A batch exceeding the bounded query capacity is not reported.
        private const int RdpGpuProfileMaxDispatches = 128;
        private const uint RdpGpuTimestampsPerSlot = RdpGpuBatchTimestamps + RdpGpuProfileMaxDispatches * 2u;
        private const byte ProfileLoad = 1, ProfileEnhanced = 2, ProfileNative = 3, ProfileFill = 4;
        private readonly byte[] rdpGpuProfileKinds = new byte[CommandSlots * RdpGpuProfileMaxDispatches];
        private readonly int[] rdpGpuProfileCounts = new int[CommandSlots];
        private int rdpGpuProfileCounter;
        private VkQueryPool rdpGpuQueries;
        private double rdpGpuNsPerTick;
        private ulong rdpGpuTimestampMask;
        private readonly bool[] rdpGpuTimed = new bool[CommandSlots];
        private int lastSubmittedSlot = -1;
        // Deferred full sync (asynchronous batches only): the guest learns that the RDP
        // finished from MI.DP, so a SyncFull submits without blocking the emulation
        // thread and DP is raised once the GPU has finished the synced batch, as the
        // hardware raises it when the RDP finishes. Each slot's submissions are
        // numbered: a slot that was resubmitted has completed its synced batch.
        private readonly ulong[] slotSequence = new ulong[CommandSlots];
        private ulong submitSequence;
        private bool syncPending;
        private int syncSlot;
        private ulong syncSequence;
        private long syncAge;
        // Emulated CPU cycles between a full sync and its DP interrupt. DP is raised at
        // exactly this emulated time (the thread blocks on the GPU there if needed) and
        // never earlier or later depending on how fast the host GPU finishes: raising it
        // when the fence signals made emulated time depend on host GPU speed, so heavy
        // or upscaled scenes looked like a slow RDP and games dropped frames (GoldenEye's
        // intro fell to 30-40 FPS at 60 VBS). 0 raises DP at the sync itself, as the
        // renderer always did before; the emulation thread runs far ahead of real time,
        // so a small emulated delay would buy almost no GPU overlap anyway.
        private static readonly long SyncMaximumCycles =
            long.TryParse(Environment.GetEnvironmentVariable("PX86_N64_SYNC_DEFER"), out long defer) ? Math.Max(defer, 0) : 0; // DIAG override
        public bool SyncPending => syncPending;
        // Reserve a little space so a long display list can be decoded in
        // batches without submitting or fence-waiting on every DPC_END write.
        private const int SubmitThreshold = DPC.MaximumOperations - 512;
        // An asynchronous batch (frozen inputs, diff writeback) needs no CPU wait, so submit
        // one once this many operations are queued: the GPU then draws while the RSP is still
        // producing the frame, instead of receiving the whole frame at its full sync.
        private static readonly int EarlySubmitThreshold =
            int.TryParse(Environment.GetEnvironmentVariable("PX86_N64_EARLY_SUBMIT"), out int early) ? early : 128; // DIAG override
        private VkSwapchainKHR swapchain;
        private VkImage[] images = [];
        private VkSemaphore[] presentSemaphores = [];
        private int width, height;
        private int surfaceRevision;
        private int swapchainRevision = -1;
        private bool initialized, active, disposed;
        // Presentation size is independent of emulated video resolution.
        private int graphicsMode;
        // renderScale is the number of storage slots per native pixel;
        // renderFactor is the actual subpixel lattice spacing. Fractional
        // pixel-count scales keep their requested pixel dimensions.
        private int renderScale = 1;
        private int requestedRenderScale = 1;
        private float renderFactor = 1f;
        private float requestedRenderFactor = 1f;

        public void SetRenderSize(string? value)
        {
            float factor = 1f;
            if (!string.IsNullOrEmpty(value))
            {
                if (value.Contains("x Pixels", StringComparison.Ordinal) &&
                    int.TryParse(value.AsSpan(0, 1), out int pixels))
                    factor = MathF.Sqrt(pixels);
                else if (value.StartsWith("HD (", StringComparison.Ordinal))
                    factor = 720f / GetOutputResolution().Height;
                else if (value.StartsWith("FHD (", StringComparison.Ordinal))
                    factor = 1080f / GetOutputResolution().Height;
                else if (value.StartsWith("QHD (", StringComparison.Ordinal))
                    factor = 1440f / GetOutputResolution().Height;
                else if (value.StartsWith("UHD (", StringComparison.Ordinal))
                    factor = 2160f / GetOutputResolution().Height;
                else if (value[0] >= '2' && value[0] <= '8')
                    factor = value[0] - '0';
            }
            factor = Math.Clamp(factor, 1f, 9f);
            int slots = (int)MathF.Ceiling(factor);
            Volatile.Write(ref requestedRenderFactor, factor);
            Volatile.Write(ref requestedRenderScale, slots);
            if (!initialized)
            {
                renderFactor = factor;
                renderScale = slots;
            }
        }

        private int outputHalfScale;

        public void SetGraphicsMode(string? value)
        {
            int mode = value switch
            {
                "Bilinear" or "Smooth" => 1,
                "Sharp Bilinear" => 2,
                "Bicubic (Mitchell)" => 3,
                "Bicubic (Catmull-Rom)" => 4,
                "Lanczos 2" => 5,
                "Lanczos 3" => 6,
                "Edge-Aware" => 7,
                "Adaptive Sharpen" => 8,
                _ => 0
            };
            Volatile.Write(ref graphicsMode, mode);
        }

        public void SetOutputSize(string? value)
        {
            int halfScale = 0;
            if (!string.IsNullOrEmpty(value) && value != "Fit to Window")
            {
                halfScale = 2;
                int start = value.LastIndexOf('(');
                int end = value.LastIndexOf('x');
                if (start >= 0 && end > start)
                {
                    if (float.TryParse(value.AsSpan(start + 1, end - start - 1),
                        System.Globalization.NumberStyles.AllowDecimalPoint,
                        System.Globalization.CultureInfo.InvariantCulture, out float factor) &&
                        factor >= 1f && factor <= 40f && factor * 2 == (int)(factor * 2))
                        halfScale = (int)(factor * 2);
                    else
                        halfScale = 0;
                }
            }
            Volatile.Write(ref outputHalfScale, halfScale);
        }


        public string ErrorContext = string.Empty;
        public ulong PresentedFrames;
        internal ulong FullSyncs { get; private set; }
        private ScanoutPacer pacer;
        // Counts decoded RDP drawing batches targeting the VI scanout buffer.
        // A batch can contain many triangles; the emulator counts at most one
        // new displayed frame per VI retrace, not one frame per draw command.
        public ulong ScanoutWrites;

        public (int Width, int Height) GetOutputResolution()
        {
            uint stepX = scanoutStepX;
            uint stepY = scanoutStepY;
            int sourceWidth = (int)Math.Max(1, (long)scanoutWidth * (stepX == 0 ? 1024 : stepX) / 1024);
            int sourceHeight = (int)Math.Max(1, (long)scanoutHeight * (stepY == 0 ? 1024 : stepY) / 1024);
            if (scanoutWidth <= 1 || scanoutHeight <= 1)
                return (320, 240);
            return (sourceWidth, sourceHeight);
        }

        public RDPVulkan(GraphicsSystem graphics, VI vi, DPC dpc, MI mi)
        {
            this.graphics = graphics;
            this.vi = vi;
            this.dpc = dpc;
            this.mi = mi;
        }

        public int Init()
        {
            if (initialized)
                return 0;
            if (disposed)
            {
                ErrorContext = "N64 Vulkan renderer has been disposed.";
                return -2;
            }

            VkResult result = vkInitialize();
            if (result != VkResult.Success)
                ErrorContext = $"N64 Vulkan loader initialization failed: {result}.";
            else if (CreateInstance() == 0 && CreateDevice() == 0 &&
                     CreateCommands() == 0 && ImportRDRAM() == 0 &&
                     CreateRDPBuffers() == 0 && CreateOutputImage() == 0 && CreateEnhancedImage() == 0 && CreateVIPipeline() == 0 && InitializeUpscaling() == 0)
            {
                initialized = true;
                InitializeRdpGpuTimestamps();
                return 0;
            }

            Dispose();
            return -2;
        }

        // PX86 must suspend its UI presentation before handing over the surface.
        public int ResetGraphics(string renderSize)
        {
            if (!initialized || active || disposed)
                return -2;

            // The renderer survives Stop(). Reset both its scanout state and
            // persistent Vulkan images before starting a different cartridge.
            scanoutWidth = 320;
            scanoutHeight = 240;
            scanoutStepX = scanoutStepY = 1024;
            pacer = default;
            lastFieldStart = 0;
            coverageInitialized = false;
            syncPending = false;
            ScanoutWrites = 0;
            SetRenderSize(renderSize);
            return ReconfigureRenderSize();
        }

        public int Activate()
        {
            if (!initialized || disposed)
            {
                if (ErrorContext.Length == 0)
                    ErrorContext = disposed ? "N64 Vulkan renderer has been disposed." :
                        "N64 Vulkan renderer has not been initialized.";
                return -2;
            }

            if (active)
                return 0;
            if (CreateSwapchain() < 0)
                return -2;

            graphics.LinkResize(Resize);
            active = true;
            PresentedFrames = 0;
            FullSyncs = 0;
            return 0;
        }

        public void Resize()
        {
            Interlocked.Increment(ref surfaceRevision);
        }

        // Decode each available DPC DMA range in order. Submit accumulated
        // drawing operations at full-sync, the capacity threshold, or VI
        // presentation; DPC_END alone does not imply an RDP completion.
        public int ExecuteRDP(SessionRecorder? sRec = null, bool sRecLoopMode = false, bool sRecAllowInts = true)
        {
            if (!active || !dpc.SubmissionPending)
                return 0;

            bool fullSync = false;
            uint scanout = vi.Registers[VI.Origin] & 0x00fffff8u;
            while (true)
            {
                int decoded = dpc.OperationCount;
                bool metrics = SystemMetrics.Enabled;
                long decodeStart = metrics ? FastClock.Now() : 0;
                int prepared = dpc.Prepare(out uint completedAddress, out bool sync, sRec, sRecLoopMode, sRecAllowInts);
                if (metrics)
                    SystemMetrics.Update(ref SystemMetrics.RdpDecode, -1, FastClock.Now() - decodeStart);
                if (prepared < 0)
                {
                    ErrorContext = dpc.Error;
                    return prepared;
                }
                // Count drawing into the framebuffer VI currently scans; drawing
                // into a backbuffer is counted when VI switches to that buffer.
                for (int i = decoded; i < dpc.OperationCount; i++)
                {
                    ref DPC.DrawOperation op = ref dpc.Operations[i];
                    if (op.Kind == DPC.OperationLoad || (op.Address & 0x00fffff8u) != scanout)
                        continue;
                    ScanoutWrites++;
                    break;
                }
                dpc.Complete(completedAddress);
                fullSync |= sync;
                if (sync)
                    break;
                if (prepared == 0)
                {
                    if (!dpc.SubmissionPending)
                        break;
                    continue;
                }
                // A batch can write guest RDRAM and read guest texture data. An
                // asynchronous batch froze its inputs and writes back only what it
                // drew, so the CPU/RSP run on; the full sync waits for all of them.
                if (SubmitRDP(false) < 0)
                    return -2;
            }

            // DPC_END is a DMA pointer update, not a mandatory GPU completion.
            // Preserve the renderer's batching: the guest-visible completion
            // point is SyncFull; overflow also requires a finished GPU batch
            // before its operation slot can be reused. Present flushes any
            // remaining operations on the existing VI path.
            if (fullSync)
            {
                // An earlier deferred sync still outstanding completes first.
                diagFenceSite = 2; // DIAG
                if (syncPending && CompleteSync(true) < 0)
                    return -2;
                if (SubmitRDP(!asyncRdp || SyncMaximumCycles == 0) < 0)
                    return -2;
                FullSyncs++;
                pacer.FullSync(vi.Frames + vi.Registers[VI.Current] / (double)((vi.Registers[VI.VSync] & 1023) + 1));
                if (!asyncRdp || SyncMaximumCycles == 0 || lastFence == VkFence.Null || lastSubmittedSlot < 0 || !submittedSlots[lastSubmittedSlot])
                    mi.Pending |= MI.DP;
                else
                {
                    syncPending = true;
                    syncSlot = lastSubmittedSlot;
                    syncSequence = slotSequence[syncSlot];
                    syncAge = 0;
                }
            }
            else if (dpc.OperationCount >= (asyncRdp ? EarlySubmitThreshold : SubmitThreshold) && SubmitRDP(false) < 0)
                return -2;
            return 0;
        }

        // Called by the main loop with the CPU cycles since the last call while a
        // full sync is deferred: raises DP once SyncMaximumCycles of emulated time have
        // passed, waiting for the synced batch's fence then if it has not signalled.
        // The fence is not polled earlier: DP timing must not depend on the host GPU.
        private int diagFenceSite; // DIAG: which caller waited (see Diagnostics.NoteFence)
        private static readonly bool DiagNoPresent = Environment.GetEnvironmentVariable("PX86_N64_NOPRESENT") == "1";
        public int PollSync(long cpuCycles)
        {
            syncAge += cpuCycles;
            if (syncAge < SyncMaximumCycles)
                return 0;
            diagFenceSite = 1; // DIAG
            return CompleteSync(true);
        }

        private int CompleteSync(bool block)
        {
            bool done = !submittedSlots[syncSlot] || slotSequence[syncSlot] != syncSequence;
            if (!done)
            {
                VkResult status = api.vkGetFenceStatus(fences[syncSlot]);
                if (status == VkResult.Success)
                    done = true;
                else if (status != VkResult.NotReady)
                {
                    ErrorContext = $"N64 RDP GPU execution failed: {status}.";
                    return -2;
                }
            }
            if (!done && block)
            {
                bool measureFence = SystemMetrics.Enabled;
                long fenceStart = measureFence ? FastClock.Now() : 0;
                VkResult result = api.vkWaitForFences(fences[syncSlot], true, ulong.MaxValue);
                if (measureFence)
                {
                    SystemMetrics.Update(ref SystemMetrics.RdpFence, -1, FastClock.Now() - fenceStart);
                    Diagnostics.NoteFence(diagFenceSite, FastClock.Now() - fenceStart); // DIAG
                }
                if (result != VkResult.Success)
                {
                    ErrorContext = $"N64 RDP GPU execution failed: {result}.";
                    return -2;
                }
                done = true;
            }
            if (done)
            {
                syncPending = false;
                mi.Pending |= MI.DP;
            }
            return 0;
        }

        // Submits the accumulated operations. With wait (a full sync or a present: the
        // guest sees the RDP's results) it returns once the GPU has finished everything
        // submitted; so does every synchronous batch (no GPU-local RDRAM, or inputs too
        // large to freeze).
        private int SubmitRDP(bool wait)
        {
            if (dpc.OperationCount != 0)
            {
                if (BeginCommands() < 0)
                    return -2;
                RecordRDP();
                if (SubmitCommands(null, null) < 0)
                    return -2;
            }
            if (lastFence == VkFence.Null)
                return 0;
            if (!wait && asyncRdp && !lastBatchSync)
                return 0;
            bool measureFence = SystemMetrics.Enabled;
            long fenceStart = measureFence ? FastClock.Now() : 0;
            VkResult result = api.vkWaitForFences(lastFence, true, ulong.MaxValue);
            if (measureFence)
            {
                SystemMetrics.Update(ref SystemMetrics.RdpFence, -1, FastClock.Now() - fenceStart);
                Diagnostics.NoteFence(wait ? (diagFenceSite == 5 ? 5 : 3) : 4, FastClock.Now() - fenceStart); // DIAG
            }
            diagFenceSite = 0; // DIAG
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 RDP GPU execution failed: {result}.";
                return -2;
            }
            if (lastSubmittedSlot >= 0)
                HarvestRdpGpuTimestamp(lastSubmittedSlot);
            // Everything submitted has finished, a deferred full sync included.
            if (syncPending)
            {
                syncPending = false;
                mi.Pending |= MI.DP;
            }
            return 0;
        }

        // A live load replaces shared RDRAM. Retire queued writes before the CPU
        // restores it, and never deliver the old timeline's DP interrupt afterwards.
        internal bool PrepareStateRestore()
        {
            if (lastFence != VkFence.Null && api.vkWaitForFences(lastFence, true, ulong.MaxValue) != VkResult.Success)
                return false;
            syncPending = false;
            pacer = default;
            return true;
        }

        private void InitializeRdpGpuTimestamps()
        {
            instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, out uint familyCount);
            var families = new VkQueueFamilyProperties[familyCount];
            instanceApi.vkGetPhysicalDeviceQueueFamilyProperties(physicalDevice, families);
            uint validBits = queueFamily < familyCount ? families[queueFamily].timestampValidBits : 0u;
            float period = instanceApi.vkGetPhysicalDeviceProperties(physicalDevice).limits.timestampPeriod;
            if (validBits == 0u || period <= 0f)
                return;
            var queryInfo = new VkQueryPoolCreateInfo
            {
                queryType = VkQueryType.Timestamp,
                queryCount = RdpGpuTimestampsPerSlot * CommandSlots
            };
            if (api.vkCreateQueryPool(in queryInfo, out rdpGpuQueries) != VkResult.Success)
                return;
            rdpGpuNsPerTick = period;
            rdpGpuTimestampMask = validBits >= 64u ? ulong.MaxValue : (1ul << (int)validBits) - 1ul;
            SystemMetrics.RdpGpuTimestampAvailable = true;
        }

        private void HarvestRdpGpuTimestamp(int completedSlot)
        {
            if (!rdpGpuTimed[completedSlot] || rdpGpuQueries == VkQueryPool.Null)
                return;
            rdpGpuTimed[completedSlot] = false;
            ulong* timestamps = stackalloc ulong[(int)RdpGpuBatchTimestamps];
            VkResult result = api.vkGetQueryPoolResults(rdpGpuQueries,
                (uint)completedSlot * RdpGpuTimestampsPerSlot, RdpGpuBatchTimestamps,
                (nuint)(RdpGpuBatchTimestamps * sizeof(ulong)), timestamps, sizeof(ulong), VkQueryResultFlags.Bit64);
            if (result != VkResult.Success)
                return;
            // Query values may wrap on adapters with fewer than 64 valid bits.
            // Reject implausible batch durations rather than poisoning a metrics window.
            double nsPerTick = rdpGpuNsPerTick;
            ulong upload = (timestamps[1] - timestamps[0]) & rdpGpuTimestampMask;
            ulong draw = (timestamps[2] - timestamps[1]) & rdpGpuTimestampMask;
            ulong writeback = (timestamps[3] - timestamps[2]) & rdpGpuTimestampMask;
            double uploadNs = upload * nsPerTick;
            double drawNs = draw * nsPerTick;
            double writebackNs = writeback * nsPerTick;
            double totalNs = uploadNs + drawNs + writebackNs;
            // Long stalls are precisely the cases a GPU profiler must retain.
            // Reject only implausibly large wrapped-query intervals.
            if (totalNs <= 0 || totalNs > 10_000_000_000.0)
                return;
            double toTicks = FastClock.Frequency / 1_000_000_000.0;
            SystemMetrics.Update(ref SystemMetrics.RdpGpuExecution, -1, (long)(totalNs * toTicks));
            SystemMetrics.Update(ref SystemMetrics.RdpGpuUpload, -1, (long)(uploadNs * toTicks));
            SystemMetrics.Update(ref SystemMetrics.RdpGpuDraw, -1, (long)(drawNs * toTicks));
            SystemMetrics.Update(ref SystemMetrics.RdpGpuWriteback, -1, (long)(writebackNs * toTicks));

            int sampleCount = rdpGpuProfileCounts[completedSlot];
            rdpGpuProfileCounts[completedSlot] = 0;
            if (sampleCount == 0)
                return;
            ulong* samples = stackalloc ulong[RdpGpuProfileMaxDispatches * 2];
            uint sampleQueries = (uint)(sampleCount * 2);
            result = api.vkGetQueryPoolResults(rdpGpuQueries,
                (uint)completedSlot * RdpGpuTimestampsPerSlot + RdpGpuBatchTimestamps,
                sampleQueries, (nuint)(sampleQueries * sizeof(ulong)), samples,
                sizeof(ulong), VkQueryResultFlags.Bit64);
            if (result != VkResult.Success)
                return;
            for (int i = 0; i < sampleCount; i++)
            {
                ulong ticks = (samples[i * 2 + 1] - samples[i * 2]) & rdpGpuTimestampMask;
                double ns = ticks * nsPerTick;
                if (ns <= 0.0 || ns > 10_000_000_000.0)
                    continue;
                long elapsed = (long)(ns * toTicks);
                Diagnostics.NoteDispatch(ns, rdpGpuProfileKinds[completedSlot * RdpGpuProfileMaxDispatches + i],
                    DiagDispatchInfo[completedSlot * RdpGpuProfileMaxDispatches + i]); // DIAG
                switch (rdpGpuProfileKinds[completedSlot * RdpGpuProfileMaxDispatches + i])
                {
                    case ProfileLoad: SystemMetrics.Update(ref SystemMetrics.RdpGpuLoadSample, -1, elapsed); break;
                    case ProfileEnhanced: SystemMetrics.Update(ref SystemMetrics.RdpGpuEnhancedSample, -1, elapsed); break;
                    case ProfileNative: SystemMetrics.Update(ref SystemMetrics.RdpGpuNativeSample, -1, elapsed); break;
                    case ProfileFill: SystemMetrics.Update(ref SystemMetrics.RdpGpuFillSample, -1, elapsed); break;
                }
                SystemMetrics.RdpGpuSampledDispatches++;
            }
            SystemMetrics.RdpGpuSampledBatches++;
        }

        private void SelectSlot(int index)
        {
            slot = index;
            commandPool = commandPools[index];
            command = commandBuffers[index];
            frameFence = fences[index];
            acquireSemaphore = acquireSemaphores[index];
        }

        private int BeginCommands()
        {
            VkResult result = api.vkResetCommandPool(commandPool, VkCommandPoolResetFlags.None);
            if (result == VkResult.Success)
                result = api.vkBeginCommandBuffer(command, VkCommandBufferUsageFlags.OneTimeSubmit);
            if (result == VkResult.Success)
                return 0;
            ErrorContext = $"N64 Vulkan command recording failed: {result}.";
            return -2;
        }

        // Submits the current slot and moves to the next, waiting for that
        // slot's previous submission before DPC decodes into its staging.
        private int SubmitCommands(VkSemaphoreSubmitInfo* wait, VkSemaphoreSubmitInfo* signal)
        {
            bool measureSubmit = SystemMetrics.Enabled;
            long submitStart = measureSubmit ? FastClock.Now() : 0;
            VkResult result = api.vkEndCommandBuffer(command);
            if (result == VkResult.Success)
                result = api.vkResetFences(frameFence);
            if (result == VkResult.Success)
            {
                var commands = new VkCommandBufferSubmitInfo { commandBuffer = command };
                var submit = new VkSubmitInfo2
                {
                    waitSemaphoreInfoCount = wait == null ? 0u : 1u, pWaitSemaphoreInfos = wait,
                    commandBufferInfoCount = 1, pCommandBufferInfos = &commands,
                    signalSemaphoreInfoCount = signal == null ? 0u : 1u, pSignalSemaphoreInfos = signal
                };
                result = gameplayCapture.Submit(api, queue, submit, frameFence);
            }
            if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan submission failed: {result}.";
                return -2;
            }
            if (measureSubmit)
                SystemMetrics.Update(ref SystemMetrics.RdpSubmit, -1, FastClock.Now() - submitStart);
            lastFence = frameFence;
            lastSubmittedSlot = slot;
            submittedSlots[slot] = true;
            slotSequence[slot] = ++submitSequence;
            SelectSlot((slot + 1) % CommandSlots);
            if (submittedSlots[slot])
            {
                bool measureSlot = SystemMetrics.Enabled;
                long slotStart = measureSlot ? FastClock.Now() : 0;
                result = api.vkWaitForFences(frameFence, true, ulong.MaxValue);
                if (measureSlot)
                    SystemMetrics.Update(ref SystemMetrics.RdpSlot, -1, FastClock.Now() - slotStart);
                if (result != VkResult.Success)
                {
                    ErrorContext = $"N64 Vulkan command slot wait failed: {result}.";
                    return -2;
                }
                submittedSlots[slot] = false;
                HarvestRdpGpuTimestamp(slot);
            }

            dpc.Operations = (DPC.DrawOperation*)(stagingMapped + SlotBytes * (ulong)slot);
            dpc.OperationCount = 0;
            return 0;
        }

        // A missing swapchain image can skip host output, but must still flush
        // this retrace's draws with the same guest inputs and writeback rules.
        private int FlushWithoutPresent()
        {
            pacer = default;
            return dpc.OperationCount == 0 ? 0 : SubmitRDP(!asyncRdp);
        }

        // Video scanout uses the latest RDP output in queue order: operations
        // not yet submitted are recorded ahead of the VI pass.
        public int Present()
        {
            if (!active)
                return 0;

            if ((renderScale != Volatile.Read(ref requestedRenderScale) ||
                renderFactor != Volatile.Read(ref requestedRenderFactor)) && ReconfigureRenderSize() < 0)
                return -2;

            if (swapchainRevision != Volatile.Read(ref surfaceRevision) || swapchain == VkSwapchainKHR.Null)
            {
                VkResult idle = api.vkDeviceWaitIdle();
                if (idle != VkResult.Success)
                {
                    ErrorContext = $"N64 Vulkan resize wait failed: {idle}.";
                    return -2;
                }
                int resized = CreateSwapchain();
                if (resized != 0)
                    return resized < 0 ? -2 : FlushWithoutPresent();
            }

            // DIAG: PX86_N64_NOPRESENT=1 skips VI scanout and presentation (RDP batches still
            // run), to measure emulation speed beyond the display's refresh rate.
            if (DiagNoPresent)
                return FlushWithoutPresent();
            VkResult acquired = api.vkAcquireNextImageKHR(swapchain, 0, acquireSemaphore, VkFence.Null, out uint imageIndex);
            if (acquired == VkResult.ErrorOutOfDateKHR)
            {
                Interlocked.Increment(ref surfaceRevision);
                return FlushWithoutPresent();
            }
            if (acquired is VkResult.NotReady or VkResult.Timeout)
                return FlushWithoutPresent();
            if (acquired is not (VkResult.Success or VkResult.SuboptimalKHR))
            {
                ErrorContext = $"N64 Vulkan image acquisition failed: {acquired}.";
                return -2;
            }
            if (acquired == VkResult.SuboptimalKHR)
                Interlocked.Increment(ref surfaceRevision);

            if (BeginCommands() < 0)
                return -2;
            // Presentation also flushes pending RDP operations. Unlike a VI-only
            // scanout, those operations can overwrite guest CPU-visible RDRAM.
            bool containsRdp = dpc.OperationCount != 0;
            RecordRDP();
            bool previous = pacer.PresentPrevious(vi.Frames, vi.Registers[VI.Origin] & 0x00fffff8u,
                ScanoutWrites, (vi.Registers[VI.Control] & 0x40) == 0);
            // RecordVI orders its write after prior transfer reads. This lets
            // the same image hold one early scanout without a copy or CPU wait.
            if (!previous)
                RecordVI();
            RecordPresentation(imageIndex);
            if (previous)
                RecordVI();

            var wait = new VkSemaphoreSubmitInfo
            {
                semaphore = acquireSemaphore,
                stageMask = VkPipelineStageFlags2.AllTransfer
            };
            var signal = new VkSemaphoreSubmitInfo
            {
                semaphore = presentSemaphores[imageIndex],
                stageMask = VkPipelineStageFlags2.AllCommands
            };
            if (SubmitCommands(&wait, &signal) < 0)
                return -2;

            VkResult result = api.vkQueuePresentKHR(queue, presentSemaphores[imageIndex], swapchain, imageIndex);
            if (result is VkResult.ErrorOutOfDateKHR or VkResult.SuboptimalKHR)
                Interlocked.Increment(ref surfaceRevision);
            else if (result != VkResult.Success)
            {
                ErrorContext = $"N64 Vulkan presentation failed: {result}.";
                return -2;
            }
            DiagWriteFrameDump(); // DIAG
            if (result is VkResult.Success or VkResult.SuboptimalKHR)
                PresentedFrames++;
            // A synchronous batch's RDRAM writeback must complete before the next
            // CPU/RSP slice can write memory. An asynchronous batch froze its inputs
            // and writes back only the words it drew (CPU writes made meanwhile
            // survive), so the emulation thread runs on while the GPU draws; the
            // next full sync, overflow or capture waits for it. VI-only
            // presentations need no RDRAM write barrier.
            diagFenceSite = 5; // DIAG
            if (containsRdp && SubmitRDP(!asyncRdp) < 0)
                return -2;
            return 0;
        }

        public int Stop()
        {
            if (!active)
                return 0;

            active = false;
            graphics.LinkResize(null);
            VkResult result = api.vkDeviceWaitIdle();
            DestroySwapchain();
            if (result == VkResult.Success)
                return 0;

            ErrorContext = $"N64 Vulkan stop wait failed: {result}.";
            return -2;
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            if (active)
                graphics.LinkResize(null);
            active = false;

            if (device != VkDevice.Null)
            {
                api.vkDeviceWaitIdle();
                DestroySwapchain();
                ReleaseGPU();
                for (int i = 0; i < CommandSlots; i++)
                {
                    if (fences[i] != VkFence.Null) api.vkDestroyFence(fences[i]);
                    if (acquireSemaphores[i] != VkSemaphore.Null) api.vkDestroySemaphore(acquireSemaphores[i]);
                    if (commandPools[i] != VkCommandPool.Null) api.vkDestroyCommandPool(commandPools[i]);
                }
                gameplayCapture.Dispose();
                api.vkDestroyDevice();
                device = VkDevice.Null;
            }
            if (instance != VkInstance.Null)
            {
                if (surface != VkSurfaceKHR.Null) instanceApi.vkDestroySurfaceKHR(surface);
                instanceApi.vkDestroyInstance();
                instance = VkInstance.Null;
                surface = VkSurfaceKHR.Null;
            }
        }
    }
}
