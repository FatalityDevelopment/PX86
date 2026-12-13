using System.Diagnostics;
using PX86.XBOXEmulator.HWController;
using Vortice.Vulkan;
using static Vortice.Vulkan.Vulkan;

namespace PX86.XBOXEmulator.GPU
{
    public sealed unsafe partial class XboxVulkan : IDisposable
    {
        private const int FrameCount = 2;
        private readonly GraphicsSystem graphics;
        private readonly NV2A gpu;
        private readonly AutoResetEvent signal = new(false);
        private readonly ManualResetEventSlim ready = new(false), completed = new(false);
        private Thread worker = null!;
        private volatile bool running;
        private volatile bool dirty;
        private bool presentationActive; // worker-owned presentation state
        private int result, command;
        private readonly int[] queued = new int[FrameCount];
        private readonly NV2A.Scanout[] queuedFrames = new NV2A.Scanout[FrameCount];
        // Decoded batches handed off before each captured field; the worker
        // presents a field after exactly those batches, never before or after later ones.
        private readonly ulong[] queuedSequence = new ulong[FrameCount];
        private int producer, consumer;
        private ulong lastScanout;
        private int startupClear; // 0=pending, 1=queued, 2=presented
        internal ulong DroppedFrames { get; private set; }
        internal void BeginPresentation() => Volatile.Write(ref startupClear, 0);
        private long kelvinDrawCount;
        private long renderingScopes, surfaceBatchCount, colorImports, colorResolves, depthImports, depthResolves, drawDataBytes;
        private long fifoTicks, prepareTicks, recordTicks, retireTicks, publishTicks;
        private long priorDraws, priorBatches, priorDrawData, priorRetireTicks, priorPublishTicks;
        private long priorScopes, priorColorImports, priorColorResolves, priorDepthImports, priorDepthResolves;
        private long priorFifoTicks, priorPrepareTicks, priorRecordTicks;
        private long reuseWaitTicks, guestWaitTicks, priorReuseWaitTicks, priorGuestWaitTicks;
        private readonly long[] barrierMethodTicks = new long[0x200C / 4 + 1];
        private static long Delta(ref long counter, ref long previous)
        {
            long now = Interlocked.Read(ref counter), delta = now - previous;
            previous = now;
            return delta;
        }
        internal void ResetMetrics()
        {
            Interlocked.Exchange(ref scanoutBlack, 0); Interlocked.Exchange(ref scanoutLit, 0);
            Interlocked.Exchange(ref scanoutSkipped, 0); Interlocked.Exchange(ref scanoutDisabled, 0);
            Interlocked.Exchange(ref scanoutResidentSamples, 0);
            Interlocked.Exchange(ref lastBlackAddress, 0); Interlocked.Exchange(ref lastLitAddress, 0);
            priorScopes = Interlocked.Read(ref renderingScopes);
            priorColorImports = Interlocked.Read(ref colorImports);
            priorColorResolves = Interlocked.Read(ref colorResolves);
            priorDepthImports = Interlocked.Read(ref depthImports);
            priorDepthResolves = Interlocked.Read(ref depthResolves);
            priorFifoTicks = Interlocked.Read(ref fifoTicks);
            priorPrepareTicks = Interlocked.Read(ref prepareTicks);
            priorRecordTicks = Interlocked.Read(ref recordTicks);
            priorDraws = Interlocked.Read(ref kelvinDrawCount);
            priorBatches = Interlocked.Read(ref surfaceBatchCount);
            priorDrawData = Interlocked.Read(ref drawDataBytes);
            priorRetireTicks = Interlocked.Read(ref retireTicks);
            priorPublishTicks = Interlocked.Read(ref publishTicks);
            priorReuseWaitTicks = Interlocked.Read(ref reuseWaitTicks);
            priorGuestWaitTicks = Interlocked.Read(ref guestWaitTicks);
            for (int i = 0; i < barrierMethodTicks.Length; i++) Interlocked.Exchange(ref barrierMethodTicks[i], 0);
        }
        internal string ReadDrawMetrics(double seconds)
        {
            double draws = Delta(ref kelvinDrawCount, ref priorDraws) / seconds;
            double batches = Delta(ref surfaceBatchCount, ref priorBatches) / seconds;
            double drawData = Delta(ref drawDataBytes, ref priorDrawData) / (1048576.0 * seconds);
            double wait = Delta(ref retireTicks, ref priorRetireTicks) * (1000.0 / Stopwatch.Frequency);
            double publish = Delta(ref publishTicks, ref priorPublishTicks) * (1000.0 / Stopwatch.Frequency);
            double reuse = Delta(ref reuseWaitTicks, ref priorReuseWaitTicks) * (1000.0 / Stopwatch.Frequency);
            double guest = Delta(ref guestWaitTicks, ref priorGuestWaitTicks) * (1000.0 / Stopwatch.Frequency);
            Span<long> largest = stackalloc long[3];
            Span<int> methods = stackalloc int[3];
            largest.Clear(); methods.Clear();
            for (int i = 0; i < barrierMethodTicks.Length; i++)
            {
                long ticks = Interlocked.Exchange(ref barrierMethodTicks[i], 0);
                for (int j = 0; j < largest.Length; j++)
                {
                    if (ticks <= largest[j]) continue;
                    for (int k = largest.Length - 1; k > j; k--) { largest[k] = largest[k - 1]; methods[k] = methods[k - 1]; }
                    largest[j] = ticks; methods[j] = i * 4; break;
                }
            }
            string barriers = "";
            for (int i = 0; i < largest.Length && largest[i] != 0; i++)
                barriers += $" {methods[i]:X4}:{largest[i] * (1000.0 / Stopwatch.Frequency):0.0}ms";
            long black = Interlocked.Exchange(ref scanoutBlack, 0), lit = Interlocked.Exchange(ref scanoutLit, 0);
            long skipped = Interlocked.Exchange(ref scanoutSkipped, 0), disabled = Interlocked.Exchange(ref scanoutDisabled, 0);
            long resident = Interlocked.Exchange(ref scanoutResidentSamples, 0);
            return $"Scanout samples lit {lit} black {black} skipped {skipped} disabled {disabled} resident {resident}\n" +
                $"  last lit {Interlocked.Read(ref lastLitAddress):X8} black {Interlocked.Read(ref lastBlackAddress):X8}\n" +
                $"NV2A draws {draws,8:0.0} /s  batches {batches,6:0.0} /s\n" +
                $"Vulkan wait {wait,7:0.0} ms  publish {publish,7:0.0} ms\n" +
                $"  slot reuse {reuse,7:0.0} ms  guest barrier {guest,7:0.0} ms\n" +
                $"  barrier methods{barriers}\n" +
                $"Vulkan draw data {drawData,7:0.0} MiB/s";
        }
        internal string ReadWorkMetrics()
        {
            double ms = 1000.0 / Stopwatch.Frequency;
            return $"  Console FIFO {Delta(ref fifoTicks, ref priorFifoTicks)*ms:0.0} ms prepare {Delta(ref prepareTicks, ref priorPrepareTicks)*ms:0.0} ms record/submit {Delta(ref recordTicks, ref priorRecordTicks)*ms:0.0} ms\n" +
                $"  attachment scopes {Delta(ref renderingScopes, ref priorScopes)} color import/resolve {Delta(ref colorImports, ref priorColorImports)}/{Delta(ref colorResolves, ref priorColorResolves)} depth {Delta(ref depthImports, ref priorDepthImports)}/{Delta(ref depthResolves, ref priorDepthResolves)}" +
                $"  textures decoded/reused {Interlocked.Exchange(ref texturesDecoded, 0)}/{Interlocked.Exchange(ref texturesReused, 0)}";
        }
        private long scanoutExtent;
        private void RecordScanoutExtent(uint w, uint h, bool attachment) =>
            Interlocked.Exchange(ref scanoutExtent, unchecked((long)(((ulong)w << 32) | h | (attachment ? 1ul << 63 : 0))));
        internal string ReadScaleMetrics()
        {
            ulong value = unchecked((ulong)Interlocked.Read(ref scanoutExtent));
            return $"  Scanout source {(value >> 32) & 0x7FFFFFFF}x{(uint)value} ({((value >> 63) != 0 ? "GPU attachment" : "native UMA")}) unchanged resident fields {Interlocked.Exchange(ref unchangedResidentFields, 0)}";
        }
        private void CompletePresentedSlot(int slot)
        {
            slotTimeline[slot] = 0;
            if (scanoutCountPending[slot])
            {
                if (scanoutResident[slot])
                {
                    Interlocked.Increment(ref scanoutResidentSamples);
                    if (scanoutResidentChanged[slot]) Interlocked.Increment(ref presentedFrames);
                }
                else
                {
                    uint flags = ((uint*)scanoutFlagsMapped)[slot];
                    if ((flags & 1) != 0) Interlocked.Increment(ref presentedFrames);
                    if ((flags & 2) != 0)
                    {
                        Interlocked.Increment(ref scanoutLit);
                        Interlocked.Exchange(ref lastLitAddress, scanoutAddresses[slot]);
                    }
                    else
                    {
                        Interlocked.Increment(ref scanoutBlack);
                        Interlocked.Exchange(ref lastBlackAddress, scanoutAddresses[slot]);
                    }
                }
            }
            scanoutCountPending[slot] = false;
        }

        private int CollectPresentedSlots()
        {
            bool pending = false;
            for (int i = 0; i < FrameCount; i++) pending |= slotTimeline[i] != 0;
            if (!pending) return 0;
            ulong done = 0;
            VkResult status = api.vkGetSemaphoreCounterValue(timeline, &done);
            if (status != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout retirement: {status}."; return -2; }
            for (int i = 0; i < FrameCount; i++)
            {
                int slot = (nextScanoutSlot + i) % FrameCount;
                if (slotTimeline[slot] != 0 && slotTimeline[slot] <= done) CompletePresentedSlot(slot);
            }
            return 0;
        }
        private long presentedFrames, queuedScanouts;
        internal ulong QueuedScanouts => (ulong)Interlocked.Read(ref queuedScanouts);
        public ulong PresentedFrames => (ulong)Interlocked.Read(ref presentedFrames);
        private NV2A.Scanout frame, lastComparedScanout;
        private bool scanoutCompared;
        private int nextScanoutSlot;
        private readonly bool[] scanoutCountPending = new bool[FrameCount];
        private readonly bool[] scanoutResident = new bool[FrameCount], scanoutResidentChanged = new bool[FrameCount];
        private bool recordedResidentChanged;
        private long scanoutResidentSamples;
        private readonly uint[] scanoutAddresses = new uint[FrameCount];
        private long scanoutBlack, scanoutLit, scanoutSkipped, scanoutDisabled;
        private long lastBlackAddress, lastLitAddress;
        private bool repaint; // renderer-owned, swapchain has no valid guest image
        public string ErrorContext = string.Empty;

        private VkInstance instance;
        private VkInstanceApi instanceApi = null!;
        private VkPhysicalDevice physicalDevice;
        private VkSurfaceKHR surface;
        private VkDevice device;
        private VkDeviceApi api = null!;
        private VkQueue queue;
        private uint queueFamily;
        private VkSwapchainKHR swapchain;
        private VkImage[] images = [];
        private VkSemaphore[] presentSemaphores = [];
        private readonly VkCommandPool[] commandPools = new VkCommandPool[FrameCount];
        private readonly VkCommandBuffer[] commands = new VkCommandBuffer[FrameCount];
        private readonly VkSemaphore[] acquireSemaphores = new VkSemaphore[FrameCount];
        private VkSemaphore timeline;
        private ulong submittedFrames;
        private readonly ulong[] slotTimeline = new ulong[FrameCount];
        private int width, height;

        public XboxVulkan(GraphicsSystem graphics, NV2A gpu)
        {
            this.graphics = graphics;
            this.gpu = gpu;
            for (int i = 0; i < surfaceSlots.Length; i++) surfaceSlots[i] = new SurfaceSlot { Index = i };
            gpu.SynchronizeOutstanding = SynchronizeGPU;
            gpu.ObserveResult = ObserveGpuResult;
        }
        public int Init()
        {
            running = true;
            worker = new Thread(RenderLoop) { IsBackground = true, Name = "Xbox Vulkan" };
            worker.Start();
            ready.Wait();
            return Volatile.Read(ref result);
        }
        public void Resize() => dirty = true;
        public int StartPresentation() => Synchronize(3);

        public int Reset(bool keepPresentation = false)
        {
            if (keepPresentation)
            {
                int status = Synchronize(4);
                if (status < 0) return status;
            }
            else Stop();
            if (Volatile.Read(ref result) < 0) return Volatile.Read(ref result);
            reportCounterDirty = true;
            lastScanout = 0;
            DroppedFrames = 0;
            BeginPresentation();
            Interlocked.Exchange(ref presentedFrames, 0);
            Interlocked.Exchange(ref queuedScanouts, 0);
            Interlocked.Exchange(ref kelvinDrawCount, 0);
            renderingScopes = surfaceBatchCount = colorImports = colorResolves = depthImports = depthResolves = drawDataBytes = 0;
            fifoTicks = prepareTicks = recordTicks = retireTicks = publishTicks = 0;
            reuseWaitTicks = guestWaitTicks = 0;
            ResetMetrics();
            return 0;
        }
        // Console scheduler owns PFIFO/PGRAPH decode and every guest-visible
        // GPU result. The Vulkan thread consumes handed-off batches in order
        // and records/submits them; it never changes guest state.
        private int DecodeFIFO()
        {
            long start = SystemMetrics.Enabled ? Stopwatch.GetTimestamp() : 0;
            int status = 0;
            bool retried = false;
            for (int quantum = 0; quantum < 64 && status >= 0; quantum++)
            {
                if (gpu.DMAWritePending) gpu.PublishDMAWrites();
                // A barrier or ordered GPU write: finish outstanding work now,
                // in zero guest time, instead of waiting for the host GPU.
                if (gpu.SurfaceBlocked && gpu.SurfaceWorkOutstanding) { status = SynchronizeGPU(ulong.MaxValue); continue; }
                if (!gpu.FIFOReady) break;
                ulong progress = gpu.FIFOProgress;
                status = gpu.ProcessFIFO(256);
                if (status < 0) break;
                if (gpu.FIFOProgress == progress && !gpu.SurfaceBlocked && !gpu.DMAWritePending)
                {
                    // A method found the packet storage full: hand it off once.
                    if (retried || gpu.SurfaceTransferCount == 0) break;
                    status = HandOff(); retried = true;
                    continue;
                }
                retried = false;
                if (gpu.SurfaceTransferCount >= NV2A.SurfaceTransferCapacity - 32) status = HandOff();
            }
            // Batches end at VBlank, at capacity, at a guest observation of
            // GPU results, or when a notify waits on submission: each boundary
            // is a guest-time point and costs an attachment resolve.
            if (status >= 0 && (gpu.ReleasesPending || gpu.GraphNotifySubmissionPending)) status = HandOff();
            if (start != 0) Interlocked.Add(ref fifoTicks, Stopwatch.GetTimestamp() - start);
            if (status < 0 && gpu.FIFOError.Length != 0) ErrorContext = gpu.FIFOError;
            return status < 0 ? status : 0;
        }
        public int Advance(int cycles)
        {
            if (cycles > 0) gpu.Advance(cycles);
            int status = Volatile.Read(ref result);
            if (status < 0) return status;
            // Batches complete in guest time: releases appear at the modeled
            // completion; the host GPU is waited for only when a due batch's
            // GPU results (reports, notifier) are observed.
            for (int due; (due = gpu.PublishDue()) != 0;)
            {
                if (due == 1) continue;
                status = WaitOldestBatch();
                if (status < 0) return status;
                gpu.PublishOldestBatch();
            }
            // The host must replace the UI's final image before the BIOS programs video.
            // This is a host clear, not a fabricated guest frame or VBlank.
            if (Volatile.Read(ref startupClear) != 2)
            {
                int clearSlot = producer;
                if (Volatile.Read(ref startupClear) == 0 && Volatile.Read(ref queued[clearSlot]) == 0)
                {
                    queuedFrames[clearSlot] = default;
                    Volatile.Write(ref startupClear, 1);
                    Volatile.Write(ref queued[clearSlot], 1);
                    producer = (clearSlot + 1) % FrameCount;
                    signal.Set();
                }
                return 0;
            }
            ulong scanout = gpu.VBlankStartCount;
            if (scanout == lastScanout) return DecodeFIFO();
            lastScanout = scanout;
            // VBlank is a batch boundary whether or not a field is captured.
            status = HandOff();
            if (status < 0) return status;
            // Bounded presentation ring. A busy host may skip presentation, never
            // skip guest hardware clocks. The CPU never waits on a Vulkan fence.
            int slot = producer;
            if (Volatile.Read(ref queued[slot]) != 0) { DroppedFrames++; return DecodeFIFO(); }
            status = gpu.GetCompletedScanout(out NV2A.Scanout next);
            if (status < 0) { ErrorContext = "Xbox NV2A scanout configuration is unsupported or outside RAM."; return status; }
            if (status != 0) { Interlocked.Increment(ref scanoutDisabled); return DecodeFIFO(); }
            // The field copy is ordered behind every packet decoded so far and
            // ahead of every later one; decoding itself is never held for it.
            status = HandOff();
            if (status < 0) return status;
            queuedFrames[slot] = next;
            queuedSequence[slot] = gpu.HandoffSequence;
            Volatile.Write(ref queued[slot], 1);
            producer = (slot + 1) % FrameCount;
            signal.Set();
            return DecodeFIFO();
        }
        internal int SuspendForState() => Synchronize(4);
        internal void StateRestored()
        {
            // Synchronize(4) has retired all surface DMA and cleared pending scanout slots.
            // Do not clear the restored guest framebuffer on resume.
            reportCounterDirty = true;
            lastScanout = gpu.VBlankStartCount == 0 ? 0 : gpu.VBlankStartCount - 1;
            Volatile.Write(ref startupClear, 2);
        }
        private int Synchronize(int request)
        {
            int status = Volatile.Read(ref result);
            if (status < 0) return status;
            if (!running) return -2;
            // Pause, state capture and Stop retire decoded work; a discarding
            // Stop drops only packets never submitted to Vulkan.
            // Pause and state capture leave every render target resolved in RAM.
            bool flush = request is 2 or 4 && gpu.DeferredResultsPending;
            if (flush && !gpu.QueueAttachmentFlush() && (HandOff() < 0 || !gpu.QueueAttachmentFlush()))
                return Volatile.Read(ref result) < 0 ? Volatile.Read(ref result) : -2;
            if (request is 2 or 4 && HandOff() < 0) return Volatile.Read(ref result) < 0 ? Volatile.Read(ref result) : -2;
            completed.Reset();
            Volatile.Write(ref command, request);
            signal.Set();
            completed.Wait();
            PublishRetiredBatches();
            if (flush) gpu.ClearDeferredResults();
            if (request == 4) gpu.GpuDrained();
            return Volatile.Read(ref result);
        }
        public void Stop(bool discardPending = false)
        {
            if (running && Volatile.Read(ref result) >= 0) Synchronize(discardPending ? 5 : 2);
            // An error retires the worker; wait for swapchain destruction before
            // the shared window is returned to another console.
            if (Volatile.Read(ref result) < 0 && worker != null)
            {
                running = false; signal.Set(); worker.Join();
            }
        }
        private void RenderLoop()
        {
            RenderWorker();
            running = false;
            // Dispose pumps console-side publication until the worker exits.
            if (Volatile.Read(ref result) >= 0 && DrainSurfaceSlots() < 0)
                Volatile.Write(ref result, -2);
            ReleaseVulkan();
            ready.Set();
            completed.Set();
        }
        private void RenderWorker()
        {
                if (vkInitialize() != VkResult.Success)
                { ErrorContext = "Xbox NV2A: Vulkan loader initialization failed."; Volatile.Write(ref result, -2); return; }
                if (CreateInstance() < 0 || CreateDevice() < 0 || CreateFrames() < 0)
                { Volatile.Write(ref result, -2); return; }
                ConsoleOutput.PrintLine(ConsoleColor.Green, "[XBOX] Initializing NV2A Vulkan shaders and pipelines...");
                long initializationStart = Stopwatch.GetTimestamp();
                if (InitializeKelvinPipelineCache(out string cachePath, out byte[] initialCache) < 0 ||
                    CreateSurfaceTransfers() < 0 || CreateKelvinDrawShaders() < 0 || CreateKelvinPipelines() < 0)
                { Volatile.Write(ref result, -2); return; }
                SaveKelvinPipelineCache(cachePath, initialCache);
                ConsoleOutput.PrintLine(ConsoleColor.Green, $"[XBOX] NV2A Vulkan initialization complete ({Stopwatch.GetElapsedTime(initializationStart).TotalSeconds:0.00}s).");
                ready.Set();
                while (running)
                {
                    // Idle retirement polling only while GPU work is outstanding.
                    // Batch, field and synchronization requests wake us immediately.
                    if (Volatile.Read(ref command) == 0 &&
                        (!presentationActive || (Volatile.Read(ref queued[consumer]) == 0 && NextBatch == null &&
                        Volatile.Read(ref syncRequest) == 0)))
                    {
                        if (SurfaceGPUPending || slotTimeline[0] != 0 || slotTimeline[1] != 0) signal.WaitOne(1);
                        else signal.WaitOne();
                    }
                    if (!running) break;
                    int status = CollectSurfaceSlots();
                    if (status >= 0) status = CollectPresentedSlots();
                    if (status < 0) { Volatile.Write(ref result, status); break; }
                    int request = Interlocked.Exchange(ref command, 0);
                    if (request == 3)
                    {
                        if (swapchain == VkSwapchainKHR.Null || dirty)
                        {
                            dirty = false;
                            if (swapchain != VkSwapchainKHR.Null)
                            {
                                VkResult wait = api.vkDeviceWaitIdle();
                                if (wait != VkResult.Success) { ErrorContext = $"Xbox NV2A presentation start: {wait}."; status = -2; }
                            }
                            if (status == 0) status = CreateSwapchain();
                        }
                        presentationActive = status == 0;
                        Volatile.Write(ref result, status);
                        completed.Set();
                        if (status < 0) break;
                        if (NextBatch != null || Volatile.Read(ref queued[consumer]) != 0) signal.Set();
                        continue;
                    }
                    if (request is 2 or 4 or 5)
                    {
                        presentationActive = false;
                        // Pause/state capture retire decoded work; Stop discards
                        // packets that were never submitted to Vulkan.
                        for (NV2A.DecodedBatch? batch; status == 0 && (batch = NextBatch) != null;)
                        {
                            if (request == 5)
                            {
                                Volatile.Write(ref batch.State, 4);
                                gpu.BatchExecute = (gpu.BatchExecute + 1) % NV2A.SurfaceSlots;
                            }
                            else status = ExecuteBatch(batch);
                        }
                        if (status == 0) status = DrainSurfaceSlots();
                        if (status == 0)
                        {
                            VkResult wait = api.vkDeviceWaitIdle();
                            if (wait != VkResult.Success) { ErrorContext = $"Xbox NV2A stop: {wait}."; status = -2; }
                            else if (request is 2 or 5) DestroySwapchain();
                        }
                        if (request == 5) gpu.DiscardPendingSurfaceTransfers();
                        DiscardAttachmentCache();
                        Array.Clear(queued);
                        Array.Clear(queuedSequence);
                        producer = consumer = 0;
                        scanoutCompared = false;
                        Interlocked.Exchange(ref scanoutExtent, 0);
                        nextScanoutSlot = 0;
                        Array.Clear(scanoutCountPending);
                        Array.Clear(scanoutResident); Array.Clear(scanoutResidentChanged);
                        Array.Clear(slotTimeline);
                        Volatile.Write(ref syncRequest, 0);
                        Volatile.Write(ref result, status);
                        completed.Set();
                        if (status < 0) break;
                        continue;
                    }
                    if (!presentationActive) continue;
                    // Decoded batches and captured fields in console order: a
                    // field is presented after exactly the batches handed off
                    // before it was captured.
                    while (status >= 0 && Volatile.Read(ref command) == 0 && running)
                    {
                        NV2A.DecodedBatch? batch = NextBatch;
                        bool field = Volatile.Read(ref queued[consumer]) != 0;
                        if (field && (batch == null || queuedSequence[consumer] < batch.Sequence))
                        {
                            status = PresentQueuedField();
                            continue;
                        }
                        if (batch == null) break;
                        status = ExecuteBatch(batch);
                    }
                    if (status >= 0) status = CollectSurfaceSlots();
                    if (status >= 0) status = CollectPresentedSlots();
                    // The console waits for the oldest outstanding batch (full
                    // ring, guest barrier: one batch at a time). Retire exactly
                    // that one as soon as the GPU finishes it; the later batches
                    // keep the GPU busy while the console continues.
                    if (status >= 0 && Volatile.Read(ref syncRequest) != 0 && NextBatch == null && Volatile.Read(ref command) == 0)
                    {
                        Volatile.Write(ref syncRequest, 0);
                        if (SurfaceGPUPending) status = SpinSurfaceGPU(surfaceSlots[surfaceRetire].Timeline);
                        batchRetired.Set();
                    }
                    if (Volatile.Read(ref command) != 0 || Volatile.Read(ref queued[consumer]) != 0 || NextBatch != null) signal.Set();
                    Volatile.Write(ref result, status < 0 ? status : 0);
                    if (status < 0)
                    {
                        // Retire on Stop/Dispose before releasing the shared window.
                        // Stop/Dispose occurs after RunEmulator returns the error.
                        batchRetired.Set();
                        while (running && Volatile.Read(ref command) == 0) signal.WaitOne();
                        break;
                    }
                }
        }
        // Worker: present the oldest captured field (or count an unchanged one).
        private int PresentQueuedField()
        {
            int status = 0;
            int pending = consumer;
            frame = queuedFrames[pending];
            if (SameResidentScanout())
            {
                status = CollectPresentedSlots();
                if (status < 0) return status;
                Interlocked.Increment(ref unchangedResidentFields);
                consumer = (pending + 1) % FrameCount;
                Volatile.Write(ref queued[pending], 0);
                return 0;
            }
            int slot = nextScanoutSlot;
            if (slotTimeline[slot] != 0)
            {
                VkSemaphore semaphore = timeline;
                ulong value = slotTimeline[slot];
                var wait = new VkSemaphoreWaitInfo { semaphoreCount = 1, pSemaphores = &semaphore, pValues = &value };
                VkResult waited = api.vkWaitSemaphores(&wait, ulong.MaxValue);
                if (waited != VkResult.Success) { ErrorContext = $"Xbox NV2A scanout retirement: {waited}."; status = -2; }
                else CompletePresentedSlot(slot);
            }
            if (status == 0 && swapchain == VkSwapchainKHR.Null)
            {
                ErrorContext = "Xbox NV2A presentation was not initialized before emulation.";
                status = -2;
            }
            if (status == 0)
            {
                status = Present(slot);
                // Account an accepted nonblank presentation at its
                // actual submission, independently of slot retirement.
                if (status == 0 && frame.Width != 0)
                    Interlocked.Increment(ref queuedScanouts);
                if (slotTimeline[slot] != 0)
                {
                    nextScanoutSlot = (slot + 1) % FrameCount;
                    scanoutCountPending[slot] = status == 0 && frame.Width != 0;
                    scanoutResident[slot] = recordedColorRevision != 0;
                    scanoutResidentChanged[slot] = recordedResidentChanged;
                    // A resident capture did not update the native comparison buffer.
                    // Force the next native capture to establish its own baseline.
                    scanoutCompared = scanoutCountPending[slot] && !scanoutResident[slot];
                    lastComparedScanout = frame;
                    scanoutAddresses[slot] = frame.Address;
                }
            }
            if (status == 1 && frame.Width != 0) Interlocked.Increment(ref scanoutSkipped);
            if (status >= 0 && frame.Height > 0)
            {
                int scaleStatus = UpdateRenderScale(frame.Height);
                if (scaleStatus < 0) status = scaleStatus;
            }
            if (frame.Width == 0 && Volatile.Read(ref startupClear) == 1)
                Volatile.Write(ref startupClear, 0); // retry an unsuccessful host clear
            consumer = (pending + 1) % FrameCount;
            Volatile.Write(ref queued[pending], 0);
            return status;
        }
        public void Dispose()
        {
            running = false;
            signal.Set();
            worker?.Join();
            completed.Dispose(); ready.Dispose(); signal.Dispose(); batchRetired.Dispose();
        }
    }
}
