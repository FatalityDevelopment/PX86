using PX86;
using PX86.PS2Emulator.EE;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Threading;
using Vortice.Vulkan;

namespace PX86.PS2Emulator.GS.Vulkan
{
    internal sealed unsafe class VkHardwareRenderer : IDisposable
    {
        internal VkHardwareRenderer() { }

        public bool Initialized { get; private set; }
        public string FailureReason { get; private set; }

        private VkGsDevice device;
        private VkSurfaceCache surfaces;
        private IntPtr hwnd;
        private uint lastSolidArgb = 0xFF000000;

        // GPU work-recording thread. GS.cs (EE thread) never calls into this renderer
        // directly anymore for draw/upload/present work -- it enqueues a self-contained
        // job (Action over already-copied arguments) and this thread runs them, strictly
        // in enqueue order, so every vkCmd*/vk*Submit call for a given VBlank/frame stays
        // single-threaded from Vulkan's perspective while the EE thread is free to keep
        // executing instructions and feeding VIF/GIF instead of blocking on GPU work.
        // GIF's own packet parsing/ordering is untouched -- it still runs synchronously
        // on the EE thread exactly as before; only the "translate a decided draw/upload
        // into real Vulkan calls" step moved off it.
        // BlockingCollection<Action> was the first version of this and measured as a
        // real, systemic slowdown -- confirmed live (game visibly running at roughly
        // half speed) once primitives started enqueueing at tens of thousands/sec, not
        // just a burst/freeze artifact. Its Add()/Take() pair does real per-call
        // bookkeeping (bounded-capacity accounting, internal semaphore signal) on every
        // single job, paid by the hottest path in the whole renderer. Plain
        // ConcurrentQueue + a semaphore only actually signaled is used instead: when
        // the GPU thread is already busy (the common case under load), enqueueing costs
        // one lock-free Enqueue and one cheap CurrentCount read -- no kernel transition
        // at all.
        private enum GpuJobKind : byte
        {
            Action,
            PrimitiveBatch,
            Signal,
            QueueClutLoad,
            RefreshWindow,
            DiscardPendingWork,
            TextureFlush,
            BeginFrame,
            SetRenderTarget,
            SetState,
            LocalToLocalCopy,
            UploadImageTransferQueue,
            ResetGsState,
            PresentDisplay,
            ApplyRenderScaleBeforeDraw
        }

        private struct GpuJob
        {
            public GpuJobKind Kind;
            public Action Action;
            public PX86.PS2Emulator.GS.PS2Vulkan.VkPrimitiveBatch PrimitiveBatch;
            public System.Threading.ManualResetEventSlim Signal;
            public VkImageTransferQueue ImageTransferQueue;
            public VkDrawConfig DrawConfig;
            public PresentCircuit Circuit1;
            public PresentCircuit Circuit2;
            public ulong U64A;
            public ulong U64B;
            public uint U32A;
            public uint U32B;
            public uint U32C;
            public uint U32D;
            public uint U32E;
            public uint U32F;
            public int I32A;
            public int I32B;
            public int I32C;
            public int I32D;
            public int I32E;
            public int I32F;
            public bool BoolA;
            public bool BoolB;
            public bool BoolC;
            public byte ByteA;

            public void ReleaseWithoutExecution(VkHardwareRenderer renderer)
            {
                switch (Kind)
                {
                    case GpuJobKind.PrimitiveBatch: PrimitiveBatch.Release(); break;
                    case GpuJobKind.UploadImageTransferQueue: ImageTransferQueue.Return(); break;
                    case GpuJobKind.Signal: Signal.Set(); break;
                    case GpuJobKind.PresentDisplay:
                        Interlocked.Decrement(ref renderer.pendingDisplayPresents);
                        break;
                }
            }

            public void Execute(VkHardwareRenderer renderer)
            {
                switch (Kind)
                {
                    case GpuJobKind.PrimitiveBatch:
                        PrimitiveBatch.Execute(renderer);
                        return;
                    case GpuJobKind.Signal:
                        Signal.Set();
                        return;
                    case GpuJobKind.QueueClutLoad:
                        renderer.QueueClutLoad(U64A, U64B);
                        return;
                    case GpuJobKind.RefreshWindow:
                        renderer.RefreshWindow();
                        return;
                    case GpuJobKind.DiscardPendingWork:
                        renderer.DiscardPendingWork();
                        return;
                    case GpuJobKind.TextureFlush:
                        renderer.TextureFlush();
                        return;
                    case GpuJobKind.BeginFrame:
                        renderer.BeginFrame(I32A, I32B, U32A);
                        return;
                    case GpuJobKind.SetRenderTarget:
                        renderer.SetRenderTarget(U32A, I32A, I32B, U32B, U32C, U32D, U32E, I32C, I32D, BoolA);
                        return;
                    case GpuJobKind.SetState:
                        renderer.SetState(in DrawConfig);
                        return;
                    case GpuJobKind.LocalToLocalCopy:
                        renderer.LocalToLocalCopy(U32A, U32B, U32C, I32A, I32B, U32D, U32E, U32F, I32C, I32D, I32E, I32F, BoolA, BoolB);
                        return;
                    case GpuJobKind.UploadImageTransferQueue:
                        renderer.UploadImageTransferQueue(ImageTransferQueue);
                        return;
                    case GpuJobKind.ResetGsState:
                        renderer.ResetGsState();
                        return;
                    case GpuJobKind.ApplyRenderScaleBeforeDraw:
                        renderer.ApplyRenderScaleBeforeDraw(I32A, BoolA, BoolB, BoolC);
                        return;
                    case GpuJobKind.PresentDisplay:
                        try
                        {
                            renderer.PresentDisplay(in Circuit1, in Circuit2, BoolA, BoolB, ByteA, U32A);
                        }
                        finally
                        {
                            Interlocked.Decrement(ref renderer.pendingDisplayPresents);
                        }
                        return;
                }

                Action();
            }
        }

        private readonly System.Collections.Concurrent.ConcurrentQueue<GpuJob> gpuJobs = new();
        private readonly System.Threading.SemaphoreSlim gpuJobSignal = new(0);
        private System.Threading.Thread gpuWorkerThread;
        private volatile bool gpuWorkerStop;
        private volatile bool gpuWorkerFailed;
        // True only while the worker is actually blocked in gpuJobSignal.Wait() below --
        // NOT just "queue is momentarily empty". Real gameplay hands this thread jobs in
        // frequent short bursts (one per draw-state batch, not a saturated stream), so
        // the queue goes empty between batches far more often than it stays busy. Without
        // this flag, EnqueueGpuJob's old "CurrentCount == 0" check fires on every one of
        // those gaps too, paying a real kernel-mode Release() even though the consumer
        // was only spinning, never asleep -- at hundreds-to-thousands of batches/frame
        // that's a genuine tax on top of the job itself, not a hypothetical one.
        private volatile bool gpuWorkerParked;
        private int gpuWakePosted;

        // A parked worker is woken once GpuWakeBatch jobs have piled up, or at once for a
        // job something waits on or shows (Signal, PresentDisplay, ResetGsState) -- not
        // for every job. Waking per job made the worker spin through every short gap
        // between the EE's jobs (a busy core all game long), because parking cost the EE a
        // semaphore release each time. The pool waits on the EE side (primitive batches,
        // transfer queues) wake it before they block, and the park itself times out, so
        // a short tail of queued jobs can never sit waiting.
        private const int GpuWakeBatch = 32;
        private int gpuJobsSinceWake;

        internal void WakeGpuWorker()
        {
            if (gpuWorkerParked && Interlocked.Exchange(ref gpuWakePosted, 1) == 0)
            {
                gpuJobsSinceWake = 0;
                gpuJobSignal.Release();
            }
        }
        private readonly object gpuSyncLock = new();
        private readonly System.Threading.ManualResetEventSlim gpuSyncSignal = new(false);
        private int pendingDisplayPresents;
        private const int MaxPendingDisplayPresents = 2;

        public void StartGpuWorker()
        {
            if (gpuWorkerThread != null)
                return;
            gpuWorkerStop = false;
            gpuWorkerFailed = false;
            VkImageTransferQueue.Consumer = this;
            gpuWorkerThread = new System.Threading.Thread(GpuWorkerLoop) { IsBackground = true, Name = "GS/GPU Worker" };
            gpuWorkerThread.Start();
        }

        // Time the worker spent executing jobs (written by the worker only; read for the
        // title-bar busy percentage).
        internal static long GpuBusyTicks;
        // Per job kind (indexed by GpuJobKind), and the number of draws Flush records.
        internal static readonly long[] GpuJobKindTicks = new long[16];
        internal static long DrawCount;
        internal const int JobKindPrimitiveBatch = (int)GpuJobKind.PrimitiveBatch;
        internal const int JobKindSetState = (int)GpuJobKind.SetState;
        internal const int JobKindPresent = (int)GpuJobKind.PresentDisplay;
        internal const int JobKindUpload = (int)GpuJobKind.UploadImageTransferQueue;
        internal const int JobKindClut = (int)GpuJobKind.QueueClutLoad;
        internal const int JobKindTarget = (int)GpuJobKind.SetRenderTarget;

        // Jobs recorded since the GPU last received work; a dry queue with at least this many
        // submits them (bounds per-frame submissions; each costs a pass break and a submit).
        private const int GpuSubmitMinJobs = 512;
        private const int GpuSubmitBurstJobs = 2048;
        private int jobsSinceGpuSubmit;

        private void SubmitRecordedWorkForOverlap()
        {
            jobsSinceGpuSubmit = 0;
            if (!device.FrameOpen)
                return;
            if (batchCount != 0)
                Flush();
            EndRenderingIfOpen();
            if (!device.SubmitRecordedWorkInSlot())
                return;
            hasBoundDrawPipeline = false;
            device.GlobalMemoryBarrier();
        }

        private void GpuWorkerLoop()
        {
            Diagnostics.RegisterGpuWorker(); // DIAG
            int idleSpins = 0;
            while (!gpuWorkerStop || !gpuJobs.IsEmpty)
            {
                if (gpuJobs.TryDequeue(out GpuJob job))
                {
                    idleSpins = 0;
                    if (gpuWorkerFailed || gpuWorkerStop)
                    {
                        // Keep consuming on this thread: the primitive pool has one returner.
                        // Signals and pooled payloads must not remain stranded after failure.
                        job.ReleaseWithoutExecution(this);
                        continue;
                    }
                    long started = System.Diagnostics.Stopwatch.GetTimestamp();
                    try
                    {
                        job.Execute(this);
                    }
                    catch (VkGsDevice.VkDeviceLostException ex)
                    {
                        // Terminal. Report it once with the job that hit it and stop; the
                        // device cannot be submitted to again, so continuing only reprints
                        // this stack for every frame the emulator keeps producing.
                        PX86.ConsoleOutput.PrintLine(ConsoleColor.Red,
                            $"[GPU-WORKER] VULKAN DEVICE LOST during {job.Kind}. The GPU driver reset the " +
                            "device; rendering is stopped for this session. Cause is upstream of the submit " +
                            "-- a GPU timeout or an out-of-range access built into the command buffer.");
                        PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, ex.ToString());
                        gpuWorkerFailed = true;
                    }
                    catch (Exception ex)
                    {
                        PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[GPU-WORKER] job threw: {ex}");
                        gpuWorkerFailed = true;
                    }
                    long jobTicks = System.Diagnostics.Stopwatch.GetTimestamp() - started;
                    jobsSinceGpuSubmit++;
                    // A queue that never runs dry still hands its work to the GPU in steps,
                    // so a long burst is already executing when a readback or present
                    // needs it finished.
                    if (jobsSinceGpuSubmit >= GpuSubmitBurstJobs && !gpuWorkerFailed)
                        SubmitRecordedWorkForOverlap();
                    GpuBusyTicks += jobTicks;
                    GpuJobKindTicks[(int)job.Kind] += jobTicks;
                    continue;
                }

                // Queue just ran dry after real work: hand what is recorded to the GPU now so it
                // executes while the EE produces more (as the GS draws while the EE runs),
                // instead of the whole frame starting only at present or at an EE readback.
                if (idleSpins == 0 && jobsSinceGpuSubmit >= GpuSubmitMinJobs && !gpuWorkerFailed)
                    SubmitRecordedWorkForOverlap();

                // Cover short packet gaps, then park so the EE can use the CPU.
                if (idleSpins < 8)
                {
                    idleSpins++;
                    System.Threading.Thread.SpinWait(40);
                    continue;
                }

                gpuJobsSinceWake = 0;
                gpuWorkerParked = true;
                Volatile.Write(ref gpuWakePosted, 0);
                Interlocked.MemoryBarrier();
                if (gpuJobs.IsEmpty)
                    gpuJobSignal.Wait(2);
                gpuWorkerParked = false;
                Volatile.Write(ref gpuWakePosted, 0);
                idleSpins = 0;
            }
        }

        // Enqueue one already-self-contained unit of GPU work. Callers must copy any
        // `in`/`ref` arguments into locals captured by the lambda -- nothing may
        // reference GS.cs's mutable instance fields, since those can change on the EE
        // thread before this job actually runs.
        // Host->local IMAGE uploads the GS front end is still accumulating: consecutive
        // transfers merge into one queue (one dispatch / one import pass per run) instead
        // of one GPU job each. Every enqueue funnel publishes them first, so a job enqueued
        // after an upload can never run before it. Set and published on the GS thread.
        internal bool DeferredUploadsPending;
        internal int DeferredUploadsThread;
        internal Action PublishDeferredUploads;

        public void EnqueueGpuJob(Action job)
        {
            if (gpuWorkerThread == null)
            {
                job();
                return;
            }

            if (DeferredUploadsPending && Environment.CurrentManagedThreadId == DeferredUploadsThread)
                PublishDeferredUploads();
            if (downloadImageValid)
            {
                Diagnostics.DownloadInvalidatedByOther++; // DIAG
                RetireDownloadImage();
            }
            *ClutElideKeyPtr = 0;
            gpuJobs.Enqueue(new GpuJob { Kind = GpuJobKind.Action, Action = job });
            if (gpuWorkerParked && ++gpuJobsSinceWake >= GpuWakeBatch)
                WakeGpuWorker();
        }

        public void EnqueuePrimitiveBatch(PX86.PS2Emulator.GS.PS2Vulkan.VkPrimitiveBatch batch)
        {
            if (gpuWorkerThread == null)
            {
                batch.Execute(this);
                return;
            }

            if (DeferredUploadsPending && Environment.CurrentManagedThreadId == DeferredUploadsThread)
                PublishDeferredUploads();
            // A batch writes only what the state ahead of it lets it write: its frame pages
            // unless fully masked, its Z pages when depth writes are on, both within the
            // scissor rows its primitives reach. Those pages of the downloaded image go
            // stale; the rest of it stays current.
            if (downloadImageValid)
                NoteBatchWritesForDownloadImage(batch);
            gpuJobs.Enqueue(new GpuJob { Kind = GpuJobKind.PrimitiveBatch, PrimitiveBatch = batch });
            if (gpuWorkerParked && ++gpuJobsSinceWake >= GpuWakeBatch)
                WakeGpuWorker();
        }

        private void EnqueueGpuJob(in GpuJob job)
        {
            if (gpuWorkerThread == null)
            {
                GpuJob direct = job;
                direct.Execute(this);
                return;
            }

            if (DeferredUploadsPending && Environment.CurrentManagedThreadId == DeferredUploadsThread)
                PublishDeferredUploads();
            // Only work that writes the pages the downloaded image was taken from makes it
            // stale. State, target selection, CLUT latching, texture-cache flushes, presents
            // and sync signals write nothing to VRAM; transfers and copies are tested against
            // their destination pages. Nothing here may force a GPU round trip for a write
            // that cannot reach the image.
            switch (job.Kind)
            {
                case GpuJobKind.SetState:
                    RecordDrawWriteSpans(in job.DrawConfig);
                    if (*ClutElideKeyPtr != 0 && DrawStateMayWriteClutElidePages())
                        *ClutElideKeyPtr = 0;
                    break;
                case GpuJobKind.UploadImageTransferQueue:
                    if (*ClutElideKeyPtr != 0)
                    {
                        List<VkImageTransferQueue.Command> commands = job.ImageTransferQueue.Commands;
                        for (int i = 0; i < commands.Count; i++)
                        {
                            VkImageTransferQueue.Command c = commands[i];
                            NoteVramWriteForClutElide(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm, c.DstX, c.DstY, c.Width, c.Height);
                        }
                    }
                    if (downloadImageValid)
                    {
                        List<VkImageTransferQueue.Command> commands = job.ImageTransferQueue.Commands;
                        bool wrote = false;
                        for (int i = 0; i < commands.Count; i++)
                        {
                            VkImageTransferQueue.Command c = commands[i];
                            RowPageSpan(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm, c.DstY, c.DstY + c.Height, c.DstX + c.Width, out uint first, out uint pages);
                            wrote |= MarkDownloadPagesWritten(first, pages);
                        }
                        if (wrote)
                            Diagnostics.DownloadInvalidatedByUpload++; // DIAG
                    }
                    break;
                case GpuJobKind.LocalToLocalCopy:
                    if (*ClutElideKeyPtr != 0)
                        NoteVramWriteForClutElide(job.U32D, job.U32E, job.U32F, (uint)Math.Max(0, job.I32C), (uint)Math.Max(0, job.I32D),
                            (uint)Math.Max(0, job.I32E), (uint)Math.Max(0, job.I32F));
                    if (downloadImageValid)
                    {
                        RowPageSpan(job.U32D, job.U32E, job.U32F, (uint)Math.Max(0, job.I32D), (uint)Math.Max(0, job.I32D + job.I32F),
                            (uint)Math.Max(0, job.I32C + job.I32E), out uint first, out uint pages);
                        if (MarkDownloadPagesWritten(first, pages))
                            Diagnostics.DownloadInvalidatedByCopy++; // DIAG
                    }
                    break;
                // TEXFLUSH empties the worker's CLUT cache; a frame begin can zero-fill VRAM
                // and a discard drops queued work: the next CLUT request goes to the worker.
                case GpuJobKind.TextureFlush:
                    *ClutElideKeyPtr = 0;
                    break;
                case GpuJobKind.SetRenderTarget:
                case GpuJobKind.QueueClutLoad:
                case GpuJobKind.RefreshWindow:
                case GpuJobKind.PresentDisplay:
                case GpuJobKind.Signal:
                // BeginFrame's only VRAM write is the one-time zero fill, which
                // DownloadRectCore itself runs before serializing, so no BeginFrame after a
                // download can write VRAM. DiscardPendingWork drops geometry that was never
                // drawn: the download flushed everything ahead of it, and any batch queued
                // after it already retired the image if it could write its pages.
                case GpuJobKind.BeginFrame:
                case GpuJobKind.DiscardPendingWork:
                    *ClutElideKeyPtr = 0;
                    break;
                default:
                    if (downloadImageValid)
                    {
                        Diagnostics.DownloadInvalidatedByOther++; // DIAG
                        RetireDownloadImage();
                    }
                    *ClutElideKeyPtr = 0;
                    break;
            }
            gpuJobs.Enqueue(job);
            if (gpuWorkerParked && (++gpuJobsSinceWake >= GpuWakeBatch || job.Kind == GpuJobKind.Signal ||
                job.Kind == GpuJobKind.PresentDisplay || job.Kind == GpuJobKind.ResetGsState))
                WakeGpuWorker();
        }

        public void EnqueueQueueClutLoad(ulong tex0, ulong texclut)
        {
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.QueueClutLoad, U64A = tex0, U64B = texclut });
            // After this request the worker's CLUT cache holds it (loaded, or found current),
            // or for CLD 4/5 its CBP register already matched. The same request again is a
            // no-op there for as long as nothing writes the palette's blocks: no draw under a
            // state whose write span reaches them (the state now in effect included), no
            // upload or copy into them, no TEXFLUSH, reset or other unknown work. CSM2
            // palettes walk a TEXCLUT rectangle and are always sent.
            ulong key = 0;
            if (((tex0 >> 55) & 1UL) == 0 && drawWriteSpansKnown)
            {
                uint cbp = (uint)(tex0 >> 37) & 0x3FFFu;
                clutElideFirstPage = cbp >> 5;
                clutElidePages = ((cbp + 3u) >> 5) - (cbp >> 5) + 1u;
                if (!DrawStateMayWriteClutElidePages())
                    key = tex0 & PX86.PS2Emulator.GS.PS2Vulkan.ClutRequestMask;
            }
            *ClutElideKeyPtr = key;
        }

        // Ctrl+F10: CLUT load requests the front end found identical to the one the worker
        // last received, with its palette unwritten since (no job, no batch split).
        internal static long ClutRequestsElided;
        // The CLUT load request the worker last received while a repeat of it would be a
        // no-op there (TEX0 & PS2Vulkan.ClutRequestMask), 0 = none. Written on the enqueuing
        // thread; read by the front-end kernel. The palette's pages: clutElide*.
        internal readonly ulong* ClutElideKeyPtr = (ulong*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8);
        private uint clutElideFirstPage, clutElidePages;

        private bool DrawStateMayWriteClutElidePages() =>
            !drawWriteSpansKnown ||
            PageSpansIntersect(drawFrameFirstPage, drawFrameWritePages, clutElideFirstPage, clutElidePages) ||
            PageSpansIntersect(drawZFirstPage, drawZWritePages, clutElideFirstPage, clutElidePages);

        // A host->local transfer, local copy or other write to rows [y, y + h) and columns
        // below x + w of a buffer: a repeat CLUT request after it must reach the worker if
        // it can reach the palette.
        internal void NoteVramWriteForClutElide(uint baseBytes, uint widthPixels, uint psm, uint x, uint y, uint w, uint h)
        {
            if (*ClutElideKeyPtr == 0)
                return;
            RowPageSpan(baseBytes, widthPixels, psm, y, y + Math.Max(1u, h), x + w, out uint first, out uint pages);
            if (PageSpansIntersect(first, pages, clutElideFirstPage, clutElidePages))
                *ClutElideKeyPtr = 0;
        }

        public void EnqueueRefreshWindow() =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.RefreshWindow });

        public void EnqueueDiscardPendingWork() =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.DiscardPendingWork });

        public void EnqueueTextureFlush() =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.TextureFlush });

        public void EnqueueBeginFrame(int width, int height, uint backgroundArgb) =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.BeginFrame, I32A = width, I32B = height, U32A = backgroundArgb });

        public void EnqueueSetRenderTarget(uint frameKey, int width, int height, uint zKey, uint fbw, uint framePsm, uint zPsm,
            int drawWidth, int drawHeight, bool depthFree) =>
            EnqueueGpuJob(new GpuJob
            {
                Kind = GpuJobKind.SetRenderTarget,
                U32A = frameKey,
                I32A = width,
                I32B = height,
                U32B = zKey,
                U32C = fbw,
                U32D = framePsm,
                U32E = zPsm,
                I32C = drawWidth,
                I32D = drawHeight,
                BoolA = depthFree
            });

        // Ordered before the first primitive submitted under the new GS display mode.
        // PresentDisplay remains the fallback when a mode change produces no draw jobs.
        public void EnqueueRenderScaleBeforeDraw(int pictureLines, bool modeChanged,
            bool keepCurrentScale = false, bool forceCacheRebuild = false) =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.ApplyRenderScaleBeforeDraw,
                I32A = pictureLines, BoolA = modeChanged, BoolB = keepCurrentScale,
                BoolC = forceCacheRebuild });

        public void EnqueueSetState(in VkDrawConfig cfg) =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.SetState, DrawConfig = cfg });

        public void EnqueueLocalToLocalCopy(uint srcBase, uint srcWidthPx, uint srcPsm, int srcX, int srcY,
            uint dstBase, uint dstWidthPx, uint dstPsm, int dstX, int dstY, int width, int height,
            bool dirXReverse, bool dirYReverse) =>
            EnqueueGpuJob(new GpuJob
            {
                Kind = GpuJobKind.LocalToLocalCopy,
                U32A = srcBase,
                U32B = srcWidthPx,
                U32C = srcPsm,
                I32A = srcX,
                I32B = srcY,
                U32D = dstBase,
                U32E = dstWidthPx,
                U32F = dstPsm,
                I32C = dstX,
                I32D = dstY,
                I32E = width,
                I32F = height,
                BoolA = dirXReverse,
                BoolB = dirYReverse
            });

        public void EnqueueUploadImageTransferQueue(VkImageTransferQueue queue) =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.UploadImageTransferQueue, ImageTransferQueue = queue });

        public void EnqueueResetGsState() =>
            EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.ResetGsState });

        public void EnqueuePresentDisplay(in PresentCircuit circuit1, in PresentCircuit circuit2,
            bool slbg, bool mmod, byte alp, uint backgroundArgb)
        {
            if (gpuWorkerThread == null || System.Threading.Thread.CurrentThread == gpuWorkerThread)
            {
                PresentDisplay(in circuit1, in circuit2, slbg, mmod, alp, backgroundArgb);
                return;
            }

            // Presentation is not an EE-visible readback boundary. Keep draws and
            // transfers ordered, but omit excess host scanouts when the worker lags.
            // The existing primitive/upload pools still bound outstanding GS work.
            if (!TryReservePresentSlot())
                return;
            EnqueueGpuJob(new GpuJob
            {
                Kind = GpuJobKind.PresentDisplay,
                Circuit1 = circuit1,
                Circuit2 = circuit2,
                BoolA = slbg,
                BoolB = mmod,
                ByteA = alp,
                U32A = backgroundArgb
            });
        }

        private bool TryReservePresentSlot()
        {
            int pending = Volatile.Read(ref pendingDisplayPresents);
            while (pending < MaxPendingDisplayPresents)
            {
                int observed = Interlocked.CompareExchange(ref pendingDisplayPresents, pending + 1, pending);
                if (observed == pending)
                    return true;
                pending = observed;
            }
            return false;
        }

        // Blocks the calling (EE) thread until every job enqueued so far has actually
        // run. Only for the few genuinely synchronous boundaries that need it (e.g. a
        // VRAM readback DMA the EE issues) -- never call this from inside a job itself.
        public void WaitForGpuJobsIdle()
        {
            if (gpuWorkerThread == null || System.Threading.Thread.CurrentThread == gpuWorkerThread)
                return;

            lock (gpuSyncLock)
            {
                gpuSyncSignal.Reset();
                EnqueueGpuJob(new GpuJob { Kind = GpuJobKind.Signal, Signal = gpuSyncSignal });
                gpuSyncSignal.Wait();
            }
        }

        // A console may remain instantiated after its video output is stopped.
        // Complete its outstanding command buffer on the GPU worker before GS
        // allows the UI thread to become the presenter again.
        internal void YieldSharedPresentation()
        {
            if (device == null) return;
            void Drain()
            {
                EndRenderingIfOpen();
                if (device.FrameOpen) device.EndFrameAndPresent();
                device.WaitIdle();
                device.ReleasePresentation();
            }
            if (gpuWorkerThread == null || Thread.CurrentThread == gpuWorkerThread)
            {
                Drain();
                return;
            }
            EnqueueGpuJob(Drain);
            WaitForGpuJobsIdle();
        }

        private void StopGpuWorker()
        {
            if (gpuWorkerThread == null)
                return;
            gpuWorkerStop = true;
            gpuJobSignal.Release(); // wake the consumer if it's blocked waiting
            gpuWorkerThread.Join();
            gpuWorkerThread = null;
        }

        // Vertex batching (never split a primitive; flush on state/topology/target change).
        private const int MaxBatchVertices = 65536;
        private int batchCount;
        private ulong batchVertexOffset;
        private bool batchHasHighSourceAlpha;
        private bool batchBoundsValid;
        private int batchMinX, batchMinY, batchMaxX, batchMaxY;
        // Native GS 10.4 fixed-point texel-space extent actually touched by this batch's
        // vertices (ConvertGsVertex populates U/V for every primitive type, not just
        // sprites; signed, so tracked as int -- wrapped/repeated reads can go negative).
        // Used to shrink an over-declared TEX0 width/height down to what was really
        // sampled before checking target coverage -- see SampledTexExtent.
        private int batchMinU, batchMaxU, batchMinV, batchMaxV;
        // A textured STQ batch tracks S/Q and T/Q (in 10.4 texels of the declared size)
        // in the same bounds: with every Q > 0, a perspective-interpolated coordinate is a
        // positively weighted average of the vertices' S/Q, so it never leaves their range.
        // Any Q <= 0 or non-finite coordinate leaves the batch unbounded (whole texture).
        private bool batchStqUnbounded;
        private uint batchMinZ, batchMaxZ; // raw GS Z range of this batch's vertices (fragment depth clamp)

        private struct BatchPrimitiveSpan
        {
            public int First, Count;
            public int X0, Y0, X1, Y1;
            public int RawX0, RawY0, RawX1, RawY1, RawX2, RawY2;
            public uint RawU0, RawV0, RawU1, RawV1, RawU2, RawV2;
            public uint RawMinU, RawMinV, RawMaxU, RawMaxV;
        }
        private const int MaxBatchPrimitives = MaxBatchVertices;
        private readonly BatchPrimitiveSpan[] batchPrimitiveSpans = new BatchPrimitiveSpan[MaxBatchPrimitives];
        private int batchPrimitiveCount;
        private bool batchPrimitiveOverlap;
        private const int PrimitiveTileShift = 4;
        private const int PrimitiveTilesPerAxis = 256;
        private readonly ushort[] batchPrimitiveTileEpochs = new ushort[PrimitiveTilesPerAxis * PrimitiveTilesPerAxis];
        private ushort batchPrimitiveTileEpoch = 1;

        private VkStreamBuffer indexRing;
        private bool batchIndexed;
        private int batchIndexCount;
        private ulong batchIndexOffset;
        private VkHwVertex indexedV0, indexedV1, indexedV2;
        private uint indexedI0, indexedI1, indexedI2;
        private bool indexedHistoryValid;
        private bool stripIndexCarryValid;
        private uint stripIndexA, stripIndexB;
        private bool fanIndexCarryValid;
        private uint fanCenterIndex, fanTailIndex;
        // Converted strip/fan window -- see AddIndexedStripTriangleGs.
        private VkHwVertex stripWindowA, stripWindowB;
        private VkHwVertex fanWindowCenter, fanWindowTail;

        // PACKED GIF runs reserve one contiguous mapped range up front. Reserved append
        // methods then become raw pointer stores instead of one VkStreamBuffer.Allocate()
        // call per completed primitive.
        private VkHwVertex* reservedVertexPtr;
        private int reservedVertexCapacity;
        private int reservedVertexUsed;
        private ulong reservedVertexOffset;
        private int reservedVertexBytes;
        private VkPrimitiveTopology batchTopology = VkPrimitiveTopology.TriangleList;
        private VkDrawConfig currentCfg;
        private int currentCfgSignature;
        private bool hasCfg;
        private VkDrawConfig batchEnvironmentCfg;
        private DrawAnalysis batchEnvironmentAnalysis;
        private bool batchEnvironmentValid;

        // Pure draw-state derivation cache. Rebuilt only when the effective VkDrawConfig
        // changes, rather than once per Flush().
        private ulong cachedBlendBits;
        private VkPipelineColorBlendAttachmentState cachedBlendState;
        private float cachedBlendConstant;
        private bool cachedNeedsFeedback;
        // Whether this draw can write pages its own texture reads at all: textured, and
        // writing a colour or depth format that shares bits and physical pages with
        // the texture. Settled at SetState rather than tested for every triangle.
        private bool cachedTexHazardPossible;
        private bool cachedTrackPrimitiveSpans;
        private bool cachedBlendNeedsLowVertexAlpha;
        private VkCompareOp cachedDepthOp;
        private bool cachedTwoPassAfail;
        private bool waveUboWritten;
        private ulong priorResolvedDrawPipelineKey;
        private VkPipeline priorResolvedDrawPipeline;
        private bool hasPriorResolvedDrawPipeline;
        private bool drawUboBound;
        private uint boundDrawUboOffset;
        // Texture-shuffle detection is all that reads a span's U/V.
        private bool cachedSpanUvNeeded;
        private bool cachedSkipPass1;
        private uint cachedPrimaryWriteMaskVariant;
        private uint cachedAfailWriteMaskVariant;
        private uint cachedEffectiveFbMask;
        private bool cachedAfailDepthWrite;
        private uint cachedBlendA, cachedBlendB, cachedBlendC, cachedBlendD, cachedBlendFix, cachedBlendFlags;

        // Central HW draw analysis. All static decisions for a GS draw are derived once
        // from the immutable draw environment captured by VkDrawConfig. Dynamic source
        // identity is layered on top in Flush(), but feedback/AFAIL/depth/write-mask and
        // semantic framebuffer rules come from one analysis record.
        private struct DrawAnalysis
        {
            public bool EffectiveDate;
            public uint EffectiveFbMask;
            public bool NeedsFeedback;
            public VkCompareOp DepthOp;
            public bool TwoPassAfail;
            public bool SkipPass1;
            // Alpha test on, but a fragment writes the same channels and Z whichever way it
            // goes: the test decides nothing and the draw is one pass with no test.
            public bool AlphaTestDecidesNothing;
            public uint PrimaryWriteMaskVariant;
            public uint AfailWriteMaskVariant;
            public bool AfailDepthWrite;
            public uint BlendA, BlendB, BlendC, BlendD, BlendFix, BlendFlags;
            // The hardware blend holds only while every vertex alpha is <= 0x80 (checked
            // at flush against the batch); otherwise the draw takes the feedback blend
            // resolved for AsMaxHigh.
            public bool BlendNeedsLowVertexAlpha;
            public uint AsMaxHigh;
            // Texel alpha range the draw can sample; AtKnown false when nothing bounds it.
            public uint AtMin, AtMax;
            public bool AtKnown;
            // 1: the fixed-function blend can leave RGB above 255, 2: below 0 -- one
            // Min/Max draw over the batch rectangle clamps it after the batch.
            public uint ClampAfter;
            public SurfaceViewClass FrameView;
            public SurfaceViewClass DepthView;
        }

        private DrawAnalysis currentDrawAnalysis;

        // Texture-state decode cache. These values are pure functions of TEX0/TEX1/
        // CLAMP/TEXA/TEXCLUT and were previously rebuilt on every Flush(), even when
        // thousands of draws reused the same effective texture state.
        private bool hasCachedTextureState;
        private ulong cachedTex0, cachedTex1, cachedClamp, cachedTexA, cachedTexClut;
        private GSState.TextureState cachedTextureState;
        private uint cachedWmsWmt, cachedMinMaxU, cachedMinMaxV;
        private uint cachedClutCbw, cachedClutCouCov;
        private uint cachedTa0, cachedTa1, cachedAem;
        private bool cachedTextureIndexed;
        private uint cachedMmag;
        private uint cachedMmin;

        // Bound target pair + dynamic-rendering pass lifetime.
        private VkColorTarget boundColor;
        private VkDepthTarget boundDepth;
        // boundDepth is the detached depth attachment (VkSurfaceCache.GetDetachedDepth), not
        // a view of GS memory: the draws neither read nor write Z, and their Z buffer's
        // pages overlap their own color target (DepthFreeOverColor).
        private bool boundDepthDetached;
        private uint boundColorKey = uint.MaxValue;
        private uint boundDepthKey = uint.MaxValue;
        private VkDrawConfig requestedTarget;
        private bool hasRequestedTarget;
        // The requested FBP's draw extent (scissor, FBP-relative) and whether its draws
        // leave depth untouched -- what decides that a draw may land inside another
        // target (SetRenderTarget).
        private int requestedDrawWidth, requestedDrawHeight;
        private bool requestedDepthFree;
        // A draw whose FBP lies page-aligned inside a resident target of the same FBW and
        // format writes those very GS pages, so it draws into that target at the pages'
        // pixel position: boundOffsetX/Y (whole pages). boundRequestFrameKey is the FBP
        // the binding answers; boundColorKey stays the bound surface's own key.
        private uint boundRequestFrameKey = uint.MaxValue;
        private int boundOffsetX, boundOffsetY;
        // A single physical GS color page may be addressed with a different FBW
        // from the resident attachment containing it. Draw it in that attachment
        // while its 64x32 page remains the complete write extent; no VRAM resolve.
        private bool boundMappedGsPage;
        private bool bypassMappedGsPageOnce;
        // Read cross-thread (GS.cs, on the EE thread, checks this to decide whether a
        // render target it thinks is still bound was invalidated on the GPU thread --
        // e.g. InvalidateVideoMem deleting boundColor out from under it). ulong can't
        // take the `volatile` keyword directly in C#, so Volatile.Read/Write make the
        // cross-thread visibility explicit instead. All increments still happen only on
        // the GPU worker thread (no concurrent writers), so a plain read-modify-write is
        // fine for that side; only the EE-thread read needs the fence.
        // In native memory: the native GS front end compares it with the epoch it last bound.
        internal readonly ulong* RenderTargetEpochPtr = (ulong*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8);
        public ulong RenderTargetEpoch => System.Threading.Volatile.Read(ref *RenderTargetEpochPtr);
        private void BumpRenderTargetEpoch() => System.Threading.Volatile.Write(ref *RenderTargetEpochPtr, *RenderTargetEpochPtr + 1);
        public ulong RenderedFrameCount => device?.RenderedFrameCount ?? 0UL;
        public ulong PresentedFrameCount => device?.PresentedFrameCount ?? 0UL;
        public int GpuJobQueueDepth => gpuJobs.Count;
        public bool GpuWorkerParked => gpuWorkerParked;
        public bool GpuWorkerAlive => gpuWorkerThread?.IsAlive ?? false;
        private long renderedOutputGeneration;
        public ulong RenderedOutputGeneration => unchecked((ulong)System.Threading.Interlocked.Read(ref renderedOutputGeneration));
        private long presentedOutputFrameCount;
        public ulong PresentedOutputFrameCount => unchecked((ulong)Interlocked.Read(ref presentedOutputFrameCount));
        private readonly record struct PresentedOutput(ulong Generation, PresentCircuit Circuit1,
            PresentCircuit Circuit2, bool Slbg, bool Mmod, byte Alp, uint BackgroundArgb);
        private PresentedOutput lastPresentedOutput;
        private bool hasPresentedOutput;

        private void RecordPresentedOutput(bool successful, in PresentCircuit circuit1, in PresentCircuit circuit2,
            bool slbg, bool mmod, byte alp, uint backgroundArgb)
        {
            if (!successful)
                return;
            var output = new PresentedOutput(RenderedOutputGeneration, circuit1, circuit2, slbg, mmod, alp, backgroundArgb);
            if (hasPresentedOutput && output == lastPresentedOutput)
                return;
            lastPresentedOutput = output;
            hasPresentedOutput = true;
            Interlocked.Increment(ref presentedOutputFrameCount);
        }
        private const int OverlayTextColumns = 60;
        private const int OverlayTextRows = 22;
        private const int OverlayTextCells = OverlayTextColumns * OverlayTextRows;
        private const ulong OverlayTextBytesPerFrame = (ulong)OverlayTextCells * sizeof(uint);
        private uint overlayVbs10, overlayFps10, overlayEe10, overlayIop10, overlayState;
        private uint overlayMaxRates, overlayRecomp, overlayVifGif, overlayOd;
        private string metricsOverlayText = string.Empty;
        public string MetricsDebugText => metricsOverlayText;
        private VkBuffer overlayTextBuffer;
        private VkDeviceMemory overlayTextMemory;
        private uint* overlayTextMapped;
        private uint overlayTextBaseIndex;
        public bool MetricsOverlayEnabled { get; private set; } = true;

        public void SetMetricsOverlayEnabled(bool enabled)
        {
            MetricsOverlayEnabled = enabled;
            if (!MetricsOverlayEnabled)
                overlayState = 0u;
        }

        public bool ToggleMetricsOverlay()
        {
            SetMetricsOverlayEnabled(!MetricsOverlayEnabled);
            return MetricsOverlayEnabled;
        }

        public void SetMetricsOverlay(bool reset = false)
        {
            // Maintain frame-rate metrics without the retired standalone debug window.
            if (!MetricsOverlayEnabled)
                overlayState = 0u;

            PS2Vulkan gs = PS2Vulkan.instance;
            if (gs == null || !MetricsOverlayEnabled)
            {
                overlayState = 0;
                return;
            }

            double vbs = gs.CurrentVblankRate;
            double fps = gs.CurrentGeneratedFps;
            overlayVbs10 = (uint)Math.Clamp((int)Math.Round(vbs * 10.0), 0, 65535);
            overlayFps10 = (uint)Math.Clamp((int)Math.Round(fps * 10.0), 0, 65535);
            overlayEe10 = 0;
            overlayIop10 = 0;
            overlayMaxRates = 0;
            overlayRecomp = 0;
            overlayVifGif = 0;
            overlayOd = 0;
            overlayState = 1u | ((uint)(gs.FrameCounter & 0x07FFFFFFUL) << 5);
            metricsOverlayText = $"FPS {fps:0.0}  VBS {vbs:0.0}";
        }

        public void SetMetricsOverlayText(string text)
        {
            metricsOverlayText = text ?? string.Empty;
            if (MetricsOverlayEnabled)
                overlayState = string.IsNullOrEmpty(metricsOverlayText) ? 0u : (overlayState | 1u);
        }

        private static string OverlayStateText(bool running) => running ? "RUN" : "PRK";

        private static uint ParseOverlayMetric(string text)
        {
            if (string.IsNullOrEmpty(text))
                return 0;

            ulong value = 0;
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c < '0' || c > '9')
                    continue;
                value = Math.Min(uint.MaxValue, value * 10UL + (uint)(c - '0'));
            }
            return (uint)value;
        }

        private void UploadMetricsOverlayText()
        {
            if (overlayTextMapped == null)
                return;

            overlayTextBaseIndex = (uint)(device.CurrentFrameSlot * OverlayTextCells);
            uint* dst = overlayTextMapped + overlayTextBaseIndex;
            for (int i = 0; i < OverlayTextCells; i++)
                dst[i] = 32u;

            int row = 0;
            int col = 0;
            string text = metricsOverlayText ?? string.Empty;
            for (int i = 0; i < text.Length && row < OverlayTextRows; i++)
            {
                char ch = text[i];
                if (ch == '\r')
                    continue;
                if (ch == '\n')
                {
                    row++;
                    col = 0;
                    continue;
                }
                if (col < OverlayTextColumns)
                    dst[(row * OverlayTextColumns) + col] = OverlayCharCode(ch);
                col++;
            }
        }

        private static uint OverlayCharCode(char ch)
        {
            if (ch >= 'a' && ch <= 'z')
                ch = (char)(ch - ('a' - 'A'));
            if (ch >= 'A' && ch <= 'Z')
                return ch;
            if (ch >= '0' && ch <= '9')
                return ch;
            return ch switch
            {
                ' ' => 32u,
                ':' => 58u,
                '.' => 46u,
                '/' => 47u,
                '-' => 45u,
                _ => 32u,
            };
        }
        private bool renderingOpen;

        // Streaming rings.
        private VkStreamBuffer vertexRing;
        private VkStreamBuffer uniformRing;
        private VkStreamBuffer storageRing;  // IMAGE-transfer qwords + local-copy staging

        // GS local memory: 4 MB device-local SSBO (word-addressed; swizzle resolved
        // in-shader). Zero-filled once at first frame like real VRAM after reset.
        private const ulong VramSizeBytes = 4 * 1024 * 1024;
        private VkBuffer vramBuffer;
        private VkDeviceMemory vramMemory;
        private bool vramCleared;

        // GS internal CLUT storage. Indexed texture sampling reads this snapshot, not
        // live VRAM. TEX0/TEX2 CLD writes reload it in command order, matching the GS.
        private const ulong ClutSizeBytes = 1024UL * sizeof(uint);
        private VkBuffer clutBuffer;
        private VkDeviceMemory clutMemory;
        private bool clutCleared;
        private bool clutLoaded;
        private uint clutCbp0;
        private uint clutCbp1;
        private bool hasClutLoadCache;
        private ulong cachedClutLoadKey;
        private ulong cachedClutSourceGeneration;
        private ulong clutGenerationCounter;
        private bool clutSnapshotValid;
        private ulong clutSnapshotGeneration, clutSnapshotSubmission;
        private uint clutSnapshotBase;
        // Per 16-entry CLUT bank: WHAT was loaded into it (load parameters + the VRAM
        // generation of the palette source), not when. Reloading the same palette from
        // unchanged VRAM gives the same tags, so textures decoded with it stay valid.
        private readonly ulong[] clutBankGeneration = new ulong[64];
        // CLUT loads recorded but not yet dispatched. A load only reaches the GPU when
        // something reads the CLUT buffer (indexed decode, shader CLUT snapshot,
        // savestate) or before anything writes GS VRAM -- so a CLUT load whose textures
        // are already decoded costs no dispatch, barrier or rendering break.
        private readonly ClutLoadPush[] pendingClutLoads = new ClutLoadPush[64];
        private int pendingClutLoadCount;
        // The CLUT entries each pending load writes: [start, end) in the lower half, and
        // the same range +256 when it is a 32-bit palette (both halves).
        private readonly uint[] pendingClutWriteStart = new uint[64];
        private readonly uint[] pendingClutWriteEnd = new uint[64];
        private readonly bool[] pendingClutWriteBoth = new bool[64];
        // The GS pages each pending load reads (first page, count); first -1: unknown (a
        // CSM2 rectangle), so any write runs the queue.
        private readonly int[] pendingClutSourceFirstPage = new int[64];
        private readonly int[] pendingClutSourcePages = new int[64];

        // Before a write to GS pages [firstPage, firstPage + pageCount): the pending loads
        // read VRAM as it is at their point in the stream, so they run first -- but only
        // when the write reaches a page one of them reads. Elsewhere it changes nothing a
        // pending load would read, and the loads stay pending (or are never needed).
        private void ExecutePendingClutLoadsBeforeWrite(uint firstPage, uint pageCount)
        {
            for (int k = 0; k < pendingClutLoadCount; k++)
            {
                if (pendingClutSourceFirstPage[k] < 0 ||
                    PageSpansIntersect(firstPage, pageCount, (uint)pendingClutSourceFirstPage[k], (uint)pendingClutSourcePages[k]))
                {
                    ExecutePendingClutLoads();
                    return;
                }
            }
        }
        private bool clutNeedsComputeVisibility;
        private bool clutNeedsFragmentVisibility;

        // Compute pipelines (IMAGE transfer decode, local-to-local copy).
        private VkDescriptorSetLayout computeSetLayout;
        private VkPipelineLayout computePipelineLayout;
        private VkDescriptorSet computeDescriptorSet;
        private VkPipeline imageTransferPipeline;
        private VkPipeline localToLocalPipeline;
        private VkPipeline clutLoadPipeline;
        private VkDescriptorSet clutComputeDescriptorSet;

        // Decoded-texture cache: each GS texture is decoded once (compute) into an
        // RGBA8 image and sampled like a normal texture — the per-fragment VRAM
        // swizzle/CLUT path stays only as the fallback for cache-unfriendly cases.
        private sealed class VkDecodedTexture
        {
            // When the image last entered the image pool (decodedPoolClock): a full pool
            // gives up the image that has waited longest.
            public ulong PooledAt;
            public VkDecodedTexture(int width = 0, int height = 0)
            {
                Width = width;
                Height = height;
                LruNode = new LinkedListNode<VkDecodedTexture>(this);
            }

            public VkImage Image;
            public VkDeviceMemory Memory;
            public VkImageView View;
            public VkDescriptorSet DecodeSet;
            // Level-0 texel rectangle (end exclusive) that holds current texels. A GS draw
            // samples only the texels its UVs reach, so only that rectangle is decoded; the
            // rest of the TW x TH image is decoded when a later draw needs it.
            public int ValidX0, ValidY0, ValidX1, ValidY1;
            // vramGenerationCounter when the decode was recorded (after its resolves):
            // any column written later has a higher generation.
            public ulong DecodedAtGeneration;
            public int FullDecodePresentPlusOne;
            // Level-0 texel at the image's (0, 0). A single-level image holds only a
            // page-aligned window of TW x TH around what draws sample (a mip atlas holds
            // everything: 0, 0); draws sample it with TexSource = -window.
            public int WindowX0, WindowY0;
            public int Width, Height;
            public uint DataBase, DataSize;   // linear-approx VRAM ranges for invalidation
            public uint ClutBase, ClutSize;
            public uint ClutStart, ClutEnd;
            public bool Clut32;
            public ulong DataPageGeneration;
            public ulong DataBlockGeneration;
            public ulong ClutPageGeneration;
            public ulong ClutGeneration;
            public ulong PrevClutGeneration; // DIAG
            // Streaming: the texels changed again within a present or two of the last
            // decode, three times running (Churn, ChurnPresent). Such a texture -- a VRAM slot
            // textures are uploaded through -- is sampled straight from VRAM; it is decoded
            // again once its blocks have held still (VolatileGeneration) for two presents.
            public int Churn;
            public int ChurnPresent = int.MinValue;
            // What the image holds, when its valid texels are exactly one upload's bytes
            // still in VRAM (ContentA/B, that upload's hash and rectangle) decoded through
            // the palette tagged ContentClut. Parked: not the key's current image, kept
            // under that content (parkedDecoded) for when it comes back.
            public bool HasContent;
            public ulong ContentA, ContentB, ContentClut;
            public bool Parked;
            public bool Volatile;
            public ulong VolatileGeneration;
            public int VolatileSince;

            public DecodedTextureKey Key;
            public ulong Pages0, Pages1, Pages2, Pages3, Pages4, Pages5, Pages6, Pages7;
            public int LastUsedPresent;
            public readonly LinkedListNode<VkDecodedTexture> LruNode;
            public bool Stale;
        }

        // No CLUT identity in the key: a palette change re-decodes the entry in place
        // (clutChanged -> Stale), into the image it already owns. Keying by CLUT made every
        // palette reload whose source blocks were rewritten -- even with identical bytes --
        // a new entry and a new image, and the dead ones were freed on eviction: a
        // vkCreateImage/vkFreeMemory pair per CLUT load.
        private readonly record struct DecodedTextureKey(ulong Tex0, ulong TexA, ulong Mip1, ulong Mip2, uint MaxLevel);
        private readonly Dictionary<DecodedTextureKey, VkDecodedTexture> decodedTextures = new();
        private readonly LinkedList<VkDecodedTexture> decodedLru = new();
        private readonly List<VkColorTarget> retiredColorKeyScratch = new(32);
        private readonly List<uint> retiredDepthKeyScratch = new(16);
        private const int SurfaceRetireAge = 180;
        private static readonly bool NoRetireAliasPending = Environment.GetEnvironmentVariable("PX86_PS2_NO_RETIREALIAS") == "1"; // DIAG
        private readonly List<VkColorTarget>[] colorTargetPageUsers = new List<VkColorTarget>[512];
        private readonly List<VkDepthTarget>[] depthTargetPageUsers = new List<VkDepthTarget>[512];
        private readonly List<VkColorTarget> colorTargetCandidateScratch = new(32);
        private readonly List<VkDepthTarget> depthTargetCandidateScratch = new(16);
        private uint surfaceCandidateStamp = 1;
        private ulong indexedSurfaceGeneration = ulong.MaxValue;
        private readonly List<uint> invalidateColorKeyScratch = new(32);
        private readonly List<uint> invalidateDepthKeyScratch = new(16);
        // Sized so a game's working set of decoded textures (one per texture and palette)
        // stays resident: every miss past the cap used to evict a batch whose images were
        // mostly destroyed, and the next misses allocated new ones -- vkAllocateMemory /
        // vkFreeMemory are WDDM kernel calls that synchronize with the GPU, every frame.
        // Retired images are kept for reuse; DecodedImageByteBudget bounds the total.
        private const int DecodedTextureCap = 2048;
        private const int DecodedImagePoolCap = 256;
        private const long DecodedImageByteBudget = 512L * 1024 * 1024;
        private const int DecodedEvictBatch = 64;
        // Bytes of every decoded image that exists: live, quarantined and pooled.
        private long decodedImageBytes;
        private const int DecodedTextureShellPoolCap = DecodedTextureCap + DecodedImagePoolCap + 16;
        private const int DecodeSetCapacity = DecodedTextureShellPoolCap * 4;
        private readonly List<VkDecodedTexture>[] decodedPageUsers = new List<VkDecodedTexture>[512];
        private readonly VkDecodedTexture[] decodedImagePool = new VkDecodedTexture[DecodedImagePoolCap];
        private readonly Stack<VkDecodedTexture> decodedTextureShellPool = new(DecodedTextureShellPoolCap);
        private int decodedImagePoolCount;
        private int decodedImageRetiredCount;
        // Decoded images retired this frame. They CANNOT go straight back into the
        // rentable pool: draws already recorded into the current command buffer still
        // reference them, and the GPU has not executed those draws yet. Renting one
        // out immediately lets the next decode overwrite the image before the earlier
        // draw samples it -- every decode is individually correct, yet draws display
        // each other's textures and appear to cycle. Confirmed 2026-07-27: 53 of 85
        // BIOS presents bound ONE VkImageView for two different TBPs in the same frame.
        // Released into the pool only when the owning frame slot is reused, i.e. after
        // that frame's fence has been waited on.
        private readonly List<VkDecodedTexture>[] decodedImageQuarantine =
            new List<VkDecodedTexture>[VkGsDevice.FramesInFlight];

        // 4 MB GS local memory / 8 KB GS pages = 512 generation slots. A cached
        // decoded texture is valid until one of the pages it depends on changes.
        // GPU render-target writes mark pages dirty immediately, even before a later
        // target->VRAM resolve, so cache hits never sample pre-draw decoded content.
        private readonly ulong[] vramPageGeneration = new ulong[512];
        private readonly ulong[] vramBlockGeneration = new ulong[16384];
        // The largest CT32 alpha byte an upload left in each 256-byte block, valid while
        // the block still carries the generation in vramBlockAlphaGeneration (any later
        // write moves vramBlockGeneration on). Palettes ride inside large texture uploads
        // (several palettes packed into one CT32 image), so a palette's alpha bound comes from
        // its blocks rather than from a palette-sized upload of its own.
        private readonly byte[] vramBlockAlphaMax = new byte[16384];
        private readonly byte[] vramBlockAlphaMin = new byte[16384];
        private readonly ulong[] vramBlockAlphaGeneration = new ulong[16384];
        private static readonly byte[] Block32Grid =
        {
            0, 1, 4, 5, 16, 17, 20, 21, 2, 3, 6, 7, 18, 19, 22, 23,
            8, 9, 12, 13, 24, 25, 28, 29, 10, 11, 14, 15, 26, 27, 30, 31,
        };
        // Block number -> its grid index (by * 8 + bx) in a CT32 page (Block32Grid inverted).
        private static readonly byte[] Block32GridIndex =
        {
            0, 1, 8, 9, 2, 3, 10, 11, 16, 17, 24, 25, 18, 19, 26, 27,
            4, 5, 12, 13, 6, 7, 14, 15, 20, 21, 28, 29, 22, 23, 30, 31,
        };
        // GS column granularity: 64 contiguous bytes, a horizontal quarter of a block
        // (CT32 8x2, CT16 16x2, T8 16x4, T4 32x4). Index = VRAM byte address >> 6.
        // Every writer of vramBlockGeneration also writes the columns it touched.
        private readonly ulong[] vramColumnGeneration = new ulong[65536];
        // A write covering a whole 8 KB page stamps the page here instead of its 32 block
        // and 128 column entries. Generations only grow, so a block's or column's
        // generation is the larger of its own entry and its page's (readers take the max).
        private readonly ulong[] vramPageWholeGeneration = new ulong[512];
        private ulong vramGenerationCounter;
        private bool vramComputeWritesPendingFragment;
        private bool hasTextureSourceCache;
        private uint cachedSourceBase;
        private uint cachedSourcePsm;
        private uint cachedSourceWidthPixels;
        private int cachedSourceRequestedWidth;
        private int cachedSourceRequestedHeight;
        private bool cachedSourceRequireAlpha;
        private ulong cachedSourceSurfaceGeneration;
        private VkColorTarget cachedTargetSource;
        private int cachedTargetSourceX;
        private int cachedTargetSourceY;
        private VkDescriptorSetLayout decodeSetLayout;
        private VkPipelineLayout decodePipelineLayout;
        private VkPipeline textureDecodePipeline;
        private VkDescriptorPool decodePool;
        private VkDescriptorPool resolvePool;
        // One set per color/depth target that has been resolved, live, pooled or retired.
        private const uint ResolveSetCapacity = 4096;

        // VRAM->target import (streamed IMAGE rect over a live target).
        private VkDescriptorSetLayout importSetLayout;
        private VkPipelineLayout importPipelineLayout;
        private readonly VkPipeline[] importPipelines = new VkPipeline[16];
        private VkPipelineLayout gpuPageCopyLayout;
        // [channels] plain CT32 page copies, [16 + channels] CT16 <-> CT32 view conversions.
        private readonly VkPipeline[] gpuPageCopyPipelines = new VkPipeline[32];
        private readonly List<DirtyRect> gpuPageVramFallback = new(32);
        private readonly List<GpuPageCopy> gpuPageCopies = new(32);
        private VkPipeline rawImageImportPipeline;
        private VkPipeline depthImportPipeline;
        private VkDescriptorSet importDescriptorSet;

        [StructLayout(LayoutKind.Sequential)]
        private struct ImportPush
        {
            public uint BaseBytes, WidthPixels, Psm;
            public int SourceX, SourceY;
            public float Scale;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct GpuPageCopyPush
        {
            public float DestX, DestY, SourceX, SourceY;
            public float Scale, SourceWidth, SourceHeight, Pad;
        }

        private struct GpuPageCopy
        {
            public VkColorTarget Source;
            public int X, Y, SourceX, SourceY;
            public byte Channels;
            // Written rect (X, Y, W, H) inside the destination page at PageX/PageY.
            // Mode 0 = plain CT32 page copy; 1 + ViewConvertFrag mode = view conversion.
            public int W, H, PageX, PageY;
            public byte Mode;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawImageImportPush
        {
            public uint DstX, DstY, Width, Height;
            public uint Psm, QwordBase, TargetWidth, TargetHeight;
            public float Scale;
        }

        // Target->VRAM resolve (the other half of page coherence).
        private VkDescriptorSetLayout resolveSetLayout;
        private VkPipelineLayout resolvePipelineLayout;
        private VkPipeline resolvePipeline;
        private VkPipeline depthResolvePipeline;

        [StructLayout(LayoutKind.Sequential)]
        private struct ResolvePush
        {
            public uint BaseBytes, WidthPixels, Psm;
            public uint X, Y, Width, Height;
            public float Scale;
            public uint Channels;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DecodePush
        {
            public uint Tbp, Tbw, Psm, Width, Height;
            public uint Cbp, Cpsm, Csa, Csm;
            public uint ClutCbw, ClutCouCov;
            public uint Ta0, Ta1, Aem;
            public uint DestY;
            public uint OriginX, OriginY;
            public uint DestX;
        }

        // Draw pipeline objects.
        private VkDescriptorSetLayout drawSetLayout;
        private VkDescriptorSetLayout drawTexSetLayout;  // set 1: render-target texture source; set 2 reuses this layout for the feedback view
        private VkPipelineLayout drawPipelineLayout;
        private VkDescriptorPool staticDescriptorPool;
        private VkDescriptorSet drawDescriptorSet;   // UBO with dynamic offset, bound per flush
        private VkDescriptorSet fallbackTexSet;      // dummy view, survives transient-pool exhaustion
        private readonly bool[] exactImportScratch = new bool[VkImageTransferQueue.MaxTransferCommands];

        // ---- Redundant upload elimination ---------------------------------------------
        // Games re-send the same textures into the same place every frame (4 MB of VRAM).
        // When a whole-rectangle upload carries byte-identical data to the last upload of
        // that exact rectangle, and nothing has written any block of the rectangle since
        // (its block generation is still the one that upload left), GS local memory --
        // and every target, decoded texture and CLUT derived from it -- already holds the
        // result. Such a command is skipped whole: no transfer dispatch, no barriers, no
        // invalidation (which is what forced the re-decodes and CLUT reloads).
        private readonly record struct UploadRectKey(ulong BaseWidthPsm, ulong XY, ulong Size, ulong Bits);
        private struct UploadRecord
        {
            public ulong HashA, HashB;
            public ulong Generation;
        }
        private const int UploadRecordCap = 8192;
        // The last whole (hashed) upload per destination base and format: its rectangle,
        // width, hash and the generation it left. A texture or palette whose texels lie
        // inside it, with the rectangle unchanged since, holds exactly those bytes.
        private struct WholeUpload
        {
            public uint X, Y, W, H, WidthPixels;
            public ulong HashA, HashB, Generation;
        }
        private readonly Dictionary<ulong, WholeUpload> lastWholeUpload = new(UploadRecordCap);
        // Per GS block (256 bytes): a hash of the bytes the last upload that wrote the whole
        // block put there (its pixels in upload order, and the upload's format), valid while
        // the block still carries the generation that upload stamped (vramBlockHashGeneration).
        private readonly ulong[] vramBlockHash = new ulong[16384];
        private readonly ulong[] vramBlockHashGeneration = new ulong[16384];

        // The content identity of a texture rectangle: every GS block it touches hashed by
        // the upload that last wrote it, unchanged since. false when any block is not.
        private bool BlockContentOf(uint baseBytes, uint widthPixels, uint psm, int x, int y, int x1e, int y1e,
            out ulong a, out ulong b)
        {
            a = 0x243F6A8885A308D3UL ^ psm; b = 0x13198A2E03707344UL;
            if (x1e <= x || y1e <= y ||
                !TryGetSurfaceBlockGeometry(psm, out byte[] blockOriginX, out byte[] blockOriginY,
                    out int blockWidth, out int blockHeight))
                return false;
            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
            uint firstCol = (uint)x0 / pageW, lastCol = (uint)(x1e - 1) / pageW;
            uint firstRow = (uint)y0 / pageH, lastRow = (uint)(y1e - 1) / pageH;
            for (uint row = firstRow; row <= lastRow; row++)
            {
                int pageY = (int)(row * pageH);
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    int pageX = (int)(col * pageW);
                    uint logicalPage = rowPage + col;
                    for (uint block = 0; block < 32u; block++)
                    {
                        int bx0 = pageX + blockOriginX[block];
                        int by0 = pageY + blockOriginY[block];
                        if (x1e <= bx0 || bx0 + blockWidth <= x0 || y1e <= by0 || by0 + blockHeight <= y0)
                            continue;
                        uint abs = (baseBlock + logicalPage * 32u + block) & 0x3FFFu;
                        ulong generation = Math.Max(vramBlockGeneration[abs], vramPageWholeGeneration[abs >> 5]);
                        if (vramBlockHashGeneration[abs] == 0 || vramBlockHashGeneration[abs] != generation)
                            return false;
                        ulong h = vramBlockHash[abs];
                        a = System.Numerics.BitOperations.RotateLeft((a ^ h) * 0x87C37B91114253D5UL, 31) + abs;
                        b = System.Numerics.BitOperations.RotateLeft((b ^ (h * 0x4CF5AD432745937FUL)) + abs, 27);
                    }
                }
            }
            return true;
        }

        // After an upload's blocks are stamped: hash each block the upload wrote whole.
        private void HashUploadBlocks(in VkImageTransferQueue.Command c, byte* source)
        {
            uint bpp = c.BitsPerPixel;
            // Only formats that write every byte of a block: CT24/Z24 leave the top byte and
            // 8H/4HL/4HH write only the top bits, so their bytes alone do not name the block.
            uint dpsm = c.DstPsm;
            if (dpsm != GSPsm.PSMCT32 && dpsm != GSPsm.PSMCT16 && dpsm != GSPsm.PSMCT16S && dpsm != GSPsm.PSMT8 &&
                dpsm != GSPsm.PSMT4 && dpsm != GSPsm.PSMZ32 && dpsm != GSPsm.PSMZ16 && dpsm != GSPsm.PSMZ16S)
                return;
            if (bpp == 0 || c.PixelCount == 0 ||
                !TryGetSurfaceBlockGeometry(c.DstPsm, out byte[] blockOriginX, out byte[] blockOriginY,
                    out int blockWidth, out int blockHeight))
                return;
            // The command carries pixels [PixelOffset, PixelOffset + PixelCount) of the
            // rectangle in row order, from SourceBitOffset on: a block is hashed when all of
            // its rows lie in that range.
            long pixelFirst = c.PixelOffset, pixelEnd = (long)c.PixelOffset + c.PixelCount;
            uint rowBytes = (uint)blockWidth * bpp / 8u;
            if ((rowBytes & 7u) != 0u || ((uint)blockWidth * bpp & 7u) != 0u)
                return;
            if (((ulong)c.Width * bpp & 7u) != 0u)
                return;
            ulong stride = (ulong)c.Width * bpp / 8u;
            (uint pageW, uint pageH) = PagePixelDims(c.DstPsm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, c.DstWidthPixels) / pageW);
            uint baseBlock = (c.DstBaseBytes >> 8) & 0x3FFFu;
            int x0 = (int)c.DstX, y0 = (int)c.DstY, x1 = (int)(c.DstX + c.Width), y1 = (int)(c.DstY + c.Height);
            if (x1 <= x0 || y1 <= y0)
                return;
            uint firstCol = (uint)x0 / pageW, lastCol = (uint)(x1 - 1) / pageW;
            uint firstRow = (uint)y0 / pageH, lastRow = (uint)(y1 - 1) / pageH;
            for (uint row = firstRow; row <= lastRow; row++)
            {
                int pageY = (int)(row * pageH);
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    int pageX = (int)(col * pageW);
                    uint logicalPage = rowPage + col;
                    for (uint block = 0; block < 32u; block++)
                    {
                        int bx0 = pageX + blockOriginX[block];
                        int by0 = pageY + blockOriginY[block];
                        // Only blocks the upload writes whole.
                        if (bx0 < x0 || by0 < y0 || bx0 + blockWidth > x1 || by0 + blockHeight > y1)
                            continue;
                        long first = (long)(by0 - y0) * c.Width + (bx0 - x0);
                        long lastEnd = (long)(by0 + blockHeight - 1 - y0) * c.Width + (bx0 - x0) + blockWidth;
                        if (first < pixelFirst || lastEnd > pixelEnd)
                            continue;
                        ulong bitAt = c.SourceBitOffset + (ulong)(first - pixelFirst) * bpp;
                        if ((bitAt & 7u) != 0u)
                            continue;
                        byte* p = source + bitAt / 8u;
                        ulong ha = 0x9E3779B97F4A7C15UL ^ c.DstPsm, hb = 0xC2B2AE3D27D4EB4FUL + bpp;
                        for (int r = 0; r < blockHeight; r++, p += stride)
                        {
                            ulong* q = (ulong*)p;
                            for (uint k = 0; k < rowBytes / 8u; k++)
                            {
                                ulong v = q[k];
                                ha = System.Numerics.BitOperations.RotateLeft((ha ^ v) * 0x87C37B91114253D5UL, 31);
                                hb = System.Numerics.BitOperations.RotateLeft((hb + v) * 0x4CF5AD432745937FUL, 33) ^ ha;
                            }
                        }
                        ha ^= ha >> 33; ha *= 0xFF51AFD7ED558CCDUL; ha ^= hb ^ (hb >> 29);
                        uint abs = (baseBlock + logicalPage * 32u + block) & 0x3FFFu;
                        vramBlockHash[abs] = ha | 1UL;
                        vramBlockHashGeneration[abs] = Math.Max(vramBlockGeneration[abs], vramPageWholeGeneration[abs >> 5]);
                    }
                }
            }
        }
        private readonly record struct ParkedKey(DecodedTextureKey Key, ulong A, ulong B, ulong Clut);
        private readonly Dictionary<ParkedKey, VkDecodedTexture> parkedDecoded = new();

        // The content identity of a texture rectangle (level 0): the upload it lies in, if
        // that upload's rectangle is unchanged since. false when no one upload accounts for it.
        private bool UploadContentOf(uint baseBytes, uint widthPixels, uint psm, int x0, int y0, int x1, int y1,
            out ulong a, out ulong b)
        {
            a = b = 0;
            if (!lastWholeUpload.TryGetValue(baseBytes | ((ulong)psm << 32), out WholeUpload u) ||
                u.WidthPixels != widthPixels ||
                x0 < (int)u.X || y0 < (int)u.Y || x1 > (int)(u.X + u.W) || y1 > (int)(u.Y + u.H) ||
                GetVramBlockRectGeneration(baseBytes, widthPixels, psm, (int)u.X, (int)u.Y, (int)u.W, (int)u.H) != u.Generation)
                return false;
            a = u.HashA ^ ((u.X | ((ulong)u.Y << 16) | ((ulong)u.W << 32) | ((ulong)u.H << 48)) * 0x9E3779B97F4A7C15UL);
            b = u.HashB;
            return true;
        }

        // A decoded image leaves the key's slot and waits under what it holds.
        private void ParkDecodedTexture(VkDecodedTexture texture)
        {
            if (decodedTextures.TryGetValue(texture.Key, out VkDecodedTexture current) && ReferenceEquals(current, texture))
                decodedTextures.Remove(texture.Key);
            var pk = new ParkedKey(texture.Key, texture.ContentA, texture.ContentB, texture.ContentClut);
            if (parkedDecoded.TryGetValue(pk, out VkDecodedTexture older) && !ReferenceEquals(older, texture))
                RemoveDecodedTexture(older);
            parkedDecoded[pk] = texture;
            texture.Parked = true;
        }

        // The largest alpha a CT32 palette can hold, so a blend through an indexed texture
        // can be proven to stay in range (ResolveBlend). A small CT32 upload rooted at its
        // block records its alpha maximum and the palette blocks' generation just after
        // the write; a CSM1 load finding the blocks unchanged since inherits it.
        // The same record names the palette by its bytes (Hash), so a palette sent again
        // each frame as its own small upload -- smaller than a GS block, which the block
        // hashes cannot name -- keeps its identity and the textures decoded through it
        // stay current. Generation covers CBP..CBP+3 (a 256-entry palette), Generation0
        // only CBP (all a 16-entry palette reads).
        private struct ClutAlphaRecord
        {
            public ulong Generation, Generation0;
            public ulong Hash;
            public uint AlphaMax, AlphaMin;
            public uint Width, Height, Psm;
        }
        private const int ClutAlphaRecordCap = 4096;
        private readonly Dictionary<uint, ClutAlphaRecord> clutAlphaRecords = new(ClutAlphaRecordCap);
        // Per 16-entry segment of the CT32 CLUT buffer: alpha bound + 1, or 0 unknown.
        private readonly byte[] clutSegmentAlpha = new byte[16];
        // Its smallest alpha, meaningful where the bound above is known.
        private readonly byte[] clutSegmentAlphaMin = new byte[16];
        private readonly Dictionary<UploadRectKey, UploadRecord> uploadRecords = new(UploadRecordCap);
        private readonly bool[] uploadSkipScratch = new bool[VkImageTransferQueue.MaxTransferCommands];
        private readonly ulong[] uploadHashAScratch = new ulong[VkImageTransferQueue.MaxTransferCommands];
        private readonly ulong[] uploadHashBScratch = new ulong[VkImageTransferQueue.MaxTransferCommands];

        private static UploadRectKey UploadKeyOf(in VkImageTransferQueue.Command c) => new UploadRectKey(
            c.DstBaseBytes | ((ulong)c.DstWidthPixels << 32) | ((ulong)c.DstPsm << 48),
            c.DstX | ((ulong)c.DstY << 32),
            c.Width | ((ulong)c.Height << 32),
            c.SourceBitOffset | ((ulong)c.BitsPerPixel << 32) | ((ulong)c.QwordCount << 40));

        // Two independent 64-bit lanes over the payload (128 bits of identity).
        private static void HashUploadPayload(ulong* data, uint count, out ulong hashA, out ulong hashB)
        {
            ulong a = 0x9E3779B97F4A7C15UL ^ count, b = 0xC2B2AE3D27D4EB4FUL + count;
            uint i = 0;
            for (; i + 2 <= count; i += 2)
            {
                ulong x = data[i], y = data[i + 1];
                a = System.Numerics.BitOperations.RotateLeft((a ^ x) * 0x87C37B91114253D5UL, 31);
                b = System.Numerics.BitOperations.RotateLeft((b ^ y) * 0x4CF5AD432745937FUL, 33);
                a += b;
                b ^= a >> 29;
            }
            if (i < count)
            {
                a = System.Numerics.BitOperations.RotateLeft((a ^ data[i]) * 0x87C37B91114253D5UL, 31);
                b += a;
            }
            a ^= a >> 33; a *= 0xFF51AFD7ED558CCDUL; a ^= a >> 33;
            b ^= b >> 29; b *= 0xC4CEB9FE1A85EC53UL; b ^= b >> 32;
            hashA = a;
            hashB = b;
        }

        private VkDescriptorSet presentFallbackSet;  // dummy views, survives transient-pool exhaustion at present time
        private VkSampler nearestSampler;
        private VkShaderModule tfxVertModule;
        private VkShaderModule tfxFragModule;
        private VkShaderModule tfxFragFastModule;
        private VkShaderModule tfxFragDepthClampModule;
        private VkShaderModule tfxFragFastDepthClampModule;
        private readonly Dictionary<ulong, VkPipeline> drawPipelines = new();
        // Everything CreateDrawPipeline was given for each draw pipeline this machine has
        // needed, in first-use order. Saved beside the driver's pipeline cache and replayed
        // when the renderer starts, so a combination is compiled mid-game at most once ever
        // -- a first-use vkCreateGraphicsPipelines is a synchronous driver compile, a
        // visible hitch whenever a new effect first appears.
        [StructLayout(LayoutKind.Sequential)]
        private struct DrawPipelineRecipe
        {
            public ulong Key;
            public int Topology;
            public uint WriteMask;
            public int Flags; // 1 fast shader, 2 native feedback loop, 4 fragment depth clamp, 8 depth write
            public VkCompareOp DepthOp;
            public VkPipelineColorBlendAttachmentState Blend;
        }
        private const uint DrawPipelineRecipeMagic = 0x32525044; // 'DPR2'
        private readonly List<DrawPipelineRecipe> drawPipelineRecipes = new();
        private readonly HashSet<ulong> drawPipelineRecipeKeys = new();
        private readonly object pipelineSaveLock = new();
        private bool pipelineCacheDirty;
        private long pipelineCacheSavedAt;
        private System.Threading.Tasks.Task pipelineSaveTask;
        private string DrawPipelineRecipePath => System.IO.Path.ChangeExtension(PipelineCachePath, ".draw");
        private ulong lastResolvedDrawPipelineKey = ulong.MaxValue;
        private VkPipeline lastResolvedDrawPipeline;
        private bool hasLastResolvedDrawPipeline;
        private ulong boundDrawPipelineKey = ulong.MaxValue;
        private bool hasBoundDrawPipeline;
        private VkPipelineCache pipelineCache;

        // Present pipeline objects.
        private VkDescriptorSetLayout presentSetLayout;
        private VkPipelineLayout presentPipelineLayout;
        private VkPipeline presentPipeline;
        private VkFormat presentPipelineFormat;
        private VkSampler linearSampler;
        // Detached display views: two per circuit (index slot * 2 + way), so a
        // double-buffered display -- DISPFB alternating between two framebuffers every
        // frame -- reuses a view per buffer. With one per circuit every present retired
        // its view and created another, and a retired target is destroyed whenever the
        // shared pool is full: an image + memory allocation and a free per present.
        private readonly VkColorTarget[] presentAliases = new VkColorTarget[4];
        private readonly ulong[] presentAliasSignatures = new ulong[4];
        private VkImage dummyImage;          // 1x1 stand-in for unused sampler slots
        private VkDeviceMemory dummyMemory;
        private VkImageView dummyView;
        private readonly VkDescriptorPool[] transientPools = new VkDescriptorPool[VkGsDevice.FramesInFlight];
        private readonly Dictionary<(VkImageView View, bool Linear, VkImageLayout Layout), VkDescriptorSet>[] rtTexSetCaches = new Dictionary<(VkImageView View, bool Linear, VkImageLayout Layout), VkDescriptorSet>[VkGsDevice.FramesInFlight];
        private readonly Dictionary<(VkImageView View1, VkImageView View2), VkDescriptorSet>[] presentSetCaches =
            new Dictionary<(VkImageView View1, VkImageView View2), VkDescriptorSet>[VkGsDevice.FramesInFlight];
        private int lastTransientResetSlot = -1;


        private int presentCount;
        private int appliedRenderLines;

        // Std140 mirror of the DrawConstants UBO in VkShaders.
        [StructLayout(LayoutKind.Sequential)]
        private struct DrawUbo
        {
            public float RtScaleX, RtScaleY, ZScale, PixelCenterOffset;
            public float FogR, FogG, FogB, Pad1;
            public uint Ate, Atst, Aref, Afail;
            public uint ScanMask, FogEnabled, Aa1Enabled, PrimClass;
            public uint Tbp, Tbw, TexPsm, TexWh;
            public uint Tcc, Tfx, Cbp, Cpsm;
            public uint Csa, Csm, ClutCbw, ClutCouCov;
            public uint WmsWmt, MinMaxU, MinMaxV, TexFlags;
            public uint Ta0, Ta1, Aem, AlphaPassMode;
            public uint RtTexW, RtTexH, Mmag, Mmin;
            public uint MipTbp1, MipTbw1, MipTbp2, MipTbw2;
            public uint MipTbp3, MipTbw3, MipTbp4, MipTbw4;
            public uint MipTbp5, MipTbw5, MipTbp6, MipTbw6;
            public uint LodLcm, LodMxl, LodMtba, LodLK;
            public uint TexSourceX, TexSourceY, ClutSnapshotBase, TexSourcePad1;
            public uint BlendA, BlendB, BlendC, BlendD;
            public uint BlendFix, BlendFlags, FbMask, FramePsm;
            public uint DimxLo, DimxHi, Pad7, Pad8;
            public uint DepthPsm, FragmentDepthClamp, Aa1DepthOnly, ShuffleChannels;
            // u_resolution: x = the internal resolution scale, y = the point/line centre
            // shift (GS pixels).
            // z = sprites snap to the native pixels they cover (above scale 1).
            public float ResolutionScale, PointLineShift, SpriteSnap, ResolutionPad2;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct PresentPush
        {
            public float R1X, R1Y, R1W, R1H;
            public float R2X, R2Y, R2W, R2H;
            public float BgR, BgG, BgB, BgA;
            public uint Mode1, Mode2, Slbg, Mmod;
            public uint V1Base, V1WidthPx, V1Psm, V1Pad;
            public uint V2Base, V2WidthPx, V2Psm, V2Pad;
            public uint OverlayViewport;
            public uint OverlayRates0;
            public uint OverlayRates1;
            public uint OverlayState;
            public uint OverlayMaxRates;
            public uint OverlayRecomp;
            public uint OverlayVifGif;
            public uint OverlayOd;
            public uint OverlayTextBase;
            public uint OverlayTextColumns;
            public uint OverlayTextRows;
            public uint OverlayTextPad;
            public float D1X, D1Y, D1W, D1H;
            public float D2X, D2Y, D2W, D2H;
            public float PicX, PicY, PicW, PicH;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct TransferPush
        {
            public uint DstBaseBytes, DstWidthPixels, DstPsm, DstX, DstY, Width, Height, QwordBase;
            public uint PixelCount, PixelOffset, SourceBitOffset, BitsPerPixel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CopyPush
        {
            public uint SrcBaseBytes, SrcWidthPixels, SrcPsm, SrcX, SrcY;
            public uint DstBaseBytes, DstWidthPixels, DstPsm, DstX, DstY;
            public uint Width, Height, StagingBase, Pass, DirXReverse, DirYReverse;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ClutLoadPush
        {
            public uint Cbp, Cpsm, Psm, Csa;
            public uint Csm, ClutCbw, ClutCouCov, Count;
        }

        // One PCRTC circuit's presentation source, built by GS.Present.
        private int pictureSourceWidth = 640;
        private int pictureSourceHeight = 448;

        internal struct PresentCircuit
        {
            public bool Enabled;
            public float OutputX, OutputY, OutputWidth, OutputHeight;
            public uint TargetKey;      // FrameBaseBytes(DBP)
            public int Width;           // display rect pixels (host, possibly line-doubled)
            public int Height;
            public uint DispFbBase;     // bytes
            public uint WidthPixels;    // DBW * 64
            public uint Psm;
            public int Dbx, Dby;
            public int VramWidth;       // raw DISPLAY dims for direct VRAM scanout
            public int VramHeight;
            public bool FieldMode;
            // The shape of the shown picture: the output's framebuffer pixels over the shown lines (512x448); 0: the framebuffer's.
            public int PictureAspectW, PictureAspectH;
            // The picture's content lines (the shown raster lines over MAGV).
            public int PictureLines;
        }

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr hWnd, out Win32Rect rect);

        [StructLayout(LayoutKind.Sequential)]
        private struct Win32Rect { public int Left, Top, Right, Bottom; }

        public bool Initialize(IntPtr hwnd, int width, int height)
        {
            if (Initialized)
                return true;

            this.hwnd = hwnd;
            // The internal resolution it starts at; a later request is applied between frames
            // (ApplyRequestedRenderScale).
            VkSurfaceCache.RenderScale = VkSurfaceCache.RequestedRenderScale;
            (int w, int h) = ClientSize(width, height);
            device = new VkGsDevice();
            if (!device.Create(hwnd, w, h))
            {
                FailureReason = device.FailureReason;
                device.Dispose();
                device = null;
                return false;
            }
            ShadercNative.ScaleDefine = "#define GS_LARGE_POINTS " + (device.LargePoints ? "1" : "0");

            try
            {
                surfaces = new VkSurfaceCache(device);
                // 64 MB/slot ≈ 1.5M vertices: the first emulated frame drains the whole
                // boot backlog in one go and overflows a smaller ring.
                vertexRing = new VkStreamBuffer(device, 64UL * 1024 * 1024, VkBufferUsageFlags.VertexBuffer, "vertexRing");
                indexRing = new VkStreamBuffer(device, 16UL * 1024 * 1024, VkBufferUsageFlags.IndexBuffer, "indexRing");
                uniformRing = new VkStreamBuffer(device, 8UL * 1024 * 1024, VkBufferUsageFlags.UniformBuffer, "uniformRing");
                storageRing = new VkStreamBuffer(device, 32UL * 1024 * 1024,
                    VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc, "storageRing");
                vramBuffer = device.CreateBuffer(VramSizeBytes,
                    VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
                    VkMemoryPropertyFlags.DeviceLocal, out vramMemory, out _);
                clutBuffer = device.CreateBuffer(ClutSizeBytes,
                    VkBufferUsageFlags.StorageBuffer | VkBufferUsageFlags.TransferDst | VkBufferUsageFlags.TransferSrc,
                    VkMemoryPropertyFlags.DeviceLocal, out clutMemory, out _);
                overlayTextBuffer = device.CreateBuffer(OverlayTextBytesPerFrame * VkGsDevice.FramesInFlight,
                    VkBufferUsageFlags.StorageBuffer,
                    VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
                    out overlayTextMemory, out void* overlayTextPtr);
                overlayTextMapped = (uint*)overlayTextPtr;
                PrepareRuntimeCaches();
                CreatePipelineObjects();
            }
            catch (Exception ex)
            {
                FailureReason = ex.Message;
                Dispose();
                return false;
            }

            Initialized = true;
            return true;
        }

        private void PrepareRuntimeCaches()
        {
            for (int i = 0; i < 512; i++)
            {
                colorTargetPageUsers[i] ??= new List<VkColorTarget>(8);
                depthTargetPageUsers[i] ??= new List<VkDepthTarget>(4);
                decodedPageUsers[i] ??= new List<VkDecodedTexture>(16);
            }

            for (int i = 0; i < VkGsDevice.FramesInFlight; i++)
            {
                decodedImageQuarantine[i] ??= new List<VkDecodedTexture>(DecodedImagePoolCap);
                rtTexSetCaches[i] ??= new Dictionary<(VkImageView View, bool Linear, VkImageLayout Layout), VkDescriptorSet>(256);
                presentSetCaches[i] ??= new Dictionary<(VkImageView View1, VkImageView View2), VkDescriptorSet>(32);
            }

            while (decodedTextureShellPool.Count < DecodedTextureShellPoolCap)
                decodedTextureShellPool.Push(new VkDecodedTexture());
        }

        private (int, int) ClientSize(int fallbackWidth, int fallbackHeight)
        {
            if (GetClientRect(hwnd, out Win32Rect rect))
            {
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                if (w > 0 && h > 0)
                    return (w, h);
            }
            return (fallbackWidth, fallbackHeight);
        }

        private string PipelineCachePath => System.IO.Path.Combine(
            Diagnostics.Headless.PipelineCacheDir ?? // DIAG
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PS2Emulator", "Vulkan"),
            "pipelines-" + device.PipelineCacheKey + ".bin");

        private void LoadPipelineCache()
        {
            byte[] data = Array.Empty<byte>();
            try
            {
                var file = new System.IO.FileInfo(PipelineCachePath);
                if (file.Exists && file.Length >= 32 && file.Length <= 64 * 1024 * 1024)
                    data = System.IO.File.ReadAllBytes(file.FullName);
            }
            catch (System.IO.IOException) { }
            catch (UnauthorizedAccessException) { }
            if (!device.IsCompatiblePipelineCache(data))
                data = Array.Empty<byte>();
            fixed (byte* ptr = data)
            {
                var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)data.Length, pInitialData = ptr };
                if (device.Api.vkCreatePipelineCache(in info, out pipelineCache) == VkResult.Success)
                    return;
            }
            CheckResult(device.Api.vkCreatePipelineCache(new VkPipelineCacheCreateInfo(), out pipelineCache), "vkCreatePipelineCache");
        }

        private void SavePipelineCache()
        {
            try
            {
                nuint size = 0;
                if (device.Api.vkGetPipelineCacheData(pipelineCache, &size, null) != VkResult.Success || size == 0 || size > 64 * 1024 * 1024)
                    return;
                byte[] data = new byte[(int)size];
                fixed (byte* ptr = data)
                    if (device.Api.vkGetPipelineCacheData(pipelineCache, &size, ptr) != VkResult.Success)
                        return;
                string path = PipelineCachePath;
                // Other PX86 sessions write the same file: merge what is on disk instead of
                // replacing it with only this session's cache (see SaveDrawPipelineRecipes).
                data = MergeWithDiskPipelineCache(path, data.AsSpan(0, (int)size).ToArray());
                size = (nuint)data.Length;
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                string temporary = path + "." + Environment.ProcessId + ".tmp";
                System.IO.File.WriteAllBytes(temporary, data.AsSpan(0, (int)size));
                System.IO.File.Move(temporary, path, overwrite: true);
            }
            catch (System.IO.IOException) { }
            catch (UnauthorizedAccessException) { }
        }

        private byte[] MergeWithDiskPipelineCache(string path, byte[] ours)
        {
            byte[] disk;
            try
            {
                var file = new System.IO.FileInfo(path);
                if (!file.Exists || file.Length < 32 || file.Length > 64 * 1024 * 1024)
                    return ours;
                disk = System.IO.File.ReadAllBytes(path);
            }
            catch (System.IO.IOException) { return ours; }
            catch (UnauthorizedAccessException) { return ours; }
            if (!device.IsCompatiblePipelineCache(disk))
                return ours;
            var api = device.Api;
            VkPipelineCache mergedCache = VkPipelineCache.Null, diskCache = VkPipelineCache.Null;
            try
            {
                fixed (byte* o = ours)
                {
                    var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)ours.Length, pInitialData = o };
                    if (api.vkCreatePipelineCache(in info, out mergedCache) != VkResult.Success)
                        return ours;
                }
                fixed (byte* d = disk)
                {
                    var info = new VkPipelineCacheCreateInfo { initialDataSize = (nuint)disk.Length, pInitialData = d };
                    if (api.vkCreatePipelineCache(in info, out diskCache) != VkResult.Success)
                        return ours;
                }
                VkPipelineCache source = diskCache;
                if (api.vkMergePipelineCaches(mergedCache, 1, &source) != VkResult.Success)
                    return ours;
                nuint size = 0;
                if (api.vkGetPipelineCacheData(mergedCache, &size, null) != VkResult.Success || size == 0 || size > 64 * 1024 * 1024)
                    return ours;
                byte[] merged = new byte[(int)size];
                fixed (byte* m = merged)
                    if (api.vkGetPipelineCacheData(mergedCache, &size, m) != VkResult.Success)
                        return ours;
                return size == (nuint)merged.Length ? merged : merged.AsSpan(0, (int)size).ToArray();
            }
            finally
            {
                if (diskCache != VkPipelineCache.Null) api.vkDestroyPipelineCache(diskCache);
                if (mergedCache != VkPipelineCache.Null) api.vkDestroyPipelineCache(mergedCache);
            }
        }

        // A pipeline compiled since the last save goes to disk shortly after, off the GPU
        // thread (a VkPipelineCache is internally synchronized), so a session that never
        // shuts down cleanly still keeps what it compiled.
        private void SavePipelinesInBackgroundIfDirty()
        {
            if (!pipelineCacheDirty || (pipelineSaveTask != null && !pipelineSaveTask.IsCompleted))
                return;
            long now = System.Diagnostics.Stopwatch.GetTimestamp();
            if (now - pipelineCacheSavedAt < 2 * System.Diagnostics.Stopwatch.Frequency)
                return;
            pipelineCacheSavedAt = now;
            DrawPipelineRecipe[] recipes;
            lock (pipelineSaveLock)
            {
                pipelineCacheDirty = false;
                recipes = drawPipelineRecipes.ToArray();
            }
            pipelineSaveTask = System.Threading.Tasks.Task.Run(() =>
            {
                SavePipelineCache();
                SaveDrawPipelineRecipes(recipes);
            });
        }

        // Every PX86 process of this user shares the recipe file. Writing only this
        // session's list dropped what other sessions recorded since this one started (two
        // instances, or one game after another), so those games compiled their pipelines
        // mid-play again: random first-run hitches that a restart then "fixed". The file is
        // read, merged and replaced under a cross-process lock.
        private void SaveDrawPipelineRecipes(DrawPipelineRecipe[] recipes)
        {
            System.Threading.Mutex fileLock = null;
            bool locked = false;
            try
            {
                fileLock = new System.Threading.Mutex(false, @"Local\PX86.PS2.DrawPipelineRecipes");
                try { locked = fileLock.WaitOne(2000); }
                catch (System.Threading.AbandonedMutexException) { locked = true; }
                SaveDrawPipelineRecipesMerged(recipes);
            }
            catch (System.IO.IOException) { }
            catch (UnauthorizedAccessException) { }
            finally
            {
                if (locked)
                    fileLock.ReleaseMutex();
                fileLock?.Dispose();
            }
        }

        private void SaveDrawPipelineRecipesMerged(DrawPipelineRecipe[] recipes)
        {
            int size = sizeof(DrawPipelineRecipe);
            string path = DrawPipelineRecipePath;
            var merged = new List<DrawPipelineRecipe>(recipes);
            var keys = new HashSet<ulong>();
            foreach (DrawPipelineRecipe r in recipes)
                keys.Add(r.Key);
            try
            {
                var file = new System.IO.FileInfo(path);
                if (file.Exists && file.Length >= 8 && file.Length <= 16 * 1024 * 1024)
                {
                    byte[] old = System.IO.File.ReadAllBytes(path);
                    if (BitConverter.ToUInt32(old, 0) == DrawPipelineRecipeMagic && BitConverter.ToInt32(old, 4) == size)
                        fixed (byte* oldBytes = old)
                            for (int offset = 8; offset + size <= old.Length; offset += size)
                            {
                                DrawPipelineRecipe r = *(DrawPipelineRecipe*)(oldBytes + offset);
                                if (keys.Add(r.Key))
                                    merged.Add(r);
                            }
                }
            }
            catch (System.IO.IOException) { }
            recipes = merged.ToArray();
            {
                byte[] data = new byte[8 + recipes.Length * size];
                BitConverter.TryWriteBytes(data.AsSpan(0), DrawPipelineRecipeMagic);
                BitConverter.TryWriteBytes(data.AsSpan(4), size);
                fixed (byte* bytes = data)
                    for (int i = 0; i < recipes.Length; i++)
                        *(DrawPipelineRecipe*)(bytes + 8 + i * size) = recipes[i];
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path));
                string temporary = path + "." + Environment.ProcessId + ".tmp";
                System.IO.File.WriteAllBytes(temporary, data);
                System.IO.File.Move(temporary, path, overwrite: true);
            }
        }

        private void CreatePipelineObjects()
        {
            var api = device.Api;

            clutSnapshotValid = false;
            LoadPipelineCache();

            // Draw set 0: DrawConstants UBO with dynamic offset (VS+FS) + VRAM SSBO (FS).
            var drawBindings = stackalloc VkDescriptorSetLayoutBinding[3];
            drawBindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0,
                descriptorType = VkDescriptorType.UniformBufferDynamic,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Vertex | VkShaderStageFlags.Fragment,
            };
            drawBindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
            };
            drawBindings[2] = new VkDescriptorSetLayoutBinding
            {
                binding = 2,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
            };
            var drawLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 3, pBindings = drawBindings };
            CheckResult(api.vkCreateDescriptorSetLayout(in drawLayoutInfo, out drawSetLayout), "vkCreateDescriptorSetLayout(draw)");

            var texBinding = new VkDescriptorSetLayoutBinding
            {
                binding = 0,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
            };
            var texLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 1, pBindings = &texBinding };
            CheckResult(api.vkCreateDescriptorSetLayout(in texLayoutInfo, out drawTexSetLayout), "vkCreateDescriptorSetLayout(drawTex)");

            var drawSetLayouts = stackalloc VkDescriptorSetLayout[3] { drawSetLayout, drawTexSetLayout, drawTexSetLayout };
            var drawPlInfo = new VkPipelineLayoutCreateInfo { setLayoutCount = 3, pSetLayouts = drawSetLayouts };
            CheckResult(api.vkCreatePipelineLayout(in drawPlInfo, out drawPipelineLayout), "vkCreatePipelineLayout(draw)");

            // Compute set: VRAM SSBO (read/write) + transfer-data SSBO (qwords/staging).
            var computeBindings = stackalloc VkDescriptorSetLayoutBinding[2];
            for (uint i = 0; i < 2; i++)
            {
                computeBindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = i,
                    descriptorType = VkDescriptorType.StorageBuffer,
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Compute,
                };
            }
            var computeLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = computeBindings };
            CheckResult(api.vkCreateDescriptorSetLayout(in computeLayoutInfo, out computeSetLayout), "vkCreateDescriptorSetLayout(compute)");

            var computePushRange = new VkPushConstantRange
            {
                stageFlags = VkShaderStageFlags.Compute,
                offset = 0,
                size = (uint)sizeof(CopyPush), // superset of TransferPush
            };
            VkDescriptorSetLayout csl = computeSetLayout;
            var computePlInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1,
                pSetLayouts = &csl,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &computePushRange,
            };
            CheckResult(api.vkCreatePipelineLayout(in computePlInfo, out computePipelineLayout), "vkCreatePipelineLayout(compute)");

            imageTransferPipeline = CreateComputePipeline(VkShaders.ImageTransferComp, "image_transfer.comp");
            localToLocalPipeline = CreateComputePipeline(VkShaders.LocalToLocalComp, "local_to_local.comp");
            imageDownloadPipeline = CreateComputePipeline(VkShaders.ImageDownloadComp, "image_download.comp");
            clutLoadPipeline = CreateComputePipeline(VkShaders.ClutLoadComp, "clut_load.comp");

            // Texture-decode pipeline: VRAM SSBO in, RGBA8 storage image out.
            var decodeBindings = stackalloc VkDescriptorSetLayoutBinding[3];
            decodeBindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Compute,
            };
            decodeBindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1,
                descriptorType = VkDescriptorType.StorageImage,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Compute,
            };
            decodeBindings[2] = new VkDescriptorSetLayoutBinding
            {
                binding = 2,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Compute,
            };
            var decodeLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 3, pBindings = decodeBindings };
            CheckResult(api.vkCreateDescriptorSetLayout(in decodeLayoutInfo, out decodeSetLayout), "vkCreateDescriptorSetLayout(decode)");

            var decodePushRange = new VkPushConstantRange
            {
                stageFlags = VkShaderStageFlags.Compute,
                offset = 0,
                size = (uint)sizeof(DecodePush),
            };
            VkDescriptorSetLayout dcl = decodeSetLayout;
            var decodePlInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1,
                pSetLayouts = &dcl,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &decodePushRange,
            };
            CheckResult(api.vkCreatePipelineLayout(in decodePlInfo, out decodePipelineLayout), "vkCreatePipelineLayout(decode)");
            textureDecodePipeline = CreateComputePipelineWithLayout(VkShaders.TextureDecodeComp, "texture_decode.comp", decodePipelineLayout);

            var decodeSizes = stackalloc VkDescriptorPoolSize[2];
            // Decode sets live as long as their images: every texture shell (live, quarantined
            // or pooled) can hold one, and the sets of destroyed images wait FramesInFlight+1
            // frames in the device's deferred queue before they return to the pool.
            decodeSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = (uint)(DecodeSetCapacity * 2) };
            decodeSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = DecodeSetCapacity };
            var decodePoolInfo = new VkDescriptorPoolCreateInfo
            {
                flags = (VkDescriptorPoolCreateFlags)0x1u, // VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT
                maxSets = DecodeSetCapacity,
                poolSizeCount = 2,
                pPoolSizes = decodeSizes
            };
            CheckResult(api.vkCreateDescriptorPool(in decodePoolInfo, out decodePool), "vkCreateDescriptorPool(decode)");

            var resolveSizes = stackalloc VkDescriptorPoolSize[2];
            resolveSizes[0] = new VkDescriptorPoolSize
            {
                type = VkDescriptorType.StorageBuffer,
                descriptorCount = ResolveSetCapacity
            };
            resolveSizes[1] = new VkDescriptorPoolSize
            {
                type = VkDescriptorType.CombinedImageSampler,
                descriptorCount = ResolveSetCapacity
            };
            var resolvePoolInfo = new VkDescriptorPoolCreateInfo
            {
                flags = (VkDescriptorPoolCreateFlags)0x1u, // VK_DESCRIPTOR_POOL_CREATE_FREE_DESCRIPTOR_SET_BIT
                maxSets = ResolveSetCapacity,
                poolSizeCount = 2,
                pPoolSizes = resolveSizes,
            };
            CheckResult(api.vkCreateDescriptorPool(in resolvePoolInfo, out resolvePool),
                "vkCreateDescriptorPool(resolve)");
            surfaces.ResolveSetPool = resolvePool;

            // Static descriptor pool: draw set (UBO + SSBO), compute set (2 SSBOs), the
            // persistent fallback texture set, the VRAM-import set, and the persistent
            // fallback PRESENT set (2 CombinedImageSampler + 1 StorageBuffer — see
            // presentFallbackSet below, sized for transient-pool-exhaustion safety).
            var staticSizes = stackalloc VkDescriptorPoolSize[3];
            staticSizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.UniformBufferDynamic, descriptorCount = 1 };
            staticSizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 12 };
            staticSizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = 3 };
            var staticPoolInfo = new VkDescriptorPoolCreateInfo { maxSets = 7, poolSizeCount = 3, pPoolSizes = staticSizes };
            CheckResult(api.vkCreateDescriptorPool(in staticPoolInfo, out staticDescriptorPool), "vkCreateDescriptorPool(static)");

            // VRAM->target import pipeline (fullscreen triangle, scissored to the rect).
            var importBindings = stackalloc VkDescriptorSetLayoutBinding[2];
            importBindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
            };
            importBindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
            };
            var importLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = importBindings };
            CheckResult(api.vkCreateDescriptorSetLayout(in importLayoutInfo, out importSetLayout), "vkCreateDescriptorSetLayout(import)");
            var importPushRange = new VkPushConstantRange
            {
                stageFlags = VkShaderStageFlags.Fragment,
                offset = 0,
                size = (uint)sizeof(RawImageImportPush),
            };
            VkDescriptorSetLayout isl = importSetLayout;
            var importPlInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1,
                pSetLayouts = &isl,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &importPushRange,
            };
            CheckResult(api.vkCreatePipelineLayout(in importPlInfo, out importPipelineLayout), "vkCreatePipelineLayout(import)");

            // Target->VRAM resolve pipeline (compute; per-call transient set).
            var resolveBindings = stackalloc VkDescriptorSetLayoutBinding[2];
            resolveBindings[0] = new VkDescriptorSetLayoutBinding
            {
                binding = 0,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Compute,
            };
            resolveBindings[1] = new VkDescriptorSetLayoutBinding
            {
                binding = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Compute,
            };
            var resolveLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 2, pBindings = resolveBindings };
            CheckResult(api.vkCreateDescriptorSetLayout(in resolveLayoutInfo, out resolveSetLayout), "vkCreateDescriptorSetLayout(resolve)");
            var resolvePushRange = new VkPushConstantRange
            {
                stageFlags = VkShaderStageFlags.Compute,
                offset = 0,
                size = (uint)sizeof(ResolvePush),
            };
            VkDescriptorSetLayout rsl = resolveSetLayout;
            var resolvePlInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1,
                pSetLayouts = &rsl,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &resolvePushRange,
            };
            CheckResult(api.vkCreatePipelineLayout(in resolvePlInfo, out resolvePipelineLayout), "vkCreatePipelineLayout(resolve)");
            resolvePipeline = CreateComputePipelineWithLayout(VkShaders.RtResolveComp, "rt_resolve.comp", resolvePipelineLayout);
            depthResolvePipeline = CreateComputePipelineWithLayout(VkShaders.DepthResolveComp, "depth_resolve.comp", resolvePipelineLayout);

            VkDescriptorSetLayout layout = drawSetLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = staticDescriptorPool,
                descriptorSetCount = 1,
                pSetLayouts = &layout,
            };
            CheckResult(api.vkAllocateDescriptorSets(in allocInfo, out drawDescriptorSet), "vkAllocateDescriptorSets(draw)");

            layout = computeSetLayout;
            allocInfo.pSetLayouts = &layout;
            CheckResult(api.vkAllocateDescriptorSets(in allocInfo, out computeDescriptorSet), "vkAllocateDescriptorSets(compute)");
            CheckResult(api.vkAllocateDescriptorSets(in allocInfo, out clutComputeDescriptorSet), "vkAllocateDescriptorSets(clut-compute)");
            CheckResult(api.vkAllocateDescriptorSets(in allocInfo, out downloadDescriptorSet), "vkAllocateDescriptorSets(download)");

            var uboInfo = new VkDescriptorBufferInfo
            {
                buffer = uniformRing.Buffer,
                offset = 0,
                range = (ulong)sizeof(DrawUbo),
            };
            var uboWrite = new VkWriteDescriptorSet
            {
                dstSet = drawDescriptorSet,
                dstBinding = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.UniformBufferDynamic,
                pBufferInfo = &uboInfo,
            };
            api.vkUpdateDescriptorSets(uboWrite);

            var vramInfo = new VkDescriptorBufferInfo { buffer = vramBuffer, offset = 0, range = VramSizeBytes };
            var vramWrite = new VkWriteDescriptorSet
            {
                dstSet = drawDescriptorSet,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &vramInfo,
            };
            api.vkUpdateDescriptorSets(vramWrite);

            var clutInfo = new VkDescriptorBufferInfo { buffer = storageRing.Buffer, offset = 0, range = ulong.MaxValue };
            var clutWrite = new VkWriteDescriptorSet
            {
                dstSet = drawDescriptorSet,
                dstBinding = 2,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &clutInfo,
            };
            api.vkUpdateDescriptorSets(clutWrite);

            vramWrite.dstSet = computeDescriptorSet;
            vramWrite.dstBinding = 0;
            api.vkUpdateDescriptorSets(vramWrite);

            // GS local->host stream: binding 0 = VRAM, binding 1 = host-visible stream buffer.
            downloadBuffer = device.CreateBuffer(DownloadCapacityBytes, VkBufferUsageFlags.StorageBuffer,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
                out downloadMemory, out downloadMapped);
            vramWrite.dstSet = downloadDescriptorSet;
            vramWrite.dstBinding = 0;
            api.vkUpdateDescriptorSets(vramWrite);
            var streamInfo = new VkDescriptorBufferInfo { buffer = downloadBuffer, offset = 0, range = DownloadCapacityBytes };
            var streamWrite = new VkWriteDescriptorSet
            {
                dstSet = downloadDescriptorSet,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &streamInfo,
            };
            api.vkUpdateDescriptorSets(streamWrite);

            layout = importSetLayout;
            allocInfo.pSetLayouts = &layout;
            CheckResult(api.vkAllocateDescriptorSets(in allocInfo, out importDescriptorSet), "vkAllocateDescriptorSets(import)");
            vramWrite.dstSet = importDescriptorSet;
            vramWrite.dstBinding = 0;
            api.vkUpdateDescriptorSets(vramWrite);

            var importDataInfo = new VkDescriptorBufferInfo { buffer = storageRing.Buffer, offset = 0, range = ulong.MaxValue };
            var importDataWrite = new VkWriteDescriptorSet
            {
                dstSet = importDescriptorSet,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &importDataInfo,
            };
            api.vkUpdateDescriptorSets(importDataWrite);

            vramWrite.dstSet = clutComputeDescriptorSet;
            vramWrite.dstBinding = 0;
            api.vkUpdateDescriptorSets(vramWrite);

            clutWrite.dstSet = clutComputeDescriptorSet;
            clutWrite.dstBinding = 1;
            clutInfo = new VkDescriptorBufferInfo { buffer = clutBuffer, offset = 0, range = ClutSizeBytes };
            api.vkUpdateDescriptorSets(clutWrite);

            var dataInfo = new VkDescriptorBufferInfo { buffer = storageRing.Buffer, offset = 0, range = ulong.MaxValue };
            var dataWrite = new VkWriteDescriptorSet
            {
                dstSet = computeDescriptorSet,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &dataInfo,
            };
            api.vkUpdateDescriptorSets(dataWrite);

            // tfx shader modules.
            tfxVertModule = CreateShaderModule(ShadercNative.Compile(VkShaders.TfxVert, "tfx.vert", VkShaderKind.Vertex));
            string tfxDefines = device.HasDualSrcBlend ? "#version 450\n#define GS_DUAL_SOURCE" : "#version 450";
            tfxFragModule = CreateShaderModule(ShadercNative.Compile(
                VkShaders.TfxFrag.Replace("#version 450", tfxDefines, StringComparison.Ordinal), "tfx.frag", VkShaderKind.Fragment));
            tfxFragFastModule = CreateShaderModule(ShadercNative.Compile(
                VkShaders.TfxFragFast.Replace("#version 450", tfxDefines, StringComparison.Ordinal), "tfx_fast.frag", VkShaderKind.Fragment));

            // Present set: two combined image samplers + the VRAM SSBO (direct scanout
            // of image-only display circuits) + the editable metrics text buffer.
            var presentBindings = stackalloc VkDescriptorSetLayoutBinding[4];
            for (uint i = 0; i < 2; i++)
            {
                presentBindings[i] = new VkDescriptorSetLayoutBinding
                {
                    binding = i,
                    descriptorType = VkDescriptorType.CombinedImageSampler,
                    descriptorCount = 1,
                    stageFlags = VkShaderStageFlags.Fragment,
                };
            }
            presentBindings[2] = new VkDescriptorSetLayoutBinding
            {
                binding = 2,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
            };
            presentBindings[3] = new VkDescriptorSetLayoutBinding
            {
                binding = 3,
                descriptorType = VkDescriptorType.StorageBuffer,
                descriptorCount = 1,
                stageFlags = VkShaderStageFlags.Fragment,
            };
            var presentLayoutInfo = new VkDescriptorSetLayoutCreateInfo { bindingCount = 4, pBindings = presentBindings };
            CheckResult(api.vkCreateDescriptorSetLayout(in presentLayoutInfo, out presentSetLayout), "vkCreateDescriptorSetLayout(present)");

            var pushRange = new VkPushConstantRange
            {
                stageFlags = VkShaderStageFlags.Fragment,
                offset = 0,
                size = (uint)sizeof(PresentPush),
            };
            VkDescriptorSetLayout psl = presentSetLayout;
            var presentPlInfo = new VkPipelineLayoutCreateInfo
            {
                setLayoutCount = 1,
                pSetLayouts = &psl,
                pushConstantRangeCount = 1,
                pPushConstantRanges = &pushRange,
            };
            CheckResult(api.vkCreatePipelineLayout(in presentPlInfo, out presentPipelineLayout), "vkCreatePipelineLayout(present)");

            var samplerInfo = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Linear,
                minFilter = VkFilter.Linear,
                addressModeU = VkSamplerAddressMode.ClampToEdge,
                addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge,
            };
            CheckResult(api.vkCreateSampler(in samplerInfo, out linearSampler), "vkCreateSampler(linear)");

            var nearestInfo = new VkSamplerCreateInfo
            {
                magFilter = VkFilter.Nearest,
                minFilter = VkFilter.Nearest,
                addressModeU = VkSamplerAddressMode.ClampToEdge,
                addressModeV = VkSamplerAddressMode.ClampToEdge,
                addressModeW = VkSamplerAddressMode.ClampToEdge,
            };
            CheckResult(api.vkCreateSampler(in nearestInfo, out nearestSampler), "vkCreateSampler(nearest)");

            dummyImage = device.CreateImage2D(VkSurfaceCache.ColorFormat, 1, 1, VkImageUsageFlags.Sampled, out dummyMemory);
            dummyView = device.CreateImageView(dummyImage, VkSurfaceCache.ColorFormat, VkImageAspectFlags.Color);

            // Persistent fallback set (dummy view) for transient-pool exhaustion.
            VkDescriptorSetLayout fbLayout = drawTexSetLayout;
            var fbAlloc = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = staticDescriptorPool,
                descriptorSetCount = 1,
                pSetLayouts = &fbLayout,
            };
            CheckResult(api.vkAllocateDescriptorSets(in fbAlloc, out fallbackTexSet), "vkAllocateDescriptorSets(fallbackTex)");
            var fbInfo = new VkDescriptorImageInfo { sampler = nearestSampler, imageView = dummyView, imageLayout = VkImageLayout.General };
            var fbWrite = new VkWriteDescriptorSet
            {
                dstSet = fallbackTexSet,
                dstBinding = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &fbInfo,
            };
            api.vkUpdateDescriptorSets(fbWrite);

            // Persistent fallback PRESENT set (dummy views + the real VRAM SSBO) for
            // transient-pool exhaustion at present time — present must never crash the
            // whole process over a descriptor pool limit; degrade to a blank frame instead.
            VkDescriptorSetLayout presentFbLayout = presentSetLayout;
            var presentFbAlloc = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = staticDescriptorPool,
                descriptorSetCount = 1,
                pSetLayouts = &presentFbLayout,
            };
            CheckResult(api.vkAllocateDescriptorSets(in presentFbAlloc, out presentFallbackSet), "vkAllocateDescriptorSets(presentFallback)");
            var presentFbInfo1 = new VkDescriptorImageInfo { sampler = nearestSampler, imageView = dummyView, imageLayout = VkImageLayout.General };
            var presentFbWrite1 = new VkWriteDescriptorSet
            {
                dstSet = presentFallbackSet,
                dstBinding = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &presentFbInfo1,
            };
            var presentFbWrite2 = new VkWriteDescriptorSet
            {
                dstSet = presentFallbackSet,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &presentFbInfo1,
            };
            var presentFbVramInfo = new VkDescriptorBufferInfo { buffer = vramBuffer, offset = 0, range = VramSizeBytes };
            var presentFbTextInfo = new VkDescriptorBufferInfo { buffer = overlayTextBuffer, offset = 0, range = OverlayTextBytesPerFrame * VkGsDevice.FramesInFlight };
            var presentFbWrite3 = new VkWriteDescriptorSet
            {
                dstSet = presentFallbackSet,
                dstBinding = 2,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &presentFbVramInfo,
            };
            var presentFbWrite4 = new VkWriteDescriptorSet
            {
                dstSet = presentFallbackSet,
                dstBinding = 3,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &presentFbTextInfo,
            };
            api.vkUpdateDescriptorSets(presentFbWrite1);
            api.vkUpdateDescriptorSets(presentFbWrite2);
            api.vkUpdateDescriptorSets(presentFbWrite3);
            api.vkUpdateDescriptorSets(presentFbWrite4);

            // Per-frame transient descriptor pools: per-flush texture/feedback sets and
            // present sets. Reset when the frame slot is reused; a mid-frame rollover
            // advances the slot, so heavy frames get fresh capacity instead of failing.
            for (int i = 0; i < VkGsDevice.FramesInFlight; i++)
            {
                var sizes = stackalloc VkDescriptorPoolSize[3];
                sizes[0] = new VkDescriptorPoolSize { type = VkDescriptorType.CombinedImageSampler, descriptorCount = 65536 };
                sizes[1] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageBuffer, descriptorCount = 32768 };
                sizes[2] = new VkDescriptorPoolSize { type = VkDescriptorType.StorageImage, descriptorCount = 32768 };
                var poolInfo = new VkDescriptorPoolCreateInfo { maxSets = 32768, poolSizeCount = 3, pPoolSizes = sizes };
                CheckResult(api.vkCreateDescriptorPool(in poolInfo, out transientPools[i]), "vkCreateDescriptorPool(transient)");
            }

            PrebuildPipelines();
        }

        private VkPipeline CreateComputePipeline(string glslSource, string name) =>
            CreateComputePipelineWithLayout(glslSource, name, computePipelineLayout);

        private VkPipeline CreateComputePipelineWithLayout(string glslSource, string name, VkPipelineLayout layout)
        {
            VkShaderModule module = CreateShaderModule(ShadercNative.Compile(glslSource, name, VkShaderKind.Compute));
            try
            {
                fixed (byte* entryPoint = "main\0"u8)
                {
                    var pipelineInfo = new VkComputePipelineCreateInfo
                    {
                        stage = new VkPipelineShaderStageCreateInfo
                        {
                            stage = VkShaderStageFlags.Compute,
                            module = module,
                            pName = entryPoint,
                        },
                        layout = layout,
                    };
                    CheckResult(device.Api.vkCreateComputePipeline(pipelineCache, pipelineInfo, out VkPipeline pipeline), $"vkCreateComputePipeline({name})");
                    return pipeline;
                }
            }
            finally
            {
                device.Api.vkDestroyShaderModule(module);
            }
        }

        // ---- Decoded-texture cache ---------------------------------------------------

        private static uint PsmBitsPerPixel(uint psm) => psm switch
        {
            0x02u or 0x0Au or 0x32u or 0x3Au => 16u,
            0x13u => 8u,
            0x14u => 4u,
            _ => 32u,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsDepthPsm(uint psm) =>
            psm == GSPsm.PSMZ32 || psm == GSPsm.PSMZ24 ||
            psm == GSPsm.PSMZ16 || psm == GSPsm.PSMZ16S;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsHighLanePsm(uint psm) =>
            psm == GSPsm.PSMT8H || psm == GSPsm.PSMT4HL || psm == GSPsm.PSMT4HH;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TextureSourceNeedsRgb(uint psm) => !IsHighLanePsm(psm);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        // CT24 never sources alpha from target storage — the shader supplies TEXA
        // (TA0/AEM) for target-sampled CT24 — so its alpha-consuming reads do not
        // require a valid target alpha channel.
        private static bool TextureSourceNeedsAlpha(uint psm, bool textureUsesAlpha) =>
            (textureUsesAlpha && psm != GSPsm.PSMCT24) || IsHighLanePsm(psm);

        // Physical GS local-memory page/block layout class. This is intentionally not
        // bits-per-pixel compatibility: high indexed formats address lanes inside the
        // CT32 layout, and the S variants use a different 16-bit block permutation.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int SurfaceLayoutClass(uint psm) => psm switch
        {
            GSPsm.PSMCT32 or GSPsm.PSMCT24 or GSPsm.PSMT8H or GSPsm.PSMT4HL or
            GSPsm.PSMT4HH or GSPsm.PSMZ32 or GSPsm.PSMZ24 => 0,
            GSPsm.PSMCT16 or GSPsm.PSMZ16 => 1,
            GSPsm.PSMCT16S or GSPsm.PSMZ16S => 2,
            GSPsm.PSMT8 => 3,
            GSPsm.PSMT4 => 4,
            _ => -1,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasSharedBits(uint sourcePsm, uint destPsm)
        {
            if ((sourcePsm == GSPsm.PSMCT24 || sourcePsm == GSPsm.PSMZ24) &&
                (destPsm == GSPsm.PSMT8H || destPsm == GSPsm.PSMT4HL || destPsm == GSPsm.PSMT4HH))
                return false;
            if ((destPsm == GSPsm.PSMCT24 || destPsm == GSPsm.PSMZ24) &&
                (sourcePsm == GSPsm.PSMT8H || sourcePsm == GSPsm.PSMT4HL || sourcePsm == GSPsm.PSMT4HH))
                return false;
            if ((sourcePsm == GSPsm.PSMT4HL && destPsm == GSPsm.PSMT4HH) ||
                (sourcePsm == GSPsm.PSMT4HH && destPsm == GSPsm.PSMT4HL))
                return false;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasCompatibleBits(uint sourcePsm, uint destPsm) =>
            sourcePsm == destPsm ||
            (sourcePsm == GSPsm.PSMCT32 && destPsm == GSPsm.PSMCT24) ||
            (sourcePsm == GSPsm.PSMCT24 && destPsm == GSPsm.PSMCT32) ||
            (sourcePsm == GSPsm.PSMCT16 && destPsm == GSPsm.PSMCT16S) ||
            (sourcePsm == GSPsm.PSMCT16S && destPsm == GSPsm.PSMCT16) ||
            (sourcePsm == GSPsm.PSMZ32 && destPsm == GSPsm.PSMZ24) ||
            (sourcePsm == GSPsm.PSMZ24 && destPsm == GSPsm.PSMZ32) ||
            (sourcePsm == GSPsm.PSMZ16 && destPsm == GSPsm.PSMZ16S) ||
            (sourcePsm == GSPsm.PSMZ16S && destPsm == GSPsm.PSMZ16);

        private enum SurfaceViewClass : byte
        {
            Unsupported,
            Color32,
            Color16,
            Color16S,
            Depth32,
            Depth16,
            Depth16S,
            HighLane,
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static SurfaceViewClass GetSurfaceViewClass(uint psm) => psm switch
        {
            GSPsm.PSMCT32 or GSPsm.PSMCT24 => SurfaceViewClass.Color32,
            GSPsm.PSMCT16 => SurfaceViewClass.Color16,
            GSPsm.PSMCT16S => SurfaceViewClass.Color16S,
            GSPsm.PSMZ32 or GSPsm.PSMZ24 => SurfaceViewClass.Depth32,
            GSPsm.PSMZ16 => SurfaceViewClass.Depth16,
            GSPsm.PSMZ16S => SurfaceViewClass.Depth16S,
            GSPsm.PSMT8H or GSPsm.PSMT4HL or GSPsm.PSMT4HH => SurfaceViewClass.HighLane,
            _ => SurfaceViewClass.Unsupported,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool RequiresTypelessVramReinterpretation(uint texturePsm, uint residentPsm)
        {
            SurfaceViewClass source = GetSurfaceViewClass(texturePsm);
            SurfaceViewClass resident = GetSurfaceViewClass(residentPsm);
            if (source == SurfaceViewClass.Unsupported || resident == SurfaceViewClass.Unsupported)
                return false;
            if (source == resident)
                return false;
            if (source == SurfaceViewClass.HighLane && resident == SurfaceViewClass.Color32)
                return false;
            return true;
        }

        private static bool CanSampleTargetDirectly(uint texturePsm, uint targetPsm,
            bool requireAlpha = false)
        {
            if (texturePsm == targetPsm)
            {
                if (texturePsm == GSPsm.PSMCT32)
                    return true;
                if (texturePsm == GSPsm.PSMCT24)
                    return true;
                // CT16/CT16S resident images retain bit 15 as their 0/1 alpha.
                // Apply TEXA per source texel in the shader before filtering, so
                // alpha-consuming reads can preserve enhanced framebuffer pixels.
                if (texturePsm == GSPsm.PSMCT16 || texturePsm == GSPsm.PSMCT16S)
                    return true;
                return false;
            }

            // CT32 and CT24 share the same 32-bit GS page/block layout. CT24 reads of a
            // CT32 target take the in-shader TEXA path (alpha never comes from storage);
            // CT32 reads of a CT24 target want the stored upper byte, which a CT24
            // resident does not maintain, so those still require the VRAM decoder when
            // alpha is consumed.
            if (texturePsm == GSPsm.PSMCT24 && targetPsm == GSPsm.PSMCT32)
                return true;
            if (texturePsm == GSPsm.PSMCT32 && targetPsm == GSPsm.PSMCT24)
                return !requireAlpha;

            // T8H/T4HL/T4HH address the upper byte/nibbles of CT32-layout storage.
            // A resident RGBA target already carries that byte in its alpha channel
            // (GS alpha domain: 0x80 == 1.0), so it is a valid live source when alpha
            // content for the requested rectangle is current.
            return IsHighLanePsm(texturePsm) &&
                   (targetPsm == GSPsm.PSMCT32 || targetPsm == GSPsm.PSMCT24);
        }

        private static readonly byte[] Block32OriginX = BuildBlockOriginX(new byte[]
        {
            0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
            8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31
        }, 8, 8);
        private static readonly byte[] Block32OriginY = BuildBlockOriginY(new byte[]
        {
            0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
            8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31
        }, 8, 8);
        private static readonly byte[] Block16OriginX = BuildBlockOriginX(new byte[]
        {
            0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
            16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31
        }, 4, 16);
        private static readonly byte[] Block16OriginY = BuildBlockOriginY(new byte[]
        {
            0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
            16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31
        }, 4, 8);
        private static readonly byte[] Block16SOriginX = BuildBlockOriginX(new byte[]
        {
            0,2,16,18, 1,3,17,19, 8,10,24,26, 9,11,25,27,
            4,6,20,22, 5,7,21,23, 12,14,28,30, 13,15,29,31
        }, 4, 16);
        private static readonly byte[] Block16SOriginY = BuildBlockOriginY(new byte[]
        {
            0,2,16,18, 1,3,17,19, 8,10,24,26, 9,11,25,27,
            4,6,20,22, 5,7,21,23, 12,14,28,30, 13,15,29,31
        }, 4, 8);

        private static readonly byte[] Block8OriginX = BuildBlockOriginX(new byte[]
        {
            0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
            8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31
        }, 8, 16);
        private static readonly byte[] Block8OriginY = BuildBlockOriginY(new byte[]
        {
            0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
            8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31
        }, 8, 16);
        private static readonly byte[] Block4OriginX = BuildBlockOriginX(new byte[]
        {
            0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
            16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31
        }, 4, 32);
        private static readonly byte[] Block4OriginY = BuildBlockOriginY(new byte[]
        {
            0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
            16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31
        }, 4, 16);

        private static readonly byte[] Block32ZOriginX = BuildDepthBlockOriginX(new byte[]
        {
            0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
            8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31
        }, 8, 8);
        private static readonly byte[] Block32ZOriginY = BuildDepthBlockOriginY(new byte[]
        {
            0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
            8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31
        }, 8, 8);
        private static readonly byte[] Block16ZOriginX = BuildDepthBlockOriginX(new byte[]
        {
            0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
            16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31
        }, 4, 16);
        private static readonly byte[] Block16ZOriginY = BuildDepthBlockOriginY(new byte[]
        {
            0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
            16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31
        }, 4, 8);
        private static readonly byte[] Block16SZOriginX = BuildDepthBlockOriginX(new byte[]
        {
            0,2,16,18, 1,3,17,19, 8,10,24,26, 9,11,25,27,
            4,6,20,22, 5,7,21,23, 12,14,28,30, 13,15,29,31
        }, 4, 16);
        private static readonly byte[] Block16SZOriginY = BuildDepthBlockOriginY(new byte[]
        {
            0,2,16,18, 1,3,17,19, 8,10,24,26, 9,11,25,27,
            4,6,20,22, 5,7,21,23, 12,14,28,30, 13,15,29,31
        }, 4, 8);

        private static byte[] BuildDepthBlockOriginX(byte[] table, int blocksPerRow, int blockWidth)
        {
            byte[] result = new byte[32];
            for (int i = 0; i < table.Length; i++)
                result[table[i] ^ 0x18] = checked((byte)((i % blocksPerRow) * blockWidth));
            return result;
        }

        private static byte[] BuildDepthBlockOriginY(byte[] table, int blocksPerRow, int blockHeight)
        {
            byte[] result = new byte[32];
            for (int i = 0; i < table.Length; i++)
                result[table[i] ^ 0x18] = checked((byte)((i / blocksPerRow) * blockHeight));
            return result;
        }

        private static byte[] BuildBlockOriginX(byte[] table, int blocksPerRow, int blockWidth)
        {
            byte[] result = new byte[32];
            for (int i = 0; i < table.Length; i++)
                result[table[i]] = checked((byte)((i % blocksPerRow) * blockWidth));
            return result;
        }

        private static byte[] BuildBlockOriginY(byte[] table, int blocksPerRow, int blockHeight)
        {
            byte[] result = new byte[32];
            for (int i = 0; i < table.Length; i++)
                result[table[i]] = checked((byte)((i / blocksPerRow) * blockHeight));
            return result;
        }

        // Translate a GS 256-byte base-pointer offset into the pixel origin inside an
        // existing target. This is block-accurate: a TBP/DBP may start at any of the 32
        // blocks within an 8 KiB page, not only at a page boundary.
        private static bool TryTranslateSurfaceBase(uint targetBaseBytes, uint targetWidthPixels,
            uint targetPsm, int targetHeight, uint sourceBaseBytes, out int sourceX, out int sourceY,
            out uint deltaBlocks)
        {
            sourceX = sourceY = 0;
            const uint gsBlocks = 0x400000u >> 8;
            uint targetBlock = (targetBaseBytes >> 8) & (gsBlocks - 1u);
            uint sourceBlock = (sourceBaseBytes >> 8) & (gsBlocks - 1u);
            deltaBlocks = (sourceBlock - targetBlock) & (gsBlocks - 1u);

            (uint pageW, uint pageH) = PagePixelDims(targetPsm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, targetWidthPixels) / pageW);
            if (pagesPerRow == 0)
                return false;
            uint pageIndex = deltaBlocks >> 5;
            uint blockInPage = deltaBlocks & 31u;
            uint pageY = pageIndex / pagesPerRow;
            uint pageX = pageIndex - pageY * pagesPerRow;

            byte[] bx, by;
            if (targetPsm == GSPsm.PSMZ16S)
            {
                bx = Block16SZOriginX; by = Block16SZOriginY;
            }
            else if (targetPsm == GSPsm.PSMCT16S)
            {
                bx = Block16SOriginX; by = Block16SOriginY;
            }
            else if (targetPsm == GSPsm.PSMZ16)
            {
                bx = Block16ZOriginX; by = Block16ZOriginY;
            }
            else if (targetPsm == GSPsm.PSMCT16)
            {
                bx = Block16OriginX; by = Block16OriginY;
            }
            else if (targetPsm == GSPsm.PSMZ32 || targetPsm == GSPsm.PSMZ24)
            {
                bx = Block32ZOriginX; by = Block32ZOriginY;
            }
            else
            {
                bx = Block32OriginX; by = Block32OriginY;
            }

            sourceX = checked((int)(pageX * pageW) + bx[blockInPage]);
            sourceY = checked((int)(pageY * pageH) + by[blockInPage]);
            return sourceX >= 0 && sourceY >= 0 && sourceY < Math.Max(1, targetHeight);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TryGetSurfaceBlockGeometry(uint psm, out byte[] originX, out byte[] originY,
            out int blockWidth, out int blockHeight)
        {
            if (psm == GSPsm.PSMT8)
            {
                originX = Block8OriginX; originY = Block8OriginY;
                blockWidth = 16; blockHeight = 16; return true;
            }
            if (psm == GSPsm.PSMT4)
            {
                originX = Block4OriginX; originY = Block4OriginY;
                blockWidth = 32; blockHeight = 16; return true;
            }
            if (psm == GSPsm.PSMZ16S)
            {
                originX = Block16SZOriginX; originY = Block16SZOriginY;
                blockWidth = 16; blockHeight = 8; return true;
            }
            if (psm == GSPsm.PSMCT16S)
            {
                originX = Block16SOriginX; originY = Block16SOriginY;
                blockWidth = 16; blockHeight = 8; return true;
            }
            if (psm == GSPsm.PSMZ16)
            {
                originX = Block16ZOriginX; originY = Block16ZOriginY;
                blockWidth = 16; blockHeight = 8; return true;
            }
            if (psm == GSPsm.PSMCT16)
            {
                originX = Block16OriginX; originY = Block16OriginY;
                blockWidth = 16; blockHeight = 8; return true;
            }
            if (psm == GSPsm.PSMZ32 || psm == GSPsm.PSMZ24)
            {
                originX = Block32ZOriginX; originY = Block32ZOriginY;
                blockWidth = 8; blockHeight = 8; return true;
            }
            if (psm == GSPsm.PSMCT32 || psm == GSPsm.PSMCT24 ||
                psm == GSPsm.PSMT8H || psm == GSPsm.PSMT4HL || psm == GSPsm.PSMT4HH)
            {
                originX = Block32OriginX; originY = Block32OriginY;
                blockWidth = 8; blockHeight = 8; return true;
            }

            originX = originY = null;
            blockWidth = blockHeight = 0;
            return false;
        }

        // GSOffset-style write->target translation at 256-byte block granularity.
        // Source and target may use unrelated bases and pitches; the shared physical
        // block address is the identity. Pixel offsets inside a block are preserved.
        // The rectangles one AddTranslatedDirtyBlocks call produces (one per page, up to four
        // per page for a shifted arrangement), joined before they reach the target's dirty
        // list: they all share one producer, so neighbours that make a rectangle are one
        // rectangle -- the join AddDirtyRect would do, without a list scan per piece. A
        // full-screen Z draw over the CT32 view of its own buffer gave ~100 pieces; Area 51
        // made ~900k AddDirtyRect calls a second, ~13 per batch.
        private readonly List<DirtyRect> translatedScratch = new(64);
        private static readonly bool NoTranslatedJoin = Environment.GetEnvironmentVariable("PX86_PS2_NO_TRANSLATEDJOIN") == "1"; // DIAG

        private void QueueTranslated(in DirtyRect r)
        {
            if (r.X1 <= r.X0 || r.Y1 <= r.Y0)
                return;
            DirtyRect q = r;
            if (!NoTranslatedJoin)
            {
                Span<DirtyRect> list = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(translatedScratch);
                for (int i = list.Length - 1; i >= 0; i--)
                {
                    ref DirtyRect p = ref list[i];
                    if (p.SrcX0 - p.X0 != q.SrcX0 - q.X0 || p.SrcY0 - p.Y0 != q.SrcY0 - q.Y0 ||
                        p.SrcBaseBytes != q.SrcBaseBytes || p.SrcWidthPixels != q.SrcWidthPixels || p.SrcPsm != q.SrcPsm ||
                        p.Rgb != q.Rgb || p.Alpha != q.Alpha || p.GpuDraw != q.GpuDraw ||
                        p.GpuChannels != q.GpuChannels || p.ImportChannels != q.ImportChannels ||
                        !ReferenceEquals(p.GpuSource, q.GpuSource))
                        continue;
                    bool rows = p.Y0 == q.Y0 && p.Y1 == q.Y1 && (p.X1 == q.X0 || q.X1 == p.X0);
                    bool cols = p.X0 == q.X0 && p.X1 == q.X1 && (p.Y1 == q.Y0 || q.Y1 == p.Y0);
                    bool inside = p.X0 <= q.X0 && p.Y0 <= q.Y0 && p.X1 >= q.X1 && p.Y1 >= q.Y1;
                    if (!rows && !cols && !inside)
                        continue;
                    if (inside)
                        return;
                    // Grow p and try the grown one against the rest (it may now meet another).
                    q.X0 = Math.Min(p.X0, q.X0); q.Y0 = Math.Min(p.Y0, q.Y0);
                    q.X1 = Math.Max(p.X1, q.X1); q.Y1 = Math.Max(p.Y1, q.Y1);
                    q.SrcX0 = q.X0 + (p.SrcX0 - p.X0);
                    q.SrcY0 = q.Y0 + (p.SrcY0 - p.Y0);
                    translatedScratch.RemoveAt(i);
                    list = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(translatedScratch);
                    i = list.Length;
                }
            }
            translatedScratch.Add(q);
        }

        private void FlushTranslated(VkColorTarget target)
        {
            for (int i = 0; i < translatedScratch.Count; i++)
                target.AddDirtyRect(translatedScratch[i]);
            translatedScratch.Clear();
        }

        private void FlushTranslated(VkDepthTarget target)
        {
            for (int i = 0; i < translatedScratch.Count; i++)
                target.AddDirtyRect(translatedScratch[i]);
            translatedScratch.Clear();
        }

        private bool AddTranslatedDirtyBlocks(VkColorTarget target,
            uint writeBaseBytes, uint writeWidthPixels, uint writePsm,
            int x, int y, int w, int h, bool writeRgb = true, bool writeAlpha = true,
            bool gpuDraw = false, byte gpuChannels = 0, VkColorTarget gpuSource = null,
            [CallerLineNumber] int callerLine = 0)
        {
            Diagnostics.TranslatedDirtyCalls[callerLine & 16383]++; // DIAG
            if (TdbLogLeft > 0 && TdbLogMode == "2" && Diagnostics.Headless.VBlankNow > 400) // DIAG
            {
                TdbLogLeft--;
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Gray, $"[TDBC] line {callerLine} write 0x{writeBaseBytes:X6} w {writeWidthPixels} psm {writePsm:X2} rect ({x},{y}) {w}x{h} -> C 0x{target.BaseBytes:X6} fbw {target.Fbw} psm {target.Psm:X2} {target.Width}x{target.Height} dirty {target.Dirty.Count}");
            }
            if (w <= 0 || h <= 0 ||
                !TryGetSurfaceBlockGeometry(writePsm, out byte[] srcBx, out byte[] srcBy,
                    out int srcBlockW, out int srcBlockH) ||
                !TryGetSurfaceBlockGeometry(target.Psm, out byte[] dstBx, out byte[] dstBy,
                    out int dstBlockW, out int dstBlockH) ||
                srcBlockW != dstBlockW || srcBlockH != dstBlockH)
                return false;

            uint pitch = Math.Max(64u, writeWidthPixels);

            // Same GS base, pitch and physical addressing permutation is already a
            // direct pixel mapping. Do not explode a streamed framebuffer IMAGE into
            // 256-byte block fragments and then reconstruct it through dozens of
            // independently offset imports. That path is only required for real
            // base/pitch/layout aliases.
            if (writeBaseBytes == target.BaseBytes &&
                pitch == Math.Max(64u, target.Fbw) &&
                ReferenceEquals(srcBx, dstBx) && ReferenceEquals(srcBy, dstBy))
            {
                int dx0 = Math.Clamp(x, 0, target.Width);
                int dy0 = Math.Clamp(y, 0, target.Height);
                int dx1 = Math.Clamp(x + w, dx0, target.Width);
                int dy1 = Math.Clamp(y + h, dy0, target.Height);
                if (dx1 <= dx0 || dy1 <= dy0)
                    return false;

                bool highLane = writePsm == GSPsm.PSMT8H ||
                                writePsm == GSPsm.PSMT4HL ||
                                writePsm == GSPsm.PSMT4HH;
                target.AddDirtyRect(new DirtyRect
                {
                    X0 = dx0, Y0 = dy0, X1 = dx1, Y1 = dy1,
                    SrcBaseBytes = highLane ? writeBaseBytes : target.BaseBytes,
                    SrcWidthPixels = highLane ? pitch : Math.Max(64u, target.Fbw),
                    SrcPsm = writePsm,
                    SrcX0 = dx0,
                    SrcY0 = dy0,
                    Rgb = !highLane && writeRgb,
                    Alpha = writeAlpha && writePsm != GSPsm.PSMCT24 && writePsm != GSPsm.PSMZ24,
                    GpuDraw = gpuDraw, GpuChannels = gpuChannels, GpuSource = gpuSource
                });
                return true;
            }

            (uint pageW, uint pageH) = PagePixelDims(writePsm);
            uint pagesPerRow = Math.Max(1u, pitch / pageW);
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
            int x1 = Math.Max(x0, x + w), y1 = Math.Max(y0, y + h);
            if (x1 <= x0 || y1 <= y0)
                return false;

            uint firstPageX = (uint)x0 / pageW;
            uint lastPageX = (uint)(x1 - 1) / pageW;
            uint firstPageY = (uint)y0 / pageH;
            uint lastPageY = (uint)(y1 - 1) / pageH;
            const uint blockMask = (0x400000u >> 8) - 1u;
            uint writeBaseBlock = (writeBaseBytes >> 8) & blockMask;
            int dirtyStartCount = target.Dirty.Count;

            for (uint py = firstPageY; py <= lastPageY; py++)
            {
                for (uint px = firstPageX; px <= lastPageX; px++)
                {
                    int pageOriginX = checked((int)(px * pageW));
                    int pageOriginY = checked((int)(py * pageH));
                    uint pageIndex = py * pagesPerRow + px;
                    // A page the write covers whole is a whole page of the target (same
                    // page shape): one rectangle, not 32 block pieces merged one by one.
                    if (x0 <= pageOriginX && y0 <= pageOriginY &&
                        pageOriginX + (int)pageW <= x1 && pageOriginY + (int)pageH <= y1 &&
                        !IsHighLanePsm(writePsm) &&
                        PagePixelDims(target.Psm) == (pageW, pageH))
                    {
                        uint pageBaseBytes = ((writeBaseBlock + pageIndex * 32u) & blockMask) << 8;
                        // Only a write page starting on a target page boundary is one
                        // target page. A block-offset write base (a texture streamed to
                        // base + N blocks) straddles two target pages and must take the
                        // per-block walk below; skipping it left those pages unmarked, so
                        // the target kept pixels the upload had replaced (Splinter Cell
                        // PT's lightmaps sampled night-vision pixels after it was off).
                        if (TryTranslateSurfaceBase(target.BaseBytes, target.Fbw, target.Psm,
                                target.Height, pageBaseBytes, out int ptx, out int pty, out uint pageDelta) &&
                            (pageDelta & 31u) == 0u)
                        {
                            uint tPagesPerRow = Math.Max(64u, target.Fbw) / pageW;
                            uint tPageRows = Math.Max(1u, ((uint)Math.Max(target.Height, 1) + pageH - 1u) / pageH);
                            if (pageDelta < tPagesPerRow * tPageRows * 32u)
                            {
                                int qx0 = ptx - dstBx[0], qy0 = pty - dstBy[0];
                                int cx0 = Math.Max(0, qx0), cy0 = Math.Max(0, qy0);
                                int cx1 = Math.Min(target.Width, qx0 + (int)pageW), cy1 = Math.Min(target.Height, qy0 + (int)pageH);
                                if (cx1 > cx0 && cy1 > cy0)
                                {
                                    bool samePerm = ReferenceEquals(srcBx, dstBx) && ReferenceEquals(srcBy, dstBy);
                                    QueueTranslated(new DirtyRect
                                    {
                                        X0 = cx0, Y0 = cy0, X1 = cx1, Y1 = cy1,
                                        SrcBaseBytes = target.BaseBytes,
                                        SrcWidthPixels = Math.Max(64u, target.Fbw),
                                        SrcPsm = samePerm ? writePsm : target.Psm,
                                        SrcX0 = cx0,
                                        SrcY0 = cy0,
                                        Rgb = writeRgb,
                                        Alpha = writeAlpha && writePsm != GSPsm.PSMCT24 && writePsm != GSPsm.PSMZ24,
                                        GpuDraw = gpuDraw, GpuChannels = gpuChannels, GpuSource = gpuSource
                                    });
                                }
                            }
                            continue;
                        }
                    }
                    // Part of a page, same block permutation and page shape, landing on a
                    // target page boundary: the part maps as one rectangle (the layout
                    // inside the page is identical), not up to 32 block pieces each merged
                    // into the dirty list. Tekken 5's main Z (pitch 640) drawn in small
                    // primitives over its pitch-320/192 views spent 12% of the GS worker
                    // walking blocks here.
                    if (!NoPartialPageMap && ReferenceEquals(srcBx, dstBx) && ReferenceEquals(srcBy, dstBy) &&
                        !IsHighLanePsm(writePsm) && PagePixelDims(target.Psm) == (pageW, pageH))
                    {
                        int pr = MapPartialPage(target.BaseBytes, target.Fbw, target.Psm, target.Width, target.Height,
                            writeBaseBlock, pageIndex, pageW, pageH, pageOriginX, pageOriginY, x0, y0, x1, y1, dstBx, dstBy,
                            out int mx0, out int my0, out int mx1, out int my1);
                        if (pr >= 0)
                        {
                            if (pr > 0)
                            {
                                QueueTranslated(new DirtyRect
                                {
                                    X0 = mx0, Y0 = my0, X1 = mx1, Y1 = my1,
                                    SrcBaseBytes = target.BaseBytes,
                                    SrcWidthPixels = Math.Max(64u, target.Fbw),
                                    SrcPsm = writePsm,
                                    SrcX0 = mx0,
                                    SrcY0 = my0,
                                    Rgb = writeRgb,
                                    Alpha = writeAlpha && writePsm != GSPsm.PSMCT24 && writePsm != GSPsm.PSMZ24,
                                    GpuDraw = gpuDraw, GpuChannels = gpuChannels, GpuSource = gpuSource
                                });
                                if (target.Dirty.Count + translatedScratch.Count - dirtyStartCount > 256)
                                    { FlushTranslated(target); return false; }
                            }
                            continue;
                        }
                    }
                    // Part of a page whose block arrangement differs from the target's only by a
                    // wrapping shift (Z32/Z24 vs CT32/CT24: block n of one is block n ^ 24 of
                    // the other, half a page across and down; the 16-bit Z/C pairs alike): at
                    // most four rectangles, not up to 32 blocks each merged into the dirty
                    // list. God of War II's Z24 draws over its CT24 views of the depth pages
                    // walked 11M blocks a second here.
                    if (!NoPartialPageMap && !ReferenceEquals(srcBx, dstBx) && !IsHighLanePsm(writePsm) &&
                        PagePixelDims(target.Psm) == (pageW, pageH) &&
                        TryBlockShift(srcBx, srcBy, dstBx, dstBy, pageW, pageH, out int shiftX, out int shiftY))
                    {
                        int pr = MapPartialPageShifted(target.BaseBytes, target.Fbw, target.Psm, target.Width, target.Height,
                            writeBaseBlock, pageIndex, pageW, pageH, pageOriginX, pageOriginY, x0, y0, x1, y1, dstBx, dstBy,
                            shiftX, shiftY, shiftedRects);
                        if (pr >= 0)
                        {
                            for (int k = 0; k < pr; k++)
                            {
                                int rx0 = shiftedRects[k * 4], ry0 = shiftedRects[k * 4 + 1];
                                QueueTranslated(new DirtyRect
                                {
                                    X0 = rx0, Y0 = ry0, X1 = shiftedRects[k * 4 + 2], Y1 = shiftedRects[k * 4 + 3],
                                    // Another permutation: read through the target's own PSM.
                                    SrcBaseBytes = target.BaseBytes,
                                    SrcWidthPixels = Math.Max(64u, target.Fbw),
                                    SrcPsm = target.Psm,
                                    SrcX0 = rx0,
                                    SrcY0 = ry0,
                                    Rgb = writeRgb,
                                    Alpha = writeAlpha && writePsm != GSPsm.PSMCT24 && writePsm != GSPsm.PSMZ24,
                                    GpuDraw = gpuDraw, GpuChannels = gpuChannels, GpuSource = gpuSource
                                });
                            }
                            if (target.Dirty.Count + translatedScratch.Count - dirtyStartCount > 256)
                                { FlushTranslated(target); return false; }
                            continue;
                        }
                    }
                    for (uint block = 0; block < 32u; block++)
                    {
                        Diagnostics.TranslatedDirtyBlocks[callerLine & 16383]++; // DIAG
                        int sx0 = pageOriginX + srcBx[block];
                        int sy0 = pageOriginY + srcBy[block];
                        int sx1 = sx0 + srcBlockW;
                        int sy1 = sy0 + srcBlockH;
                        int ix0 = Math.Max(x0, sx0), iy0 = Math.Max(y0, sy0);
                        int ix1 = Math.Min(x1, sx1), iy1 = Math.Min(y1, sy1);
                        if (ix1 <= ix0 || iy1 <= iy0)
                            continue;

                        uint absoluteBlock = (writeBaseBlock + pageIndex * 32u + block) & blockMask;
                        uint absoluteBaseBytes = absoluteBlock << 8;
                        if (!TryTranslateSurfaceBase(target.BaseBytes, target.Fbw, target.Psm,
                            target.Height, absoluteBaseBytes, out int tx0, out int ty0, out uint deltaBlocks))
                            continue;

                        (uint targetPageW, uint targetPageH) = PagePixelDims(target.Psm);
                        uint targetPitch = Math.Max(64u, target.Fbw);
                        uint targetPagesPerRow = targetPitch / targetPageW;
                        uint targetPageRows = Math.Max(1u, ((uint)Math.Max(target.Height, 1) + targetPageH - 1u) / targetPageH);
                        if (deltaBlocks >= targetPagesPerRow * targetPageRows * 32u)
                            continue;

                        int localX = ix0 - sx0, localY = iy0 - sy0;
                        int rw = ix1 - ix0, rh = iy1 - iy0;
                        int dx0 = tx0 + localX, dy0 = ty0 + localY;
                        int dx1 = dx0 + rw, dy1 = dy0 + rh;
                        if (dx1 <= 0 || dy1 <= 0 || dx0 >= target.Width || dy0 >= target.Height)
                            continue;

                        int clipLeft = Math.Max(0, -dx0), clipTop = Math.Max(0, -dy0);
                        int clipRight = Math.Max(0, dx1 - target.Width), clipBottom = Math.Max(0, dy1 - target.Height);
                        dx0 += clipLeft; dy0 += clipTop; dx1 -= clipRight; dy1 -= clipBottom;
                        int srcX0 = ix0 + clipLeft, srcY0 = iy0 + clipTop;
                        if (dx1 <= dx0 || dy1 <= dy0)
                            continue;

                        bool highLane = IsHighLanePsm(writePsm);
                        bool samePermutation = ReferenceEquals(srcBx, dstBx) && ReferenceEquals(srcBy, dstBy);
                        QueueTranslated(new DirtyRect
                        {
                            X0 = dx0, Y0 = dy0, X1 = dx1, Y1 = dy1,
                            // Physical overlap has already been translated into target
                            // coordinates. Read through target coordinates. The writer's
                            // PSM remains valid only when both surfaces share the exact
                            // block permutation; color/depth permutation aliases are read
                            // through the target PSM so GSOffset is not applied twice.
                            SrcBaseBytes = highLane ? writeBaseBytes : target.BaseBytes,
                            SrcWidthPixels = highLane ? pitch : Math.Max(64u, target.Fbw),
                            SrcPsm = highLane || samePermutation ? writePsm : target.Psm,
                            SrcX0 = highLane ? srcX0 : dx0,
                            SrcY0 = highLane ? srcY0 : dy0,
                            Rgb = !highLane && writeRgb,
                            Alpha = writeAlpha && writePsm != GSPsm.PSMCT24 && writePsm != GSPsm.PSMZ24,
                            GpuDraw = gpuDraw, GpuChannels = gpuChannels, GpuSource = gpuSource
                        });
                        if (target.Dirty.Count + translatedScratch.Count - dirtyStartCount > 256)
                            { FlushTranslated(target); return false; }
                    }
                }
            }

            // A shared page can contain no pixels inside this target's bounds.
            // Successful translation with no dirty pixels is not a failed mapping.
            FlushTranslated(target);
            return true;
        }

        private static readonly string TdbLogMode = Environment.GetEnvironmentVariable("PX86_PS2_TDBLOG"); // DIAG
        private static int TdbLogLeft = int.TryParse(Environment.GetEnvironmentVariable("PX86_PS2_TDBLOG_N"), out int tdbn) ? tdbn : 40; // DIAG
        private readonly int[] shiftedRects = new int[16];

        // Block arrangement pairs (by table identity) whose every block sits at the same
        // wrapping offset from one layout to the other; dx < 0 marks "not a shift".
        private static readonly List<(byte[] Sx, byte[] Sy, byte[] Dx, byte[] Dy, int ShX, int ShY)> blockShiftCache = new();

        private static bool TryBlockShift(byte[] srcBx, byte[] srcBy, byte[] dstBx, byte[] dstBy, uint pageW, uint pageH,
            out int shiftX, out int shiftY)
        {
            lock (blockShiftCache)
            {
                foreach (var e in blockShiftCache)
                {
                    if (ReferenceEquals(e.Sx, srcBx) && ReferenceEquals(e.Sy, srcBy) &&
                        ReferenceEquals(e.Dx, dstBx) && ReferenceEquals(e.Dy, dstBy))
                    {
                        shiftX = e.ShX; shiftY = e.ShY;
                        return shiftX >= 0;
                    }
                }
                int pw = (int)pageW, ph = (int)pageH;
                shiftX = ((dstBx[0] - srcBx[0]) % pw + pw) % pw;
                shiftY = ((dstBy[0] - srcBy[0]) % ph + ph) % ph;
                for (int n = 1; n < 32 && shiftX >= 0; n++)
                {
                    if ((srcBx[n] + shiftX) % pw != dstBx[n] || (srcBy[n] + shiftY) % ph != dstBy[n])
                        shiftX = shiftY = -1;
                }
                blockShiftCache.Add((srcBx, srcBy, dstBx, dstBy, shiftX, shiftY));
                return shiftX >= 0;
            }
        }

        // The part of write page `pageIndex` inside [x0,x1)x[y0,y1), in target coordinates,
        // when the target's block arrangement is the write's shifted by (shiftX, shiftY) with
        // wrap inside the page, and the page starts on a target page boundary. Writes up to
        // four rectangles (x0, y0, x1, y1) into rects. -1: not page-aligned (the caller walks
        // blocks); otherwise the rectangle count.
        private static int MapPartialPageShifted(uint targetBase, uint targetFbw, uint targetPsm, int targetWidth, int targetHeight,
            uint writeBaseBlock, uint pageIndex, uint pageW, uint pageH, int pageOriginX, int pageOriginY,
            int x0, int y0, int x1, int y1, byte[] dstBx, byte[] dstBy, int shiftX, int shiftY, int[] rects)
        {
            const uint blockMask = (0x400000u >> 8) - 1u;
            uint pageBaseBytes = ((writeBaseBlock + pageIndex * 32u) & blockMask) << 8;
            if (!TryTranslateSurfaceBase(targetBase, targetFbw, targetPsm, targetHeight, pageBaseBytes,
                    out int ptx, out int pty, out uint pageDelta))
                return 0;
            if ((pageDelta & 31u) != 0u)
                return -1;
            uint tPagesPerRow = Math.Max(64u, targetFbw) / pageW;
            uint tPageRows = Math.Max(1u, ((uint)Math.Max(targetHeight, 1) + pageH - 1u) / pageH);
            if (pageDelta >= tPagesPerRow * tPageRows * 32u)
                return 0;
            int pw = (int)pageW, ph = (int)pageH;
            int qx0 = ptx - dstBx[0], qy0 = pty - dstBy[0];
            int lx0 = Math.Max(x0, pageOriginX) - pageOriginX, lx1 = Math.Min(x1, pageOriginX + pw) - pageOriginX;
            int ly0 = Math.Max(y0, pageOriginY) - pageOriginY, ly1 = Math.Min(y1, pageOriginY + ph) - pageOriginY;
            if (lx1 <= lx0 || ly1 <= ly0)
                return 0;
            Span<int> xs = stackalloc int[4];
            Span<int> ys = stackalloc int[4];
            int nx = SplitShifted(lx0, lx1, shiftX, pw, xs);
            int ny = SplitShifted(ly0, ly1, shiftY, ph, ys);
            int n = 0;
            for (int j = 0; j < ny; j++)
            {
                for (int i = 0; i < nx; i++)
                {
                    int rx0 = Math.Max(0, qx0 + xs[i * 2]), rx1 = Math.Min(targetWidth, qx0 + xs[i * 2 + 1]);
                    int ry0 = Math.Max(0, qy0 + ys[j * 2]), ry1 = Math.Min(targetHeight, qy0 + ys[j * 2 + 1]);
                    if (rx1 <= rx0 || ry1 <= ry0)
                        continue;
                    rects[n * 4] = rx0; rects[n * 4 + 1] = ry0; rects[n * 4 + 2] = rx1; rects[n * 4 + 3] = ry1;
                    n++;
                }
            }
            return n;
        }

        // [a0, a1) inside a page of size `size`, moved by `shift` with wrap: one or two spans.
        private static int SplitShifted(int a0, int a1, int shift, int size, Span<int> spans)
        {
            int b0 = a0 + shift, b1 = a1 + shift;
            if (b0 >= size) { b0 -= size; b1 -= size; }
            if (b1 <= size)
            {
                spans[0] = b0; spans[1] = b1;
                return 1;
            }
            spans[0] = b0; spans[1] = size;
            spans[2] = 0; spans[3] = b1 - size;
            return 2;
        }
        private static readonly bool NoPaletteRecordId = Environment.GetEnvironmentVariable("PX86_PS2_NO_PALETTEID") == "1"; // DIAG
        private static readonly bool NoParkedGrow = Environment.GetEnvironmentVariable("PX86_PS2_NO_PARKEDGROW") == "1"; // DIAG

        // A palette upload's identity: its bytes plus its shape and format (salt).
        private static ulong PaletteBytesHash(ReadOnlySpan<byte> bytes, uint salt)
        {
            ulong h = 0xCBF29CE484222325UL ^ ((ulong)salt * 0xFF51AFD7ED558CCDUL) ^ (ulong)bytes.Length;
            ReadOnlySpan<ulong> words = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, ulong>(bytes);
            for (int i = 0; i < words.Length; i++)
                h = System.Numerics.BitOperations.RotateLeft((h ^ words[i]) * 0x87C37B91114253D5UL, 29);
            for (int i = words.Length * 8; i < bytes.Length; i++)
                h = (h ^ bytes[i]) * 0x100000001B3UL;
            h ^= h >> 33;
            h *= 0xC4CEB9FE1A85EC53UL;
            return h ^ (h >> 29);
        }
        private static readonly bool NoPartialPageMap = Environment.GetEnvironmentVariable("PX86_PS2_NO_PARTIALPAGE") == "1"; // DIAG

        // The part of write page `pageIndex` inside [x0,x1)x[y0,y1), in target coordinates,
        // when that page starts on a target page boundary (same block permutation and page
        // shape assumed by the caller). -1: not page-aligned (the caller walks blocks);
        // 0: nothing of the target; 1: the rectangle.
        private static int MapPartialPage(uint targetBase, uint targetFbw, uint targetPsm, int targetWidth, int targetHeight,
            uint writeBaseBlock, uint pageIndex, uint pageW, uint pageH, int pageOriginX, int pageOriginY,
            int x0, int y0, int x1, int y1, byte[] dstBx, byte[] dstBy,
            out int mx0, out int my0, out int mx1, out int my1)
        {
            mx0 = my0 = mx1 = my1 = 0;
            const uint blockMask = (0x400000u >> 8) - 1u;
            uint pageBaseBytes = ((writeBaseBlock + pageIndex * 32u) & blockMask) << 8;
            if (!TryTranslateSurfaceBase(targetBase, targetFbw, targetPsm, targetHeight, pageBaseBytes,
                    out int ptx, out int pty, out uint pageDelta))
                return 0;
            if ((pageDelta & 31u) != 0u)
                return -1;
            uint tPagesPerRow = Math.Max(64u, targetFbw) / pageW;
            uint tPageRows = Math.Max(1u, ((uint)Math.Max(targetHeight, 1) + pageH - 1u) / pageH);
            if (pageDelta >= tPagesPerRow * tPageRows * 32u)
                return 0;
            int qx0 = ptx - dstBx[0], qy0 = pty - dstBy[0];
            int ix0 = Math.Max(x0, pageOriginX), iy0 = Math.Max(y0, pageOriginY);
            int ix1 = Math.Min(x1, pageOriginX + (int)pageW), iy1 = Math.Min(y1, pageOriginY + (int)pageH);
            mx0 = Math.Max(0, qx0 + (ix0 - pageOriginX));
            my0 = Math.Max(0, qy0 + (iy0 - pageOriginY));
            mx1 = Math.Min(targetWidth, qx0 + (ix1 - pageOriginX));
            my1 = Math.Min(targetHeight, qy0 + (iy1 - pageOriginY));
            return mx1 > mx0 && my1 > my0 ? 1 : 0;
        }
        private bool AddTranslatedDirtyBlocks(VkDepthTarget target,
            uint writeBaseBytes, uint writeWidthPixels, uint writePsm,
            int x, int y, int w, int h, [CallerLineNumber] int callerLine = 0)
        {
            Diagnostics.TranslatedDirtyCalls[callerLine & 16383]++; // DIAG
            if (TdbLogLeft > 0 && TdbLogMode == "1") // DIAG
            {
                TdbLogLeft--;
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Gray, $"[TDB] line {callerLine} write 0x{writeBaseBytes:X6} w {writeWidthPixels} psm {writePsm:X2} rect ({x},{y}) {w}x{h} -> Z 0x{target.BaseBytes:X6} fbw {target.Fbw} psm {target.Psm:X2} {target.Width}x{target.Height}");
            }
            if (w <= 0 || h <= 0 ||
                !TryGetSurfaceBlockGeometry(writePsm, out byte[] srcBx, out byte[] srcBy,
                    out int srcBlockW, out int srcBlockH) ||
                !TryGetSurfaceBlockGeometry(target.Psm, out byte[] dstBx, out byte[] dstBy,
                    out int dstBlockW, out int dstBlockH) ||
                srcBlockW != dstBlockW || srcBlockH != dstBlockH)
                return false;

            uint pitch = Math.Max(64u, writeWidthPixels);

            if (writeBaseBytes == target.BaseBytes &&
                pitch == Math.Max(64u, target.Fbw) &&
                ReferenceEquals(srcBx, dstBx) && ReferenceEquals(srcBy, dstBy) &&
                writePsm != GSPsm.PSMT8H && writePsm != GSPsm.PSMT4HL &&
                writePsm != GSPsm.PSMT4HH)
            {
                int dx0 = Math.Clamp(x, 0, target.Width);
                int dy0 = Math.Clamp(y, 0, target.Height);
                int dx1 = Math.Clamp(x + w, dx0, target.Width);
                int dy1 = Math.Clamp(y + h, dy0, target.Height);
                if (dx1 <= dx0 || dy1 <= dy0)
                    return true;

                target.AddDirtyRect(new DirtyRect
                {
                    X0 = dx0, Y0 = dy0, X1 = dx1, Y1 = dy1,
                    // Import the containing Z value. A 24-bit write preserves the
                    // upper byte of a Z32 target and must not change its depth scale.
                    SrcBaseBytes = target.BaseBytes,
                    SrcWidthPixels = Math.Max(64u, target.Fbw),
                    SrcPsm = target.Psm,
                    SrcX0 = dx0,
                    SrcY0 = dy0,
                    Rgb = true,
                    Alpha = true
                });
                return true;
            }

            (uint pageW, uint pageH) = PagePixelDims(writePsm);
            uint pagesPerRow = Math.Max(1u, pitch / pageW);
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
            int x1 = Math.Max(x0, x + w), y1 = Math.Max(y0, y + h);
            if (x1 <= x0 || y1 <= y0)
                return false;

            uint firstPageX = (uint)x0 / pageW;
            uint lastPageX = (uint)(x1 - 1) / pageW;
            uint firstPageY = (uint)y0 / pageH;
            uint lastPageY = (uint)(y1 - 1) / pageH;
            const uint blockMask = (0x400000u >> 8) - 1u;
            uint writeBaseBlock = (writeBaseBytes >> 8) & blockMask;
            for (uint py = firstPageY; py <= lastPageY; py++)
            {
                for (uint px = firstPageX; px <= lastPageX; px++)
                {
                    int pageOriginX = checked((int)(px * pageW));
                    int pageOriginY = checked((int)(py * pageH));
                    uint pageIndex = py * pagesPerRow + px;
                    // A page the write covers whole is a whole page of the target (same
                    // page shape): one rectangle, not 32 block pieces.
                    if (x0 <= pageOriginX && y0 <= pageOriginY &&
                        pageOriginX + (int)pageW <= x1 && pageOriginY + (int)pageH <= y1 &&
                        !IsHighLanePsm(writePsm) &&
                        PagePixelDims(target.Psm) == (pageW, pageH))
                    {
                        uint pageBaseBytes = ((writeBaseBlock + pageIndex * 32u) & blockMask) << 8;
                        if (TryTranslateSurfaceBase(target.BaseBytes, target.Fbw, target.Psm,
                                target.Height, pageBaseBytes, out int ptx, out int pty, out uint pageDelta) &&
                            (pageDelta & 31u) == 0u)
                        {
                            uint tPitch = Math.Max(64u, target.Fbw);
                            uint tPagesPerRow = tPitch / pageW;
                            uint tPageRows = Math.Max(1u, ((uint)Math.Max(target.Height, 1) + pageH - 1u) / pageH);
                            if (pageDelta < tPagesPerRow * tPageRows * 32u)
                            {
                                int qx0 = ptx - dstBx[0], qy0 = pty - dstBy[0];
                                int cx0 = Math.Max(0, qx0), cy0 = Math.Max(0, qy0);
                                int cx1 = Math.Min(target.Width, qx0 + (int)pageW), cy1 = Math.Min(target.Height, qy0 + (int)pageH);
                                if (cx1 > cx0 && cy1 > cy0)
                                {
                                    QueueTranslated(new DirtyRect
                                    {
                                        X0 = cx0, Y0 = cy0, X1 = cx1, Y1 = cy1,
                                        SrcBaseBytes = target.BaseBytes,
                                        SrcWidthPixels = tPitch,
                                        SrcPsm = target.Psm,
                                        SrcX0 = cx0,
                                        SrcY0 = cy0,
                                        Rgb = true,
                                        Alpha = true
                                    });
                                }
                            }
                            continue;
                        }
                        // A block-offset write page straddles two target pages: per-block walk.
                    }
                    // Part of a page with the same permutation and page shape: one rectangle
                    // (see the color overload).
                    if (!NoPartialPageMap && ReferenceEquals(srcBx, dstBx) && ReferenceEquals(srcBy, dstBy) &&
                        !IsHighLanePsm(writePsm) && PagePixelDims(target.Psm) == (pageW, pageH))
                    {
                        int pr = MapPartialPage(target.BaseBytes, target.Fbw, target.Psm, target.Width, target.Height,
                            writeBaseBlock, pageIndex, pageW, pageH, pageOriginX, pageOriginY, x0, y0, x1, y1, dstBx, dstBy,
                            out int mx0, out int my0, out int mx1, out int my1);
                        if (pr >= 0)
                        {
                            if (pr > 0)
                            {
                                QueueTranslated(new DirtyRect
                                {
                                    X0 = mx0, Y0 = my0, X1 = mx1, Y1 = my1,
                                    SrcBaseBytes = target.BaseBytes,
                                    SrcWidthPixels = Math.Max(64u, target.Fbw),
                                    SrcPsm = target.Psm,
                                    SrcX0 = mx0,
                                    SrcY0 = my0,
                                    Rgb = true,
                                    Alpha = true
                                });
                            }
                            continue;
                        }
                    }
                    // Part of a page whose block arrangement is a wrapping shift of the
                    // target's: at most four rectangles (see the color overload).
                    if (!NoPartialPageMap && !ReferenceEquals(srcBx, dstBx) && !IsHighLanePsm(writePsm) &&
                        PagePixelDims(target.Psm) == (pageW, pageH) &&
                        TryBlockShift(srcBx, srcBy, dstBx, dstBy, pageW, pageH, out int shiftX, out int shiftY))
                    {
                        int pr = MapPartialPageShifted(target.BaseBytes, target.Fbw, target.Psm, target.Width, target.Height,
                            writeBaseBlock, pageIndex, pageW, pageH, pageOriginX, pageOriginY, x0, y0, x1, y1, dstBx, dstBy,
                            shiftX, shiftY, shiftedRects);
                        if (pr >= 0)
                        {
                            for (int k = 0; k < pr; k++)
                            {
                                int rx0 = shiftedRects[k * 4], ry0 = shiftedRects[k * 4 + 1];
                                QueueTranslated(new DirtyRect
                                {
                                    X0 = rx0, Y0 = ry0, X1 = shiftedRects[k * 4 + 2], Y1 = shiftedRects[k * 4 + 3],
                                    SrcBaseBytes = target.BaseBytes,
                                    SrcWidthPixels = Math.Max(64u, target.Fbw),
                                    SrcPsm = target.Psm,
                                    SrcX0 = rx0,
                                    SrcY0 = ry0,
                                    Rgb = true,
                                    Alpha = true
                                });
                            }
                            continue;
                        }
                    }
                    for (uint block = 0; block < 32u; block++)
                    {
                        Diagnostics.TranslatedDirtyBlocks[callerLine & 16383]++; // DIAG
                        int sx0 = pageOriginX + srcBx[block];
                        int sy0 = pageOriginY + srcBy[block];
                        int sx1 = sx0 + srcBlockW;
                        int sy1 = sy0 + srcBlockH;
                        int ix0 = Math.Max(x0, sx0), iy0 = Math.Max(y0, sy0);
                        int ix1 = Math.Min(x1, sx1), iy1 = Math.Min(y1, sy1);
                        if (ix1 <= ix0 || iy1 <= iy0)
                            continue;

                        uint absoluteBlock = (writeBaseBlock + pageIndex * 32u + block) & blockMask;
                        uint absoluteBaseBytes = absoluteBlock << 8;
                        if (!TryTranslateSurfaceBase(target.BaseBytes, target.Fbw, target.Psm,
                            target.Height, absoluteBaseBytes, out int tx0, out int ty0, out uint deltaBlocks))
                            continue;

                        (uint targetPageW, uint targetPageH) = PagePixelDims(target.Psm);
                        uint targetPitch = Math.Max(64u, target.Fbw);
                        uint targetPagesPerRow = targetPitch / targetPageW;
                        uint targetPageRows = Math.Max(1u, ((uint)Math.Max(target.Height, 1) + targetPageH - 1u) / targetPageH);
                        if (deltaBlocks >= targetPagesPerRow * targetPageRows * 32u)
                            continue;

                        int localX = ix0 - sx0, localY = iy0 - sy0;
                        int rw = ix1 - ix0, rh = iy1 - iy0;
                        int dx0 = tx0 + localX, dy0 = ty0 + localY;
                        int dx1 = dx0 + rw, dy1 = dy0 + rh;
                        if (dx1 <= 0 || dy1 <= 0 || dx0 >= target.Width || dy0 >= target.Height)
                            continue;

                        int clipLeft = Math.Max(0, -dx0), clipTop = Math.Max(0, -dy0);
                        int clipRight = Math.Max(0, dx1 - target.Width), clipBottom = Math.Max(0, dy1 - target.Height);
                        dx0 += clipLeft; dy0 += clipTop; dx1 -= clipRight; dy1 -= clipBottom;
                        if (dx1 <= dx0 || dy1 <= dy0)
                            continue;

                        QueueTranslated(new DirtyRect
                        {
                            X0 = dx0, Y0 = dy0, X1 = dx1, Y1 = dy1,
                            SrcBaseBytes = target.BaseBytes,
                            SrcWidthPixels = targetPitch,
                            SrcPsm = target.Psm,
                            SrcX0 = dx0,
                            SrcY0 = dy0,
                            Rgb = true,
                            Alpha = true
                        });
                    }
                }
            }

            // A valid physical mapping can touch only the allocation margin.
            FlushTranslated(target);
            return true;
        }

        // A write the block translation cannot map onto this view (another block shape: a
        // 4/8-bit upload over a 32-bit view): the GS pages it touched, re-read whole through
        // the view's own format. The same bytes a retirement would re-import for those
        // pages, without discarding the view's other pages.
        private bool AddTouchedPagesDirty(VkColorTarget target,
            uint writeBaseBytes, uint writeWidthPixels, uint writePsm, int x, int y, int w, int h,
            bool writeRgb = true, bool writeAlpha = true, bool gpuDraw = false,
            byte gpuChannels = 0, VkColorTarget gpuSource = null, byte importChannels = 0)
        {
            if (importChannels != 0)
            {
                writeRgb = (importChannels & 7) != 0;
                writeAlpha = (importChannels & 8) != 0;
            }
            if (w <= 0 || h <= 0 || IsHighLanePsm(writePsm) ||
                !TryGetSurfaceBlockGeometry(target.Psm, out byte[] dstBx, out byte[] dstBy, out _, out _))
                return false;
            (uint pageW, uint pageH) = PagePixelDims(writePsm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, writeWidthPixels) / pageW);
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
            int x1 = x + w, y1 = y + h;
            if (x1 <= x0 || y1 <= y0)
                return false;
            (uint tPageW, uint tPageH) = PagePixelDims(target.Psm);
            uint tPitch = Math.Max(64u, target.Fbw);
            uint tPagesPerRow = Math.Max(1u, tPitch / tPageW);
            uint tPageRows = Math.Max(1u, ((uint)Math.Max(target.Height, 1) + tPageH - 1u) / tPageH);
            int added = 0;
            for (uint py = (uint)y0 / pageH; py <= (uint)(y1 - 1) / pageH; py++)
            {
                for (uint px = (uint)x0 / pageW; px <= (uint)(x1 - 1) / pageW; px++)
                {
                    // The write's page may straddle two physical pages (a block-aligned base).
                    uint start = (writeBaseBytes + (py * pagesPerRow + px) * 8192u) & 0x3FFFFFu;
                    uint firstPhysical = start >> 13, lastPhysical = ((start + 8191u) & 0x3FFFFFu) >> 13;
                    for (uint k = 0; k < 2u; k++)
                    {
                        uint physical = k == 0 ? firstPhysical : lastPhysical;
                        if (k == 1 && physical == firstPhysical)
                            break;
                        if (!TryTranslateSurfaceBase(target.BaseBytes, target.Fbw, target.Psm, target.Height,
                                physical << 13, out int tx, out int ty, out uint delta))
                            continue;
                        if ((delta & 31u) != 0u)
                            return false;
                        if (delta >= tPagesPerRow * tPageRows * 32u)
                            continue;
                        int qx0 = tx - dstBx[0], qy0 = ty - dstBy[0];
                        int cx0 = Math.Max(0, qx0), cy0 = Math.Max(0, qy0);
                        int cx1 = Math.Min(target.Width, qx0 + (int)tPageW), cy1 = Math.Min(target.Height, qy0 + (int)tPageH);
                        if (cx1 <= cx0 || cy1 <= cy0)
                            continue;
                        if (++added > 512)
                            return false;
                        target.AddDirtyRect(new DirtyRect
                        {
                            X0 = cx0, Y0 = cy0, X1 = cx1, Y1 = cy1,
                            SrcBaseBytes = target.BaseBytes, SrcWidthPixels = tPitch, SrcPsm = target.Psm,
                            SrcX0 = cx0, SrcY0 = cy0,
                            Rgb = writeRgb,
                            Alpha = writeAlpha && writePsm != GSPsm.PSMCT24 && writePsm != GSPsm.PSMZ24,
                            GpuDraw = gpuDraw, GpuChannels = gpuChannels, GpuSource = gpuSource,
                            ImportChannels = importChannels
                        });
                    }
                }
            }
            return true;
        }

        private bool AddTouchedPagesDirty(VkDepthTarget target,
            uint writeBaseBytes, uint writeWidthPixels, uint writePsm, int x, int y, int w, int h)
        {
            if (w <= 0 || h <= 0 || IsHighLanePsm(writePsm) ||
                !TryGetSurfaceBlockGeometry(target.Psm, out byte[] dstBx, out byte[] dstBy, out _, out _))
                return false;
            (uint pageW, uint pageH) = PagePixelDims(writePsm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, writeWidthPixels) / pageW);
            int x0 = Math.Max(0, x), y0 = Math.Max(0, y);
            int x1 = x + w, y1 = y + h;
            if (x1 <= x0 || y1 <= y0)
                return false;
            (uint tPageW, uint tPageH) = PagePixelDims(target.Psm);
            uint tPitch = Math.Max(64u, target.Fbw);
            uint tPagesPerRow = Math.Max(1u, tPitch / tPageW);
            uint tPageRows = Math.Max(1u, ((uint)Math.Max(target.Height, 1) + tPageH - 1u) / tPageH);
            int added = 0;
            for (uint py = (uint)y0 / pageH; py <= (uint)(y1 - 1) / pageH; py++)
            {
                for (uint px = (uint)x0 / pageW; px <= (uint)(x1 - 1) / pageW; px++)
                {
                    // The write's page may straddle two physical pages (a block-aligned base).
                    uint start = (writeBaseBytes + (py * pagesPerRow + px) * 8192u) & 0x3FFFFFu;
                    uint firstPhysical = start >> 13, lastPhysical = ((start + 8191u) & 0x3FFFFFu) >> 13;
                    for (uint k = 0; k < 2u; k++)
                    {
                        uint physical = k == 0 ? firstPhysical : lastPhysical;
                        if (k == 1 && physical == firstPhysical)
                            break;
                        if (!TryTranslateSurfaceBase(target.BaseBytes, target.Fbw, target.Psm, target.Height,
                                physical << 13, out int tx, out int ty, out uint delta))
                            continue;
                        if ((delta & 31u) != 0u)
                            return false;
                        if (delta >= tPagesPerRow * tPageRows * 32u)
                            continue;
                        int qx0 = tx - dstBx[0], qy0 = ty - dstBy[0];
                        int cx0 = Math.Max(0, qx0), cy0 = Math.Max(0, qy0);
                        int cx1 = Math.Min(target.Width, qx0 + (int)tPageW), cy1 = Math.Min(target.Height, qy0 + (int)tPageH);
                        if (cx1 <= cx0 || cy1 <= cy0)
                            continue;
                        if (++added > 512)
                            return false;
                        target.AddDirtyRect(new DirtyRect
                        {
                            X0 = cx0, Y0 = cy0, X1 = cx1, Y1 = cy1,
                            SrcBaseBytes = target.BaseBytes, SrcWidthPixels = tPitch, SrcPsm = target.Psm,
                            SrcX0 = cx0, SrcY0 = cy0,
                            Rgb = true,
                            Alpha = true
                        });
                    }
                }
            }
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TargetPitchCompatibleForRect(VkColorTarget target, uint sourceWidthPixels,
            uint sourcePsm, int sourceX, int sourceY, int width, int height)
        {
            (uint sourcePageW, uint sourcePageH) = PagePixelDims(sourcePsm);
            (uint targetPageW, uint targetPageH) = PagePixelDims(target.Psm);
            if (sourcePageW != targetPageW || sourcePageH != targetPageH)
                return false;

            uint sourcePagesPerRow = Math.Max(64u, sourceWidthPixels) / sourcePageW;
            uint targetPagesPerRow = Math.Max(64u, target.Fbw) / targetPageW;
            if (sourcePagesPerRow == targetPagesPerRow)
                return true;

            // Different TBW/FBW values only change the address when page Y advances.
            // A source footprint contained in its current page row has identical block
            // progression and can remain a direct host-target sample.
            int pageRowY = sourceY % (int)sourcePageH;
            return pageRowY + Math.Max(1, height) <= (int)sourcePageH;
        }

        // The texels [lo, hiExclusive) one axis of a batch can sample, from its 10.4 UV
        // extent and the CLAMP mode. Nearest sampling reads floor(u) of a coordinate inside
        // the extent, so the floored extent is exact; bilinear also reads the next texel.
        // REGION_REPEAT addresses (u & MSK) | FIX, which is not monotonic in u, so a short
        // span is evaluated texel by texel (an 8-bit reinterpretation pass samples an
        // 8-texel span with e.g. MSK=0x3F7, FIX=0x008). Anything that cannot be bounded to one
        // span inside the texture (perspective STQ, a REPEAT that wraps) is the whole axis.
        internal static void TextureAxisRange(int declared, int minFixed, int maxFixed,
            bool useUv, uint wrap, int regionMin, int regionMax, bool linear, out int lo, out int hiExclusive)
        {
            declared = Math.Max(1, declared);
            lo = 0;
            hiExclusive = declared;

            int a = (Math.Min(minFixed, maxFixed) - (linear ? 8 : 0)) >> 4;
            int b = ((Math.Max(minFixed, maxFixed) - (linear ? 8 : 0)) >> 4) + (linear ? 1 : 0);

            if (wrap == 3u)
            {
                // regionMin = MSK, regionMax = FIX (CLAMP MINU/MINV, MAXU/MAXV).
                int msk = regionMin, fix = regionMax;
                int min, max;
                if (useUv && b - a < declared)
                {
                    min = int.MaxValue;
                    max = int.MinValue;
                    for (int u = a; u <= b; u++)
                    {
                        int c = (u & msk) | fix;
                        if (c < min) min = c;
                        if (c > max) max = c;
                    }
                }
                else
                {
                    min = fix;
                    max = msk | fix;
                }
                lo = min;
                hiExclusive = max + 1;
                return;
            }
            if (!useUv)
            {
                if (wrap == 2u)
                {
                    lo = regionMin;
                    hiExclusive = Math.Max(regionMin, regionMax) + 1;
                }
                return;
            }

            if (wrap == 0u)
            {
                if (b - a >= declared || (a & ~(declared - 1)) != (b & ~(declared - 1)))
                    return;
                a &= declared - 1;
                b &= declared - 1;
            }
            else
            {
                int lower = wrap == 2u ? regionMin : 0;
                int upper = wrap == 2u ? Math.Max(regionMin, regionMax) : declared - 1;
                a = Math.Clamp(a, lower, upper);
                b = Math.Clamp(b, lower, upper);
            }
            lo = a;
            hiExclusive = b + 1;
        }

        // Target lookup uses a rectangle rooted at TEX0's base. Return a conservative
        // addressed prefix, not the coordinate span: U=320..640 needs texel 640, not
        // merely 320 texels. ST/Q uses the full address domain until traced separately.
        internal static int TextureAxisExtent(int declared, int minFixed, int maxFixed,
            bool useUv, uint wrap, int regionMin, int regionMax, bool linear)
        {
            declared = Math.Max(1, declared);
            if (wrap == 3u)
                return (regionMin | regionMax) + 1;
            if (!useUv)
                return wrap == 2u ? Math.Max(regionMin, regionMax) + 1 : declared;

            int lo = (Math.Min(minFixed, maxFixed) - (linear ? 8 : 0)) >> 4;
            int hi = ((Math.Max(minFixed, maxFixed) - (linear ? 8 : 0)) >> 4) + (linear ? 1 : 0);
            if (wrap == 0u)
            {
                if (hi - lo >= declared || (lo & ~(declared - 1)) != (hi & ~(declared - 1)))
                    return declared;
                return (hi & (declared - 1)) + 1;
            }
            int lower = wrap == 2u ? regionMin : 0;
            int upper = wrap == 2u ? Math.Max(regionMin, regionMax) : declared - 1;
            return Math.Clamp(hi, lower, upper) + 1;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TargetCoversSourceRect(VkColorTarget target, int sourceX, int sourceY,
            int width, int height, bool requireRgb = true, bool requireAlpha = false)
        {
            if (target == null || !target.HasValid)
                return false;
            int x1 = sourceX + Math.Max(1, width);
            int y1 = sourceY + Math.Max(1, height);
            byte required = (byte)((requireRgb ? 7 : 0) | (requireAlpha ? 8 : 0));
            return sourceX >= target.ValidX0 && sourceY >= target.ValidY0 &&
                   x1 <= target.ValidX1 && y1 <= target.ValidY1 &&
                   target.MissingValidChannels(sourceX, sourceY, x1, y1, required) == 0;
        }

        // Texture-from-target acceptance. A sampled rect routinely runs past the edge of
        // the target image by the bilinear footprint or a power-of-two TW/TH (a 448-row
        // frame read as 450 rows). For a target whose base IS the texture base, the part
        // of the rect beyond the image is not held against it; every texel inside the
        // image must still be valid. An offset/region match must contain the whole rect.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TargetUsableForSourceRect(VkColorTarget target, int sourceX, int sourceY,
            int width, int height, bool requireRgb, bool requireAlpha)
        {
            if (sourceX != 0 || sourceY != 0)
                return TargetCoversSourceRect(target, sourceX, sourceY, width, height, requireRgb, requireAlpha);

            // Only the part of the rect past the target image itself is forgiven: inside
            // the image, every requested texel must still be valid, as before.
            return TargetCoversSourceRect(target, 0, 0,
                Math.Min(Math.Max(1, width), target?.Width ?? 0),
                Math.Min(Math.Max(1, height), target?.Height ?? 0),
                requireRgb, requireAlpha);
        }

        private static (uint W, uint H) PagePixelDims(uint psm) => psm switch
        {
            0x02u or 0x0Au or 0x32u or 0x3Au => (64u, 64u),
            0x13u => (128u, 64u),
            0x14u => (128u, 128u),
            _ => (64u, 32u),
        };

        // Page span [first, last) a surface occupies. GS page addresses are linear.
        private static (uint First, uint Count) PageSpan(uint baseBytes, uint widthPixels, uint psm, uint heightPixels)
        {
            (uint pw, uint ph) = PagePixelDims(psm);
            uint pitch = Math.Max(64u, widthPixels);
            uint pagesPerRow = Math.Max(1u, pitch / pw);
            uint pageRows = Math.Max(1u, (heightPixels + ph - 1) / ph);
            uint columns = (pitch + pw - 1u) / pw;
            // FBP/TBP are 256/2048-byte units, not 8 KiB page units. Each
            // logical GS page starts at baseBytes + n*8192; if baseBytes is
            // inside a physical page, its final blocks spill into the next one.
            // Omitting that page loses live-target aliases and skips GPU VRAM
            // resolves for textures uploaded over a resident render target.
            uint spill = (baseBytes & 0x1FFFu) != 0u ? 1u : 0u;
            return (baseBytes >> 13, (pageRows - 1u) * pagesPerRow + columns + spill);
        }

        private void EnsureSurfacePageIndex()
        {
            ulong generation = surfaces.Generation;
            if (indexedSurfaceGeneration == generation)
                return;

            for (int i = 0; i < 512; i++)
            {
                colorTargetPageUsers[i].Clear();
                depthTargetPageUsers[i].Clear();
            }

            foreach (VkColorTarget target in surfaces.ColorTargets)
            {
                uint height = (uint)Math.Max(1, target.Height);
                (uint first, uint count) = PageSpan(
                    target.BaseBytes, Math.Max(64u, target.Fbw), target.Psm, height);
                count = Math.Min(count, 512u);
                for (uint page = 0; page < count; page++)
                {
                    int index = (int)((first + page) & 511u);
                    colorTargetPageUsers[index].Add(target);
                }
            }

            foreach (VkDepthTarget target in surfaces.DepthTargets)
            {
                uint height = (uint)Math.Max(1, target.Height);
                (uint first, uint count) = PageSpan(
                    target.BaseBytes, Math.Max(64u, target.Fbw), target.Psm, height);
                count = Math.Min(count, 512u);
                for (uint page = 0; page < count; page++)
                {
                    int index = (int)((first + page) & 511u);
                    depthTargetPageUsers[index].Add(target);
                }
            }

            indexedSurfaceGeneration = generation;
        }

        private void CollectSurfaceCandidatesPages(uint firstPage, uint pageCount)
        {
            EnsureSurfacePageIndex();
            colorTargetCandidateScratch.Clear();
            depthTargetCandidateScratch.Clear();

            uint stamp = ++surfaceCandidateStamp;
            if (stamp == 0)
            {
                surfaceCandidateStamp = stamp = 1;
                foreach (VkColorTarget target in surfaces.ColorTargets)
                    target.CandidateStamp = 0;
                foreach (VkDepthTarget target in surfaces.DepthTargets)
                    target.CandidateStamp = 0;
            }

            uint pages = Math.Min(512u, Math.Max(1u, pageCount));
            for (uint i = 0; i < pages; i++)
            {
                int page = (int)((firstPage + i) & 511u);

                List<VkColorTarget> colorUsers = colorTargetPageUsers[page];
                if (colorUsers.Count != 0)
                {
                    for (int j = 0; j < colorUsers.Count; j++)
                    {
                        VkColorTarget target = colorUsers[j];
                        if (target.CandidateStamp != stamp)
                        {
                            target.CandidateStamp = stamp;
                            colorTargetCandidateScratch.Add(target);
                        }
                    }
                }

                List<VkDepthTarget> depthUsers = depthTargetPageUsers[page];
                if (depthUsers.Count != 0)
                {
                    for (int j = 0; j < depthUsers.Count; j++)
                    {
                        VkDepthTarget target = depthUsers[j];
                        if (target.CandidateStamp != stamp)
                        {
                            target.CandidateStamp = stamp;
                            depthTargetCandidateScratch.Add(target);
                        }
                    }
                }
            }
        }

        private void CollectSurfaceCandidates(uint baseBytes, uint widthPixels, uint psm, int heightPixels)
        {
            (uint first, uint count) = PageSpan(baseBytes, widthPixels, psm,
                (uint)Math.Max(1, heightPixels));
            CollectSurfaceCandidatesPages(first, count);
        }

        // Draw alias checks only need surfaces subscribed to pages the actual write
        // rectangle can touch. Using PageSpan(..., y + h) here made a small draw low
        // on the target walk every preceding page row before the exact overlap test.
        private void CollectSurfaceCandidatesRect(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height)
        {
            EnsureSurfacePageIndex();
            colorTargetCandidateScratch.Clear();
            depthTargetCandidateScratch.Clear();

            if (width <= 0 || height <= 0)
                return;

            uint stamp = ++surfaceCandidateStamp;
            if (stamp == 0)
            {
                surfaceCandidateStamp = stamp = 1;
                foreach (VkColorTarget target in surfaces.ColorTargets)
                    target.CandidateStamp = 0;
                foreach (VkDepthTarget target in surfaces.DepthTargets)
                    target.CandidateStamp = 0;
            }

            // Match WriteRectPagesIntersectSurface's clipping exactly so candidate
            // narrowing can only remove pages the final overlap test could never use.
            long x0 = Math.Max(0, x);
            long y0 = Math.Max(0, y);
            long x1 = Math.Max(x0 + 1, (long)x + width);
            long y1 = Math.Max(y0 + 1, (long)y + height);

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint basePage = (baseBytes >> 13) & 511u;
            // A logical GS page based partway into a physical page straddles
            // two physical pages. Candidate gathering must include both;
            // the exact overlap test below can reject any false positives.
            bool splitPhysicalPage = (baseBytes & 0x1FFFu) != 0u;
            uint firstCol = (uint)(x0 / pageW);
            uint lastCol = (uint)((x1 - 1) / pageW);
            uint firstRow = (uint)(y0 / pageH);
            uint lastRow = (uint)((y1 - 1) / pageH);

            for (uint row = firstRow; row <= lastRow; row++)
            {
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    int page = (int)((basePage + rowPage + col) & 511u);

                    List<VkColorTarget> colorUsers = colorTargetPageUsers[page];
                    for (int i = 0; i < colorUsers.Count; i++)
                    {
                        VkColorTarget target = colorUsers[i];
                        if (target.CandidateStamp == stamp)
                            continue;
                        target.CandidateStamp = stamp;
                        colorTargetCandidateScratch.Add(target);
                    }

                    List<VkDepthTarget> depthUsers = depthTargetPageUsers[page];
                    for (int i = 0; i < depthUsers.Count; i++)
                    {
                        VkDepthTarget target = depthUsers[i];
                        if (target.CandidateStamp == stamp)
                            continue;
                        target.CandidateStamp = stamp;
                        depthTargetCandidateScratch.Add(target);
                    }

                    if (splitPhysicalPage)
                    {
                        int spillPage = (page + 1) & 511;
                        List<VkColorTarget> spillColors = colorTargetPageUsers[spillPage];
                        for (int i = 0; i < spillColors.Count; i++)
                        {
                            VkColorTarget target = spillColors[i];
                            if (target.CandidateStamp == stamp)
                                continue;
                            target.CandidateStamp = stamp;
                            colorTargetCandidateScratch.Add(target);
                        }
                        List<VkDepthTarget> spillDepths = depthTargetPageUsers[spillPage];
                        for (int i = 0; i < spillDepths.Count; i++)
                        {
                            VkDepthTarget target = spillDepths[i];
                            if (target.CandidateStamp == stamp)
                                continue;
                            target.CandidateStamp = stamp;
                            depthTargetCandidateScratch.Add(target);
                        }
                    }
                }
            }
        }

        // GS local memory is a 4 MiB ring: page 511 is followed by page 0. Treat page
        // footprints as wrapped intervals instead of host-linear ranges.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool PageSpansIntersect(uint aFirst, uint aCount, uint bFirst, uint bCount)
        {
            const uint PageCount = 512u;
            if (aCount == 0u || bCount == 0u)
                return false;
            if (aCount >= PageCount || bCount >= PageCount)
                return true;

            aFirst &= PageCount - 1u;
            bFirst &= PageCount - 1u;
            uint aEnd = aFirst + aCount;
            uint bEnd = bFirst + bCount;

            if (aEnd <= PageCount && bEnd <= PageCount)
                return aFirst < bEnd && bFirst < aEnd;

            // Split either wrapped interval into at most two non-wrapped pieces.
            uint a0Count = Math.Min(aCount, PageCount - aFirst);
            uint a1Count = aCount - a0Count;
            uint b0Count = Math.Min(bCount, PageCount - bFirst);
            uint b1Count = bCount - b0Count;

            if (aFirst < bFirst + b0Count && bFirst < aFirst + a0Count)
                return true;
            if (a1Count != 0u && 0u < bFirst + b0Count && bFirst < a1Count)
                return true;
            if (b1Count != 0u && aFirst < b1Count && 0u < aFirst + a0Count)
                return true;
            return a1Count != 0u && b1Count != 0u;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AddDecodedPage(ref VkDecodedTexture t, uint page)
        {
            page &= 511u;
            ulong bit = 1UL << (int)(page & 63u);
            switch (page >> 6)
            {
                case 0: t.Pages0 |= bit; break;
                case 1: t.Pages1 |= bit; break;
                case 2: t.Pages2 |= bit; break;
                case 3: t.Pages3 |= bit; break;
                case 4: t.Pages4 |= bit; break;
                case 5: t.Pages5 |= bit; break;
                case 6: t.Pages6 |= bit; break;
                default: t.Pages7 |= bit; break;
            }
        }

        private static void AddDecodedRangePages(ref VkDecodedTexture t, uint baseBytes, uint sizeBytes)
        {
            if (sizeBytes == 0)
                return;
            uint first = (baseBytes >> 13) & 511u;
            uint offset = baseBytes & 8191u;
            uint count = Math.Max(1u, (offset + sizeBytes + 8191u) >> 13);
            for (uint i = 0; i < count; i++)
                AddDecodedPage(ref t, first + i);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void AddDecodedLogicalPage(ref VkDecodedTexture t, uint baseBlock, uint logicalPage)
        {
            uint firstBlock = (baseBlock + logicalPage * 32u) & 0x3FFFu;
            uint lastBlock = (firstBlock + 31u) & 0x3FFFu;
            AddDecodedPage(ref t, firstBlock >> 5);
            if ((firstBlock >> 5) != (lastBlock >> 5))
                AddDecodedPage(ref t, lastBlock >> 5);
        }

        private void RegisterDecodedTexturePages(VkDecodedTexture t, uint dataBase, uint pitchPixels,
            uint psm, uint widthPixels, uint heightPixels, uint clutBase, uint clutSize)
        {
            t.Pages0 = t.Pages1 = t.Pages2 = t.Pages3 = 0;
            t.Pages4 = t.Pages5 = t.Pages6 = t.Pages7 = 0;

            AddDecodedTexturePages(t, dataBase, pitchPixels, psm, widthPixels, heightPixels);
            AddDecodedRangePages(ref t, clutBase, clutSize);
            SubscribeDecodedTexturePages(t);
        }

        private static void AddDecodedTexturePages(VkDecodedTexture t, uint dataBase, uint pitchPixels,
            uint psm, uint widthPixels, uint heightPixels, uint originX = 0, uint originY = 0)
        {
            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, pitchPixels) / pageW);
            uint firstCol = originX / pageW, firstRow = originY / pageH;
            uint endCol = Math.Max(firstCol + 1u, (originX + Math.Max(1u, widthPixels) + pageW - 1u) / pageW);
            uint endRow = Math.Max(firstRow + 1u, (originY + Math.Max(1u, heightPixels) + pageH - 1u) / pageH);
            uint baseBlock = (dataBase >> 8) & 0x3FFFu;

            for (uint row = firstRow; row < endRow; row++)
            {
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col < endCol; col++)
                    AddDecodedLogicalPage(ref t, baseBlock, rowPage + col);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SubscribeDecodedPageWord(VkDecodedTexture t, ulong bits, int basePage)
        {
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                decodedPageUsers[basePage + bit].Add(t);
                bits &= bits - 1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void UnregisterDecodedPageWord(VkDecodedTexture t, ulong bits, int basePage)
        {
            while (bits != 0)
            {
                int bit = System.Numerics.BitOperations.TrailingZeroCount(bits);
                decodedPageUsers[basePage + bit].Remove(t);
                bits &= bits - 1;
            }
        }

        private void SubscribeDecodedTexturePages(VkDecodedTexture t)
        {
            SubscribeDecodedPageWord(t, t.Pages0, 0);
            SubscribeDecodedPageWord(t, t.Pages1, 64);
            SubscribeDecodedPageWord(t, t.Pages2, 128);
            SubscribeDecodedPageWord(t, t.Pages3, 192);
            SubscribeDecodedPageWord(t, t.Pages4, 256);
            SubscribeDecodedPageWord(t, t.Pages5, 320);
            SubscribeDecodedPageWord(t, t.Pages6, 384);
            SubscribeDecodedPageWord(t, t.Pages7, 448);
        }

        private void UnregisterDecodedTexturePages(VkDecodedTexture t)
        {
            UnregisterDecodedPageWord(t, t.Pages0, 0);
            UnregisterDecodedPageWord(t, t.Pages1, 64);
            UnregisterDecodedPageWord(t, t.Pages2, 128);
            UnregisterDecodedPageWord(t, t.Pages3, 192);
            UnregisterDecodedPageWord(t, t.Pages4, 256);
            UnregisterDecodedPageWord(t, t.Pages5, 320);
            UnregisterDecodedPageWord(t, t.Pages6, 384);
            UnregisterDecodedPageWord(t, t.Pages7, 448);
            t.Pages0 = t.Pages1 = t.Pages2 = t.Pages3 = 0;
            t.Pages4 = t.Pages5 = t.Pages6 = t.Pages7 = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkDecodedPageChanged(uint page, ulong generation)
        {
            page &= 511u;
            if (vramPageGeneration[page] == generation)
                return;
            vramPageGeneration[page] = generation;
            List<VkDecodedTexture> users = decodedPageUsers[page];
            if (users.Count == 0)
                return;
            for (int i = 0; i < users.Count; i++)
                users[i].Stale = true;
        }

        // Vertex alpha of the batch, from TrackBatchVertex and the strip run.
        private uint batchAlphaMin = 255, batchAlphaMax;

        // What the alpha test does to this whole batch: 1 every fragment passes, 2 every
        // fragment fails, 0 not provable. As is bounded by the texel range the draw's palette
        // or TEXA allows and the batch's vertex alpha (interpolation stays between its
        // vertices, filtering between its texels), widened by one for the shader's rounding.
        // A pass that nothing can reach draws nothing, so a decided batch is one pass with no
        // ordering between primitives at all.
        private int AlphaOutcome(in VkDrawConfig cfg, in DrawAnalysis analysis, bool imageIsDecodedTexture)
        {
            if (cfg.Aa1Enabled)
                return 0;
            uint lo = batchAlphaMin, hi = batchAlphaMax;
            if (cfg.TextureEnabled && ((cfg.Tex0 >> 34) & 1UL) != 0UL)
            {
                if (!imageIsDecodedTexture || !analysis.AtKnown || ((cfg.Tex0 >> 35) & 3UL) != 0UL)
                    return 0;
                lo = (analysis.AtMin * lo) >> 7;
                hi = (analysis.AtMax * hi) >> 7;
            }
            lo = lo == 0u ? 0u : lo - 1u;
            hi = hi + 1u;
            uint aref = cfg.AlphaRef;
            switch (cfg.AlphaTest)
            {
                case 2u: return hi < aref ? 1 : lo >= aref ? 2 : 0;   // LESS
                case 3u: return hi <= aref ? 1 : lo > aref ? 2 : 0;   // LEQUAL
                case 4u: return lo > aref || hi < aref ? 2 : 0;       // EQUAL
                case 5u: return lo >= aref ? 1 : hi < aref ? 2 : 0;   // GEQUAL
                case 6u: return lo > aref ? 1 : hi <= aref ? 2 : 0;   // GREATER
                case 7u: return lo > aref || hi < aref ? 1 : 0;       // NOTEQUAL
                default: return 0;
            }
        }

        internal static bool VramMarkGrid = true;
        private static readonly byte[][] blockGridOrigins = new byte[8][];
        private static readonly byte[][] blockGrids = new byte[8][];
        private static int blockGridCount;

        // Grid cell -> block of a page layout: the inverse of its origin tables, built once
        // per layout. Null when the 32 blocks do not fill a grid of their size exactly.
        private static byte[] BlockGrid(byte[] originX, byte[] originY, int blockWidth, int blockHeight, int columns)
        {
            for (int i = 0; i < blockGridCount; i++)
                if (ReferenceEquals(blockGridOrigins[i], originX))
                    return blockGrids[i];
            byte[] grid = new byte[32];
            bool[] seen = new bool[32];
            bool whole = columns > 0 && 32 % columns == 0;
            for (int block = 0; block < 32 && whole; block++)
            {
                int cell = originY[block] / blockHeight * columns + originX[block] / blockWidth;
                if (originX[block] % blockWidth != 0 || originY[block] % blockHeight != 0 ||
                    originX[block] / blockWidth >= columns || cell >= 32 || seen[cell])
                {
                    whole = false;
                    break;
                }
                seen[cell] = true;
                grid[cell] = (byte)block;
            }
            if (blockGridCount < blockGridOrigins.Length)
            {
                blockGridOrigins[blockGridCount] = originX;
                blockGrids[blockGridCount] = whole ? grid : null;
                blockGridCount++;
            }
            return whole ? grid : null;
        }

        private void MarkVramRectChanged(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return;

            ulong generation = ++vramGenerationCounter;
            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;

            int x0 = Math.Max(0, x);
            int y0 = Math.Max(0, y);
            int x1 = Math.Max(x + width, 0);
            int y1 = Math.Max(y + height, 0);
            if (x1 <= x0 || y1 <= y0)
                return;

            if (TryGetSurfaceBlockGeometry(psm, out byte[] blockOriginX, out byte[] blockOriginY,
                out int blockWidth, out int blockHeight))
            {
                uint firstCol = (uint)x0 / pageW;
                uint lastCol = (uint)(x1 - 1) / pageW;
                uint firstRow = (uint)y0 / pageH;
                uint lastRow = (uint)(y1 - 1) / pageH;
                int columnHeight = blockHeight >> 2;

                for (uint row = firstRow; row <= lastRow; row++)
                {
                    int pageY = checked((int)(row * pageH));
                    uint rowPage = row * pagesPerRow;
                    bool rowCovered = y0 <= pageY && pageY + (int)pageH <= y1;
                    for (uint col = firstCol; col <= lastCol; col++)
                    {
                        int pageX = checked((int)(col * pageW));
                        uint logicalPage = rowPage + col;

                        // A page the rect covers whole: every block and every column of it
                        // takes this generation. Its 32 blocks are contiguous in the block
                        // ring unless they wrap at 0x4000, so that is two vector fills and
                        // the page(s) they sit in -- not 32 geometry tests and 160 scalar
                        // stores. Partly covered pages and the wrap keep the exact walk.
                        uint pageFirstBlock = (baseBlock + logicalPage * 32u) & 0x3FFFu;
                        if (rowCovered && x0 <= pageX && pageX + (int)pageW <= x1 && (pageFirstBlock & 31u) == 0)
                        {
                            // A page-aligned page (every frame/Z buffer): one stamp.
                            vramPageWholeGeneration[pageFirstBlock >> 5] = generation;
                            MarkDecodedPageChanged(pageFirstBlock >> 5, generation);
                            continue;
                        }
                        if (rowCovered && x0 <= pageX && pageX + (int)pageW <= x1 && pageFirstBlock <= 0x4000u - 32u)
                        {
                            vramBlockGeneration.AsSpan((int)pageFirstBlock, 32).Fill(generation);
                            vramColumnGeneration.AsSpan((int)(pageFirstBlock << 2), 128).Fill(generation);
                            MarkDecodedPageChanged(pageFirstBlock >> 5, generation);
                            if ((pageFirstBlock & 31u) != 0)
                                MarkDecodedPageChanged((pageFirstBlock + 31u) >> 5, generation);
                            continue;
                        }

                        // Only the grid cells the rect reaches: a batch's rect is a few blocks
                        // of a page, and this runs for its colour and its depth on every flush.
                        int gridColumns = (int)pageW / blockWidth;
                        byte[] blockAt = VramMarkGrid ? BlockGrid(blockOriginX, blockOriginY, blockWidth, blockHeight, gridColumns) : null;
                        int cellX0 = 0, cellY0 = 0, cellX1 = 7, cellY1 = 3;
                        if (blockAt != null)
                        {
                            cellX0 = Math.Max(x0 - pageX, 0) / blockWidth;
                            cellY0 = Math.Max(y0 - pageY, 0) / blockHeight;
                            cellX1 = (Math.Min(x1 - pageX, (int)pageW) - 1) / blockWidth;
                            cellY1 = (Math.Min(y1 - pageY, (int)pageH) - 1) / blockHeight;
                        }
                        else
                        {
                            cellX0 = 0; cellY0 = 0; cellX1 = 31; cellY1 = 0;
                        }
                        for (int cellY = cellY0; cellY <= cellY1; cellY++)
                        for (int cellX = cellX0; cellX <= cellX1; cellX++)
                        {
                            uint block = blockAt != null ? blockAt[cellY * gridColumns + cellX] : (uint)cellX;
                            int bx0 = pageX + blockOriginX[block];
                            int by0 = pageY + blockOriginY[block];
                            int bx1 = bx0 + blockWidth;
                            int by1 = by0 + blockHeight;
                            if (x1 <= bx0 || bx1 <= x0 || y1 <= by0 || by1 <= y0)
                                continue;

                            uint absoluteBlock = (baseBlock + logicalPage * 32u + block) & 0x3FFFu;
                            vramBlockGeneration[absoluteBlock] = generation;
                            int firstColumn = (Math.Max(y0, by0) - by0) / columnHeight;
                            int lastColumn = (Math.Min(y1, by1) - by0 - 1) / columnHeight;
                            uint columnBase = absoluteBlock << 2;
                            for (int column = firstColumn; column <= lastColumn; column++)
                                vramColumnGeneration[columnBase + (uint)column] = generation;
                            MarkDecodedPageChanged(absoluteBlock >> 5, generation);
                        }
                    }
                }
                return;
            }

            // Packed T8/T4 fallback: retain page granularity until their exact inverse
            // block geometry is promoted into the surface translator.
            uint ux0 = (uint)x0;
            uint uy0 = (uint)y0;
            uint ux1 = (uint)(x1 - 1);
            uint uy1 = (uint)(y1 - 1);
            uint firstPageCol = ux0 / pageW;
            uint lastPageCol = ux1 / pageW;
            uint firstPageRow = uy0 / pageH;
            uint lastPageRow = uy1 / pageH;

            for (uint row = firstPageRow; row <= lastPageRow; row++)
            {
                uint rowPage = row * pagesPerRow;
                for (uint col = firstPageCol; col <= lastPageCol; col++)
                {
                    uint firstBlock = (baseBlock + (rowPage + col) * 32u) & 0x3FFFu;
                    for (uint block = 0; block < 32u; block++)
                    {
                        uint absoluteBlock = (firstBlock + block) & 0x3FFFu;
                        vramBlockGeneration[absoluteBlock] = generation;
                        uint columnBase = absoluteBlock << 2;
                        vramColumnGeneration[columnBase] = generation;
                        vramColumnGeneration[columnBase + 1u] = generation;
                        vramColumnGeneration[columnBase + 2u] = generation;
                        vramColumnGeneration[columnBase + 3u] = generation;
                    }
                    MarkDecodedPageChanged(firstBlock >> 5, generation);
                    uint lastBlock = (firstBlock + 31u) & 0x3FFFu;
                    if ((firstBlock >> 5) != (lastBlock >> 5))
                        MarkDecodedPageChanged(lastBlock >> 5, generation);
                }
            }
        }

        // Exact page-footprint test for a rectangular GS local-memory write against a
        // complete render-target surface. Unlike PageSpan(base, pitch, psm, y + h),
        // this does not treat every page before the write's Y coordinate as touched.
        // Each source page-row contributes only the columns intersected by x..x+w.
        private static bool WriteRectPagesIntersectSurface(
            uint writeBaseBytes, uint writeWidthPixels, uint writePsm,
            int x, int y, int w, int h,
            uint targetBaseBytes, uint targetWidthPixels, uint targetPsm, uint targetHeightPixels)
        {
            if (w <= 0 || h <= 0)
                return false;

            (uint wpw, uint wph) = PagePixelDims(writePsm);
            uint writePitch = Math.Max(64u, writeWidthPixels);
            // Indexed TBW=1 is 64 pixels, i.e. less than a 128-pixel GS
            // page. Its physical page pitch is one, never zero.
            uint writePagesPerRow = Math.Max(1u, writePitch / wpw);

            long x0 = Math.Max(0, x);
            long y0 = Math.Max(0, y);
            long x1 = Math.Max(x0 + 1, (long)x + w);
            long y1 = Math.Max(y0 + 1, (long)y + h);

            uint firstWriteCol = (uint)(x0 / wpw);
            uint lastWriteCol = (uint)((x1 - 1) / wpw);
            uint firstWriteRow = (uint)(y0 / wph);
            uint lastWriteRow = (uint)((y1 - 1) / wph);

            (uint targetFirst, uint targetCount) = PageSpan(
                targetBaseBytes, Math.Max(64u, targetWidthPixels), targetPsm, Math.Max(1u, targetHeightPixels));
            ulong writeBasePage = writeBaseBytes >> 13;

            // Every row lies inside the write's overall page span, so a target that misses
            // that span misses every row -- the usual answer, settled in one test. When the
            // rows are contiguous (one row, or a full-pitch write) the span IS their union
            // and the test is exact; only a partial-width multi-row write walks its rows.
            uint rowPages = lastWriteCol - firstWriteCol + 1u;
            uint spanBegin = (uint)(writeBasePage + (ulong)firstWriteRow * writePagesPerRow + firstWriteCol);
            uint spill = (writeBaseBytes & 0x1FFFu) != 0u ? 1u : 0u;
            uint spanCount = (lastWriteRow - firstWriteRow) * writePagesPerRow + rowPages + spill;
            if (!PageSpansIntersect(spanBegin, spanCount, targetFirst, targetCount))
                return false;
            if (firstWriteRow == lastWriteRow || rowPages >= writePagesPerRow)
                return true;

            for (uint row = firstWriteRow; row <= lastWriteRow; row++)
            {
                uint rowBegin = (uint)(writeBasePage + (ulong)row * writePagesPerRow + firstWriteCol);
                uint rowCount = lastWriteCol - firstWriteCol + 1u + spill;
                if (PageSpansIntersect(rowBegin, rowCount, targetFirst, targetCount))
                    return true;
            }

            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong GetVramRangeGeneration(uint baseBytes, uint sizeBytes)
        {
            if (sizeBytes == 0)
                return 0;

            const uint VramMask = 0x003FFFFFu;
            uint first = (baseBytes & VramMask) >> 13;
            uint last = ((baseBytes + sizeBytes - 1u) & VramMask) >> 13;
            ulong max = 0;

            if (first <= last && sizeBytes <= VramSizeBytes)
            {
                for (uint p = first; p <= last; p++)
                    if (vramPageGeneration[p] > max) max = vramPageGeneration[p];
            }
            else
            {
                for (uint p = first; p < 512; p++)
                    if (vramPageGeneration[p] > max) max = vramPageGeneration[p];
                for (uint p = 0; p <= last; p++)
                    if (vramPageGeneration[p] > max) max = vramPageGeneration[p];
            }

            return max;
        }

        private ulong GetVramRectGeneration(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return 0;

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;

            uint x0 = (uint)Math.Max(0, x);
            uint y0 = (uint)Math.Max(0, y);
            uint x1 = (uint)Math.Max(x + width - 1, 0);
            uint y1 = (uint)Math.Max(y + height - 1, 0);
            uint firstCol = x0 / pageW;
            uint lastCol = x1 / pageW;
            uint firstRow = y0 / pageH;
            uint lastRow = y1 / pageH;
            ulong max = 0;

            for (uint row = firstRow; row <= lastRow; row++)
            {
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    uint firstBlock = (baseBlock + (rowPage + col) * 32u) & 0x3FFFu;
                    uint lastBlock = (firstBlock + 31u) & 0x3FFFu;
                    ulong g0 = vramPageGeneration[(firstBlock >> 5) & 511u];
                    if (g0 > max) max = g0;
                    uint p1 = (lastBlock >> 5) & 511u;
                    if (p1 != ((firstBlock >> 5) & 511u))
                    {
                        ulong g1 = vramPageGeneration[p1];
                        if (g1 > max) max = g1;
                    }
                }
            }

            return max;
        }

        // Newest change to any GS column a rectangle of this PSM covers. Exact for the
        // in-place passes that read and write the same blocks one column at a time
        // (an 8x2 CT32 strip is one column), where block granularity reports every
        // strip as changed by the strip before it.
        private ulong GetVramColumnRectGeneration(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return 0;

            if (!TryGetSurfaceBlockGeometry(psm, out byte[] blockOriginX, out byte[] blockOriginY,
                out int blockWidth, out int blockHeight))
            {
                return GetVramBlockRectGeneration(baseBytes, widthPixels, psm, x, y, width, height);
            }

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;
            int x0 = Math.Max(0, x);
            int y0 = Math.Max(0, y);
            int x1 = Math.Max(x + width, 0);
            int y1 = Math.Max(y + height, 0);
            if (x1 <= x0 || y1 <= y0)
                return 0;

            int columnHeight = blockHeight >> 2;
            uint firstCol = (uint)x0 / pageW;
            uint lastCol = (uint)(x1 - 1) / pageW;
            uint firstRow = (uint)y0 / pageH;
            uint lastRow = (uint)(y1 - 1) / pageH;
            ulong max = 0;

            for (uint row = firstRow; row <= lastRow; row++)
            {
                int pageY = checked((int)(row * pageH));
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    int pageX = checked((int)(col * pageW));
                    uint logicalPage = rowPage + col;
                    for (uint block = 0; block < 32u; block++)
                    {
                        int bx0 = pageX + blockOriginX[block];
                        int by0 = pageY + blockOriginY[block];
                        int bx1 = bx0 + blockWidth;
                        int by1 = by0 + blockHeight;
                        if (x1 <= bx0 || bx1 <= x0 || y1 <= by0 || by1 <= y0)
                            continue;

                        uint absoluteBlock = (baseBlock + logicalPage * 32u + block) & 0x3FFFu;
                        uint columnBase = absoluteBlock << 2;
                        ulong whole = vramPageWholeGeneration[absoluteBlock >> 5];
                        if (whole > max)
                            max = whole;
                        int firstColumn = (Math.Max(y0, by0) - by0) / columnHeight;
                        int lastColumn = (Math.Min(y1, by1) - by0 - 1) / columnHeight;
                        for (int column = firstColumn; column <= lastColumn; column++)
                        {
                            ulong generation = vramColumnGeneration[columnBase + (uint)column];
                            if (generation > max)
                                max = generation;
                        }
                    }
                }
            }

            return max;
        }

        // Returns a single-level decoded texture that already holds current texels for the
        // whole rectangle this draw samples: nothing has written any of those GS columns
        // since it was decoded and its CLUT is unchanged. Such a draw needs no target
        // resolve and no decode. Return the entry itself so Flush can reuse the verified
        // hit without repeating its VRAM generation walk in GetOrDecodeTexture.
        private VkDecodedTexture FindCurrentDecodedTexture(in VkDrawConfig cfg, in GSState.TextureState tex,
            int needX0, int needY0, int needX1, int needY1)
        {
            ulong tex0Key = cfg.Tex0 & ~((0x7UL << 34) | (0x7UL << 61));
            if (!decodedTextures.TryGetValue(new DecodedTextureKey(tex0Key, cfg.TexA, 0, 0, 0), out VkDecodedTexture hit))
                return null;
            return DecodedRectCurrent(hit, in cfg, in tex, needX0, needY0, needX1, needY1) ? hit : null;
        }

        private bool DecodedRectCurrent(VkDecodedTexture hit, in VkDrawConfig cfg, in GSState.TextureState tex,
            int needX0, int needY0, int needX1, int needY1)
        {
            int w = (int)tex.Width;
            int h = (int)tex.Height;
            needX0 = Math.Clamp(needX0, 0, w - 1);
            needY0 = Math.Clamp(needY0, 0, h - 1);
            needX1 = Math.Clamp(needX1, needX0 + 1, w);
            needY1 = Math.Clamp(needY1, needY0 + 1, h);
            if (needX0 < hit.ValidX0 || needY0 < hit.ValidY0 || needX1 > hit.ValidX1 || needY1 > hit.ValidY1)
                return false;
            if (hit.ClutSize != 0 && hit.ClutGeneration != GetClutGeneration(hit))
                return false;
            GetMipLayout(in cfg, in tex, 0, out uint tbp, out uint tbw, out _, out _);
            return !VramColumnRectNewerThan(tbp * 256u, tbw * 64u, tex.PSM,
                needX0, needY0, needX1 - needX0, needY1 - needY0, hit.DecodedAtGeneration);
        }

        // GetVramColumnRectGeneration(...) > generation, exactly, without the full walk:
        // every writer of a block or column also stamps its page (MarkDecodedPageChanged),
        // so a page stamped no later than `generation` holds no newer column and is
        // skipped whole, and the walk stops at the first newer column.
        private bool VramColumnRectNewerThan(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height, ulong generation)
        {
            if (width <= 0 || height <= 0)
                return false;

            if (!TryGetSurfaceBlockGeometry(psm, out byte[] blockOriginX, out byte[] blockOriginY,
                out int blockWidth, out int blockHeight))
            {
                return GetVramBlockRectGeneration(baseBytes, widthPixels, psm, x, y, width, height) > generation;
            }

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;
            int x0 = Math.Max(0, x);
            int y0 = Math.Max(0, y);
            int x1 = Math.Max(x + width, 0);
            int y1 = Math.Max(y + height, 0);
            if (x1 <= x0 || y1 <= y0)
                return false;

            int columnHeight = blockHeight >> 2;
            uint firstCol = (uint)x0 / pageW;
            uint lastCol = (uint)(x1 - 1) / pageW;
            uint firstRow = (uint)y0 / pageH;
            uint lastRow = (uint)(y1 - 1) / pageH;

            for (uint row = firstRow; row <= lastRow; row++)
            {
                int pageY = checked((int)(row * pageH));
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    uint logicalPage = rowPage + col;
                    // The logical page's 32 blocks lie in one GS page or straddle two.
                    uint pageFirstBlock = (baseBlock + logicalPage * 32u) & 0x3FFFu;
                    if (vramPageGeneration[pageFirstBlock >> 5] <= generation &&
                        vramPageGeneration[((pageFirstBlock + 31u) & 0x3FFFu) >> 5] <= generation)
                        continue;

                    int pageX = checked((int)(col * pageW));
                    for (uint block = 0; block < 32u; block++)
                    {
                        int bx0 = pageX + blockOriginX[block];
                        int by0 = pageY + blockOriginY[block];
                        int bx1 = bx0 + blockWidth;
                        int by1 = by0 + blockHeight;
                        if (x1 <= bx0 || bx1 <= x0 || y1 <= by0 || by1 <= y0)
                            continue;

                        uint absoluteBlock = (baseBlock + logicalPage * 32u + block) & 0x3FFFu;
                        if (vramPageWholeGeneration[absoluteBlock >> 5] > generation)
                            return true;
                        uint columnBase = absoluteBlock << 2;
                        int firstColumn = (Math.Max(y0, by0) - by0) / columnHeight;
                        int lastColumn = (Math.Min(y1, by1) - by0 - 1) / columnHeight;
                        for (int column = firstColumn; column <= lastColumn; column++)
                            if (vramColumnGeneration[columnBase + (uint)column] > generation)
                                return true;
                    }
                }
            }
            return false;
        }

        private ulong GetVramBlockRectGeneration(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return 0;

            if (!TryGetSurfaceBlockGeometry(psm, out byte[] blockOriginX, out byte[] blockOriginY,
                out int blockWidth, out int blockHeight))
            {
                return GetVramRectGeneration(baseBytes, widthPixels, psm, x, y, width, height);
            }

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;
            int x0 = Math.Max(0, x);
            int y0 = Math.Max(0, y);
            int x1 = Math.Max(x + width, 0);
            int y1 = Math.Max(y + height, 0);
            if (x1 <= x0 || y1 <= y0)
                return 0;

            uint firstCol = (uint)x0 / pageW;
            uint lastCol = (uint)(x1 - 1) / pageW;
            uint firstRow = (uint)y0 / pageH;
            uint lastRow = (uint)(y1 - 1) / pageH;
            ulong max = 0;

            for (uint row = firstRow; row <= lastRow; row++)
            {
                int pageY = checked((int)(row * pageH));
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    int pageX = checked((int)(col * pageW));
                    uint logicalPage = rowPage + col;
                    for (uint block = 0; block < 32u; block++)
                    {
                        int bx0 = pageX + blockOriginX[block];
                        int by0 = pageY + blockOriginY[block];
                        int bx1 = bx0 + blockWidth;
                        int by1 = by0 + blockHeight;
                        if (x1 <= bx0 || bx1 <= x0 || y1 <= by0 || by1 <= y0)
                            continue;

                        uint absoluteBlock = (baseBlock + logicalPage * 32u + block) & 0x3FFFu;
                        ulong generation = vramBlockGeneration[absoluteBlock];
                        if (generation > max)
                            max = generation;
                        ulong whole = vramPageWholeGeneration[absoluteBlock >> 5];
                        if (whole > max)
                            max = whole;
                    }
                }
            }

            return max;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkVramRangeChanged(uint baseBytes, uint sizeBytes)
        {
            if (sizeBytes == 0)
                return;

            ulong generation = ++vramGenerationCounter;
            const uint VramMask = 0x003FFFFFu;
            uint first = (baseBytes & VramMask) >> 13;
            uint last = ((baseBytes + sizeBytes - 1u) & VramMask) >> 13;

            // Columns are 64 linear bytes and blocks 256, so a byte range maps onto both
            // exactly; a range of the whole of VRAM or more marks all of it.
            uint columnCount = sizeBytes >= VramSizeBytes ? 65536u
                : (((baseBytes & VramMask) + sizeBytes - 1u) >> 6) - ((baseBytes & VramMask) >> 6) + 1u;
            uint firstColumn = (baseBytes & VramMask) >> 6;
            for (uint i = 0; i < columnCount; i++)
            {
                uint column = (firstColumn + i) & 0xFFFFu;
                vramColumnGeneration[column] = generation;
                vramBlockGeneration[column >> 2] = generation;
            }

            if (first <= last && sizeBytes <= VramSizeBytes)
            {
                for (uint p = first; p <= last; p++)
                    MarkDecodedPageChanged(p, generation);
            }
            else
            {
                for (uint p = first; p < 512; p++)
                    MarkDecodedPageChanged(p, generation);
                for (uint p = 0; p <= last; p++)
                    MarkDecodedPageChanged(p, generation);
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong GetClutGeneration(uint start, uint end)
        {
            if (end <= start)
                return 0;

            uint firstBank = Math.Min(63u, start >> 4);
            uint lastBank = Math.Min(63u, (end - 1u) >> 4);
            ulong generation = 0;
            for (uint bank = firstBank; bank <= lastBank; bank++)
                generation = System.Numerics.BitOperations.RotateLeft(generation, 7) ^ clutBankGeneration[bank];
            return generation;
        }

        private ulong GetClutGeneration(VkDecodedTexture texture)
        {
            ulong generation = GetClutGeneration(texture.ClutStart, texture.ClutEnd);
            return texture.Clut32
                ? System.Numerics.BitOperations.RotateLeft(generation, 29) ^ GetClutGeneration(texture.ClutStart + 256u, texture.ClutEnd + 256u)
                : generation;
        }

        private static void SetDecodedClutRange(VkDecodedTexture entry, in GSState.TextureState tex)
        {
            bool indexed4 = tex.PSM == 0x14u || tex.PSM == 0x24u || tex.PSM == 0x2Cu;
            bool clut16 = tex.CPSM == 0x02u || tex.CPSM == 0x0Au;
            entry.Clut32 = !clut16;
            entry.ClutStart = (tex.CSA & (clut16 ? 0x1Fu : 0x0Fu)) << 4;
            entry.ClutEnd = indexed4 ? entry.ClutStart + 16u : clut16 ? entry.ClutStart + 256u : 256u;
        }

        private void MarkClutRangeWritten(uint start, uint end, ulong generation)
        {
            uint firstBank = Math.Min(63u, start >> 4);
            uint lastBank = Math.Min(63u, (end - 1u) >> 4);
            for (uint bank = firstBank; bank <= lastBank; bank++)
                clutBankGeneration[bank] = generation ^ ((ulong)(bank + 1u) * 0x9E3779B97F4A7C15UL);
        }

        private void EnsureClutReadable(bool compute, bool fragment, [CallerLineNumber] int callerLine = 0)
        {
            VkPipelineStageFlags2 dstStage = VkPipelineStageFlags2.None;
            VkAccessFlags2 dstAccess = VkAccessFlags2.None;
            if (compute && clutNeedsComputeVisibility)
            {
                dstStage |= VkPipelineStageFlags2.ComputeShader;
                dstAccess |= VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite;
            }
            if (fragment && clutNeedsFragmentVisibility)
            {
                dstStage |= VkPipelineStageFlags2.FragmentShader;
                dstAccess |= VkAccessFlags2.ShaderStorageRead;
            }
            if (dstStage == VkPipelineStageFlags2.None)
                return;

            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = dstStage,
                dstAccessMask = dstAccess,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            VkGsDevice.CountBarrier(callerLine);
            device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dep);

            if (compute)
                clutNeedsComputeVisibility = false;
            if (fragment)
                clutNeedsFragmentVisibility = false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TouchDecodedTexture(VkDecodedTexture texture)
        {
            texture.LastUsedPresent = presentCount;
            LinkedListNode<VkDecodedTexture> node = texture.LruNode;
            if (node.List == null)
            {
                decodedLru.AddLast(node);
            }
            else if (!ReferenceEquals(decodedLru.Last, node))
            {
                decodedLru.Remove(node);
                decodedLru.AddLast(node);
            }
        }

        private void RemoveDecodedTexture(VkDecodedTexture texture)
        {
            UnregisterDecodedTexturePages(texture);
            if (texture.Parked)
            {
                var pk = new ParkedKey(texture.Key, texture.ContentA, texture.ContentB, texture.ContentClut);
                if (parkedDecoded.TryGetValue(pk, out VkDecodedTexture parked) && ReferenceEquals(parked, texture))
                    parkedDecoded.Remove(pk);
                texture.Parked = false;
            }
            else if (decodedTextures.TryGetValue(texture.Key, out VkDecodedTexture current) && ReferenceEquals(current, texture))
                decodedTextures.Remove(texture.Key);
            texture.HasContent = false;
            if (texture.LruNode.List != null)
                decodedLru.Remove(texture.LruNode);

            // The decode set names only this image's view (plus VRAM/CLUT), so it stays on
            // the entry through quarantine and the pool and is freed with the image. Freeing
            // it here released it while its decode dispatch could still be in flight -- or
            // still in the command buffer being recorded -- and the next decode reallocated
            // and rewrote it for another image, so that pending dispatch wrote the new
            // (possibly smaller) image with the old extent.
            ReturnDecodedImage(texture);
        }

        private static readonly bool NoDecodeCache = Environment.GetEnvironmentVariable("PX86_PS2_NO_DECODECACHE") == "1"; // DIAG

        private VkDecodedTexture GetOrDecodeTexture(in VkDrawConfig cfg, in GSState.TextureState tex, bool sourceAlreadyCoherent = false, uint maxLevel = 0,
            int needX0 = 0, int needY0 = 0, int needX1 = int.MaxValue, int needY1 = int.MaxValue)
        {
            int w = (int)tex.Width;
            int h = (int)tex.Height;
            // A mip atlas is decoded whole; a single level only where this draw samples.
            if (maxLevel != 0)
            {
                needX0 = needY0 = 0;
                needX1 = needY1 = int.MaxValue;
            }
            needX0 = Math.Clamp(needX0, 0, w - 1);
            needY0 = Math.Clamp(needY0, 0, h - 1);
            needX1 = Math.Clamp(needX1, needX0 + 1, w);
            needY1 = Math.Clamp(needY1, needY0 + 1, h);
            int atlasHeight = MipAtlasHeight(h, maxLevel);
            // A single level is held as the GS pages around what is sampled, not TW x TH:
            // an in-place 8-bit pass samples one 128x64 PSMT8 page of a 1024x1024 texture per
            // FBP page, and whole-texture images (4 MB each, a new TBP per page) cost a
            // full decode apiece and overran the decode budget into create/free churn.
            (uint windowPageW, uint windowPageH) = PagePixelDims(tex.PSM);
            uint dataBase = cfg.TexBaseBytes;
            uint dataSize = Math.Max(1u, (uint)(w * h) * PsmBitsPerPixel(tex.PSM) / 8u);
            uint clutBase = GSPsm.IsIndexed(tex.PSM) ? tex.CBP * 256u : 0u;
            uint clutSize = GSPsm.IsIndexed(tex.PSM) ? 1u : 0u; // internal-CLUT dependency marker

            // TCC/TFX/CLD are applied at sample/UBO time, not baked into texels.
            // TEXCLUT only addresses CSM2 palette loads; decoded indexed images are
            // invalidated by actual internal-CLUT reloads, not by TEXCLUT writes.
            ulong tex0Key = cfg.Tex0 & ~((0x7UL << 34) | (0x7UL << 61));
            var key = new DecodedTextureKey(tex0Key, cfg.TexA,
                maxLevel != 0 ? cfg.MipTbp1 : 0, maxLevel != 0 ? cfg.MipTbp2 : 0, maxLevel);

            // True fast hit: do not walk render targets or resolve GPU images unless
            // a page used by this decoded texture actually changed.
            VkDecodedTexture entry = null;
            bool reuseDecodedImage = false;
            bool reusedDecodedAllocation = false;
            // The draw samples texels outside what the image holds, and none of them was
            // written since its last decode: it depends on nothing newer than that decode,
            // it only reaches texels not decoded yet. Decode the whole window again then.
            bool reachesUndecodedOnly = false;
            int decodeReason = 0; // DIAG
            bool hitParked = false;

            if (decodedTextures.TryGetValue(key, out VkDecodedTexture hit))
            {
                TouchDecodedTexture(hit);
                // Column-precise currency: page/block staleness also fires for writes to
                // other columns of the same blocks (each strip of an in-place pass).
                if (NoDecodeCache) hit.Stale = true; // DIAG
                if (!NoDecodeCache && maxLevel == 0 && DecodedRectCurrent(hit, in cfg, in tex, needX0, needY0, needX1, needY1))
                    return hit;
                if (maxLevel == 0 &&
                    (needX0 < hit.ValidX0 || needY0 < hit.ValidY0 || needX1 > hit.ValidX1 || needY1 > hit.ValidY1))
                {
                    GetMipLayout(in cfg, in tex, 0, out uint needTbp, out uint needTbw, out _, out _);
                    reachesUndecodedOnly = !VramColumnRectNewerThan(needTbp * 256u, needTbw * 64u, tex.PSM,
                        needX0, needY0, needX1 - needX0, needY1 - needY0, hit.DecodedAtGeneration);
                }
                bool clutChanged = hit.ClutSize != 0 &&
                    hit.ClutGeneration != GetClutGeneration(hit);
                decodeReason = clutChanged ? (hit.PrevClutGeneration == GetClutGeneration(hit) ? 2 : 1) : hit.Stale ? 3 : 4; // DIAG

                if (hit.Stale && !clutChanged && !NoDecodeCache)
                {
                    // A single level only holds its window: only its blocks matter.
                    ulong exactBlockGeneration = maxLevel == 0
                        ? GetVramBlockRectGeneration(cfg.TexBaseBytes, (tex.TBW == 0 ? 1u : tex.TBW) * 64u, tex.PSM,
                            hit.WindowX0, hit.WindowY0, hit.Width, hit.Height)
                        : GetMipBlockGeneration(in cfg, in tex, maxLevel);
                    if (exactBlockGeneration == hit.DataBlockGeneration)
                    {
                        hit.Stale = false;
                        decodeReason = 4; // DIAG: a page-level false alarm; any decode below only grows the image
                    }
                }
                else if (clutChanged)
                {
                    hit.Stale = true;
                    if (maxLevel != 0) Diagnostics.ContentDecodes[5]++; // DIAG
                }

                // Stale by data or palette: what the image's window now holds, by block content.
                if (hit.Stale && maxLevel == 0 && !NoDecodeCache)
                {
                    if (BlockContentOf(cfg.TexBaseBytes, (tex.TBW == 0 ? 1u : tex.TBW) * 64u, tex.PSM,
                        hit.WindowX0, hit.WindowY0, Math.Min(hit.WindowX0 + hit.Width, w), Math.Min(hit.WindowY0 + hit.Height, h),
                        out ulong contentA, out ulong contentB))
                    {
                        ulong exactBlockGeneration = GetVramBlockRectGeneration(cfg.TexBaseBytes, (tex.TBW == 0 ? 1u : tex.TBW) * 64u, tex.PSM,
                            hit.WindowX0, hit.WindowY0, hit.Width, hit.Height);
                        // The same bytes rewritten (a texture sent again each frame): the image is
                        // still current. Else an image decoded from these bytes through this
                        // palette before comes back.
                        ulong contentClut = hit.ClutSize != 0 ? GetClutGeneration(hit) : 0;
                        if (hit.HasContent && hit.ContentA == contentA && hit.ContentB == contentB && hit.ContentClut == contentClut)
                        {
                            hit.DataPageGeneration = GetVramRangeGeneration(hit.DataBase, hit.DataSize);
                            hit.DataBlockGeneration = exactBlockGeneration;
                            hit.Stale = false;
                            Diagnostics.DecodeReasons[7]++; // DIAG
                        }
                        else if (!NoParkedGrow &&
                            parkedDecoded.TryGetValue(new ParkedKey(key, contentA, contentB, contentClut), out VkDecodedTexture grow) &&
                            grow.WindowX0 == hit.WindowX0 && grow.WindowY0 == hit.WindowY0 &&
                            grow.Width == hit.Width && grow.Height == hit.Height &&
                            !(needX0 >= grow.ValidX0 && needY0 >= grow.ValidY0 && needX1 <= grow.ValidX1 && needY1 <= grow.ValidY1))
                        {
                            // The image of this content and palette exists but holds less than this
                            // draw samples: bring it back and decode the rest into it (below, as a
                            // current image whose valid rect grows) rather than decoding a fresh one
                            // that holds only this draw's part -- which, parked, then lacked the part
                            // the next draw through it samples, every frame.
                            parkedDecoded.Remove(new ParkedKey(key, contentA, contentB, contentClut));
                            grow.Parked = false;
                            if (hit.HasContent)
                                ParkDecodedTexture(hit);
                            else
                                RemoveDecodedTexture(hit);
                            decodedTextures[key] = grow;
                            grow.DataPageGeneration = GetVramRangeGeneration(grow.DataBase, grow.DataSize);
                            grow.DataBlockGeneration = exactBlockGeneration;
                            grow.ClutGeneration = contentClut;
                            grow.Stale = false;
                            TouchDecodedTexture(grow);
                            hit = grow;
                            decodeReason = 4; // DIAG
                            Diagnostics.ContentDecodes[2]++; // DIAG
                        }
                        else if (parkedDecoded.TryGetValue(new ParkedKey(key, contentA, contentB, contentClut), out VkDecodedTexture back) &&
                            back.WindowX0 == hit.WindowX0 && back.WindowY0 == hit.WindowY0 &&
                            back.Width == hit.Width && back.Height == hit.Height &&
                            needX0 >= back.ValidX0 && needY0 >= back.ValidY0 && needX1 <= back.ValidX1 && needY1 <= back.ValidY1)
                        {
                            parkedDecoded.Remove(new ParkedKey(key, contentA, contentB, contentClut));
                            back.Parked = false;
                            if (hit.HasContent)
                                ParkDecodedTexture(hit);
                            else
                                RemoveDecodedTexture(hit);
                            decodedTextures[key] = back;
                            back.DataPageGeneration = GetVramRangeGeneration(back.DataBase, back.DataSize);
                            back.DataBlockGeneration = exactBlockGeneration;
                            back.ClutGeneration = contentClut;
                            back.Stale = false;
                            TouchDecodedTexture(back);
                            Diagnostics.DecodeReasons[7]++; // DIAG
                            return back;
                        }
                        else
                        {
                            // A decode follows: the image this one holds stays parked under its own
                            // content, and the new content gets an image of its own.
                            Diagnostics.ContentDecodes[0]++; // DIAG
                            if (parkedDecoded.ContainsKey(new ParkedKey(key, contentA, contentB, contentClut))) // DIAG
                                Diagnostics.ContentDecodes[7]++; // DIAG
                            else if (clutChanged) // DIAG
                                Diagnostics.ContentDecodes[6]++; // DIAG
                            if (hit.HasContent)
                            {
                                ParkDecodedTexture(hit);
                                hitParked = true;
                            }
                        }
                    }
                    else
                    {
                        Diagnostics.ContentDecodes[1]++; // DIAG
                    }
                }

                if (!hit.Stale)
                {
                    if (needX0 >= hit.ValidX0 && needY0 >= hit.ValidY0 &&
                        needX1 <= hit.ValidX1 && needY1 <= hit.ValidY1)
                        return hit;

                    // Current texels, just not this draw's part of the image yet: decode
                    // the bounding box of what is valid and what is needed.
                    needX0 = Math.Min(needX0, hit.ValidX0);
                    needY0 = Math.Min(needY0, hit.ValidY0);
                    needX1 = Math.Max(needX1, hit.ValidX1);
                    needY1 = Math.Max(needY1, hit.ValidY1);
                }

                if (hitParked)
                {
                    // A fresh image for the new content (window from this draw's need).
                }
                else if (maxLevel == 0 &&
                    (needX0 < hit.WindowX0 || needY0 < hit.WindowY0 ||
                     needX1 > hit.WindowX0 + hit.Width || needY1 > hit.WindowY0 + hit.Height))
                {
                    // Outside this image's window: a larger window replaces it.
                    decodeReason = 5; // DIAG
                    RemoveDecodedTexture(hit);
                }
                else
                {
                    // Keep the GPU allocation. Page-indexed invalidation is the cheap first
                    // tier; exact block generations above discard false-positive page dirties.
                    entry = hit;
                    reuseDecodedImage = true;
                }
            }

            int windowX0 = 0, windowY0 = 0, windowW = w, windowH = atlasHeight;
            if (maxLevel == 0)
            {
                if (entry != null)
                {
                    windowX0 = entry.WindowX0;
                    windowY0 = entry.WindowY0;
                    windowW = entry.Width;
                    windowH = entry.Height;
                }

                else
                {
                    windowX0 = needX0 / (int)windowPageW * (int)windowPageW;
                    windowY0 = needY0 / (int)windowPageH * (int)windowPageH;
                    windowW = Math.Min(w, (needX1 + (int)windowPageW - 1) / (int)windowPageW * (int)windowPageW) - windowX0;
                    windowH = Math.Min(h, (needY1 + (int)windowPageH - 1) / (int)windowPageH * (int)windowPageH) - windowY0;
                }
            }

            // Only stale/missing sources pay the GPU-target coherence path. The caller
            // may already have resolved this exact source rectangle while selecting a
            // live-target source; do not repeat the target scan/resolve for the same bind.
            // A single level decodes only its window, so only targets over the window's
            // pages need writing back -- not every target under the declared TW x TH.
            if (!sourceAlreadyCoherent && maxLevel == 0)
                ResolveTargetsOverlappingRect(cfg.TexBaseBytes, (tex.TBW == 0 ? 1u : tex.TBW) * 64u, tex.PSM,
                    windowX0, windowY0, windowW, windowH);
            else if (!sourceAlreadyCoherent)
                ResolveMipTargetsOverlapping(in cfg, in tex, maxLevel);
            // CLUT source coherence is resolved when TEX0/TEX2 CLD actually loads
            // the internal palette. Sampling does not read live palette VRAM.

            if (!reuseDecodedImage && decodedTextures.Count + parkedDecoded.Count >= DecodedTextureCap)
                EvictDecodedTextureBatch();

            var api = device.Api;

            if (entry == null)
            {
                entry = RentDecodedImage(windowW, windowH);
                reusedDecodedAllocation = entry != null;
                if (entry == null)
                {
                    long newBytes = (long)windowW * windowH * 4;
                    // Over budget: unused pooled images go first, then the oldest entries.
                    while (decodedImageBytes + newBytes > DecodedImageByteBudget && decodedImagePoolCount != 0)
                        ReleaseOnePooledDecodedImageForShell();
                    if (decodedImageBytes + newBytes > DecodedImageByteBudget && decodedTextures.Count != 0)
                        EvictDecodedTextureBatch();
                    decodedImageBytes += newBytes;
                    entry = RentDecodedTextureShell(windowW, windowH);
                    entry.Image = device.CreateImage2D(VkFormat.R8G8B8A8Unorm, windowW, windowH,
                        VkImageUsageFlags.Storage | VkImageUsageFlags.Sampled |
                        VkImageUsageFlags.TransferSrc, out entry.Memory);
                    entry.View = device.CreateImageView(entry.Image, VkFormat.R8G8B8A8Unorm, VkImageAspectFlags.Color);
                }

                entry.Key = key;
                entry.WindowX0 = windowX0;
                entry.WindowY0 = windowY0;
                entry.FullDecodePresentPlusOne = 0;
            }

            entry.DataBase = dataBase;
            entry.DataSize = dataSize;
            entry.ClutBase = clutBase;
            entry.ClutSize = clutSize;
            if (clutSize != 0)
            {
                SetDecodedClutRange(entry, in tex);
            }
            else
            {
                entry.ClutStart = entry.ClutEnd = 0u;
                entry.Clut32 = false;
            }
            entry.DataPageGeneration = GetVramRangeGeneration(dataBase, dataSize);
            entry.DataBlockGeneration = maxLevel == 0
                ? GetVramBlockRectGeneration(cfg.TexBaseBytes, (tex.TBW == 0 ? 1u : tex.TBW) * 64u, tex.PSM,
                    entry.WindowX0, entry.WindowY0, entry.Width, entry.Height)
                : GetMipBlockGeneration(in cfg, in tex, maxLevel);
            entry.ClutPageGeneration = 0;
            entry.PrevClutGeneration = entry.ClutGeneration; // DIAG
            entry.ClutGeneration = clutSize != 0
                ? GetClutGeneration(entry)
                : 0;
            TouchDecodedTexture(entry);
            entry.Stale = false;
            if (!reuseDecodedImage)
            {
                // A single level holds only its window: only the window's pages can make it
                // stale. (Whole declared TW x TH -- 128 pages for a 1024x1024 PSMT8
                // strip texture -- put every strip texture on every page's user list, walked on
                // every write and searched on every eviction.)
                if (maxLevel == 0)
                {
                    AddDecodedTexturePages(entry, cfg.TexBaseBytes, (tex.TBW == 0 ? 1u : tex.TBW) * 64u, tex.PSM,
                        (uint)entry.Width, (uint)entry.Height, (uint)entry.WindowX0, (uint)entry.WindowY0);
                }
                else
                {
                    for (uint level = 0; level <= maxLevel; level++)
                    {
                        GetMipLayout(in cfg, in tex, level, out uint tbp, out uint tbw, out int lw, out int lh);
                        AddDecodedTexturePages(entry, tbp * 256u, tbw * 64u, tex.PSM, (uint)lw, (uint)lh);
                    }
                }
                SubscribeDecodedTexturePages(entry);
            }

            // One persistent decode descriptor per decoded source. Stale page updates
            // rewrite the same image and reuse the same descriptor set instead of
            // allocating/updating three transient descriptors for every re-decode.
            if (entry.DecodeSet == VkDescriptorSet.Null)
            {
                VkDescriptorSetLayout layout = decodeSetLayout;
                var allocInfo = new VkDescriptorSetAllocateInfo
                {
                    descriptorPool = decodePool,
                    descriptorSetCount = 1,
                    pSetLayouts = &layout,
                };
                CheckResult(api.vkAllocateDescriptorSets(in allocInfo, out entry.DecodeSet),
                    "vkAllocateDescriptorSets(decode-cache)");

                var vramInfo = new VkDescriptorBufferInfo { buffer = vramBuffer, offset = 0, range = VramSizeBytes };
                var vramWrite = new VkWriteDescriptorSet
                {
                    dstSet = entry.DecodeSet,
                    dstBinding = 0,
                    descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer,
                    pBufferInfo = &vramInfo,
                };
                var imageInfo = new VkDescriptorImageInfo { imageView = entry.View, imageLayout = VkImageLayout.General };
                var imageWrite = new VkWriteDescriptorSet
                {
                    dstSet = entry.DecodeSet,
                    dstBinding = 1,
                    descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageImage,
                    pImageInfo = &imageInfo,
                };
                var clutInfo = new VkDescriptorBufferInfo { buffer = clutBuffer, offset = 0, range = ClutSizeBytes };
                var clutWrite = new VkWriteDescriptorSet
                {
                    dstSet = entry.DecodeSet,
                    dstBinding = 2,
                    descriptorCount = 1,
                    descriptorType = VkDescriptorType.StorageBuffer,
                    pBufferInfo = &clutInfo,
                };
                api.vkUpdateDescriptorSets(vramWrite);
                api.vkUpdateDescriptorSets(imageWrite);
                api.vkUpdateDescriptorSets(clutWrite);
            }

            // An indexed decode reads the CLUT buffer.
            if (IsIndexedPsm(tex.PSM))
                ExecutePendingClutLoads();
            // Record the decode: outside any render pass, after all prior VRAM writes.
            EndRenderingIfOpen();
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            // One dependency for the decode: the image (a reused one after the draws and
            // decodes that touched it; a fresh one from Undefined) and memory -- every
            // earlier compute VRAM write, and the CLUT's when an indexed decode reads it.
            // The decode only reads VRAM and no fragment shader writes it, so nothing waits
            // on fragment work for VRAM (the image barrier still does for a reused image).
            bool reusedImage = reuseDecodedImage || reusedDecodedAllocation;
            var decodeImageBarrier = new VkImageMemoryBarrier2
            {
                srcStageMask = reusedImage ? VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader : VkPipelineStageFlags2.None,
                srcAccessMask = reusedImage ? VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ShaderStorageWrite : VkAccessFlags2.None,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageWrite,
                oldLayout = reusedImage ? VkImageLayout.General : VkImageLayout.Undefined,
                newLayout = VkImageLayout.General,
                srcQueueFamilyIndex = uint.MaxValue,
                dstQueueFamilyIndex = uint.MaxValue,
                image = entry.Image,
                subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
            };
            bool clutForDecode = IsIndexedPsm(tex.PSM) && clutNeedsComputeVisibility;
            var decodeMemoryBarrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | (clutForDecode ? VkAccessFlags2.ShaderStorageWrite : VkAccessFlags2.None),
            };
            var decodeDependency = new VkDependencyInfo
            {
                memoryBarrierCount = 1,
                pMemoryBarriers = &decodeMemoryBarrier,
                imageMemoryBarrierCount = 1,
                pImageMemoryBarriers = &decodeImageBarrier,
            };
            VkGsDevice.CountBarrier(4335);
            api.vkCmdPipelineBarrier2(cmd, &decodeDependency);
            if (clutForDecode)
                clutNeedsComputeVisibility = false;
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, textureDecodePipeline);
            VkDescriptorSet decodeSet = entry.DecodeSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, decodePipelineLayout, 0, 1, &decodeSet, 0, null);
            ulong texClut = cfg.TexClut;
            var push = new DecodePush
            {
                Tbp = tex.TBP0,
                Tbw = tex.TBW == 0 ? 1u : tex.TBW,
                Psm = tex.PSM,
                Width = (uint)w,
                Height = (uint)h,
                Cbp = tex.CBP,
                Cpsm = tex.CPSM,
                Csa = tex.CSA,
                Csm = tex.CSM,
                ClutCbw = (uint)(texClut & 0x3FUL) * 64u,
                ClutCouCov = ((uint)((texClut >> 6) & 0x3FUL) * 16u) | ((uint)((texClut >> 12) & 0x3FFUL) << 16),
                Ta0 = (uint)(cfg.TexA & 0xFFUL),
                Ta1 = (uint)((cfg.TexA >> 32) & 0xFFUL),
                Aem = (uint)((cfg.TexA >> 15) & 1UL),
            };
            // The first decode of a texture in a frame takes the whole window (one resolve
            // and one decode serve every later draw that samples unchanged columns); after
            // that only what a draw samples, so a pass where every draw depends on the one
            // before it stays bounded instead of re-decoding the whole window per draw.
            // A draw that only reaches undecoded texels depends on nothing since the last
            // decode: the whole window again. (an in-place 8-bit pass run twice a
            // frame: on the second pass each strip decoded just its own 8x2 -- a resolve,
            // a break and a decode for every one of 128 strips a page, instead of one.)
            if (maxLevel == 0 && (entry.FullDecodePresentPlusOne != presentCount + 1 || reachesUndecodedOnly))
            {
                entry.FullDecodePresentPlusOne = presentCount + 1;
                // (The whole-texture target resolve above already covers this rectangle.)
                needX0 = entry.WindowX0;
                needY0 = entry.WindowY0;
                needX1 = entry.WindowX0 + entry.Width;
                needY1 = entry.WindowY0 + entry.Height;
            }
            entry.DecodedAtGeneration = vramGenerationCounter;
            entry.ValidX0 = needX0;
            entry.ValidY0 = needY0;
            entry.ValidX1 = needX1;
            entry.ValidY1 = needY1;
            for (uint level = 0; level <= maxLevel; level++)
            {
                GetMipLayout(in cfg, in tex, level, out push.Tbp, out push.Tbw, out int lw, out int lh);
                // Level 0 of a single-level texture: only the needed rectangle. (A mip
                // atlas arrives here with the full rectangle, so this is a no-op for it.)
                int ox = 0, oy = 0;
                if (maxLevel == 0)
                {
                    ox = needX0;
                    oy = needY0;
                    lw = needX1 - needX0;
                    lh = needY1 - needY0;
                }
                push.OriginX = (uint)ox;
                push.OriginY = (uint)oy;
                push.Width = (uint)lw;
                push.Height = (uint)lh;
                if (StaleReadCheck) // DIAG
                    CheckStaleVramRead(push.Tbp * 256u, push.Tbw * 64u, tex.PSM, ox, oy, lw, lh, null);
                // Texel -> image position: minus the window origin (0 for a mip atlas).
                push.DestX = unchecked((uint)-entry.WindowX0);
                if (maxLevel == 0)
                    push.DestY = unchecked((uint)-entry.WindowY0);
                api.vkCmdPushConstants(cmd, decodePipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(DecodePush), &push);
                VkGsDevice.CmdDispatchCount++;
                VkGsDevice.DecodeCount++;
                Diagnostics.DecodeReasons[decodeReason]++; // DIAG
                Diagnostics.DecodeReasons[8 + decodeReason] += lw * lh; // DIAG
                vramOtherOps++;
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatDecode); // DIAG
                api.vkCmdDispatch(cmd, (uint)((lw + 7) / 8), (uint)((lh + 7) / 8), 1);
                push.DestY += (uint)(maxLevel == 0 ? h : lh);
            }

            device.ImageBarrier(entry.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderStorageWrite,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);

            decodedTextures[key] = entry;
            TouchDecodedTexture(entry);
            ulong heldA = 0, heldB = 0;
            entry.HasContent = maxLevel == 0 &&
                BlockContentOf(cfg.TexBaseBytes, (tex.TBW == 0 ? 1u : tex.TBW) * 64u, tex.PSM,
                    entry.WindowX0, entry.WindowY0, Math.Min(entry.WindowX0 + entry.Width, w), Math.Min(entry.WindowY0 + entry.Height, h),
                    out heldA, out heldB);
            entry.ContentA = entry.HasContent ? heldA : 0;
            entry.ContentB = entry.HasContent ? heldB : 0;
            entry.ContentClut = entry.ClutSize != 0 ? entry.ClutGeneration : 0;
            return entry;
        }

        private VkDecodedTexture RentDecodedTextureShell(int width, int height)
        {
            if (decodedTextureShellPool.Count == 0)
                ReleaseOnePooledDecodedImageForShell();
            if (decodedTextureShellPool.Count == 0)
                EvictDecodedTextureBatch();
            if (decodedTextureShellPool.Count == 0)
                ReleaseOnePooledDecodedImageForShell();

            if (decodedTextureShellPool.Count == 0)
                throw new InvalidOperationException("Vulkan decoded texture shell pool exhausted.");

            VkDecodedTexture entry = decodedTextureShellPool.Pop();

            entry.Width = width;
            entry.Height = height;
            entry.Image = VkImage.Null;
            entry.Memory = VkDeviceMemory.Null;
            entry.View = VkImageView.Null;
            entry.DecodeSet = VkDescriptorSet.Null;
            entry.Stale = false;
            entry.Pages0 = entry.Pages1 = entry.Pages2 = entry.Pages3 = 0;
            entry.Pages4 = entry.Pages5 = entry.Pages6 = entry.Pages7 = 0;
            return entry;
        }

        private void ReturnDecodedTextureShell(VkDecodedTexture entry)
        {
            if (entry == null)
                return;

            if (entry.LruNode.List != null)
                decodedLru.Remove(entry.LruNode);

            entry.Image = VkImage.Null;
            entry.Memory = VkDeviceMemory.Null;
            entry.View = VkImageView.Null;
            entry.DecodeSet = VkDescriptorSet.Null;
            entry.Width = entry.Height = 0;
            entry.DataBase = entry.DataSize = 0;
            entry.ClutBase = entry.ClutSize = 0;
            entry.ClutStart = entry.ClutEnd = 0;
            entry.Clut32 = false;
            entry.DataPageGeneration = entry.DataBlockGeneration = 0;
            entry.ClutPageGeneration = entry.ClutGeneration = 0;
            entry.Key = default;
            entry.Pages0 = entry.Pages1 = entry.Pages2 = entry.Pages3 = 0;
            entry.Pages4 = entry.Pages5 = entry.Pages6 = entry.Pages7 = 0;
            entry.LastUsedPresent = 0;
            entry.Stale = false;

            if (decodedTextureShellPool.Count < DecodedTextureShellPoolCap)
                decodedTextureShellPool.Push(entry);
        }

        private void ReleaseOnePooledDecodedImageForShell()
        {
            if (decodedImagePoolCount == 0)
                return;

            VkDecodedTexture entry = decodedImagePool[--decodedImagePoolCount];
            decodedImagePool[decodedImagePoolCount] = null;
            decodedImageRetiredCount--;
            decodedImageBytes -= (long)entry.Width * entry.Height * 4;
            device.DeferDestroyImage(entry.Image, entry.View, VkImageView.Null, entry.Memory, decodePool, entry.DecodeSet);
            ReturnDecodedTextureShell(entry);
        }

        // VRAM page generations are the decoded-source validity map. Writes only bump
        // the touched pages; cache entries remain allocated and are re-decoded in place
        // on the next lookup if one of their data/CLUT pages changed.
        private void InvalidateDecodedTextures(uint baseBytes, uint sizeBytes)
        {
            MarkVramRangeChanged(baseBytes, sizeBytes);
        }

        private ulong decodedPoolClock;

        // A full image pool gives up its longest-waiting image, so the sizes being decoded
        // now stay pooled. Dropping the arriving image instead kept sizes nothing asks for
        // anymore, and every decode of a current size became a fresh allocation.
        private int EvictOldestPooledDecodedImage()
        {
            int oldest = 0;
            for (int i = 1; i < decodedImagePoolCount; i++)
                if (decodedImagePool[i].PooledAt < decodedImagePool[oldest].PooledAt)
                    oldest = i;
            VkDecodedTexture evicted = decodedImagePool[oldest];
            decodedImageBytes -= (long)evicted.Width * evicted.Height * 4;
            device.DeferDestroyImage(evicted.Image, evicted.View, VkImageView.Null, evicted.Memory, decodePool, evicted.DecodeSet);
            ReturnDecodedTextureShell(evicted);
            decodedImagePool[oldest] = null;
            return oldest;
        }

        private VkDecodedTexture RentDecodedImage(int width, int height)
        {
            for (int i = decodedImagePoolCount - 1; i >= 0; i--)
            {
                VkDecodedTexture entry = decodedImagePool[i];
                if (entry.Width != width || entry.Height != height)
                    continue;

                decodedImagePool[i] = decodedImagePool[--decodedImagePoolCount];
                decodedImagePool[decodedImagePoolCount] = null;
                decodedImageRetiredCount--;
                return entry;
            }

            return null;
        }

        private void ReturnDecodedImage(VkDecodedTexture entry)
        {
            entry.Stale = true;
            entry.Pages0 = entry.Pages1 = entry.Pages2 = entry.Pages3 = 0;
            entry.Pages4 = entry.Pages5 = entry.Pages6 = entry.Pages7 = 0;

            if (decodedImageRetiredCount >= DecodedImagePoolCap && decodedImagePoolCount != 0)
            {
                // Make room by the oldest pooled image; the arriving one is the likelier
                // to be rented again.
                int hole = EvictOldestPooledDecodedImage();
                decodedImagePool[hole] = decodedImagePool[--decodedImagePoolCount];
                decodedImagePool[decodedImagePoolCount] = null;
                decodedImageRetiredCount--;
            }
            if (decodedImageRetiredCount >= DecodedImagePoolCap)
            {
                decodedImageBytes -= (long)entry.Width * entry.Height * 4;
                device.DeferDestroyImage(entry.Image, entry.View, VkImageView.Null, entry.Memory, decodePool, entry.DecodeSet);
                ReturnDecodedTextureShell(entry);
                return;
            }

            int slot = device.CurrentFrameSlot;
            List<VkDecodedTexture> q = decodedImageQuarantine[slot];
            q.Add(entry);
            decodedImageRetiredCount++;
        }

        // Called when a frame slot is reused (its fence has been waited on), so nothing
        // recorded in that frame can still be reading these images.
        private void ReleaseQuarantinedDecodedImages(int slot)
        {
            List<VkDecodedTexture> q = decodedImageQuarantine[slot];
            if (q == null || q.Count == 0)
                return;

            for (int i = 0; i < q.Count; i++)
            {
                VkDecodedTexture entry = q[i];
                entry.PooledAt = ++decodedPoolClock;
                if (decodedImagePoolCount < DecodedImagePoolCap)
                    decodedImagePool[decodedImagePoolCount++] = entry;
                else
                {
                    decodedImagePool[EvictOldestPooledDecodedImage()] = entry;
                    decodedImageRetiredCount--;
                }
            }
            q.Clear();
        }

        // Immediate teardown only: the device is idle, nothing can still use the set.
        private void FreeDecodeSetNow(VkDecodedTexture entry)
        {
            if (entry.DecodeSet == VkDescriptorSet.Null)
                return;
            VkDescriptorSet set = entry.DecodeSet;
            device.Api.vkFreeDescriptorSets(decodePool, 1, &set);
            entry.DecodeSet = VkDescriptorSet.Null;
        }

        private void ClearDecodedImagePool(bool immediate)
        {
            for (int i = 0; i < decodedImagePoolCount; i++)
            {
                VkDecodedTexture entry = decodedImagePool[i];
                if (entry == null)
                    continue;

                if (immediate)
                {
                    FreeDecodeSetNow(entry);
                    device.Api.vkDestroyImageView(entry.View);
                    device.DestroyImage(entry.Image);
                    device.Api.vkFreeMemory(entry.Memory);
                }
                else
                {
                    device.DeferDestroyImage(entry.Image, entry.View, VkImageView.Null, entry.Memory, decodePool, entry.DecodeSet);
                }
                ReturnDecodedTextureShell(entry);
                decodedImageRetiredCount--;
                decodedImagePool[i] = null;
            }

            // Quarantined images are owned by this pool too; destroy them on the same
            // path or they leak whenever the cache is torn down.
            for (int slot = 0; slot < decodedImageQuarantine.Length; slot++)
            {
                List<VkDecodedTexture> q = decodedImageQuarantine[slot];
                if (q == null)
                    continue;
                for (int i = 0; i < q.Count; i++)
                {
                    VkDecodedTexture entry = q[i];
                    if (immediate)
                    {
                        FreeDecodeSetNow(entry);
                        device.Api.vkDestroyImageView(entry.View);
                        device.DestroyImage(entry.Image);
                        device.Api.vkFreeMemory(entry.Memory);
                    }
                    else
                    {
                        device.DeferDestroyImage(entry.Image, entry.View, VkImageView.Null, entry.Memory, decodePool, entry.DecodeSet);
                    }
                    ReturnDecodedTextureShell(entry);
                    decodedImageRetiredCount--;
                }
                q.Clear();
            }

            decodedImagePoolCount = 0;
            decodedImageRetiredCount = 0;
        }

        private void EvictDecodedTextureBatch()
        {
            if (decodedTextures.Count + parkedDecoded.Count == 0)
                return;

            // A fixed, small batch: every entry removed can destroy its image, and a burst
            // of hundreds of image/memory frees at once is a frame hitch.
            int removeCount = Math.Max(1, Math.Min(DecodedEvictBatch, decodedTextures.Count + parkedDecoded.Count));
            while (removeCount-- > 0 && decodedLru.First != null)
                RemoveDecodedTexture(decodedLru.First.Value);
        }

        private void ClearDecodedTextures(bool immediate = false)
        {
            // Parked images go the same way as the current ones (a reset path, not hot).
            var all = new List<VkDecodedTexture>(decodedTextures.Values);
            all.AddRange(parkedDecoded.Values);
            parkedDecoded.Clear();
            foreach (VkDecodedTexture t in all)
            {
                t.Parked = false;
                t.HasContent = false;
                UnregisterDecodedTexturePages(t);
                decodedImageBytes -= (long)t.Width * t.Height * 4;
                if (immediate)
                {
                    FreeDecodeSetNow(t);
                    device.Api.vkDestroyImageView(t.View);
                    device.DestroyImage(t.Image);
                    device.Api.vkFreeMemory(t.Memory);
                }
                else
                {
                    device.DeferDestroyImage(t.Image, t.View, VkImageView.Null, t.Memory, decodePool, t.DecodeSet);
                }
                ReturnDecodedTextureShell(t);
            }
            decodedTextures.Clear();
            for (int i = 0; i < decodedPageUsers.Length; i++)
                decodedPageUsers[i].Clear();
            ClearDecodedImagePool(immediate);
        }

        // Barrier covering GS VRAM (and the transfer-data ring) around compute work.
        private void VramWritersToComputeBarrier([CallerLineNumber] int callerLine = 0)
        {
            // No fragment shader writes VRAM, so fragment work matters only as a reader a
            // later compute VRAM write must not overtake -- and only when one ran since the
            // last barrier that waited on fragment work (as UploadVramBarrier). Waiting on
            // it every time drained every in-flight draw before each CLUT load and resolve.
            bool fragment = vramFragmentReadsSinceBarrier;
            vramFragmentReadsSinceBarrier = false;
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader | (fragment ? VkPipelineStageFlags2.FragmentShader : VkPipelineStageFlags2.None),
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            VkGsDevice.CountBarrier(callerLine);
            device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dep);
            // A global compute -> compute barrier: the CLUT's compute readers see its loads too.
            clutNeedsComputeVisibility = false;
        }

        // A fragment shader that binds the VRAM buffer (the general TFX shader, imports,
        // presentation) ran since the last barrier that waited on fragment work: a later
        // VRAM write must wait for its reads. No fragment shader writes VRAM, and the fast
        // TFX shader does not bind it.
        private bool vramFragmentReadsSinceBarrier = true;

        // Before an IMAGE upload run, which only writes VRAM (its source, the storage ring, is
        // host-written and visible at submit): after every earlier compute VRAM write and
        // read, and after fragment reads only when there were any. Waiting on fragment work
        // for every upload drained all in-flight draws once per transfer (~650 a
        // frame) while nothing on the fragment side could conflict.
        private void UploadVramBarrier([CallerLineNumber] int callerLine = 0)
        {
            bool fragment = vramFragmentReadsSinceBarrier;
            vramFragmentReadsSinceBarrier = false;
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader | (fragment ? VkPipelineStageFlags2.FragmentShader : VkPipelineStageFlags2.None),
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            VkGsDevice.CountBarrier(callerLine);
            if (!fragment)
                Diagnostics.Worker.UploadBarriersWithoutFragmentWait++; // DIAG
            device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dep);
        }

        // Every GPU operation other than an IMAGE upload that reads or writes the VRAM buffer
        // (decode, CLUT load, local copy, download, resolves, clears, capture/restore copies)
        // counts here. An upload run follows the previous one with no barrier when nothing
        // else touched VRAM since (no such operation, no fragment shader that binds VRAM, the
        // same command buffer) and its pages are disjoint from the uploads not yet behind a
        // barrier (uploadBlocksSinceBarrier): disjoint compute writes need no ordering, and
        // every reader orders itself after the uploads it reads.
        private ulong vramOtherOps;
        private ulong uploadChainOps, uploadChainSerial;
        private bool uploadChainValid;
        // GS blocks (256 bytes, 16384 of them) the uploads not yet behind a barrier wrote.
        private readonly ulong[] uploadBlocksSinceBarrier = new ulong[256];

        // The blocks an upload rectangle writes, tested against or added to
        // uploadBlocksSinceBarrier: true (test) when one of them is already there. The same
        // block walk as MarkVramRectChanged; formats without a block table, and a
        // rectangle past the 2048 wrap, take whole pages / all of VRAM.
        private bool UploadBlocks(uint baseBytes, uint widthPixels, uint psm, uint x, uint y, uint width, uint height, bool mark)
        {
            ulong[] bits = uploadBlocksSinceBarrier;
            if (width == 0 || height == 0)
                return false;
            if (x + width > 2048u || y + height > 2048u)
            {
                if (!mark)
                    return true;
                Array.Fill(bits, ulong.MaxValue);
                return false;
            }
            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;
            int x0 = (int)x, y0 = (int)y, x1 = (int)(x + width), y1 = (int)(y + height);
            uint firstCol = x / pageW, lastCol = (x + width - 1u) / pageW;
            uint firstRow = y / pageH, lastRow = (y + height - 1u) / pageH;
            bool geometry = TryGetSurfaceBlockGeometry(psm, out byte[] originX, out byte[] originY,
                out int blockWidth, out int blockHeight);
            for (uint row = firstRow; row <= lastRow; row++)
            {
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    uint pageFirst = baseBlock + (row * pagesPerRow + col) * 32u;
                    int pageX = (int)(col * pageW), pageY = (int)(row * pageH);
                    for (uint b = 0; b < 32u; b++)
                    {
                        if (geometry)
                        {
                            int bx0 = pageX + originX[b], by0 = pageY + originY[b];
                            if (x1 <= bx0 || bx0 + blockWidth <= x0 || y1 <= by0 || by0 + blockHeight <= y0)
                                continue;
                        }
                        uint block = (pageFirst + b) & 0x3FFFu;
                        ulong bit = 1UL << (int)(block & 63u);
                        if (mark)
                            bits[block >> 6] |= bit;
                        else if ((bits[block >> 6] & bit) != 0)
                            return true;
                    }
                }
            }
            return false;
        }

        private void EnsureVramFragmentReadable([CallerLineNumber] int callerLine = 0)
        {
            vramFragmentReadsSinceBarrier = true;
            if (!vramComputeWritesPendingFragment)
                return;

            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.FragmentShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            VkGsDevice.CountBarrier(callerLine);
            device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dep);
            vramComputeWritesPendingFragment = false;
        }

        // Dirty target imports read GS local memory from the VRAM SSBO in a fragment
        // shader. Transfers/local copies/depth resolves may have written that SSBO from
        // compute immediately beforehand, so make that dependency explicit instead of
        // relying on unrelated target-image barriers.

        // Narrow compute-write -> compute-read/write dependency for multi-pass compute
        // algorithms using the storage ring/VRAM. Avoids advertising fragment stages
        // at an internal pass boundary where no graphics access can participate.
        private void ComputeStorageBarrier([CallerLineNumber] int callerLine = 0)
        {
            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = VkAccessFlags2.ShaderStorageRead | VkAccessFlags2.ShaderStorageWrite,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            VkGsDevice.CountBarrier(callerLine);
            device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dep);
        }

        // Mid-frame rollover: submits the recorded work (no present) and advances to the
        // next frame slot so the streaming rings gain a fresh region. Used when a single
        // emulated frame outgrows a ring (the boot-backlog frame, big menu transitions).
        private void RolloverSubmit([CallerLineNumber] int callerLine = 0)
        {
            Diagnostics.RolloverByLine[callerLine & 32767]++; // DIAG
            EndRenderingIfOpen();
            device.SubmitRecordedWork();
            long rolloverWaitStart = VkGsDevice.FenceWaitTicks; // DIAG
            device.BeginRecording();
            Diagnostics.RolloverByLine[30000] += (VkGsDevice.FenceWaitTicks - rolloverWaitStart) * 1000000 / System.Diagnostics.Stopwatch.Frequency; // DIAG: rollover fence wait us
            // Flush may roll over while preparing textures/uniforms, before its draw
            // has been recorded. Keep that pending batch in the new slot so recycling
            // the previous slot cannot overwrite vertices/indices still being read.
            if (batchCount != 0)
            {
                vertexRing.MovePendingToCurrentSlot(ref batchVertexOffset, batchCount * sizeof(VkHwVertex));
                if (batchIndexCount != 0)
                    indexRing.MovePendingToCurrentSlot(ref batchIndexOffset, batchIndexCount * sizeof(uint));
            }
            hasBoundDrawPipeline = false;
            device.GlobalMemoryBarrier();
            EnsureTransientFrameSlotFresh();
        }

        private void EnsureVramCleared([CallerLineNumber] int callerLine = 0)
        {
            if (vramCleared && clutCleared)
                return;

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            if (!vramCleared)
            {
                vramCleared = true;
                // One-time init recorded in the first frame: dummy sampler image to
                // GENERAL and GS local memory zero-fill.
                device.ImageBarrier(dummyImage, VkImageLayout.Undefined, VkImageLayout.General,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None,
                    VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
                vramOtherOps++;
                api.vkCmdFillBuffer(cmd, vramBuffer, 0, VramSizeBytes, 0);
            }

            if (!clutCleared)
            {
                clutCleared = true;
                api.vkCmdFillBuffer(cmd, clutBuffer, 0, ClutSizeBytes, 0);
            }

            var barrier = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.Copy,
                srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.AllCommands,
                dstAccessMask = VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
            VkGsDevice.CountBarrier(callerLine);
            api.vkCmdPipelineBarrier2(cmd, &dep);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool IsIndexedPsm(uint psm) =>
            psm == 0x13u || psm == 0x14u || psm == 0x1Bu || psm == 0x24u || psm == 0x2Cu;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool PendingBatchConsumesInternalClut()
        {
            if (batchCount == 0 || !hasCfg || !currentCfg.TextureEnabled)
                return false;
            uint psm = (uint)((currentCfg.Tex0 >> 20) & 0x3FUL);
            return IsIndexedPsm(psm);
        }

        // TEX0/TEX2 write-time CLUT load. This is intentionally called from the GS
        // register handler, not lazily at draw time: CLD is an ordered GS side effect.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool PendingBatchMayWriteVramRange(uint baseBytes, uint sizeBytes)
        {
            if (batchCount == 0 || boundColor == null)
                return false;

            uint drawHeight = batchBoundsValid
                ? (uint)Math.Max(1, Math.Min(boundColor.Height, (batchMaxY + 15) >> 4))
                : (uint)Math.Max(1, boundColor.Height);
            (uint drawFirst, uint drawCount) = PageSpan(
                boundColor.BaseBytes, Math.Max(64u, boundColor.Fbw),
                boundColor.Psm, drawHeight);
            (uint rangeFirst, uint rangeCount) = PageSpan(baseBytes, 64u, 0x00u, 32u);
            return PageSpansIntersect(drawFirst, drawCount, rangeFirst, rangeCount);
        }

        // Newest change to the four blocks a CSM1 CLUT load reads, CBP..CBP+3.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private ulong GetClutBlockGeneration(uint cbp)
        {
            ulong g0 = vramBlockGeneration[cbp & 0x3FFFu];
            ulong g1 = vramBlockGeneration[(cbp + 1u) & 0x3FFFu];
            ulong g2 = vramBlockGeneration[(cbp + 2u) & 0x3FFFu];
            ulong g3 = vramBlockGeneration[(cbp + 3u) & 0x3FFFu];
            ulong a = g0 > g1 ? g0 : g1;
            ulong b = g2 > g3 ? g2 : g3;
            ulong blocks = a > b ? a : b;
            // The four blocks lie in one page or straddle two.
            ulong w0 = vramPageWholeGeneration[(cbp & 0x3FFFu) >> 5];
            ulong w1 = vramPageWholeGeneration[((cbp + 3u) & 0x3FFFu) >> 5];
            ulong whole = w0 > w1 ? w0 : w1;
            return blocks > whole ? blocks : whole;
        }

        // Whether the pending batch can write any of blocks firstBlock..+count: its
        // bounding rectangle on the bound color target (and on the depth target when it
        // writes depth), tested block by block against the GS block layout.
        private bool PendingBatchMayWriteBlocks(uint firstBlock, uint blockCount)
        {
            if (batchCount == 0 || boundColor == null)
                return false;

            int x0, y0, x1, y1;
            if (batchBoundsValid)
            {
                // The pixels the batch covers: see the draw-rect note in the draw path.
                x0 = (batchMinX + 14) >> 4;
                y0 = (batchMinY + 14) >> 4;
                x1 = (batchMaxX + 14) >> 4;
                y1 = (batchMaxY + 14) >> 4;
                if (x1 == x0) x1++;
                if (y1 == y0) y1++;
            }
            else
            {
                x0 = 0;
                y0 = 0;
                x1 = (int)Math.Max(64u, boundColor.Fbw);
                y1 = Math.Max(1, boundColor.Height);
            }

            if (RectTouchesBlocks(boundColor.BaseBytes, Math.Max(64u, boundColor.Fbw), boundColor.Psm,
                x0, y0, x1 - x0, y1 - y0, firstBlock, blockCount))
                return true;
            return boundDepth != null && currentCfg.DepthWrite &&
                RectTouchesBlocks(boundDepth.BaseBytes, Math.Max(64u, boundDepth.Fbw), boundDepth.Psm,
                    x0, y0, x1 - x0, y1 - y0, firstBlock, blockCount);
        }

        // Whether a rectangle of a surface covers any of blocks firstBlock..+count (block
        // numbers wrap at 0x4000). Pages of the rectangle that hold none of them cost one
        // compare per block; a surface format without exact block geometry answers at
        // page granularity.
        private static bool RectTouchesBlocks(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height, uint firstBlock, uint blockCount)
        {
            int x0 = Math.Max(0, x);
            int y0 = Math.Max(0, y);
            int x1 = x + width;
            int y1 = y + height;
            if (x1 <= x0 || y1 <= y0)
                return false;

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, widthPixels) / pageW);
            uint baseBlock = (baseBytes >> 8) & 0x3FFFu;
            bool exact = TryGetSurfaceBlockGeometry(psm, out byte[] originX, out byte[] originY,
                out int blockWidth, out int blockHeight);

            uint firstCol = (uint)x0 / pageW;
            uint lastCol = (uint)(x1 - 1) / pageW;
            uint firstRow = (uint)y0 / pageH;
            uint lastRow = (uint)(y1 - 1) / pageH;
            for (uint row = firstRow; row <= lastRow; row++)
            {
                int pageY = (int)(row * pageH);
                uint rowPage = row * pagesPerRow;
                for (uint col = firstCol; col <= lastCol; col++)
                {
                    int pageX = (int)(col * pageW);
                    uint pageFirst = (baseBlock + (rowPage + col) * 32u) & 0x3FFFu;
                    for (uint i = 0; i < blockCount; i++)
                    {
                        uint rel = ((firstBlock + i) - pageFirst) & 0x3FFFu;
                        if (rel >= 32u)
                            continue;
                        if (!exact)
                            return true;
                        int bx0 = pageX + originX[rel];
                        int by0 = pageY + originY[rel];
                        if (bx0 < x1 && x0 < bx0 + blockWidth && by0 < y1 && y0 < by0 + blockHeight)
                            return true;
                    }
                }
            }
            return false;
        }

        private bool PendingBatchMayWriteVramRect(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height)
        {
            if (batchCount == 0 || boundColor == null || width <= 0 || height <= 0)
                return false;

            uint drawHeight = batchBoundsValid
                ? (uint)Math.Max(1, Math.Min(boundColor.Height, (batchMaxY + 15) >> 4))
                : (uint)Math.Max(1, boundColor.Height);

            return WriteRectPagesIntersectSurface(
                baseBytes, widthPixels, psm, x, y, width, height,
                boundColor.BaseBytes, Math.Max(64u, boundColor.Fbw),
                boundColor.Psm, drawHeight);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong BuildClutLoadKey(in GSState.TextureState tex, ulong texclut, uint count)
        {
            ulong key = tex.CBP;
            key |= (ulong)tex.CPSM << 14;
            key |= (ulong)tex.PSM << 20;
            key |= (ulong)tex.CSA << 26;
            key |= (ulong)tex.CSM << 31;
            key ^= texclut * 0x9E3779B185EBCA87UL;
            key ^= (ulong)count << 56;
            return key;
        }

        internal void QueueClutLoad(ulong tex0, ulong texclut)
        {
            GSState.TextureState tex = GSState.DecodeTex0(tex0);
            if (!IsIndexedPsm(tex.PSM))
                return;

            bool load;
            switch (tex.CLD)
            {
                case 0:
                case 6:
                case 7:
                    
                    return;
                case 1:
                    load = true;
                    break;
                case 2:
                    clutCbp0 = tex.CBP;
                    load = true;
                    break;
                case 3:
                    clutCbp1 = tex.CBP;
                    load = true;
                    break;
                case 4:
                    load = tex.CBP != clutCbp0;
                    clutCbp0 = tex.CBP;
                    break;
                case 5:
                    load = tex.CBP != clutCbp1;
                    clutCbp1 = tex.CBP;
                    break;
                default:
                    return;
            }

            if (!load)
                return;

            bool indexed4 = tex.PSM == 0x14u || tex.PSM == 0x24u || tex.PSM == 0x2Cu;
            bool clut16 = tex.CPSM == 0x02u || tex.CPSM == 0x0Au;
            uint count = indexed4
                ? 16u
                : (tex.CSM == 0u && !clut16
                    ? (16u - (tex.CSA & 0x0Fu)) << 4
                    : 256u);

            uint clutBaseBytes = tex.CBP * 256u;
            uint clutCbw = (uint)(texclut & 0x3FUL) * 64u;
            uint clutCou = (uint)((texclut >> 6) & 0x3FUL) * 16u;
            uint clutCov = (uint)((texclut >> 12) & 0x3FFUL);
            uint clutCouCov = clutCou | (clutCov << 16);
            bool csm2 = tex.CSM != 0u;
            ulong loadKey = BuildClutLoadKey(in tex, csm2 ? texclut : 0UL, count);

            uint csm2Width = clutCbw == 0u ? 256u : clutCbw;
            int csm2RectW = (int)count;
            const int csm2RectH = 1;
            const uint clutPageSpanBytes = 8192u;

            ulong sourceGeneration = csm2
                ? GetVramRectGeneration(clutBaseBytes, csm2Width, tex.CPSM,
                    (int)clutCou, (int)clutCov, csm2RectW, csm2RectH)
                : GetClutBlockGeneration(tex.CBP);

            bool pendingPaletteWrite = csm2
                ? PendingBatchMayWriteVramRect(clutBaseBytes, csm2Width, tex.CPSM,
                    (int)clutCou, (int)clutCov, csm2RectW, csm2RectH)
                : PendingBatchMayWriteBlocks(tex.CBP, 4u);

            if (hasClutLoadCache && cachedClutLoadKey == loadKey &&
                cachedClutSourceGeneration == sourceGeneration &&
                !pendingPaletteWrite)
            {
                return;
            }

            RequireInitialized();
            device.BeginRecording();
            EnsureVramCleared();

            if (pendingPaletteWrite || PendingBatchConsumesInternalClut())
                Flush();

            // CSM1 reads the CLUT page rooted at CBP. CSM2 addresses a real TEXCLUT
            // rectangle and can walk beyond CBP's first 8 KiB page.
            if (csm2)
            {
                ResolveTargetsOverlappingRect(clutBaseBytes, csm2Width, tex.CPSM,
                    (int)clutCou, (int)clutCov, csm2RectW, csm2RectH);
                sourceGeneration = GetVramRectGeneration(clutBaseBytes, csm2Width, tex.CPSM,
                    (int)clutCou, (int)clutCov, csm2RectW, csm2RectH);
            }
            else
            {
                ResolveTargetsOverlapping(clutBaseBytes, clutPageSpanBytes);
                sourceGeneration = GetClutBlockGeneration(tex.CBP);
                if (StaleReadCheck) // DIAG
                    CheckStaleVramRead(clutBaseBytes, 64u, tex.CPSM, 0, 0, clut16 || count > 16 ? 16 : 8, count > 16 ? 16 : 2, null);
            }

            if (hasClutLoadCache && cachedClutLoadKey == loadKey &&
                cachedClutSourceGeneration == sourceGeneration)
            {
                return;
            }

            uint csa = tex.CSA & (clut16 ? 0x1Fu : 0x0Fu);
            uint writtenStart = csa << 4;
            uint writtenEnd = writtenStart + (indexed4 ? 16u : 256u);
            if (!indexed4 && !clut16 && tex.CSM == 0u)
                writtenEnd = 256u;

            // The alpha bound of what this load puts in the CT32 buffer: a CSM1 CT32 load
            // whose source an upload covered entirely, unchanged since; unknown otherwise.
            byte loadedAlpha = 0, loadedAlphaMin = 0;
            if (!csm2 && !clut16 && !pendingPaletteWrite)
            {
                ClutAlphaRecord record = clutAlphaRecords.GetValueOrDefault(tex.CBP);
                bool covers = record.Psm == GSPsm.PSMCT32 &&
                    (indexed4 ? record.Width >= 8u && record.Height >= 2u
                              : record.Width >= 16u && record.Height >= 16u);
                if (covers && record.Generation == sourceGeneration)
                {
                    loadedAlpha = (byte)(record.AlphaMax + 1u);
                    loadedAlphaMin = (byte)record.AlphaMin;
                }
                else if (tex.CSM == 0u)
                {
                    // The palette's blocks (a 16x16 CT32 palette spans CBP..CBP+3, an 8x2 one
                    // lies in CBP) all still as an upload left them: their alpha maximum.
                    uint blocks = indexed4 ? 1u : 4u;
                    uint alphaMax = 0, alphaMin = 255;
                    bool known = true;
                    for (uint b = 0; b < blocks && known; b++)
                    {
                        uint block = (tex.CBP + b) & 0x3FFFu;
                        ulong blockGeneration = Math.Max(vramBlockGeneration[block], vramPageWholeGeneration[block >> 5]);
                        known = vramBlockAlphaGeneration[block] != 0 &&
                            vramBlockAlphaGeneration[block] == blockGeneration;
                        alphaMax = Math.Max(alphaMax, vramBlockAlphaMax[block]);
                        alphaMin = Math.Min(alphaMin, vramBlockAlphaMin[block]);
                    }
                    if (known)
                    {
                        loadedAlpha = (byte)(alphaMax + 1u);
                        loadedAlphaMin = (byte)alphaMin;
                    }
                }
            }
            bool clutAlphaChanged = false;
            if (csm2 || clut16)
            {
                for (int seg = 0; seg < 16; seg++)
                {
                    clutAlphaChanged |= clutSegmentAlpha[seg] != 0;
                    clutSegmentAlpha[seg] = 0;
                }
            }
            else
            {
                for (uint seg = writtenStart >> 4; seg < 16u && seg < ((writtenEnd + 15u) >> 4); seg++)
                {
                    clutAlphaChanged |= clutSegmentAlpha[seg] != loadedAlpha || clutSegmentAlphaMin[seg] != loadedAlphaMin;
                    clutSegmentAlpha[seg] = loadedAlpha;
                    clutSegmentAlphaMin[seg] = loadedAlphaMin;
                }
            }
            // The draw state's blend was resolved against the old bound.
            if (clutAlphaChanged && hasCfg)
                UpdateDerivedDrawState(in currentCfg);

            // Pending loads run back to back with nothing reading the CLUT between them
            // (every consumer executes the queue first), so a queued load whose every
            // entry this one overwrites contributes nothing to the buffer: drop it, its
            // dispatch and its ordering barrier. Ranges that would wrap the 512-entry
            // buffer are never dropped or used to drop.
            bool writesBoth = !clut16;
            if (writtenEnd <= (writesBoth ? 256u : 512u))
            {
                int kept = 0;
                for (int k = 0; k < pendingClutLoadCount; k++)
                {
                    bool dead = pendingClutWriteEnd[k] != 0u &&
                        pendingClutWriteStart[k] >= writtenStart && pendingClutWriteEnd[k] <= writtenEnd &&
                        (!pendingClutWriteBoth[k] || writesBoth);
                    if (dead)
                        continue;
                    if (kept != k)
                    {
                        pendingClutLoads[kept] = pendingClutLoads[k];
                        pendingClutWriteStart[kept] = pendingClutWriteStart[k];
                        pendingClutWriteEnd[kept] = pendingClutWriteEnd[k];
                        pendingClutWriteBoth[kept] = pendingClutWriteBoth[k];
                        pendingClutSourceFirstPage[kept] = pendingClutSourceFirstPage[k];
                        pendingClutSourcePages[kept] = pendingClutSourcePages[k];
                    }
                    kept++;
                }
                pendingClutLoadCount = kept;
            }

            if (pendingClutLoadCount == pendingClutLoads.Length)
                ExecutePendingClutLoads();
            // End 0 marks a range too irregular to reason about (it would wrap).
            pendingClutWriteStart[pendingClutLoadCount] = writtenStart;
            pendingClutWriteEnd[pendingClutLoadCount] = writtenEnd <= (writesBoth ? 256u : 512u) ? writtenEnd : 0u;
            pendingClutWriteBoth[pendingClutLoadCount] = writesBoth;
            if (!csm2)
            {
                // CSM1: the palette's blocks from CBP (at most four).
                uint sourceStart = (tex.CBP * 256u) & 0x3FFFFFu;
                pendingClutSourceFirstPage[pendingClutLoadCount] = (int)(sourceStart >> 13);
                pendingClutSourcePages[pendingClutLoadCount] = (int)(((sourceStart + 1023u) >> 13) - (sourceStart >> 13) + 1u);
            }
            else
                pendingClutSourceFirstPage[pendingClutLoadCount] = -1;
            pendingClutLoads[pendingClutLoadCount++] = new ClutLoadPush
            {
                Cbp = tex.CBP,
                Cpsm = tex.CPSM,
                Psm = tex.PSM,
                Csa = tex.CSA,
                Csm = tex.CSM,
                ClutCbw = clutCbw,
                ClutCouCov = clutCouCov,
                Count = count,
            };

            clutLoaded = true;
            hasClutLoadCache = true;
            cachedClutLoadKey = loadKey;
            cachedClutSourceGeneration = sourceGeneration;

            // The buffer changed (CLUT snapshots key on this); the banks are tagged with
            // the identity of what they now hold.
            ++clutGenerationCounter;
            // A palette whose source is exactly an upload still in place is named by that
            // upload's bytes, so the same palette loaded again carries the same identity
            // and the images decoded through it stay current; otherwise by its generation.
            ulong clutSourceId = sourceGeneration * 0xD6E8FEB86659FD93UL;
            if (!csm2 && !pendingPaletteWrite)
            {
                int pw = indexed4 ? 8 : 16, ph = indexed4 ? 2 : 16;
                if (BlockContentOf(tex.CBP * 256u, 64u, tex.CPSM, 0, 0, pw, ph, out ulong pa, out ulong pb))
                    clutSourceId = (pa ^ System.Numerics.BitOperations.RotateLeft(pb, 23)) | 0x8000000000000000UL;
                else if (!NoPaletteRecordId && clutAlphaRecords.TryGetValue(tex.CBP, out ClutAlphaRecord pr) &&
                    pr.Psm == tex.CPSM && pr.Width >= (uint)pw && pr.Height >= (uint)ph &&
                    (indexed4
                        ? pr.Generation0 == Math.Max(vramBlockGeneration[tex.CBP & 0x3FFFu], vramPageWholeGeneration[(tex.CBP & 0x3FFFu) >> 5])
                        : pr.Generation == sourceGeneration))
                    // The upload's bytes and rectangle, rooted at CBP, unchanged since.
                    clutSourceId = (pr.Hash * 0x9E3779B97F4A7C15UL ^ tex.CBP) | 0x8000000000000000UL;
            }
            Diagnostics.ContentDecodes[(clutSourceId & 0x8000000000000000UL) != 0 ? 3 : 4]++; // DIAG
            ulong clutIdentity = (loadKey ^ clutSourceId) | 1UL;
            MarkClutRangeWritten(writtenStart, writtenEnd, clutIdentity);
            if (!clut16)
                MarkClutRangeWritten(writtenStart + 256u, writtenEnd + 256u, ~clutIdentity);
        }

        // Dispatches the recorded CLUT loads, in order, in one rendering break.
        private void ExecutePendingClutLoads()
        {
            int count = pendingClutLoadCount;
            if (count == 0)
                return;
            pendingClutLoadCount = 0;

            device.BeginRecording();
            EndRenderingIfOpen();
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            var api = device.Api;
            VramWritersToComputeBarrier();
            EnsureClutReadable(compute: true, fragment: false);
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, clutLoadPipeline);
            VkDescriptorSet set = clutComputeDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, computePipelineLayout, 0, 1, &set, 0, null);
            for (int i = 0; i < count; i++)
            {
                // A later load overwrites the banks of an earlier one: keep their order.
                if (i != 0)
                    ComputeStorageBarrier();
                ClutLoadPush push = pendingClutLoads[i];
                api.vkCmdPushConstants(cmd, computePipelineLayout, VkShaderStageFlags.Compute,
                    0, (uint)sizeof(ClutLoadPush), &push);
                VkGsDevice.CmdDispatchCount++;
                VkGsDevice.ClutLoadCount++;
                vramOtherOps++;
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatClut); // DIAG
                api.vkCmdDispatch(cmd, (push.Count + 63u) / 64u, 1, 1);
            }

            clutNeedsComputeVisibility = true;
            clutNeedsFragmentVisibility = true;
        }

        public void TextureFlush()
        {
            RequireInitialized();
            device.BeginRecording();

            // TEXFLUSH orders all prior GS texture/local-memory producers before later
            // texture fetches. Drain the current draw environment, then invalidate only
            // texture/source decisions; render targets remain resident and authoritative.
            // No render-pass break and no CLUT reload: the break made nothing visible (no
            // barrier is emitted here; every consumer that needs one -- a target sampled,
            // a decode, a resolve, a CLUT load -- ends the pass itself), and the CLUT load
            // cache is keyed by the load and the palette blocks' generation, which the
            // Flush above has already stamped with every pending draw. Both made every
            // TEXFLUSH a pass break and every palette after it a reload of the same bytes.
            if (batchCount != 0)
                Flush();
            Diagnostics.RingEvent(10, 0, 0, 0, 0, 0, 0, 0, 0, 0); // DIAG

            hasTextureSourceCache = false;
            cachedTargetSource = null;
            cachedTargetSourceX = cachedTargetSourceY = 0;
            hasCachedTextureState = false;

            // TEXFLUSH does not mean every decoded texture changed. Physical VRAM/page
            // generations and CLUT generations already invalidate the exact affected
            // decoded entries. Keep unaffected decoded images resident; this is an
            // ordering/source-selection boundary only.

            // Deferred compute writes become visible at the next actual consumer. The
            // hazard flags remain pending; no broad all-stage barrier is emitted here.
        }

        // ---- GS VRAM compute interop -------------------------------------------------

        // Dispatches all queued host->local IMAGE transfers. Must run at the GS point
        // the transfer completed (between the draws before and after it).
        private bool DirectUploadImageTransferToExactTarget(in VkImageTransferQueue.Command c, uint qwordBase)
        {
            if (c.Width == 0 || c.Height == 0 ||
                !(c.DstPsm == GSPsm.PSMCT32 || c.DstPsm == GSPsm.PSMCT24 ||
                  c.DstPsm == GSPsm.PSMCT16 || c.DstPsm == GSPsm.PSMCT16S))
                return false;

            if (!surfaces.TryGetColorExact(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm, out VkColorTarget target) ||
                !CanSampleTargetDirectly(c.DstPsm, target.Psm, requireAlpha: false))
                return false;

            int x = (int)c.DstX;
            int y = (int)c.DstY;
            int w = (int)c.Width;
            int h = (int)c.Height;
            if (x < 0 || y < 0 || x + w > target.Width || y + h > target.Height)
                return false;

            EndRenderingIfOpen();
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite);

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                imageView = target.View,
                imageLayout = VkImageLayout.General,
                loadOp = target.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 0.0f),
            };
            var renderingInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)target.PhysWidth, (uint)target.PhysHeight),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colorAttachment,
            };

            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &renderingInfo);
            BindAuxiliaryGraphicsPipeline(cmd, EnsureRawImageImportPipeline());
            PhysViewport(cmd, 0, 0, target.Width, target.Height);
            PhysScissor(cmd, x, y, w, h);
            VkDescriptorSet set = importDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, importPipelineLayout, 0, 1, &set, 0, null);

            var push = new RawImageImportPush
            {
                DstX = c.DstX,
                DstY = c.DstY,
                Width = c.Width,
                Height = c.Height,
                Psm = c.DstPsm,
                QwordBase = qwordBase + c.StartQword,
                TargetWidth = (uint)target.Width,
                TargetHeight = (uint)target.Height,
            };
            push.Scale = VkSurfaceCache.RenderScale;
            api.vkCmdPushConstants(cmd, importPipelineLayout, VkShaderStageFlags.Fragment, 0,
                (uint)sizeof(RawImageImportPush), &push);
            Diagnostics.GpuCategory(device, Diagnostics.GpuCatUpload); // DIAG
            api.vkCmdDraw(cmd, 3, 1, 0, 0);
            api.vkCmdEndRendering(cmd);

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);

            target.Initialized = true;
            target.PendingSampleBarrier = true;
            if (!target.HasValid)
            {
                target.HasValid = true;
                target.ValidX0 = x;
                target.ValidY0 = y;
                target.ValidX1 = x + w;
                target.ValidY1 = y + h;
            }
            else
            {
                target.ValidX0 = Math.Min(target.ValidX0, x);
                target.ValidY0 = Math.Min(target.ValidY0, y);
                target.ValidX1 = Math.Max(target.ValidX1, x + w);
                target.ValidY1 = Math.Max(target.ValidY1, y + h);
            }
            target.ValidRgb = true;
            target.ValidAlpha |= c.DstPsm != GSPsm.PSMCT24;
            target.MarkValidRect(x, y, x + w, y + h,
                (byte)(c.DstPsm == GSPsm.PSMCT24 ? 7 : 15));
            target.MarkShadowStaleRect(x, y, x + w, y + h);
            if (c.DstPsm != GSPsm.PSMCT24 || target.Psm == GSPsm.PSMCT24)
                target.ClearGpuRect(x, y, x + w, y + h);
            target.ClearDirty();
            return true;
        }

        // Batch consecutive IMAGE commands which target the same resident color target
        // into one render pass. Streaming load screens commonly submit many horizontal
        // bands; the old path opened/closed a render pass and emitted two full barriers
        // for every band.
        private int DirectUploadImageTransferRunToExactTarget(
            List<VkImageTransferQueue.Command> commands, int startIndex, uint qwordBase, bool[] imported)
        {
            VkImageTransferQueue.Command first = commands[startIndex];
            if (first.Width == 0 || first.Height == 0 ||
                !(first.DstPsm == GSPsm.PSMCT32 || first.DstPsm == GSPsm.PSMCT24 ||
                  first.DstPsm == GSPsm.PSMCT16 || first.DstPsm == GSPsm.PSMCT16S) ||
                !surfaces.TryGetColorExact(first.DstBaseBytes, first.DstWidthPixels, first.DstPsm, out VkColorTarget target) ||
                !CanSampleTargetDirectly(first.DstPsm, target.Psm, requireAlpha: false))
                return 0;

            int end = startIndex;
            while (end < commands.Count)
            {
                VkImageTransferQueue.Command c = commands[end];
                if (c.PixelOffset != 0 || c.SourceBitOffset != 0 || c.PixelCount != c.Width * c.Height)
                    break;
                if (c.DstBaseBytes != first.DstBaseBytes || c.DstWidthPixels != first.DstWidthPixels || c.DstPsm != first.DstPsm)
                    break;
                int x = (int)c.DstX, y = (int)c.DstY, w = (int)c.Width, h = (int)c.Height;
                if (w <= 0 || h <= 0 || x < 0 || y < 0 || x + w > target.Width || y + h > target.Height)
                    break;
                end++;
            }
            if (end == startIndex)
                return 0;

            EndRenderingIfOpen();
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite);

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                imageView = target.View,
                imageLayout = VkImageLayout.General,
                loadOp = target.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 0.0f),
            };
            var renderingInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)target.PhysWidth, (uint)target.PhysHeight),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colorAttachment,
            };
            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &renderingInfo);
            BindAuxiliaryGraphicsPipeline(cmd, EnsureRawImageImportPipeline());
            PhysViewport(cmd, 0, 0, target.Width, target.Height);
            VkDescriptorSet set = importDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, importPipelineLayout, 0, 1, &set, 0, null);

            for (int i = startIndex; i < end; i++)
            {
                VkImageTransferQueue.Command c = commands[i];
                int x = (int)c.DstX, y = (int)c.DstY, w = (int)c.Width, h = (int)c.Height;
                PhysScissor(cmd, x, y, w, h);
                var push = new RawImageImportPush
                {
                    DstX = c.DstX, DstY = c.DstY, Width = c.Width, Height = c.Height,
                    Psm = c.DstPsm, QwordBase = qwordBase + c.StartQword,
                    TargetWidth = (uint)target.Width, TargetHeight = (uint)target.Height,
                };
                push.Scale = VkSurfaceCache.RenderScale;
                api.vkCmdPushConstants(cmd, importPipelineLayout, VkShaderStageFlags.Fragment, 0,
                    (uint)sizeof(RawImageImportPush), &push);
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatUpload); // DIAG
                api.vkCmdDraw(cmd, 3, 1, 0, 0);
                imported[i] = true;

                if (!target.HasValid)
                {
                    target.HasValid = true;
                    target.ValidX0 = x; target.ValidY0 = y; target.ValidX1 = x + w; target.ValidY1 = y + h;
                }
                else
                {
                    target.ValidX0 = Math.Min(target.ValidX0, x); target.ValidY0 = Math.Min(target.ValidY0, y);
                    target.ValidX1 = Math.Max(target.ValidX1, x + w); target.ValidY1 = Math.Max(target.ValidY1, y + h);
                }
                target.ValidRgb = true;
                target.ValidAlpha |= c.DstPsm != GSPsm.PSMCT24;
                target.MarkValidRect(x, y, x + w, y + h,
                    (byte)(c.DstPsm == GSPsm.PSMCT24 ? 7 : 15));
                target.MarkShadowStaleRect(x, y, x + w, y + h);
                if (c.DstPsm != GSPsm.PSMCT24 || target.Psm == GSPsm.PSMCT24)
                    target.ClearGpuRect(x, y, x + w, y + h);
            }

            api.vkCmdEndRendering(cmd);
            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            target.Initialized = true;
            target.PendingSampleBarrier = true;
            // Do NOT unconditionally clear the whole Dirty list here. This function only
            // ever handles a run of commands sharing ONE exact base/width/psm (first's);
            // a DIFFERENT band of the same banded transfer landing at a different base
            // goes through InvalidateVideoMem instead, which only ADDS a dirty rect for
            // its own region without importing it yet. If that other band's command sits
            // between two runs of this exact base in the same upload batch (e.g. a real
            // interleaved multi-base image stream: base A, base B, base A again), the
            // second base-A run reaching here would wipe out base B's still-unconsumed
            // dirty rect before it is ever imported -- silently dropping every other band
            // of the image. The region this run just wrote no longer NEEDS a dirty entry
            // (already correct in the GPU image), but leaving any unrelated entries alone
            // is what actually matters; a redundant re-import of this run's own region
            // later is harmless.
            return end - startIndex;
        }

        public void UploadImageTransferQueue(VkImageTransferQueue queue)
        {
            try
            {
                UploadImageTransferQueueCore(queue);
            }
            finally
            {
                queue.Return();
            }
        }

        private void UploadImageTransferQueueCore(VkImageTransferQueue queue)
        {
            RequireInitialized();
            if (!queue.HasPending)
            {
                queue.MarkSubmitted();
                return;
            }
            device.BeginRecording();
            EnsureVramCleared();

            // Host->local transfer is ordered after prior GS draws. Submit only when
            // there is an actual CPU-side batch; an already-recorded render pass merely
            // needs to be closed before compute. The flush also stamps the batch's
            // writes into the block generations the redundancy test reads.
            if (batchCount != 0)
                Flush();

            // Which commands rewrite exactly what is already there.
            {
                List<VkImageTransferQueue.Command> pending = queue.Commands;
                bool anyWrite = false;
                fixed (ulong* payload = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(queue.Qwords))
                {
                    int qwordTotal = queue.Qwords.Count;
                    for (int i = 0; i < pending.Count; i++)
                    {
                        VkImageTransferQueue.Command c = pending[i];
                        uploadSkipScratch[i] = false;
                        uploadHashAScratch[i] = uploadHashBScratch[i] = 0;
                        bool whole = c.PixelOffset == 0 && c.PixelCount == c.Width * c.Height &&
                            c.QwordCount != 0 && (long)c.StartQword + c.QwordCount <= qwordTotal;
                        if (!whole)
                        {
                            anyWrite = true;
                            continue;
                        }
                        HashUploadPayload(payload + c.StartQword, c.QwordCount, out ulong ha, out ulong hb);
                        uploadHashAScratch[i] = ha;
                        uploadHashBScratch[i] = hb;
                        if (uploadRecords.TryGetValue(UploadKeyOf(in c), out UploadRecord record) &&
                            record.HashA == ha && record.HashB == hb &&
                            GetVramBlockRectGeneration(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm,
                                (int)c.DstX, (int)c.DstY, (int)c.Width, (int)c.Height) == record.Generation)
                        {
                            uploadSkipScratch[i] = true;
                            continue;
                        }
                        anyWrite = true;
                    }
                }
                if (!anyWrite)
                {
                    queue.MarkSubmitted();
                    return;
                }
                for (int i = 0; i < pending.Count && pendingClutLoadCount != 0; i++)
                {
                    if (uploadSkipScratch[i])
                        continue;
                    VkImageTransferQueue.Command c = pending[i];
                    (uint wFirst, uint wCount) = PageSpan(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm, c.DstY + c.Height);
                    ExecutePendingClutLoadsBeforeWrite(wFirst, wCount);
                }
            }

            hasBoundDrawPipeline = false;
            EndRenderingIfOpen();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            // Upload the raw qword stream into the storage ring.
            var qwords = queue.Qwords;
            int qwordCount = qwords.Count;
            int byteCount = qwordCount * 8;
            if (byteCount == 0)
            {
                queue.MarkSubmitted();
                return;
            }

            if (!storageRing.Allocate(byteCount, 8, out ulong dataOffset, out byte* dataPtr))
            {
                RolloverSubmit();
                if (!storageRing.Allocate(byteCount, 8, out dataOffset, out dataPtr))
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, $"[VULKAN] IMAGE transfer batch ({byteCount} bytes) exceeds the storage ring region; dropped.");
                    queue.MarkSubmitted();
                    return;
                }
            }
            fixed (ulong* source = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(qwords))
                PX86.PS2Emulator.HWController.X86.NativeHelpers.Copy((nuint)source, 0, (nuint)dataPtr, 0, (uint)byteCount);
            uint qwordBase = (uint)(dataOffset / 8);
            cmd = device.CurrentCommandBuffer; // the ring rollover may have switched buffers

            if (uploadChainValid && uploadChainSerial == device.RecordingSerial && uploadChainOps == vramOtherOps &&
                !vramFragmentReadsSinceBarrier)
            {
                Diagnostics.Worker.UploadBarriersElided++; // DIAG
            }
            else
            {
                UploadVramBarrier();
                Array.Clear(uploadBlocksSinceBarrier);
            }
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, imageTransferPipeline);
            VkDescriptorSet set = computeDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, computePipelineLayout, 0, 1, &set, 0, null);

            List<VkImageTransferQueue.Command> transferCommands = queue.Commands;
            // Uploads into different GS blocks write disjoint VRAM words, so they run back to
            // back; a barrier is owed only when one writes a block an upload since the last
            // barrier wrote (every later VRAM reader orders itself after them).
            for (int ci = 0; ci < transferCommands.Count; ci++)
            {
                VkImageTransferQueue.Command c = transferCommands[ci];
                if (uploadSkipScratch[ci])
                {
                    // The pre-pass compared every command against GS memory as it stood
                    // before this queue ran. A queue holds many transfers, and an earlier one
                    // (or a resolve it forced) may since have written this rectangle or
                    // replaced its record: skip only if the rectangle still holds this payload.
                    if (uploadRecords.TryGetValue(UploadKeyOf(in c), out UploadRecord current) &&
                        current.HashA == uploadHashAScratch[ci] && current.HashB == uploadHashBScratch[ci] &&
                        GetVramBlockRectGeneration(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm,
                            (int)c.DstX, (int)c.DstY, (int)c.Width, (int)c.Height) == current.Generation)
                        continue;
                    uploadSkipScratch[ci] = false;
                }
                // Upload after upload into the same blocks (WAW): a compute-only barrier, unless
                // a fragment shader that binds VRAM ran since (UploadVramBarrier decides).
                if (UploadBlocks(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm, c.DstX, c.DstY, c.Width, c.Height, mark: false))
                {
                    UploadVramBarrier();
                    Array.Clear(uploadBlocksSinceBarrier);
                }
                bool resolved = ResolveDeferredWritersBeforeWrite(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm,
                    (int)c.DstX, (int)c.DstY, (int)c.Width, (int)c.Height);
                // A partial row must preserve neighboring pixels still resident in a target.
                if (c.PixelOffset != 0 || c.PixelCount != c.Width * c.Height)
                {
                    resolved |= ResolveTargetsOverlappingRect(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm,
                        (int)c.DstX, (int)c.DstY, (int)c.Width, (int)c.Height);
                }
                // A deferred resolve can replace the compute binding.
                if (resolved)
                {
                    cmd = device.CurrentCommandBuffer;
                    VramWritersToComputeBarrier();
                    Array.Clear(uploadBlocksSinceBarrier);
                    api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, imageTransferPipeline);
                    api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, computePipelineLayout, 0, 1, &set, 0, null);
                }
                MarkVramRectChanged(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm,
                    (int)c.DstX, (int)c.DstY, (int)c.Width, (int)c.Height);
                if ((long)c.StartQword + c.QwordCount <= queue.Qwords.Count)
                {
                    fixed (ulong* uploadData = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(queue.Qwords))
                        HashUploadBlocks(in c, (byte*)(uploadData + c.StartQword));
                }
                // Every whole 8x8 block of a block-aligned CT32 upload: its alpha maximum,
                // stamped with the generation just given to it.
                if (c.DstPsm == GSPsm.PSMCT32 && c.PixelOffset == 0 && c.SourceBitOffset == 0 &&
                    ((c.DstX | c.DstY | c.Width | c.Height) & 7u) == 0u && c.Width != 0u && c.Height != 0u &&
                    c.PixelCount == c.Width * c.Height &&
                    (long)c.StartQword + ((c.PixelCount + 1u) >> 1) <= queue.Qwords.Count)
                {
                    System.Span<ulong> uploadQwords = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(queue.Qwords);
                    System.ReadOnlySpan<uint> pixels = System.Runtime.InteropServices.MemoryMarshal.Cast<ulong, uint>(
                        uploadQwords.Slice((int)c.StartQword, (int)((c.PixelCount + 1u) >> 1)));
                    uint pagesPerRow = Math.Max(1u, Math.Max(64u, c.DstWidthPixels) / 64u);
                    uint baseBlock = (c.DstBaseBytes >> 8) & 0x3FFFu;
                    ulong stamped = vramGenerationCounter;
                    for (uint ty = 0; ty < c.Height; ty += 8u)
                    {
                        uint gy = c.DstY + ty;
                        for (uint tx = 0; tx < c.Width; tx += 8u)
                        {
                            uint gx = c.DstX + tx;
                            uint block = (baseBlock + ((gy >> 5) * pagesPerRow + (gx >> 6)) * 32u +
                                Block32Grid[((gy >> 3) & 3u) * 8u + ((gx >> 3) & 7u)]) & 0x3FFFu;
                            System.Runtime.Intrinsics.Vector128<uint> max = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                            System.Runtime.Intrinsics.Vector128<uint> min = System.Runtime.Intrinsics.Vector128<uint>.AllBitsSet;
                            for (uint row = 0; row < 8u; row++)
                            {
                                int at = (int)((ty + row) * c.Width + tx);
                                max = System.Runtime.Intrinsics.Vector128.Max(max,
                                    System.Runtime.Intrinsics.Vector128.Create(pixels.Slice(at, 4)));
                                max = System.Runtime.Intrinsics.Vector128.Max(max,
                                    System.Runtime.Intrinsics.Vector128.Create(pixels.Slice(at + 4, 4)));
                                min = System.Runtime.Intrinsics.Vector128.Min(min,
                                    System.Runtime.Intrinsics.Vector128.Create(pixels.Slice(at, 4)));
                                min = System.Runtime.Intrinsics.Vector128.Min(min,
                                    System.Runtime.Intrinsics.Vector128.Create(pixels.Slice(at + 4, 4)));
                            }
                            // Alpha is the top byte: the largest word holds the largest alpha.
                            max = System.Runtime.Intrinsics.Vector128.ShiftRightLogical(max, 24);
                            uint m = Math.Max(Math.Max(max[0], max[1]), Math.Max(max[2], max[3]));
                            vramBlockAlphaMax[block] = (byte)m;
                            min = System.Runtime.Intrinsics.Vector128.ShiftRightLogical(min, 24);
                            vramBlockAlphaMin[block] = (byte)Math.Min(Math.Min(min[0], min[1]), Math.Min(min[2], min[3]));
                            vramBlockAlphaGeneration[block] = stamped;
                        }
                    }
                }
                // A palette-sized image rooted at its block: its bytes' hash (and for CT32
                // its alpha bounds), valid while the palette blocks keep the generation
                // just stamped.
                bool clutRecordPsm = c.DstPsm == GSPsm.PSMCT32 || c.DstPsm == GSPsm.PSMCT16 || c.DstPsm == GSPsm.PSMCT16S;
                uint clutRecordBytes = c.DstPsm == GSPsm.PSMCT32 ? c.PixelCount * 4u : c.PixelCount * 2u;
                if (clutRecordPsm && c.DstX == 0 && c.DstY == 0 && c.PixelOffset == 0 &&
                    c.SourceBitOffset == 0 && c.Width <= 16u && c.Height <= 16u &&
                    c.PixelCount == c.Width * c.Height && c.PixelCount != 0 &&
                    (long)c.StartQword + ((clutRecordBytes + 7u) >> 3) <= queue.Qwords.Count)
                {
                    System.Span<ulong> pixels = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(queue.Qwords);
                    uint alphaMax = 0, alphaMin = 255;
                    if (c.DstPsm == GSPsm.PSMCT32)
                    {
                        for (uint px = 0; px < c.PixelCount; px++)
                        {
                            uint alpha = (uint)(pixels[(int)(c.StartQword + (px >> 1))] >> (int)((px & 1u) * 32u + 24u)) & 0xFFu;
                            if (alpha > alphaMax)
                                alphaMax = alpha;
                            if (alpha < alphaMin)
                                alphaMin = alpha;
                        }
                    }
                    ulong hash = PaletteBytesHash(System.Runtime.InteropServices.MemoryMarshal.AsBytes(
                            pixels.Slice((int)c.StartQword, (int)((clutRecordBytes + 7u) >> 3))).Slice(0, (int)clutRecordBytes),
                        c.Width | (c.Height << 8) | (c.DstPsm << 16));
                    if (clutAlphaRecords.Count >= ClutAlphaRecordCap)
                        clutAlphaRecords.Clear();
                    uint cbp = (c.DstBaseBytes >> 8) & 0x3FFFu;
                    clutAlphaRecords[c.DstBaseBytes >> 8] = new ClutAlphaRecord
                    {
                        Generation = GetClutBlockGeneration(c.DstBaseBytes >> 8),
                        Generation0 = Math.Max(vramBlockGeneration[cbp], vramPageWholeGeneration[cbp >> 5]),
                        Hash = hash,
                        AlphaMax = alphaMax,
                        AlphaMin = alphaMin,
                        Width = c.Width,
                        Height = c.Height,
                        Psm = c.DstPsm,
                    };
                }
                if (uploadHashAScratch[ci] != 0 || uploadHashBScratch[ci] != 0)
                {
                    if (uploadRecords.Count >= UploadRecordCap)
                        uploadRecords.Clear();
                    // Every block of the rectangle now carries the generation just stamped;
                    // a later write to any of them moves it on.
                    uploadRecords[UploadKeyOf(in c)] = new UploadRecord
                    {
                        HashA = uploadHashAScratch[ci],
                        HashB = uploadHashBScratch[ci],
                        Generation = vramGenerationCounter,
                    };
                    if (lastWholeUpload.Count >= UploadRecordCap)
                        lastWholeUpload.Clear();
                    lastWholeUpload[c.DstBaseBytes | ((ulong)c.DstPsm << 32)] = new WholeUpload
                    {
                        X = c.DstX, Y = c.DstY, W = c.Width, H = c.Height, WidthPixels = c.DstWidthPixels,
                        HashA = uploadHashAScratch[ci],
                        HashB = uploadHashBScratch[ci],
                        Generation = vramGenerationCounter,
                    };
                }

                var push = new TransferPush
                {
                    DstBaseBytes = c.DstBaseBytes,
                    DstWidthPixels = c.DstWidthPixels,
                    DstPsm = c.DstPsm,
                    DstX = c.DstX,
                    DstY = c.DstY,
                    Width = c.Width,
                    Height = c.Height,
                    QwordBase = qwordBase + c.StartQword,
                    PixelCount = c.PixelCount,
                    PixelOffset = c.PixelOffset,
                    SourceBitOffset = c.SourceBitOffset,
                    BitsPerPixel = c.BitsPerPixel,
                };
                api.vkCmdPushConstants(cmd, computePipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(TransferPush), &push);
                uint total = c.PixelCount;
                VkGsDevice.CmdDispatchCount++;
                VkGsDevice.UploadCount++;
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatUpload); // DIAG
                api.vkCmdDispatch(cmd, (total + 63) / 64, 1, 1);
                UploadBlocks(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm, c.DstX, c.DstY, c.Width, c.Height, mark: true);
            }
            // Every operation counted so far is behind a barrier this run issued (or the one it
            // continued): the next run may follow on with disjoint blocks.
            uploadChainValid = true;
            uploadChainOps = vramOtherOps;
            uploadChainSerial = device.RecordingSerial;
            // No trailing barrier: every later VRAM user orders itself against these writes.
            // Compute readers and writers (decode, CLUT load, resolves, copies, downloads,
            // the next upload run) issue VramWritersToComputeBarrier immediately before
            // their own dispatch, transfer copies take a global memory barrier, and fragment
            // reads take EnsureVramFragmentReadable through the flag below. No fragment
            // shader writes VRAM. A barrier here only drained the GPU once more per upload.
            vramComputeWritesPendingFragment = true;

            // Exact resident color targets receive the linear host IMAGE stream directly
            // from the same GPU storage ring. This avoids reconstructing a 640-wide raw
            // frame by immediately decoding the swizzled VRAM copy we just produced.
            // Other aliases still follow physical GS page/block invalidation.
            List<VkImageTransferQueue.Command> uploadCommands = queue.Commands;
            if (uploadCommands.Count > exactImportScratch.Length)
                throw new InvalidOperationException($"Vulkan IMAGE upload command batch exceeded fixed scratch capacity: {uploadCommands.Count}/{exactImportScratch.Length}");
            Array.Clear(exactImportScratch, 0, uploadCommands.Count);
            bool[] directImported = exactImportScratch;
            for (int i = 0; i < uploadCommands.Count;)
            {
                if (uploadSkipScratch[i])
                {
                    i++;
                    continue;
                }
                int run = DirectUploadImageTransferRunToExactTarget(uploadCommands, i, qwordBase, directImported);
                i += run != 0 ? run : 1;
            }

            for (int i = 0; i < uploadCommands.Count; i++)
            {
                Diagnostics.RingEvent(2, uploadCommands[i].DstBaseBytes, uploadCommands[i].PixelCount, uploadCommands[i].DstWidthPixels, uploadCommands[i].DstPsm, (int)uploadCommands[i].DstX, (int)uploadCommands[i].DstY, (int)uploadCommands[i].Width, (int)uploadCommands[i].Height, (uploadSkipScratch[i] ? 1u : 0u) | (directImported[i] ? 2u : 0u) | ((uint)uploadCommands[i].PixelOffset << 2)); // DIAG
                if (uploadSkipScratch[i])
                    continue;
                VkImageTransferQueue.Command c = uploadCommands[i];
                InvalidateVideoMem(c.DstBaseBytes, c.DstWidthPixels, c.DstPsm,
                    (int)c.DstX, (int)c.DstY, (int)c.Width, (int)c.Height,
                    skipExactColorTarget: directImported[i]);
            }

            queue.MarkSubmitted();
        }

        // GPU local-to-local VRAM copy (two passes through a staging region so
        // overlapping rects cannot race).
        public bool LocalToLocalCopy(uint srcBase, uint srcWidthPx, uint srcPsm, int srcX, int srcY,
            uint dstBase, uint dstWidthPx, uint dstPsm, int dstX, int dstY, int width, int height,
            bool dirXReverse, bool dirYReverse)
        {
            if (pendingClutLoadCount != 0 && width > 0 && height > 0)
            {
                (uint wFirst, uint wCount) = PageSpan(dstBase, dstWidthPx, dstPsm, (uint)Math.Max(0, dstY + height));
                ExecutePendingClutLoadsBeforeWrite(wFirst, wCount);
            }
            RequireInitialized();
            
            device.BeginRecording();
            hasBoundDrawPipeline = false;
            EnsureVramCleared();
            // Local-to-local reads/writes GS VRAM in command order.
            if (batchCount != 0)
                Flush();
            EndRenderingIfOpen();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            int stagingBytes = width * height * 4;
            if (!storageRing.Allocate(stagingBytes, 4, out ulong stagingOffset, out _))
            {
                RolloverSubmit();
                if (!storageRing.Allocate(stagingBytes, 4, out stagingOffset, out _))
                {
                    PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[VULKAN] local-to-local copy exceeds the storage ring region; dropped.");
                    return false;
                }
            }

            cmd = device.CurrentCommandBuffer; // the ring rollover may have switched buffers

            // Sources that live in a drawn target must be resolved into VRAM first.
            ResolveTargetsOverlappingRect(srcBase, srcWidthPx, srcPsm, srcX, srcY, width, height);
            ResolveDeferredWritersBeforeWrite(dstBase, dstWidthPx, dstPsm, dstX, dstY, width, height);
            cmd = device.CurrentCommandBuffer;

            MarkVramRectChanged(dstBase, dstWidthPx, dstPsm, dstX, dstY, width, height);

            var push = new CopyPush
            {
                SrcBaseBytes = srcBase,
                SrcWidthPixels = srcWidthPx,
                SrcPsm = srcPsm,
                SrcX = (uint)srcX,
                SrcY = (uint)srcY,
                DstBaseBytes = dstBase,
                DstWidthPixels = dstWidthPx,
                DstPsm = dstPsm,
                DstX = (uint)dstX,
                DstY = (uint)dstY,
                Width = (uint)width,
                Height = (uint)height,
                StagingBase = (uint)(stagingOffset / 4),
                Pass = 0,
                DirXReverse = dirXReverse ? 1u : 0u,
                DirYReverse = dirYReverse ? 1u : 0u,
            };
            uint groups = (uint)((width * height + 63) / 64);

            VramWritersToComputeBarrier();
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, localToLocalPipeline);
            VkDescriptorSet set = computeDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, computePipelineLayout, 0, 1, &set, 0, null);
            api.vkCmdPushConstants(cmd, computePipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(CopyPush), &push);
            VkGsDevice.CmdDispatchCount++;
            vramOtherOps++;
            api.vkCmdDispatch(cmd, groups, 1, 1);

            ComputeStorageBarrier(); // staging write -> staging read
            push.Pass = 1;
            api.vkCmdPushConstants(cmd, computePipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(CopyPush), &push);
            VkGsDevice.CmdDispatchCount++;
            api.vkCmdDispatch(cmd, groups, 1, 1);
            vramComputeWritesPendingFragment = true;

            InvalidateVideoMem(dstBase, dstWidthPx, dstPsm, dstX, dstY, width, height);
            return true;
        }

        private VkShaderModule CreateShaderModule(byte[] spirv)
        {
            fixed (byte* code = spirv)
            {
                var moduleInfo = new VkShaderModuleCreateInfo
                {
                    codeSize = (nuint)spirv.Length,
                    pCode = (uint*)code,
                };
                CheckResult(device.Api.vkCreateShaderModule(in moduleInfo, out VkShaderModule module), "vkCreateShaderModule");
                return module;
            }
        }

        private void AgeAndRetireUnusedTargets(VkColorTarget present1, VkColorTarget present2)
        {
            retiredColorKeyScratch.Clear();
            retiredDepthKeyScratch.Clear();

            foreach (VkColorTarget t in surfaces.ColorTargets)
            {
                bool pinned =
                    ReferenceEquals(t, boundColor) ||
                    ReferenceEquals(t, present1) ||
                    ReferenceEquals(t, present2);
                if (pinned)
                {
                    t.Age = 0;
                    continue;
                }

                t.Age++;
                // An alias-pending view went to GS memory when it became pending
                // (DeferDrawAliases) and its pending rects are other surfaces' newer
                // writes: with no own draw since, retiring it loses nothing. Requiring
                // an empty dirty list kept views whose memory other surfaces keep
                // drawing over alive forever (Tomb Raider AoD's 1024-wide boot surface
                // under its frame buffer and texture pool after a fresh boot: every
                // draw then added dirty blocks to it, slowing in-game frames to a crawl).
                if (t.Age > SurfaceRetireAge &&
                    (t.Dirty.Count == 0 || (t.AliasPending && !NoRetireAliasPending)) &&
                    !t.DrawnSinceResolve)
                {
                    retiredColorKeyScratch.Add(t);
                }
            }

            foreach (VkDepthTarget t in surfaces.DepthTargets)
            {
                if (ReferenceEquals(t, boundDepth))
                {
                    t.Age = 0;
                    continue;
                }

                t.Age++;
                if (t.Age > SurfaceRetireAge &&
                    t.Dirty.Count == 0 &&
                    !t.DrawnSinceResolve)
                {
                    retiredDepthKeyScratch.Add(t.BaseBytes);
                }
            }

            for (int i = 0; i < retiredColorKeyScratch.Count; i++)
                surfaces.RemoveColorTarget(retiredColorKeyScratch[i]);
            retiredColorKeyScratch.Clear();
            for (int i = 0; i < retiredDepthKeyScratch.Count; i++)
                surfaces.RemoveDepth(retiredDepthKeyScratch[i]);
        }

        // ---- Frame lifecycle -------------------------------------------------------

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void EnsureTransientFrameSlotFresh()
        {
            int slot = device.CurrentFrameSlot;
            if (slot == lastTransientResetSlot)
                return;

            // A frame slot is reused only after VkGsDevice.BeginRecording() has waited
            // for that slot's timeline value. Reset every transient descriptor/cache
            // owner exactly once at that boundary. PresentDisplay can be the first
            // recording entry for a newly-reused slot, so this must not live only in
            // BeginFrame or stale present descriptor sets can survive across slot reuse.
            lastTransientResetSlot = slot;
            device.Api.vkResetDescriptorPool(transientPools[slot], 0);
            rtTexSetCaches[slot]?.Clear();
            ReleaseQuarantinedDecodedImages(slot);
            presentSetCaches[slot]?.Clear();
        }

        public void BeginFrame(int width, int height, uint backgroundArgb)
        {
            RequireInitialized();
            lastSolidArgb = backgroundArgb;
            bool wasOpen = device.FrameOpen;
            device.BeginRecording();
            EnsureTransientFrameSlotFresh();
            hasBoundDrawPipeline = false;
            EnsureVramCleared();
            if (!wasOpen)
                device.GlobalMemoryBarrier();
        }

        // ---- Target binding --------------------------------------------------------

        public void SetRenderTarget(uint frameKey, int width, int height, uint zKey, uint fbw, uint framePsm, uint zPsm,
            int drawWidth, int drawHeight, bool depthFree)
        {
            RequireInitialized();
            // GS color addresses belong to complete physical pages. A CT32/CT24
            // target with 112 visible rows occupies four 32-row GS page rows, not
            // three. Keep the backing Vulkan attachment page-complete so a later
            // indexed/typeless read can retrieve the last page directly rather than
            // falling back to native-resolution GS memory. This does not extend
            // the GS scissor or change the area rasterized by any primitive.
            int gsPageHeight = (int)PagePixelDims(framePsm).H;
            height = Math.Min(2048, (Math.Max(1, height) + gsPageHeight - 1) / gsPageHeight * gsPageHeight);
            device.BeginRecording();
            requestedTarget = new VkDrawConfig
            {
                FrameKey = frameKey, TargetWidth = width, TargetHeight = height,
                ZKey = zKey, Fbw = fbw, FramePsm = framePsm, ZPsm = zPsm
            };
            requestedDrawWidth = drawWidth;
            requestedDrawHeight = drawHeight;
            requestedDepthFree = depthFree;
            hasRequestedTarget = true;
            // A target's GS extent can remain unchanged after the GS changes video
            // modes while its Vulkan allocation was created at a different scale.
            // Target size checks alone cannot detect that mismatch: reject the old
            // physical allocation before the same-target fast path reuses it.
            bool wrongColorScale = surfaces.TryGetColor(frameKey, out VkColorTarget scaleColor) &&
                (scaleColor.PhysWidth != VkSurfaceCache.Phys(scaleColor.Width) ||
                 scaleColor.PhysHeight != VkSurfaceCache.Phys(scaleColor.Height));
            bool wrongDepthScale = surfaces.TryGetDepth(zKey, out VkDepthTarget scaleDepth) &&
                (scaleDepth.PhysWidth != VkSurfaceCache.Phys(scaleDepth.Width) ||
                 scaleDepth.PhysHeight != VkSurfaceCache.Phys(scaleDepth.Height));
            if (wrongColorScale || wrongDepthScale)
                RebuildMismatchedPhysicalTargets();
            // Size >= requested size is enough for drawing but not for GS-memory
            // ownership: an unused tail of an old target can cover another buffer.
            // Do not take the same-target fast path when the live GPU-drawn portion
            // fits the newly programmed smaller extent and can be retained intact.
            bool trimOverhang = surfaces.TryGetColorExact(frameKey, fbw, framePsm, out VkColorTarget oldExtent) &&
                oldExtent.Width == width && oldExtent.Height > height &&
                oldExtent.MaxDrawnY <= height && oldExtent.DisplayHeight <= height &&
                oldExtent.ResolveY1 <= height;
            if (DrawTargetsCurrent() && !trimOverhang)
                return;

            // Attachment identity changes are hard draw boundaries, but avoid
            // running the empty Flush reset path when no vertices are pending.
            if (batchCount != 0)
                Flush();
            EndRenderingIfOpen();
            hasBoundDrawPipeline = false;
            boundMappedGsPage = false;
            bool bypassMappedPage = bypassMappedGsPageOnce;
            bypassMappedGsPageOnce = false;

            // A CT32 page occupies exactly the same 8 KiB regardless of the pitch
            // the guest selects when writing it. A 64x32 page draw can therefore
            // render directly into the live image containing those 8192 bytes,
            // including when FRAME.FBW differs. Switching to a separate 64x32
            // image would alias the parent and force a native-VRAM resolve; on an
            // enhanced target that destroys the subpixel pixels inside the page.
            // Only a clean, GPU-authored parent may own these physical pixels.
            // PreparePrimitiveBatchExtent verifies the *actual* primitives stay
            // inside the page, independently of the (often much larger) scissor.
            if (!bypassMappedPage && depthFree && framePsm == GSPsm.PSMCT32 &&
                width == 64 && height == 32 && (frameKey & 8191u) == 0)
            {
                VkColorTarget pageParent = null;
                int pageX = 0, pageY = 0;
                long parentArea = long.MaxValue;
                foreach (VkColorTarget t in surfaces.ColorTargets)
                {
                    // DrawnSinceResolve is *not* an ownership/validity test: a
                    // framebuffer read can resolve a clean image to GS VRAM and
                    // clear that flag while its enhanced Vulkan pixels remain
                    // authoritative. Reject only genuinely stale (dirty or
                    // alias-pending) views. Otherwise successive FBW changes
                    // split the same resident page into separate Vulkan images.
                    if (!t.Initialized || !t.HasValid || !t.ValidRgb ||
                        t.AliasPending || t.Dirty.Count != 0 || t.Psm != framePsm ||
                        Math.Max(64u, t.Fbw) == Math.Max(64u, fbw) ||
                        t.PhysWidth != VkSurfaceCache.Phys(t.Width) ||
                        t.PhysHeight != VkSurfaceCache.Phys(t.Height) ||
                        !TryTranslateSurfaceBase(t.BaseBytes, t.Fbw, t.Psm, t.Height,
                            frameKey, out int x, out int y, out uint deltaBlocks) ||
                        (deltaBlocks & 31u) != 0 || (x & 63) != 0 || (y & 31) != 0 ||
                        x + 64 > t.Width || y + 32 > t.Height ||
                        !TargetCoversSourceRect(t, x, y, 64, 32, requireAlpha: false))
                        continue;
                    long area = (long)t.Width * t.Height;
                    if (area >= parentArea)
                        continue;
                    pageParent = t;
                    pageX = x;
                    pageY = y;
                    parentArea = area;
                }
                if (pageParent != null)
                {
                    // A page has no unique Vulkan owner when different initialized
                    // framebuffer views begin at this same GS address. In particular,
                    // a clean wider view is not necessarily the current destination
                    // for byte-masked 64-pitch channel passes. Writing into it can
                    // leak those partial channels into a larger sampled framebuffer.
                    // An interior page of a larger view has no such same-base
                    // ambiguity, so it can still be rendered in place at full scale.
                    bool competingView = false;
                    foreach (VkColorTarget other in surfaces.ColorTargets)
                    {
                        if (ReferenceEquals(other, pageParent) || !other.Initialized ||
                            other.Psm != framePsm ||
                            other.BaseBytes != frameKey ||
                            Math.Max(64u, other.Fbw) == Math.Max(64u, pageParent.Fbw))
                            continue;
                        competingView = true;
                        break;
                    }
                    if (competingView)
                        pageParent = null;
                }
                if (pageParent != null)
                {
                    VkCommandBuffer pageCmd = device.CurrentCommandBuffer;
                    boundColor = pageParent;
                    boundDepthDetached = true;
                    boundDepth = surfaces.GetDetachedDepth(pageParent.Width, pageParent.Height,
                        fbw, zPsm, pageCmd);
                    boundColor.Age = 0;
                    boundDepth.Age = 0;
                    boundColorKey = pageParent.BaseBytes;
                    boundDepthKey = zKey;
                    boundRequestFrameKey = frameKey;
                    boundOffsetX = pageX;
                    boundOffsetY = pageY;
                    boundMappedGsPage = true;
                    return;
                }
            }

            // An FBP no resident target starts at, page-aligned inside one of the same FBW
            // and format, is those GS pages: draw there, offset by whole pages, instead of
            // opening an overlapping target per FBP (an in-place 8-bit pass stepping FBP one page
            // per 128 8x2 sprites -- a new 640x224 target each, all aliasing the scene,
            // ~60 image creates/frees and 30K alias resolves a second). Pages map onto the
            // container's pixels by a pure translation while the draw stays within the
            // pitch from its starting page column (no row wrap). Depth has no such
            // translation, so only draws that never read or write Z qualify.
            if (depthFree && !surfaces.TryGetColor(frameKey, out _))
            {
                uint pitch = Math.Max(64u, fbw);
                (uint pageW, uint pageH) = PagePixelDims(framePsm);
                uint pagesPerRow = Math.Max(1u, pitch / pageW);
                VkColorTarget container = null;
                uint containerPage = uint.MaxValue;
                foreach (VkColorTarget t in surfaces.ColorTargets)
                {
                    if (!t.Initialized || t.Psm != framePsm || Math.Max(64u, t.Fbw) != pitch ||
                        t.BaseBytes >= frameKey || ((frameKey - t.BaseBytes) & 8191u) != 0)
                        continue;
                    uint page = (frameKey - t.BaseBytes) >> 13;
                    int x = (int)((page % pagesPerRow) * pageW);
                    int y = (int)((page / pagesPerRow) * pageH);
                    // SCISSOR is inclusive: a one-page draw's scissor reaches one pixel
                    // past the page, so the extent may overhang the pitch/target by one.
                    if (page >= containerPage || x + drawWidth - 1 > (int)pitch ||
                        x + drawWidth - 1 > t.Width || y + drawHeight - 1 > t.Height)
                        continue;
                    container = t;
                    containerPage = page;
                }
                if (container != null)
                {
                    VkCommandBuffer offsetCmd = device.CurrentCommandBuffer;
                    boundColor = container;
                    boundDepthDetached = DepthFreeOverColor(true, frameKey, zKey, fbw, framePsm, zPsm, drawHeight);
                    boundDepth = boundDepthDetached
                        ? surfaces.GetDetachedDepth(container.Width, container.Height, fbw, zPsm, offsetCmd)
                        : surfaces.GetOrCreateDepth(zKey, container.Width, container.Height, fbw, zPsm, offsetCmd);
                    boundColor.Age = 0;
                    boundDepth.Age = 0;
                    if (!boundDepthDetached)
                        UpdateTargetIfDirty(boundDepth);
                    boundColorKey = container.BaseBytes;
                    boundDepthKey = zKey;
                    boundRequestFrameKey = frameKey;
                    boundOffsetX = (int)((containerPage % pagesPerRow) * pageW);
                    boundOffsetY = (int)((containerPage / pagesPerRow) * pageH);
                    return;
                }
            }

            if (surfaces.TryGetColor(frameKey, out VkColorTarget existingAtKey))
            {
                SurfaceViewClass oldView = GetSurfaceViewClass(existingAtKey.Psm);
                SurfaceViewClass newView = GetSurfaceViewClass(framePsm);
                bool sameAddressing =
                    Math.Max(64u, existingAtKey.Fbw) == Math.Max(64u, fbw) &&
                    (oldView == newView ||
                     (oldView == SurfaceViewClass.Color32 && newView == SurfaceViewClass.Color32));

                if (!sameAddressing)
                {
                    // Same FBP with a different FBW/layout is a different GS local-memory
                    // view. Do not retag the host image: first preserve pending VRAM writes,
                    // then materialize GPU draws, and recreate from local memory.
                    UpdateTargetIfDirty(existingAtKey);
                    if (existingAtKey.DrawnSinceResolve)
                        ResolveTargetToVram(existingAtKey);
                    // Keep the old view resident as an alternate cache identity.
                    // GetOrCreateColor() will demote/promote by base+FBW+storage view.
                    if (ReferenceEquals(boundColor, existingAtKey))
                    {
                        boundColor = null;
                        boundColorKey = uint.MaxValue;
                        BumpRenderTargetEpoch();
                    }
                }
            }

            if (surfaces.TryGetDepth(zKey, out VkDepthTarget existingDepthAtKey))
            {
                bool sameDepthAddressing =
                    Math.Max(64u, existingDepthAtKey.Fbw) == Math.Max(64u, fbw) &&
                    existingDepthAtKey.Psm == zPsm;
                if (!sameDepthAddressing)
                {
                    UpdateTargetIfDirty(existingDepthAtKey);
                    if (existingDepthAtKey.DrawnSinceResolve)
                        ResolveDepthTargetToVram(existingDepthAtKey);
                    // Preserve the old depth interpretation as an alternate view.
                    if (ReferenceEquals(boundDepth, existingDepthAtKey))
                    {
                        boundDepth = null;
                        boundDepthKey = uint.MaxValue;
                        BumpRenderTargetEpoch();
                    }
                }
            }

            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            bool detachDepth = DepthFreeOverColor(depthFree, frameKey, zKey, fbw, framePsm, zPsm, height);
            // A newly-created/promoted view must inherit prior writes from other
            // resident interpretations of the same GS memory, not stale VRAM.
            // The views this bind keeps as they are (exact base, pitch and format, already
            // large enough) hold their own newest pixels: writing them back here served
            // no reader -- every GS-memory read (decode, CLUT load, import, copy, readback,
            // present) writes back the targets over what it reads first. Area 51 re-binds
            // its shadow and scene buffers ~1.5k times a second; each paid a write-back,
            // a render-pass break and its barriers. Other views over these pages still go
            // to GS memory first: their writes are older than anything drawn from here on.
            // (At fractional scales the edge pixels a draw rasterizes just outside its GS
            // rectangle reach GS memory with a later write-back instead; integer scales are
            // bit-identical.)
            VkColorTarget selfColor = null;
            VkDepthTarget selfDepth = null;
            if (!NoBindSelfSkip)
            {
                if (!trimOverhang && surfaces.TryGetColorExact(frameKey, fbw, framePsm, out VkColorTarget sc) &&
                    sc.Initialized && sc.Width >= width && sc.Height >= height)
                    selfColor = sc;
                if (!detachDepth && surfaces.TryGetDepthExact(zKey, fbw, zPsm, out VkDepthTarget sd) &&
                    sd.Initialized && sd.Width >= width && sd.Height >= height)
                    selfDepth = sd;
            }
            ResolveTargetsOverlappingRect(frameKey, fbw, framePsm, 0, 0, width, height,
                exceptColor: selfColor, exceptDepth: selfDepth);
            if (!detachDepth)
                ResolveTargetsOverlappingRect(zKey, fbw, zPsm, 0, 0, width, height,
                    exceptColor: selfColor, exceptDepth: selfDepth);
            cmd = device.CurrentCommandBuffer;
            // Trim an unused historical extent whenever the guest now requests a
            // smaller view. Its pixels beyond the new height have no GPU-authored
            // drawing or active scanout; those pages belong to GS local memory,
            // regardless of whether a second framebuffer has entered this cache yet.
            // Reallocation copies the live enhanced image, never a native VRAM resolve.
            if (trimOverhang &&
                surfaces.TryGetColorExact(frameKey, fbw, framePsm, out VkColorTarget oversized))
            {
                // Reconcile pending newer writers before copying. The old overhang
                // may itself be alias-pending precisely because it covers another
                // framebuffer; merely rejecting pending targets here perpetuates it.
                if (oversized.AliasPending || oversized.Dirty.Count != 0)
                    UpdateTargetIfDirty(oversized);
                if (!oversized.AliasPending && oversized.Dirty.Count == 0)
                {
                    surfaces.TrimColorHeight(frameKey, height, device.CurrentCommandBuffer);
                    cachedTargetSource = null;
                    cachedTargetSourceX = cachedTargetSourceY = 0;
                    hasTextureSourceCache = false;
                    cmd = device.CurrentCommandBuffer;
                }
            }

            boundColor = surfaces.GetOrCreateColor(frameKey, width, height, fbw, framePsm, cmd);
            boundDepthDetached = detachDepth;
            boundDepth = detachDepth
                ? surfaces.GetDetachedDepth(Math.Max(width, boundColor.Width), Math.Max(height, boundColor.Height), fbw, zPsm, cmd)
                : surfaces.GetOrCreateDepth(zKey, width, height, fbw, zPsm, cmd);
            boundColor.Age = 0;
            boundDepth.Age = 0;
            if (!detachDepth)
                UpdateTargetIfDirty(boundDepth);
            boundColorKey = frameKey;
            boundDepthKey = zKey;
            boundRequestFrameKey = frameKey;
            boundOffsetX = 0;
            boundOffsetY = 0;
        }

        // A draw that neither reads nor writes Z (ZTE off, or ZTST ALWAYS without a Z
        // write) leaves GS memory at its ZBP untouched. When those Z pages overlap the
        // draw's own color target, a depth view there would be a second, stale
        // interpretation of the very pages the draw writes as color: every color write
        // would publish an alias against it and reconcile through local memory, which
        // loses everything drawn above scale 1. Such draws get the detached depth
        // attachment instead -- the GS reads none of it, so neither does the draw.
        private static bool DepthFreeOverColor(bool depthFree, uint frameKey, uint zKey, uint fbw,
            uint framePsm, uint zPsm, int height)
        {
            if (!depthFree)
                return false;
            uint pitch = Math.Max(64u, fbw);
            (uint colorFirst, uint colorCount) = PageSpan(frameKey, pitch, framePsm, (uint)Math.Max(1, height));
            (uint depthFirst, uint depthCount) = PageSpan(zKey, pitch, zPsm, (uint)Math.Max(1, height));
            return depthFirst < colorFirst + colorCount && colorFirst < depthFirst + depthCount;
        }

        public bool HasPresentTarget(uint key) => surfaces.TryGetColor(key, out VkColorTarget t) && t.Initialized;

        private bool DrawTargetsCurrent()
        {
            ref VkDrawConfig target = ref requestedTarget;
            if (boundMappedGsPage)
            {
                return hasRequestedTarget && boundColor != null && boundDepth != null &&
                    requestedDepthFree && target.FramePsm == GSPsm.PSMCT32 &&
                    target.TargetWidth == 64 && target.TargetHeight == 32 &&
                    boundRequestFrameKey == target.FrameKey && boundDepthKey == target.ZKey &&
                    boundDepthDetached &&
                    surfaces.TryGetColorExact(boundColorKey, boundColor.Fbw, boundColor.Psm,
                        out VkColorTarget mappedParent) && ReferenceEquals(mappedParent, boundColor) &&
                    boundColor.Psm == target.FramePsm && boundDepth.Psm == target.ZPsm &&
                    boundOffsetX >= 0 && boundOffsetY >= 0 &&
                    boundOffsetX + 64 <= boundColor.Width &&
                    boundOffsetY + 32 <= boundColor.Height &&
                    boundDepth.Width >= boundColor.Width && boundDepth.Height >= boundColor.Height;
            }
            if ((boundOffsetX | boundOffsetY) != 0)
            {
                // Bound inside a container: still that container, still depth-free, and
                // the draw extent still fits from the offset.
                return hasRequestedTarget && boundColor != null && boundDepth != null &&
                    requestedDepthFree &&
                    boundRequestFrameKey == target.FrameKey && boundDepthKey == target.ZKey &&
                    surfaces.TryGetColorExact(boundColorKey, target.Fbw, target.FramePsm, out VkColorTarget container) &&
                    ReferenceEquals(container, boundColor) &&
                    boundDepthDetached == DepthFreeOverColor(true, target.FrameKey, target.ZKey, target.Fbw,
                        target.FramePsm, target.ZPsm, requestedDrawHeight) &&
                    (boundDepthDetached ||
                     (surfaces.TryGetDepthExact(target.ZKey, target.Fbw, target.ZPsm, out VkDepthTarget containerDepth) &&
                      ReferenceEquals(containerDepth, boundDepth))) &&
                    boundColor.Psm == target.FramePsm && boundDepth.Psm == target.ZPsm &&
                    boundOffsetX + requestedDrawWidth - 1 <= boundColor.Width &&
                    boundOffsetY + requestedDrawHeight - 1 <= boundColor.Height &&
                    boundDepth.Width >= boundColor.Width && boundDepth.Height >= boundColor.Height;
            }
            return hasRequestedTarget && boundColor != null && boundDepth != null &&
                boundColorKey == target.FrameKey && boundDepthKey == target.ZKey &&
                surfaces.TryGetColorExact(target.FrameKey, target.Fbw, target.FramePsm, out VkColorTarget color) &&
                ReferenceEquals(color, boundColor) &&
                boundDepthDetached == DepthFreeOverColor(requestedDepthFree, target.FrameKey, target.ZKey, target.Fbw,
                    target.FramePsm, target.ZPsm, target.TargetHeight) &&
                (boundDepthDetached ||
                 (surfaces.TryGetDepthExact(target.ZKey, target.Fbw, target.ZPsm, out VkDepthTarget depth) &&
                  ReferenceEquals(depth, boundDepth))) &&
                boundColor.Psm == target.FramePsm && boundDepth.Psm == target.ZPsm &&
                boundColor.Width >= Math.Min(target.TargetWidth, 2048) &&
                boundColor.Height >= Math.Min(target.TargetHeight, 2048) &&
                boundDepth.Width >= Math.Min(target.TargetWidth, 2048) &&
                boundDepth.Height >= Math.Min(target.TargetHeight, 2048);
        }

        private void EnsureDrawTargetsCurrent()
        {
            // This runs on the worker after preceding uploads/copies. The EE's
            // epoch check cannot see invalidations in jobs that have not run yet.
            if (!hasRequestedTarget || DrawTargetsCurrent())
                return;

            VkDrawConfig target = requestedTarget;
            SetRenderTarget(target.FrameKey, target.TargetWidth, target.TargetHeight,
                target.ZKey, target.Fbw, target.FramePsm, target.ZPsm,
                requestedDrawWidth, requestedDrawHeight, requestedDepthFree);
        }

        public void DiscardPendingWork()
        {
            if (!Initialized)
                return;

            // Intentionally do not call Flush() or EndRenderingIfOpen(). NoRender
            // means queued CPU-side GS geometry is thrown away, never submitted.
            batchCount = 0;
            batchIndexCount = 0;
            batchVertexOffset = 0;
            batchIndexOffset = 0;
            batchHasHighSourceAlpha = false;
            batchAlphaMin = 255; batchAlphaMax = 0;
            batchBoundsValid = false;
            ResetBatchPrimitiveTracking();

            indexedHistoryValid = false;
            stripIndexCarryValid = false;
            fanIndexCarryValid = false;

            hasCfg = false;
            hasBoundDrawPipeline = false;
            hasCachedTextureState = false;
            hasTextureSourceCache = false;
            cachedTargetSource = null;
            cachedTargetSourceX = 0;
            cachedTargetSourceY = 0;
            cachedSourceRequestedWidth = 0;
            cachedSourceRequestedHeight = 0;
            cachedSourceRequireAlpha = false;
        }

        public void ResetGsState()
        {
            *ClutElideKeyPtr = 0;
            if (!Initialized)
                return;

            device.BeginRecording();
            Flush();
            EndRenderingIfOpen();

            for (int alias = 0; alias < presentAliases.Length; alias++)
            {
                if (presentAliases[alias] != null)
                    surfaces.RetireDetachedColor(presentAliases[alias]);
                presentAliases[alias] = null;
                presentAliasSignatures[alias] = 0;
            }
            boundColor = null;
            boundDepth = null;
            boundColorKey = uint.MaxValue;
            boundDepthKey = uint.MaxValue;
            hasRequestedTarget = false;
            batchCount = 0;
            batchIndexCount = 0;
            batchVertexOffset = 0;
            batchIndexOffset = 0;
            batchBoundsValid = false;
            ResetBatchPrimitiveTracking();
            indexedHistoryValid = false;
            stripIndexCarryValid = false;
            fanIndexCarryValid = false;
            hasCfg = false;
            batchEnvironmentValid = false;
            hasCachedTextureState = false;
            hasTextureSourceCache = false;
            clutCbp0 = 0;
            clutCbp1 = 0;
            clutLoaded = false;
            clutCleared = false;
            hasClutLoadCache = false;
            cachedClutLoadKey = 0;
            System.Array.Clear(clutSegmentAlpha);
            clutAlphaRecords.Clear();
            cachedClutSourceGeneration = 0;
            clutGenerationCounter = 0;
            pendingClutLoadCount = 0;
            clutSnapshotValid = false;
            // CSR.RESET resets drawing state, not GS local memory. Keep deferred
            // alias ownership intact while resident color/depth images survive.
            clutNeedsComputeVisibility = false;
            clutNeedsFragmentVisibility = false;
            Array.Clear(clutBankGeneration, 0, clutBankGeneration.Length);
            cachedTargetSource = null;
            cachedTargetSourceX = cachedTargetSourceY = 0;

            ClearDecodedTextures();

            // Do not retire color/depth images here. Their latest guest-visible
            // contents may still exist only in those Vulkan attachments. Retiring
            // them without resolving destroys pixels, and resolving at native GS
            // resolution destroys enhanced detail. Cold boot and savestate restore
            // explicitly retire the old images after resetting drawing state.
            BumpRenderTargetEpoch();
        }

        // Runs on the GPU worker in FIFO order after the previous game's jobs.
        // Cold boot clears GS local memory; guest CSR RESET must NOT do that.
        public void ColdResetGsState()
        {
            if (!Initialized)
                return;

            ResetGsState();
            surfaces.ClearForColdBoot();
            mayHaveDeferredAliasWrites = false;

            // Keep GS VRAM authoritative on the GPU. EnsureVramCleared also
            // performs the dummy-image's required first-use layout transition.
            bool vramWasInitialized = vramCleared;
            EnsureVramCleared();
            if (vramWasInitialized)
            {
                device.GlobalMemoryBarrier();
                vramOtherOps++;
                device.Api.vkCmdFillBuffer(device.CurrentCommandBuffer, vramBuffer, 0, VramSizeBytes, 0);
                device.GlobalMemoryBarrier();
            }

            MarkVramRangeChanged(0, (uint)VramSizeBytes);
            downloadImageValid = false;

            // Clearing GS VRAM does not change the last image presented to the
            // window. Replace that image so the old game is not visible under UI.
            PresentSolid(0xFF000000u, 640, 448);
        }

        internal const int SavedPaletteBytes = 16 + (int)ClutSizeBytes;
        private const uint SavedPaletteMagic = 0x56534731;

        public void CaptureLocalMemory(byte[] snapshot, int offset)
        {
            Exception failure = null;
            void Capture()
            {
                try { CaptureLocalMemoryCore(snapshot, offset); }
                catch (Exception ex) { failure = ex; }
            }
            if (System.Threading.Thread.CurrentThread == gpuWorkerThread) Capture();
            else { EnqueueGpuJob(Capture); WaitForGpuJobsIdle(); }
            if (failure != null) throw new InvalidOperationException("Vulkan GS state capture failed.", failure);
        }

        // GS local->host (TRXDIR=1). GS memory changes only when GS work is submitted, so
        // every download between two GS submissions observes the same VRAM state and costs
        // one GPU synchronization in total, not one each:
        //  - first download after GS work: wait for the queued GS work (as the real GS
        //    must finish before the FIFO reverses), then image_download.comp serializes the
        //    source -- the whole resident render/depth target it lies in, as a linear image,
        //    or exactly the requested rectangle when it is not a target -- into the
        //    host-visible stream;
        //  - later downloads of that buffer: served from that image while none of the
        //    pages they read has been written since it was serialized.
        // Every GPU job enqueue that can write VRAM marks the image pages it writes
        // (downloadDirtyPages), or retires the whole image when its writes are unknown, so a
        // download never observes a VRAM state older than the GS work issued before it.
        private const uint DownloadCapacityBytes = 4 * 1024 * 1024;
        private VkPipeline imageDownloadPipeline;
        private VkDescriptorSet downloadDescriptorSet;
        private VkBuffer downloadBuffer;
        private VkDeviceMemory downloadMemory;
        private void* downloadMapped;

        [StructLayout(LayoutKind.Sequential)]
        private struct DownloadPush
        {
            public uint SrcBaseBytes, SrcWidthPixels, SrcPsm, SrcX, SrcY, Width, PixelCount, WordCount, BitsPerPixel;
        }

        // Request (EE -> worker) and result (worker -> EE) of one synchronizing download.
        private uint dlBase, dlWidthPixels, dlPsm, dlX, dlY, dlW, dlH, dlBpp;
        private uint dlResultWords, dlResultImageW, dlResultImageH;

        // Linear image of the GS state at its serialization; downloadDirtyPages holds the
        // VRAM pages (index & 511) written since. Enqueuing thread only.
        private bool downloadImageValid;
        private bool downloadImageDirty;
        private readonly ulong[] downloadDirtyPages = new ulong[8];
        private uint imgBase, imgWidthPixels, imgPsm, imgW, imgH, imgWords;
        // Pages the image was serialized from, and the pages draws under the last enqueued
        // state can write (0 pages = that buffer is not written). Enqueuing thread only.
        private uint downloadImageFirstPage, downloadImagePages;
        private bool drawWriteSpansKnown;
        private uint drawFrameFirstPage, drawFrameWritePages, drawZFirstPage, drawZWritePages;
        // The state RecordDrawWriteSpans took them from, for NoteBatchWritesForDownloadImage:
        // scissor rows [drawSpanRow0, drawSpanRows) and columns below drawSpanXEnd.
        private uint drawSpanRows, drawSpanRow0, drawSpanXEnd, drawSpanFrameKey, drawSpanZKey, drawSpanFbw, drawSpanFramePsm, drawSpanZPsm;
        private bool drawSpanWritesFrame, drawSpanWritesZ;

        // Every page a buffer's rows 0..rows-1 touch. A base inside a page spills the last
        // row of pages into one more.
        private static void WritePageSpan(uint baseBytes, uint widthPixels, uint psm, uint rows, out uint first, out uint pages,
            uint lastXExclusive = 0)
        {
            (uint pw, uint ph) = PagePixelDims(psm);
            uint pitch = Math.Max(64u, widthPixels);
            uint pagesPerRow = Math.Max(1u, pitch / pw);
            uint pageRows = Math.Max(1u, (Math.Min(rows, 2048u) + ph - 1u) / ph);
            first = baseBytes >> 13;
            // TRXPOS.DSAX + TRXREG.RRW can extend past DBW. The GS still addresses
            // those columns, but a pitch-only span missed their physical VRAM pages.
            // This span is a conservative contiguous superset used for GPU barriers
            // and download-cache invalidation; it must never miss a written page.
            uint rightEdge = Math.Max(pitch, lastXExclusive);
            pages = (pageRows - 1u) * pagesPerRow + (rightEdge + pw - 1u) / pw
                + ((baseBytes & 0x1FFFu) != 0 ? 1u : 0u);
        }

        private void RecordDrawWriteSpans(in VkDrawConfig cfg)
        {
            uint rows = (uint)Math.Clamp(cfg.ScissorY1 + 1, 1, 2048);
            drawSpanRows = rows;
            drawSpanRow0 = (uint)Math.Clamp(cfg.ScissorY0, 0, 2047);
            drawSpanXEnd = (uint)Math.Clamp(cfg.ScissorX1 + 1, 1, 2048);
            drawSpanFrameKey = cfg.FrameKey; drawSpanZKey = cfg.ZKey;
            drawSpanFbw = cfg.Fbw; drawSpanFramePsm = cfg.FramePsm; drawSpanZPsm = cfg.ZPsm;
            drawSpanWritesFrame = cfg.FbMask != 0xFFFFFFFFu;
            drawSpanWritesZ = cfg.DepthWrite;
            if (drawSpanWritesFrame)
                WritePageSpan(cfg.FrameKey, cfg.Fbw, cfg.FramePsm, rows, out drawFrameFirstPage, out drawFrameWritePages, drawSpanXEnd);
            else
                drawFrameWritePages = 0;
            if (drawSpanWritesZ)
                WritePageSpan(cfg.ZKey, cfg.Fbw, cfg.ZPsm, rows, out drawZFirstPage, out drawZWritePages, drawSpanXEnd);
            else
                drawZWritePages = 0;
            drawWriteSpansKnown = true;
        }

        // Pages rows [y0, y1) of a buffer touch, columns below max(pitch, xEnd): a contiguous
        // superset (a base inside a page spills each page row into one more page). Rows or
        // columns past the 2048 wrap cover the whole of VRAM.
        private static void RowPageSpan(uint baseBytes, uint widthPixels, uint psm, uint y0, uint y1, uint xEnd,
            out uint first, out uint pages)
        {
            if (y1 <= y0)
            {
                first = 0;
                pages = 0;
                return;
            }
            if (y1 > 2048u || xEnd > 2048u)
            {
                first = 0;
                pages = 512u;
                return;
            }
            (uint pw, uint ph) = PagePixelDims(psm);
            uint pitch = Math.Max(64u, widthPixels);
            uint pagesPerRow = Math.Max(1u, pitch / pw);
            uint pageRow0 = y0 / ph;
            uint pageRow1 = (y1 - 1u) / ph;
            uint rightEdge = Math.Max(pitch, xEnd);
            first = (baseBytes >> 13) + pageRow0 * pagesPerRow;
            pages = (pageRow1 - pageRow0) * pagesPerRow + (rightEdge + pw - 1u) / pw
                + ((baseBytes & 0x1FFFu) != 0 ? 1u : 0u);
        }

        private void RetireDownloadImage()
        {
            downloadImageValid = false;
            if (downloadImageDirty)
            {
                downloadImageDirty = false;
                Array.Clear(downloadDirtyPages);
            }
        }

        // Marks the pages of [first, first + pages) the image holds as written since it was
        // serialized. True when any of them belongs to the image.
        private bool MarkDownloadPagesWritten(uint first, uint pages)
        {
            if (!PageSpansIntersect(first, pages, downloadImageFirstPage, downloadImagePages))
                return false;
            if (pages >= 512u)
            {
                first = 0;
                pages = 512u;
            }
            for (uint k = 0; k < pages; k++)
            {
                uint page = (first + k) & 511u;
                downloadDirtyPages[page >> 6] |= 1UL << (int)(page & 63u);
            }
            downloadImageDirty = true;
            return true;
        }

        // The first page of [first, first + pages) written since the image was serialized,
        // or -1.
        private int FirstWrittenDownloadPage(uint first, uint pages)
        {
            if (pages >= 512u)
            {
                first = 0;
                pages = 512u;
            }
            for (uint k = 0; k < pages; k++)
            {
                uint page = (first + k) & 511u;
                if ((downloadDirtyPages[page >> 6] & (1UL << (int)(page & 63u))) != 0)
                    return (int)page;
            }
            return -1;
        }

        // The draw state's write span runs over the scissor's rows, but a batch writes only
        // the rows its primitives reach. Vertices are frame-relative pixels (GSVertex.Y, the
        // integer part of the 12.4 position); a primitive covers rows from the one above its
        // highest vertex to the one after its lowest. An indexed strip/fan continuation
        // carries only its new vertex: the two it reuses arrived with an earlier primitive of
        // its strip -- in this batch when that strip's first primitive is here, otherwise in
        // an earlier batch, whose rows are unknown here, so that case takes every scissor row.
        private void NoteBatchWritesForDownloadImage(PX86.PS2Emulator.GS.PS2Vulkan.VkPrimitiveBatch batch)
        {
            if (!drawWriteSpansKnown)
            {
                Diagnostics.DownloadInvalidatedByDraw++; // DIAG
                RetireDownloadImage();
                return;
            }
            bool frame = PageSpansIntersect(drawFrameFirstPage, drawFrameWritePages, downloadImageFirstPage, downloadImagePages);
            bool z = PageSpansIntersect(drawZFirstPage, drawZWritePages, downloadImageFirstPage, downloadImagePages);
            if (!frame && !z)
                return;

            int minY = int.MaxValue, maxY = int.MinValue;
            bool stripOpen = false, fanOpen = false, unknownRows = false;
            PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim[] items = batch.Items;
            int count = batch.Count;
            for (int i = 0; i < count; i++)
            {
                ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p = ref items[i];
                if ((p.Kind == 4 || p.Kind == 5) && !p.First)
                {
                    if (!(p.Kind == 4 ? stripOpen : fanOpen))
                    {
                        unknownRows = true;
                        break;
                    }
                }
                else
                {
                    if (p.Kind == 4) stripOpen = true;
                    else if (p.Kind == 5) fanOpen = true;
                    minY = Math.Min(minY, Math.Min(p.A.Y, p.B.Y));
                    maxY = Math.Max(maxY, Math.Max(p.A.Y, p.B.Y));
                }
                minY = Math.Min(minY, p.C.Y);
                maxY = Math.Max(maxY, p.C.Y);
            }
            uint y0 = drawSpanRow0, y1 = drawSpanRows;
            if (!unknownRows)
            {
                // Nothing reaches row 0 from above it (an AA1 edge pixel at most one row).
                if (maxY == int.MinValue || maxY < -1)
                    return;
                y0 = (uint)Math.Max((long)y0, (long)minY - 1);
                y1 = (uint)Math.Min((long)y1, (long)maxY + 2);
            }
            if (y1 <= y0)
                return;
            bool wrote = false;
            if (frame)
            {
                RowPageSpan(drawSpanFrameKey, drawSpanFbw, drawSpanFramePsm, y0, y1, drawSpanXEnd, out uint first, out uint pages);
                wrote |= MarkDownloadPagesWritten(first, pages);
            }
            if (z)
            {
                RowPageSpan(drawSpanZKey, drawSpanFbw, drawSpanZPsm, y0, y1, drawSpanXEnd, out uint first, out uint pages);
                wrote |= MarkDownloadPagesWritten(first, pages);
            }
            if (wrote)
                Diagnostics.DownloadInvalidatedByDraw++; // DIAG
        }

        // Returns the stream for a local->host transfer. imageWidth == 0: packed stream of
        // exactly the rectangle (wordCount words). imageWidth != 0: linear image of the
        // source buffer from (0,0), imageWidth pixels per row at the PSM bit width.
        public uint* DownloadRect(uint srcBaseBytes, uint srcWidthPixels, uint srcPsm, uint srcX, uint srcY,
            uint width, uint height, uint bitsPerPixel, out uint wordCount, out uint imageWidth)
        {
            // Host->local uploads still held for merging are GS memory writes that precede
            // this read: hand them over first. Publishing enqueues the upload, which retires
            // the cached image if it writes any of its pages, so the read below sees them.
            if (DeferredUploadsPending && Environment.CurrentManagedThreadId == DeferredUploadsThread)
                PublishDeferredUploads();
            int staleWriterPage = -1;
            if (downloadImageValid && srcBaseBytes == imgBase && srcWidthPixels == imgWidthPixels &&
                srcPsm == imgPsm && srcX + width <= imgW && srcY + height <= imgH)
            {
                if (downloadImageDirty)
                {
                    RowPageSpan(srcBaseBytes, srcWidthPixels, srcPsm, srcY, srcY + height, srcX + width, out uint first, out uint pages);
                    staleWriterPage = FirstWrittenDownloadPage(first, pages);
                }
                if (staleWriterPage < 0)
                {
                    Diagnostics.DownloadImageHits++; // DIAG
                    wordCount = imgWords;
                    imageWidth = imgW;
                    return (uint*)downloadMapped;
                }
                Diagnostics.DownloadReadOfWrittenPages++; // DIAG
            }
            else if (downloadImageValid)
                Diagnostics.DownloadImageOtherSource++; // DIAG
            // The image this download replaces is not retired by any write: keep that
            // reason out of the retirement counters the enqueue below would charge it to.
            downloadImageValid = false;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            dlBase = srcBaseBytes; dlWidthPixels = srcWidthPixels; dlPsm = srcPsm;
            dlX = srcX; dlY = srcY; dlW = width; dlH = height; dlBpp = bitsPerPixel;
            if (System.Threading.Thread.CurrentThread == gpuWorkerThread)
                DownloadRectCore();
            else
            {
                EnqueueGpuJob(DownloadRectCore);
                WaitForGpuJobsIdle();
            }
            VkGsDevice.ReadbackCount++;
            VkGsDevice.ReadbackWaitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - started;

            wordCount = dlResultWords;
            imageWidth = dlResultImageW;
            if (imageWidth != 0)
            {
                imgBase = srcBaseBytes; imgWidthPixels = srcWidthPixels; imgPsm = srcPsm;
                imgW = dlResultImageW; imgH = dlResultImageH; imgWords = dlResultWords;
                WritePageSpan(imgBase, imgWidthPixels, imgPsm, imgH, out downloadImageFirstPage, out downloadImagePages);
                downloadImageValid = true;
                if (downloadImageDirty)
                {
                    downloadImageDirty = false;
                    Array.Clear(downloadDirtyPages);
                }
            }
            return (uint*)downloadMapped;
        }

        private void DownloadRectCore()
        {
            RequireInitialized();
            device.BeginRecording();
            EnsureVramCleared();
            Flush();
            EndRenderingIfOpen();

            // Whole resident target containing the source -> linear image of it.
            uint imageH = 0;
            uint widthPx = Math.Max(64u, dlWidthPixels);
            (uint firstPage, uint pageCount) = PageSpan(dlBase, widthPx, dlPsm, dlY + dlH);
            CollectSurfaceCandidatesPages(firstPage, pageCount);
            for (int i = 0; i < colorTargetCandidateScratch.Count; i++)
            {
                VkColorTarget t = colorTargetCandidateScratch[i];
                if (t.Initialized && t.BaseBytes == dlBase && t.Fbw == dlWidthPixels && (uint)t.Height > imageH)
                    imageH = (uint)t.Height;
            }
            for (int i = 0; i < depthTargetCandidateScratch.Count; i++)
            {
                VkDepthTarget t = depthTargetCandidateScratch[i];
                if (t.Initialized && t.BaseBytes == dlBase && t.Fbw == dlWidthPixels && (uint)t.Height > imageH)
                    imageH = (uint)t.Height;
            }

            DownloadPush push;
            ulong imageWords = 0;
            if (imageH != 0)
            {
                imageH = Math.Max(imageH, dlY + dlH);
                imageWords = ((ulong)dlWidthPixels * imageH * dlBpp + 31ul) >> 5;
            }
            if (imageH != 0 && imageWords * 4ul <= DownloadCapacityBytes)
            {
                push = new DownloadPush
                {
                    SrcBaseBytes = dlBase, SrcWidthPixels = dlWidthPixels, SrcPsm = dlPsm,
                    SrcX = 0, SrcY = 0, Width = dlWidthPixels, PixelCount = dlWidthPixels * imageH,
                    WordCount = (uint)imageWords, BitsPerPixel = dlBpp,
                };
                dlResultImageW = dlWidthPixels;
                dlResultImageH = imageH;
            }
            else
            {
                ulong words = ((ulong)dlW * dlH * dlBpp + 31ul) >> 5;
                if (words > DownloadCapacityBytes / 4u)
                    words = DownloadCapacityBytes / 4u;
                push = new DownloadPush
                {
                    SrcBaseBytes = dlBase, SrcWidthPixels = dlWidthPixels, SrcPsm = dlPsm,
                    SrcX = dlX, SrcY = dlY, Width = dlW, PixelCount = dlW * dlH,
                    WordCount = (uint)words, BitsPerPixel = dlBpp,
                };
                dlResultImageW = 0;
                dlResultImageH = 0;
            }
            dlResultWords = push.WordCount;
            if (dlResultImageW == 0)
                Diagnostics.DownloadExactStreams++; // DIAG
            if (push.WordCount == 0 || push.Width == 0)
                return;

            uint rows = (push.PixelCount + push.Width - 1u) / push.Width;
            ResolveTargetsOverlappingRect(push.SrcBaseBytes, push.SrcWidthPixels, push.SrcPsm,
                (int)push.SrcX, (int)push.SrcY, (int)push.Width, (int)rows);

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            VramWritersToComputeBarrier();
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, imageDownloadPipeline);
            VkDescriptorSet set = downloadDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, computePipelineLayout, 0, 1, &set, 0, null);
            api.vkCmdPushConstants(cmd, computePipelineLayout, VkShaderStageFlags.Compute, 0, (uint)sizeof(DownloadPush), &push);
            VkGsDevice.CmdDispatchCount++;
            vramOtherOps++;
            Diagnostics.GpuCategory(device, Diagnostics.GpuCatResolve); // DIAG
            api.vkCmdDispatch(cmd, (push.WordCount + 63u) / 64u, 1, 1);

            var toHost = new VkMemoryBarrier2
            {
                srcStageMask = VkPipelineStageFlags2.ComputeShader,
                srcAccessMask = VkAccessFlags2.ShaderStorageWrite,
                dstStageMask = VkPipelineStageFlags2.Host,
                dstAccessMask = VkAccessFlags2.HostRead,
            };
            var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &toHost };
            VkGsDevice.CountBarrier(7486);
            api.vkCmdPipelineBarrier2(cmd, &dep);
            EndRenderingIfOpen();
            device.SubmitRecordedWorkAndWaitInPlace();
            hasBoundDrawPipeline = false;
            device.GlobalMemoryBarrier();

        }

        private void CaptureLocalMemoryCore(byte[] snapshot, int offset)
        {
            RequireInitialized();
            device.BeginRecording();
            EnsureVramCleared();
            Flush();
            EndRenderingIfOpen();
            ResolveTargetsOverlapping(0, (uint)VramSizeBytes);
            var api = device.Api;
            VkBuffer readback = device.CreateBuffer(VramSizeBytes + ClutSizeBytes, VkBufferUsageFlags.TransferDst,
                VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
                out VkDeviceMemory memory, out void* mapped);
            try
            {
                ExecutePendingClutLoads();
                device.GlobalMemoryBarrier();
                var copy = new VkBufferCopy { size = VramSizeBytes };
                vramOtherOps++;
                api.vkCmdCopyBuffer(device.CurrentCommandBuffer, vramBuffer, readback, 1, &copy);
                copy.dstOffset = VramSizeBytes; copy.size = ClutSizeBytes;
                api.vkCmdCopyBuffer(device.CurrentCommandBuffer, clutBuffer, readback, 1, &copy);
                device.GlobalMemoryBarrier();
                RolloverSubmit();
                device.WaitIdle();
                new ReadOnlySpan<byte>(mapped, (int)VramSizeBytes).CopyTo(snapshot.AsSpan(offset));
                int palette = offset + (int)VramSizeBytes + 8;
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(palette), SavedPaletteMagic);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(palette + 4), clutCbp0);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(palette + 8), clutCbp1);
                System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(snapshot.AsSpan(palette + 12), clutLoaded ? 1u : 0u);
                new ReadOnlySpan<byte>((byte*)mapped + VramSizeBytes, (int)ClutSizeBytes).CopyTo(snapshot.AsSpan(palette + 16));
            }
            finally
            {
                api.vkDestroyBuffer(readback);
                api.vkFreeMemory(memory);
            }
        }

        public void RestoreLocalMemory(byte[] snapshot, int offset)
        {
            *ClutElideKeyPtr = 0;
            pendingClutLoadCount = 0;
            RequireInitialized();
            // Reset frees cached descriptors; finish the old timeline before doing so.
            device.BeginRecording();
            Flush();
            RolloverSubmit();
            device.WaitIdle();
            ResetGsState();
            // The savestate replaces GS local memory wholesale. Previously
            // resident target views (including alternates) are no longer valid.
            surfaces.ClearForColdBoot();
            mayHaveDeferredAliasWrites = false;
            EnsureVramCleared();
            int palette = offset + (int)VramSizeBytes + 8;
            bool hasPalette = snapshot.Length >= palette + SavedPaletteBytes &&
                System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(snapshot.AsSpan(palette)) == SavedPaletteMagic;
            int bytes = (int)VramSizeBytes + (hasPalette ? (int)ClutSizeBytes : 0);
            if (!storageRing.Allocate(bytes, 4, out ulong stagingOffset, out byte* mapped))
            {
                RolloverSubmit();
                if (!storageRing.Allocate(bytes, 4, out stagingOffset, out mapped))
                    throw new InvalidOperationException("Vulkan state restore staging allocation failed.");
            }
            snapshot.AsSpan(offset, (int)VramSizeBytes).CopyTo(new Span<byte>(mapped, (int)VramSizeBytes));
            device.GlobalMemoryBarrier();
            var copy = new VkBufferCopy { srcOffset = stagingOffset, dstOffset = 0, size = VramSizeBytes };
            vramOtherOps++;
            device.Api.vkCmdCopyBuffer(device.CurrentCommandBuffer, storageRing.Buffer, vramBuffer, 1, &copy);
            if (hasPalette)
            {
                snapshot.AsSpan(palette + 16, (int)ClutSizeBytes).CopyTo(new Span<byte>(mapped + VramSizeBytes, (int)ClutSizeBytes));
                copy.srcOffset += VramSizeBytes; copy.size = ClutSizeBytes;
                device.Api.vkCmdCopyBuffer(device.CurrentCommandBuffer, storageRing.Buffer, clutBuffer, 1, &copy);
                clutCbp0 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(snapshot.AsSpan(palette + 4));
                clutCbp1 = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(snapshot.AsSpan(palette + 8));
                clutLoaded = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(snapshot.AsSpan(palette + 12)) != 0;
                clutGenerationCounter = 1;
                Array.Fill(clutBankGeneration, 1UL);
                clutNeedsComputeVisibility = clutNeedsFragmentVisibility = true;
            }
            device.GlobalMemoryBarrier();
            MarkVramRangeChanged(0, (uint)VramSizeBytes);
            vramComputeWritesPendingFragment = true;

            // Every block's CT32 alpha bound, as an upload would have stamped it: restored
            // memory holds palettes a scene may never upload again, and without a bound every
            // AFAIL draw through them stayed undecided (two passes, waves). A block is 256
            // contiguous bytes; a CT32 word's alpha is its top byte, so the largest (smallest)
            // word holds the largest (smallest) alpha.
            fixed (byte* image = &snapshot[offset])
            {
                for (int block = 0; block < 16384; block++)
                {
                    uint* words = (uint*)(image + (long)block * 256);
                    System.Runtime.Intrinsics.Vector128<uint> max = System.Runtime.Intrinsics.Vector128<uint>.Zero;
                    System.Runtime.Intrinsics.Vector128<uint> min = System.Runtime.Intrinsics.Vector128<uint>.AllBitsSet;
                    for (int w = 0; w < 64; w += 4)
                    {
                        System.Runtime.Intrinsics.Vector128<uint> v = System.Runtime.Intrinsics.Vector128.Load(words + w);
                        max = System.Runtime.Intrinsics.Vector128.Max(max, v);
                        min = System.Runtime.Intrinsics.Vector128.Min(min, v);
                    }
                    max = System.Runtime.Intrinsics.Vector128.ShiftRightLogical(max, 24);
                    min = System.Runtime.Intrinsics.Vector128.ShiftRightLogical(min, 24);
                    vramBlockAlphaMax[block] = (byte)Math.Max(Math.Max(max[0], max[1]), Math.Max(max[2], max[3]));
                    vramBlockAlphaMin[block] = (byte)Math.Min(Math.Min(min[0], min[1]), Math.Min(min[2], min[3]));
                    vramBlockAlphaGeneration[block] = Math.Max(vramBlockGeneration[block], vramPageWholeGeneration[block >> 5]);
                }
            }
        }

        // ---- State + batching ------------------------------------------------------

        internal static uint ShaderFramebufferMask(in VkDrawConfig cfg)
        {
            uint mask = cfg.EffectiveFbMask;
            if (cfg.FrameColorFormat == GSPsm.PSMCT16 || cfg.FrameColorFormat == GSPsm.PSMCT16S)
            {
                // Entire lanes are preserved by the attachment write mask.
                if ((mask & 0x001Fu) == 0x001Fu) mask &= ~0x001Fu;
                if ((mask & 0x03E0u) == 0x03E0u) mask &= ~0x03E0u;
                if ((mask & 0x7C00u) == 0x7C00u) mask &= ~0x7C00u;
                mask &= ~0x8000u;
                return mask;
            }
            for (int shift = 0; shift < 32; shift += 8)
                if (((mask >> shift) & 255u) == 255u)
                    mask &= ~(255u << shift);
            return mask;
        }

        internal static uint FramebufferWriteChannels(in VkDrawConfig cfg)
        {
            uint channels = cfg.FrameColorFormat == GSPsm.PSMCT24 ? 7u : 15u;
            uint mask = cfg.EffectiveFbMask;
            // FBMSK is applied by the host write mask: a channel is kept when all of its
            // bits are masked (a partially masked channel is written).
            if (cfg.FrameColorFormat == GSPsm.PSMCT16 || cfg.FrameColorFormat == GSPsm.PSMCT16S)
            {
                if ((mask & 0x001Fu) == 0x001Fu) channels &= ~1u;
                if ((mask & 0x03E0u) == 0x03E0u) channels &= ~2u;
                if ((mask & 0x7C00u) == 0x7C00u) channels &= ~4u;
                if ((mask & 0x8000u) == 0x8000u) channels &= ~8u;
                return channels;
            }
            for (int channel = 0; channel < 4; channel++)
                if (((mask >> (channel * 8)) & 255u) == 255u)
                    channels &= ~(1u << channel);
            return channels;
        }

        private DrawAnalysis AnalyzeDraw(in VkDrawConfig cfg)
        {
            DrawAnalysis analysis = new DrawAnalysis();
            analysis.FrameView = GetSurfaceViewClass(cfg.FramePsm);
            analysis.DepthView = GetSurfaceViewClass(cfg.ZPsm);
            analysis.EffectiveDate = cfg.DateEnabled && cfg.FrameColorFormat != GSPsm.PSMCT24;
            analysis.EffectiveFbMask = ShaderFramebufferMask(in cfg);

            // The largest source alpha (As) the draw can blend with, for a vertex alpha of at
            // most 0x80 (low) and of at most 0xFF (high). A blend reading the destination
            // fits the fixed-function blender exactly when As <= 0x80: the result is then a
            // blend of Cs and Cd and never leaves the byte range the GS clamps to.
            uint asMaxLow = 0x80u, asMaxHigh = 0xFFu;
            if (cfg.TextureEnabled && ((cfg.Tex0 >> 34) & 1UL) != 0UL)
            {
                // TCC=1: the texel's alpha. CT24/CT16 texels (or a CT16 CLUT) take it from
                // TEXA (TA0, TA1, or 0 with AEM); a CT32 texel or CLUT carries any value.
                uint texPsm = (uint)((cfg.Tex0 >> 20) & 0x3FUL);
                uint clutPsm = (uint)((cfg.Tex0 >> 51) & 0xFUL);
                bool indexed = texPsm == 0x13u || texPsm == 0x14u || texPsm == 0x1Bu ||
                    texPsm == 0x24u || texPsm == 0x2Cu;
                uint alphaPsm = indexed ? clutPsm : texPsm;
                uint ta0 = (uint)(cfg.TexA & 0xFFUL);
                uint ta1 = (uint)((cfg.TexA >> 32) & 0xFFUL);
                uint atMax = alphaPsm switch
                {
                    0x01u or 0x31u => ta0,
                    0x02u or 0x0Au or 0x32u or 0x3Au => Math.Max(ta0, ta1),
                    _ => 0xFFu,
                };
                // A CT32 palette: the bound of the segments the texture reads (4-bit: the
                // CSA segment; 8-bit: all of them), when every one is known.
                if (indexed && clutPsm == 0x00u)
                {
                    bool indexed4 = texPsm == 0x14u || texPsm == 0x24u || texPsm == 0x2Cu;
                    int firstSeg = indexed4 ? (int)((cfg.Tex0 >> 56) & 0x0FUL) : 0;
                    int lastSeg = indexed4 ? firstSeg : 15;
                    uint bound = 0, floor = 255;
                    for (int seg = firstSeg; seg <= lastSeg; seg++)
                    {
                        uint v = clutSegmentAlpha[seg];
                        if (v == 0) { bound = 0x100u; break; }
                        if (v - 1u > bound) bound = v - 1u;
                        if (clutSegmentAlphaMin[seg] < floor) floor = clutSegmentAlphaMin[seg];
                    }
                    atMax = bound > 0xFFu ? 0xFFu : bound;
                    analysis.AtKnown = bound <= 0xFFu;
                    analysis.AtMin = floor;
                }
                else if (alphaPsm is 0x01u or 0x31u or 0x02u or 0x0Au or 0x32u or 0x3Au)
                {
                    // TEXA: TA0/TA1, and 0 where AEM applies.
                    analysis.AtKnown = true;
                    bool aem = ((cfg.TexA >> 15) & 1UL) != 0UL;
                    analysis.AtMin = aem ? 0u : alphaPsm is 0x01u or 0x31u ? ta0 : Math.Min(ta0, ta1);
                }
                analysis.AtMax = atMax;
                uint tfx = (uint)((cfg.Tex0 >> 35) & 3UL);
                (asMaxLow, asMaxHigh) = tfx switch
                {
                    0u => (Math.Min(0xFFu, (atMax * 0x80u) >> 7), Math.Min(0xFFu, (atMax * 0xFFu) >> 7)),
                    2u => (Math.Min(0xFFu, atMax + 0x80u), Math.Min(0xFFu, atMax + 0xFFu)),
                    _ => (atMax, atMax),
                };
            }
            bool destinationReadAnyway = analysis.EffectiveDate || analysis.EffectiveFbMask != 0u;
            uint hwBlendFlags;
            (cachedBlendBits, cachedBlendState, cachedBlendConstant, hwBlendFlags) = ResolveBlend(in cfg,
                destinationReadAnyway, asMaxHigh);
            analysis.AsMaxHigh = asMaxHigh;
            // With As bounded only by a vertex alpha above 0x80, the blend may need the
            // destination-reading shader, or (a hardware blend that can leave 0..255 both
            // ways) a clamp after every wave of non-overlapping primitives. When the vertex
            // alpha stays at or below 0x80 neither may be needed: draw the low variant, and
            // Flush returns to the high one for a batch whose vertices pass 0x80.
            bool highTwoWayClamp = (hwBlendFlags & 1u) == 0u && ((hwBlendFlags >> 10) & 3u) == 3u;
            if (((hwBlendFlags & 1u) != 0u || highTwoWayClamp) && !destinationReadAnyway && asMaxLow < asMaxHigh)
            {
                var low = ResolveBlend(in cfg, false, asMaxLow);
                if ((low.Item4 & 1u) == 0u && (!highTwoWayClamp || ((low.Item4 >> 10) & 3u) != 3u))
                {
                    (cachedBlendBits, cachedBlendState, cachedBlendConstant, hwBlendFlags) = low;
                    analysis.BlendNeedsLowVertexAlpha = true;
                }
            }
            analysis.NeedsFeedback = destinationReadAnyway || (hwBlendFlags & 1u) != 0u;
            analysis.ClampAfter = (hwBlendFlags >> 10) & 3u;
            if (analysis.ClampAfter == 3u)
                Diagnostics.Worker.AnalysesClampTwoWay++; // DIAG
            analysis.DepthOp = cfg.DepthTestEnabled
                ? cfg.DepthCompare switch
                {
                    0 => VkCompareOp.Never,
                    1 => VkCompareOp.Always,
                    2 => VkCompareOp.GreaterOrEqual,
                    _ => VkCompareOp.Greater,
                }
                : VkCompareOp.Always;

            uint channels = FramebufferWriteChannels(in cfg);
            bool writesZ = cfg.DepthTestEnabled && cfg.DepthWrite;
            analysis.AlphaTestDecidesNothing = cfg.AlphaTestEnabled && cfg.AlphaFail switch
            {
                1 => !writesZ,                         // FB_ONLY: no Z either way
                2 => channels == 0u,                   // ZB_ONLY: no colour either way
                3 => !writesZ && (channels & 8u) == 0u, // RGB_ONLY: no Z, no alpha either way
                _ => false,
            };
            analysis.TwoPassAfail = cfg.AlphaTestEnabled && cfg.AlphaFail != 0 && cfg.AlphaTest != 1u &&
                !analysis.AlphaTestDecidesNothing;
            analysis.SkipPass1 = analysis.TwoPassAfail && cfg.AlphaTest == 0u;
            analysis.PrimaryWriteMaskVariant = channels;
            analysis.AfailWriteMaskVariant = cfg.AlphaFail switch
            {
                2 => 0u,
                3 => channels & 7u,
                _ => analysis.PrimaryWriteMaskVariant,
            };
            bool effectiveDepthWrite = cfg.DepthTestEnabled && cfg.DepthWrite;
            analysis.AfailDepthWrite = cfg.AlphaFail == 2 && effectiveDepthWrite;

            analysis.BlendA = (uint)(cfg.Alpha & 0x3UL);
            analysis.BlendB = (uint)((cfg.Alpha >> 2) & 0x3UL);
            analysis.BlendC = (uint)((cfg.Alpha >> 4) & 0x3UL);
            analysis.BlendD = (uint)((cfg.Alpha >> 6) & 0x3UL);
            analysis.BlendFix = (uint)((cfg.Alpha >> 32) & 0xFFUL);
            analysis.BlendFlags =
                (analysis.NeedsFeedback ? 1u : 0u) |
                (cfg.PabeEnabled ? 2u : 0u) |
                (cfg.FbaEnabled && cfg.FrameColorFormat != GSPsm.PSMCT24 ? 4u : 0u) |
                (cfg.ColorClamp ? 8u : 0u) |
                (analysis.EffectiveDate ? 0x10u : 0u) |
                (cfg.DateMode != 0 ? 0x20u : 0u) |
                (cfg.DitherEnabled ? 0x40u : 0u) |
                (cfg.AlphaBlend ? 0x80u : 0u) |
                (hwBlendFlags & 0x300u);
            return analysis;
        }

        // A state-only, conservative page test for whether an entire scissored draw
        // could write any page belonging to TEX0 or an addressable mip level. The exact
        // per-batch rectangle test stays in FlushTextureReadAfterWriteHazardIfNeeded;
        // this only rejects physically disjoint configurations up front.
        private static bool DrawSurfaceMayOverlapTexturePages(in VkDrawConfig cfg,
            uint writeBase, uint writePitch, uint writePsm, uint texPsm,
            bool fullTarget = false)
        {
            uint writeFirst, writePages;
            if (fullTarget)
            {
                // Self-target texture reads can come from outside the draw scissor.
                // Include the complete possible GS framebuffer, including columns
                // beyond FBW; bound color targets may be wider than their GS pitch.
                WritePageSpan(writeBase, writePitch, writePsm, 2048u,
                    out writeFirst, out writePages, 2048u);
            }
            else
            {
                WritePageSpan(writeBase, writePitch, writePsm,
                    (uint)Math.Clamp(cfg.ScissorY1 + 1, 1, 2048),
                    out writeFirst, out writePages,
                    (uint)Math.Clamp(cfg.ScissorX1 + 1, 1, 2048));
            }

            uint texPitch = Math.Max(1u, (uint)((cfg.Tex0 >> 14) & 0x3FUL)) * 64u;
            uint texHeight = 1u << (int)((cfg.Tex0 >> 30) & 0xFUL);
            (uint first, uint pages) = PageSpan(cfg.TexBaseBytes, texPitch, texPsm, texHeight);
            if (PageSpansIntersect(writeFirst, writePages, first, pages))
                return true;

            uint mmin = (uint)((cfg.Tex1 >> 6) & 0x7UL);
            uint mxl = (uint)((cfg.Tex1 >> 2) & 0x7UL);
            if (mxl == 0u || mmin < 2u || mmin > 5u)
                return false;

            for (uint level = 1; level <= Math.Min(6u, mxl); level++)
            {
                ulong packed = level <= 3u ? cfg.MipTbp1 : cfg.MipTbp2;
                packed >>= (int)(((level - 1u) % 3u) * 20u);
                uint levelTbp = (uint)(packed & 0x3FFFUL);
                uint levelTbw = Math.Max(1u, (uint)((packed >> 14) & 0x3FUL));
                (first, pages) = PageSpan(levelTbp * 256u, levelTbw * 64u,
                    texPsm, Math.Max(1u, texHeight >> (int)level));
                if (PageSpansIntersect(writeFirst, writePages, first, pages))
                    return true;
            }

            return false;
        }

        private void UpdateDerivedDrawState(in VkDrawConfig cfg)
        {
            hazardOverlapCached = false;
            currentDrawAnalysis = AnalyzeDraw(in cfg);
            cachedNeedsFeedback = currentDrawAnalysis.NeedsFeedback;
            cachedBlendNeedsLowVertexAlpha = currentDrawAnalysis.BlendNeedsLowVertexAlpha;
            {
                bool writesColor = DrawCanWriteColor(in cfg);
                // Z the draw can actually write: ZTE on, ZMSK off, and an alpha test that
                // can let Z through (pass 1 runs, or AFAIL = ZB_ONLY). Strips drawn with
                // ATST NEVER + FB_ONLY write none; counting ZMSK alone put Z at 0x300000
                // under every strip's declared 1 MB texture and split each into its own draw.
                bool writesDepth = cfg.DepthTestEnabled && cfg.DepthWrite &&
                    (!currentDrawAnalysis.SkipPass1 || currentDrawAnalysis.AfailDepthWrite);
                uint texPsm = (uint)((cfg.Tex0 >> 20) & 0x3FUL);
                // Self-target sampling can require logical primitive spans even if
                // colour writes are masked: do not gate this alias on writesColor.
                bool colorPageAlias = cfg.TextureEnabled &&
                    DrawSurfaceMayOverlapTexturePages(in cfg, cfg.FrameKey, cfg.Fbw, cfg.FramePsm, texPsm);
                bool colorHazard = colorPageAlias && writesColor && HasSharedBits(cfg.FramePsm, texPsm);
                bool depthHazard = cfg.TextureEnabled && writesDepth &&
                    HasSharedBits(cfg.ZPsm, texPsm) &&
                    DrawSurfaceMayOverlapTexturePages(in cfg, cfg.ZKey, cfg.Fbw, cfg.ZPsm, texPsm);
                cachedTexHazardPossible = colorHazard || depthHazard;

                uint mmag = (uint)((cfg.Tex1 >> 5) & 1UL);
                uint mmin = (uint)((cfg.Tex1 >> 6) & 7UL);
                bool couldShuffle = cfg.TextureEnabled && cfg.UseUV &&
                    (cfg.PrimClass == 2u || cfg.PrimClass == 3u) &&
                    PsmBitsPerPixel(cfg.FramePsm) == 16u &&
                    !cfg.AlphaBlend && !cfg.AlphaTestEnabled &&
                    mmag == 0u && mmin != 1u && mmin != 4u && mmin != 5u;
                bool possibleSelfTarget = colorPageAlias || (cfg.TextureEnabled &&
                    DrawSurfaceMayOverlapTexturePages(in cfg, cfg.FrameKey, cfg.Fbw,
                        cfg.FramePsm, texPsm, fullTarget: true));
                cachedSpanUvNeeded = couldShuffle;
                cachedTrackPrimitiveSpans = cachedNeedsFeedback || cachedBlendNeedsLowVertexAlpha ||
                    currentDrawAnalysis.ClampAfter == 3u ||
                                        possibleSelfTarget || couldShuffle ||
                    (currentDrawAnalysis.TwoPassAfail && !currentDrawAnalysis.SkipPass1);
            }
            cachedEffectiveFbMask = currentDrawAnalysis.EffectiveFbMask;
            cachedDepthOp = currentDrawAnalysis.DepthOp;
            cachedTwoPassAfail = currentDrawAnalysis.TwoPassAfail;
            cachedSkipPass1 = currentDrawAnalysis.SkipPass1;
            cachedPrimaryWriteMaskVariant = currentDrawAnalysis.PrimaryWriteMaskVariant;
            cachedAfailWriteMaskVariant = currentDrawAnalysis.AfailWriteMaskVariant;
            cachedAfailDepthWrite = currentDrawAnalysis.AfailDepthWrite;
            cachedBlendA = currentDrawAnalysis.BlendA;
            cachedBlendB = currentDrawAnalysis.BlendB;
            cachedBlendC = currentDrawAnalysis.BlendC;
            cachedBlendD = currentDrawAnalysis.BlendD;
            cachedBlendFix = currentDrawAnalysis.BlendFix;
            cachedBlendFlags = currentDrawAnalysis.BlendFlags;
        }

        private static readonly long[] StateDiffSpec = Environment.GetEnvironmentVariable("PX86_PS2_STATEDIFF")?.Split(':').Select(long.Parse).ToArray(); // DIAG vbFrom:vbTo
        private void LogStateDiff(in VkDrawConfig a, in VkDrawConfig b) // DIAG
        {
            var d = new System.Text.StringBuilder();
            void F(string n, bool diff) { if (diff) d.Append(n).Append(' '); }
            F("frame", a.FrameKey != b.FrameKey || a.Fbw != b.Fbw || a.FramePsm != b.FramePsm);
            F("fbmsk", a.EffectiveFbMask != b.EffectiveFbMask);
            F("z", a.ZKey != b.ZKey || a.ZPsm != b.ZPsm);
            F("zstate", a.DepthTestEnabled != b.DepthTestEnabled || a.DepthWrite != b.DepthWrite || a.DepthCompare != b.DepthCompare);
            F("atest", a.AlphaTestEnabled != b.AlphaTestEnabled || a.AlphaTest != b.AlphaTest || a.AlphaRef != b.AlphaRef || a.AlphaFail != b.AlphaFail);
            F("date", a.DateEnabled != b.DateEnabled || a.DateMode != b.DateMode);
            F("abe", a.AlphaBlend != b.AlphaBlend);
            F("alpha", a.Alpha != b.Alpha || a.PabeEnabled != b.PabeEnabled);
            F("fba/clamp", a.FbaEnabled != b.FbaEnabled || a.ColorClamp != b.ColorClamp);
            F("iip", a.Gouraud != b.Gouraud);
            F("fge", a.FogEnabled != b.FogEnabled);
            F("fogcol", a.FogColor != b.FogColor);
            F("scissor", a.ScissorX0 != b.ScissorX0 || a.ScissorY0 != b.ScissorY0 || a.ScissorX1 != b.ScissorX1 || a.ScissorY1 != b.ScissorY1);
            F("dither", a.DitherEnabled != b.DitherEnabled || a.Dimx != b.Dimx);
            F("aa1", a.Aa1Enabled != b.Aa1Enabled);
            F("prim", a.PrimClass != b.PrimClass);
            F("tme", a.TextureEnabled != b.TextureEnabled);
            F("fst", a.UseUV != b.UseUV);
            F("tbp", (a.Tex0 & 0x3FFF) != (b.Tex0 & 0x3FFF));
            F("tbw/psm", ((a.Tex0 >> 14) & 0xFFF) != ((b.Tex0 >> 14) & 0xFFF));
            F("twth", ((a.Tex0 >> 26) & 0xFF) != ((b.Tex0 >> 26) & 0xFF));
            F("tcc/tfx", ((a.Tex0 >> 34) & 7) != ((b.Tex0 >> 34) & 7));
            F("clut", (a.Tex0 >> 37) != (b.Tex0 >> 37) || a.TexClut != b.TexClut);
            F("tex1", a.Tex1 != b.Tex1);
            F("clamp", a.Clamp != b.Clamp);
            F("texa", a.TexA != b.TexA);
            F("mip", a.MipTbp1 != b.MipTbp1 || a.MipTbp2 != b.MipTbp2);
            PX86.ConsoleOutput.PrintLine(ConsoleColor.Gray, $"[SDIFF] {d}| prims {batchPrimitiveCount} tme {(b.TextureEnabled ? 1 : 0)}");
        }

        public void SetState(in VkDrawConfig cfg)
        {
            int signature = cfg.GetBatchSignature();
            bool changed = !hasCfg ||
                signature != currentCfgSignature ||
                !cfg.SameAs(in currentCfg);

            if (StateDiffSpec != null && hasCfg && changed && Diagnostics.Headless.VBlankNow >= StateDiffSpec[0] && Diagnostics.Headless.VBlankNow <= StateDiffSpec[1]) // DIAG
                LogStateDiff(in currentCfg, in cfg);
            if (hasCfg && batchCount != 0 && changed)
                Flush();

            // Queued GS primitives bypass the direct AddPoint/AddLine wrappers.
            SetBatchTopology(cfg.PrimClass switch
            {
                0 => VkPrimitiveTopology.PointList,
                1 => VkPrimitiveTopology.LineList,
                _ => VkPrimitiveTopology.TriangleList
            });
            currentCfg = cfg;
            currentCfgSignature = signature;
            if (changed)
                UpdateDerivedDrawState(in cfg);
            hasCfg = true;
        }

        private void SetBatchTopology(VkPrimitiveTopology topology)
        {
            if (topology != batchTopology)
            {
                if (batchCount != 0)
                    Flush();
                stripIndexCarryValid = false;
                fanIndexCarryValid = false;
                indexedHistoryValid = false;
                batchTopology = topology;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool BatchWriteOverlapsTextureLevel(
            uint texBaseBytes, uint texPitchPixels, uint texPsm, int texHeight,
            int x, int y, int width, int height, bool writesColor, bool writesDepth)
        {
            uint framePitch = Math.Max(64u, currentCfg.Fbw);
            if (writesColor && HasSharedBits(currentCfg.FramePsm, texPsm) &&
                WriteRectPagesIntersectSurface(
                    currentCfg.FrameKey, framePitch, currentCfg.FramePsm,
                    x, y, width, height,
                    texBaseBytes, Math.Max(64u, texPitchPixels), texPsm, (uint)Math.Max(1, texHeight)))
                return true;

            return writesDepth && HasSharedBits(currentCfg.ZPsm, texPsm) &&
                WriteRectPagesIntersectSurface(
                    currentCfg.ZKey, framePitch, currentCfg.ZPsm,
                    x, y, width, height,
                    texBaseBytes, Math.Max(64u, texPitchPixels), texPsm, (uint)Math.Max(1, texHeight));
        }

        private bool hazardOverlapCached, hazardOverlap;
        private uint hazardOverlapSerial;
        private ulong hazardOverlapKey;

        private void FlushTextureReadAfterWriteHazardIfNeeded(int spriteU0 = int.MinValue, int spriteU1 = 0,
            int spriteV0 = 0, int spriteV1 = 0)
        {
            if (batchCount == 0 || !batchBoundsValid || !hasCfg || !cachedTexHazardPossible)
                return;

            bool writesColor = DrawCanWriteColor(in currentCfg);
            bool writesDepth = currentCfg.DepthTestEnabled && currentCfg.DepthWrite &&
                (!currentDrawAnalysis.SkipPass1 || currentDrawAnalysis.AfailDepthWrite);
            uint texPsm = (uint)((currentCfg.Tex0 >> 20) & 0x3FUL);

            // The pixels the batch covers: see the draw-rect note in the draw path. This
            // test addresses from the FBP, so back out a container's page offset.
            int bx0 = ((batchMinX + 14) >> 4) - boundOffsetX, bx1 = ((batchMaxX + 14) >> 4) - boundOffsetX;
            int by0 = ((batchMinY + 14) >> 4) - boundOffsetY, by1 = ((batchMaxY + 14) >> 4) - boundOffsetY;
            if (bx1 == bx0) bx1++;
            if (by1 == by0) by1++;
            int x0 = Math.Max(currentCfg.ScissorX0, bx0);
            int y0 = Math.Max(currentCfg.ScissorY0, by0);
            int x1 = Math.Min(currentCfg.ScissorX1 + 1, bx1);
            int y1 = Math.Min(currentCfg.ScissorY1 + 1, by1);
            if (x1 <= x0 || y1 <= y0)
                return;

            int drawW = x1 - x0;
            int drawH = y1 - y0;
            uint tbw = Math.Max(1u, (uint)((currentCfg.Tex0 >> 14) & 0x3FUL));
            int texHeight = 1 << (int)((currentCfg.Tex0 >> 30) & 0xFUL);
            uint mmin = (uint)((currentCfg.Tex1 >> 6) & 0x7UL);
            uint mxl = (uint)((currentCfg.Tex1 >> 2) & 0x7UL);

            // The level-0 test reads only the GS pages the box touches (frame and Z pages
            // are 64x32 or 64x64) and draw state that cannot change inside a batch: it is
            // recomputed only when the box reaches another page.
            int kx0 = Math.Max(0, x0), ky0 = Math.Max(0, y0);
            int kx1 = Math.Max(kx0 + 1, x1), ky1 = Math.Max(ky0 + 1, y1);
            ulong hazardKey = (ulong)(uint)(kx0 >> 6) | ((ulong)(uint)((kx1 - 1) >> 6) << 16) |
                ((ulong)(uint)(ky0 >> 5) << 32) | ((ulong)(uint)((ky1 - 1) >> 5) << 48);
            bool level0Overlap;
            if (hazardOverlapCached && hazardOverlapSerial == batchSerial && hazardOverlapKey == hazardKey)
            {
                level0Overlap = hazardOverlap;
            }
            else
            {
                level0Overlap = BatchWriteOverlapsTextureLevel(
                    currentCfg.TexBaseBytes, tbw * 64u, texPsm, texHeight,
                    x0, y0, drawW, drawH, writesColor, writesDepth);
                hazardOverlapCached = true;
                hazardOverlapSerial = batchSerial;
                hazardOverlapKey = hazardKey;
                hazardOverlap = level0Overlap;
            }

            if (level0Overlap)
            {
                bool columnExact = spriteU0 != int.MinValue && currentCfg.UseUV &&
                    texPsm == GSPsm.PSMT8 && currentCfg.FramePsm == GSPsm.PSMCT32 &&
                    (mxl == 0 || mmin < 2u || mmin > 5u) &&
                    (currentCfg.FrameKey & 8191u) == 0u &&
                    !BatchWriteOverlapsTextureLevel(currentCfg.TexBaseBytes, tbw * 64u, texPsm, texHeight,
                        x0, y0, drawW, drawH, writesColor: false, writesDepth);
                if (columnExact)
                {
                    // The texels the sprite samples, as the draw computes them (wrap modes,
                    // bilinear's second texel included).
                    uint mmag = (uint)((currentCfg.Tex1 >> 5) & 1UL);
                    bool linear = mmag != 0u || mmin == 1u || mmin == 4u || mmin == 5u;
                    ulong clamp = currentCfg.Clamp;
                    TextureAxisRange(1 << (int)((currentCfg.Tex0 >> 26) & 0xFUL), spriteU0, spriteU1, true,
                        (uint)(clamp & 3UL), (int)((clamp >> 4) & 1023UL), (int)((clamp >> 14) & 1023UL),
                        linear, out int u0, out int u1);
                    TextureAxisRange(texHeight, spriteV0, spriteV1, true,
                        (uint)((clamp >> 2) & 3UL), (int)((clamp >> 24) & 1023UL), (int)((clamp >> 34) & 1023UL),
                        linear, out int v0, out int v1);
                    int firstCu = u0 >> 4, lastCu = (u1 - 1) >> 4;
                    int firstCv = v0 >> 2, lastCv = (v1 - 1) >> 2;
                    if ((lastCu - firstCu + 1) * (lastCv - firstCv + 1) > 64)
                    {
                        Flush();
                        return;
                    }
                    uint texPagesPerRow = Math.Max(1u, tbw >> 1);
                    uint framePagesPerRow = Math.Max(64u, currentCfg.Fbw) / 64u;
                    // Inside the batch's bounding box, a column is tested against the pixels
                    // its sprites actually cover (the box of a row of strips plus one strip of
                    // the next row already spans that whole next row).
                    bool exactSpans = cachedTrackPrimitiveSpans && currentCfg.PrimClass == 3u &&
                        batchPrimitiveCount < batchPrimitiveSpans.Length && batchPrimitiveCount <= 512;
                    // The frame columns (bound-target pixels, 8x2) the sampled texels live in
                    // that fall inside the batch's box; then one pass over the batch's sprites,
                    // each rejected against the columns' union box before any column test.
                    long* colX = stackalloc long[64];
                    long* colY = stackalloc long[64];
                    int columns = 0;
                    long ux0 = long.MaxValue, uy0 = long.MaxValue, ux1 = long.MinValue, uy1 = long.MinValue;
                    for (int cv = firstCv; cv <= lastCv; cv++)
                    {
                        for (int cu = firstCu; cu <= lastCu; cu++)
                        {
                            // T8 column -> its GS address -> the CT32 column of the frame
                            // holding those 64 bytes, in FBP-relative frame pixels.
                            uint texPage = (uint)(cv >> 4) * texPagesPerRow + (uint)(cu >> 3);
                            uint block = Block32Grid[((cv >> 2) & 3) * 8 + (cu & 7)];
                            uint addr = (currentCfg.TexBaseBytes + texPage * 8192u + block * 256u +
                                (uint)(cv & 3) * 64u) & 0x3FFFFFu;
                            uint rel = (addr - currentCfg.FrameKey) & 0x3FFFFFu;
                            uint page = rel >> 13;
                            uint grid = Block32GridIndex[(rel >> 8) & 31u];
                            long cx = (long)(page % framePagesPerRow) * 64 + (grid & 7u) * 8u;
                            long cy = (long)(page / framePagesPerRow) * 32 + (grid >> 3) * 8u + ((rel >> 6) & 3u) * 2u;
                            if (cx < x1 && cx + 8 > x0 && cy < y1 && cy + 2 > y0)
                            {
                                if (!exactSpans)
                                {
                                    Flush();
                                    return;
                                }
                                long tx0 = cx + boundOffsetX, ty0 = cy + boundOffsetY;
                                colX[columns] = tx0;
                                colY[columns] = ty0;
                                columns++;
                                if (tx0 < ux0) ux0 = tx0;
                                if (ty0 < uy0) uy0 = ty0;
                                if (tx0 + 8 > ux1) ux1 = tx0 + 8;
                                if (ty0 + 2 > uy1) uy1 = ty0 + 2;
                            }
                        }
                    }
                    if (columns == 0)
                        return;
                    // Spans are in bound-target 12.4; a sprite covers [(min + 15) >> 4,
                    // (max + 15) >> 4) on each axis.
                    for (int i = 0; i < batchPrimitiveCount; i++)
                    {
                        ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[i];
                        int sx0 = (Math.Min(span.RawX0, span.RawX1) + 15) >> 4;
                        int sx1 = (Math.Max(span.RawX0, span.RawX1) + 15) >> 4;
                        int sy0 = (Math.Min(span.RawY0, span.RawY1) + 15) >> 4;
                        int sy1 = (Math.Max(span.RawY0, span.RawY1) + 15) >> 4;
                        if (ux0 >= sx1 || ux1 <= sx0 || uy0 >= sy1 || uy1 <= sy0)
                            continue;
                        for (int c = 0; c < columns; c++)
                        {
                            long tx0 = colX[c], ty0 = colY[c];
                            if (tx0 < sx1 && tx0 + 8 > sx0 && ty0 < sy1 && ty0 + 2 > sy0)
                            {
                                Flush();
                                return;
                            }
                        }
                    }
                    return;
                }
                Flush();
                return;
            }

            if (mxl == 0 || mmin < 2u || mmin > 5u)
                return;

            // Variable LOD can touch any level up to MXL. Fixed LOD could be narrowed
            // further, but checking every possible level is cheap here because this path
            // only runs for an already-live framebuffer/texture alias.
            uint maxLevel = Math.Min(6u, mxl);
            for (uint level = 1; level <= maxLevel; level++)
            {
                ulong packed = level <= 3u ? currentCfg.MipTbp1 : currentCfg.MipTbp2;
                packed >>= (int)(((level - 1u) % 3u) * 20u);
                uint levelTbp = (uint)(packed & 0x3FFFUL);
                uint levelTbw = Math.Max(1u, (uint)((packed >> 14) & 0x3FUL));
                int levelHeight = Math.Max(1, texHeight >> (int)level);
                if (BatchWriteOverlapsTextureLevel(
                    levelTbp * 256u, levelTbw * 64u, texPsm, levelHeight,
                    x0, y0, drawW, drawH, writesColor, writesDepth))
                {
                    Flush();
                    return;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void CaptureBatchEnvironment()
        {
            EnsureDrawTargetsCurrent();
            if (batchEnvironmentValid)
                return;
            batchEnvironmentCfg = currentCfg;
            batchEnvironmentAnalysis = currentDrawAnalysis;
            batchEnvironmentValid = true;
        }

        // Strip/fan indexed carry points into the CURRENT batch.  AllocateIndexedAppend()
        // is allowed to Flush()/RolloverSubmit() when the batch or streaming rings fill,
        // and Flush() invalidates that carry.  Continuation callers must therefore make
        // any boundary happen BEFORE deciding whether they can append only the new vertex.
        // Reserve against the restart-sized (3 vertex) form so the following allocation
        // cannot silently cross a batch/ring boundary after `restart` has been computed.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void PrepareIndexedContinuationAppend(int restartVertexCount, int indexCount)
        {
            if (batchCount != 0 && batchCount + restartVertexCount > MaxBatchVertices)
                Flush();

            int vertexBytes = restartVertexCount * sizeof(VkHwVertex);
            int indexBytes = indexCount * sizeof(uint);
            if (!vertexRing.CanAllocate(vertexBytes, 4) ||
                !indexRing.CanAllocate(indexBytes, 4))
            {
                if (batchCount != 0 || batchIndexCount != 0)
                    Flush();

                // A carry can never cross a submitted streaming-ring region.  Flush()
                // normally cleared these already; keep the invariant explicit for the
                // empty-batch case as well.
                stripIndexCarryValid = false;
                fanIndexCarryValid = false;
                RolloverSubmit();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool AllocateIndexedAppend(int vertexCount, int indexCount,
            out VkHwVertex* vertices, out uint* indices)
        {
            vertices = null;
            indices = null;
            if (vertexCount <= 0 || indexCount <= 0 ||
                vertexCount > MaxBatchVertices)
                return false;

            if (batchCount != 0 && batchCount + vertexCount > MaxBatchVertices)
                Flush();

            int vertexBytes = vertexCount * sizeof(VkHwVertex);
            int indexBytes = indexCount * sizeof(uint);

            // Never allow a primitive to be split by a ring rollover. The previous
            // code could append vertices, then Flush/Rollover while allocating indices,
            // leaving stale base indices in the next batch.
            if (!vertexRing.CanAllocate(vertexBytes, 4) ||
                !indexRing.CanAllocate(indexBytes, 4))
            {
                if (batchCount != 0 || batchIndexCount != 0)
                    Flush();
                RolloverSubmit();

                // Only a rollover can have changed the answer.
                if (!vertexRing.CanAllocate(vertexBytes, 4) ||
                    !indexRing.CanAllocate(indexBytes, 4))
                    return false;
            }

            if (batchCount == 0)
                CaptureBatchEnvironment();

            if (!vertexRing.Allocate(vertexBytes, 4, out ulong vertexOffset, out byte* vertexPtr) ||
                !indexRing.Allocate(indexBytes, 4, out ulong indexOffset, out byte* indexPtr))
                return false;

            if (batchCount == 0)
                batchVertexOffset = vertexOffset;
            else
            {
                ulong expected = batchVertexOffset + (ulong)(batchCount * sizeof(VkHwVertex));
                if (vertexOffset != expected)
                    throw new InvalidOperationException("Non-contiguous indexed vertex append.");
            }

            if (batchIndexCount == 0)
                batchIndexOffset = indexOffset;
            else
            {
                ulong expected = batchIndexOffset + (ulong)(batchIndexCount * sizeof(uint));
                if (indexOffset != expected)
                    throw new InvalidOperationException("Non-contiguous indexed index append.");
            }

            vertices = (VkHwVertex*)vertexPtr;
            indices = (uint*)indexPtr;
            return true;
        }

        private VkHwVertex* AllocateBatchVertices(int vertices)
        {
            if (batchCount == 0)
                CaptureBatchEnvironment();
            if (batchCount + vertices > MaxBatchVertices)
            {
                Flush();
                CaptureBatchEnvironment();
            }

            int bytes = vertices * sizeof(VkHwVertex);
            if (!vertexRing.Allocate(bytes, 4, out ulong offset, out byte* ptr))
            {
                // Existing vertices are already resident in the mapped ring, so they can
                // be drawn before rolling to a fresh frame-slot region.
                Flush();
                RolloverSubmit();
                CaptureBatchEnvironment();

                if (!vertexRing.Allocate(bytes, 4, out offset, out ptr))
                {
                    return null;
                }
            }

            if (batchCount == 0)
            {
                batchVertexOffset = offset;
            }
            else
            {
                ulong expected = batchVertexOffset + (ulong)(batchCount * sizeof(VkHwVertex));
                if (offset != expected)
                {
                    // A non-vertex ring allocation can never interleave here today, but
                    // keep the invariant explicit: finish the old contiguous draw and
                    // start a new one at the returned mapped range.
                    Flush();
                    CaptureBatchEnvironment();
                    batchVertexOffset = offset;
                }
            }

            return (VkHwVertex*)ptr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void TrackBatchVertex(in VkHwVertex v)
        {
            uint vertexAlpha = (v.Rgba >> 24) & 0xFFu;
            if (vertexAlpha > 0x80u)
                batchHasHighSourceAlpha = true;
            if (vertexAlpha < batchAlphaMin) batchAlphaMin = vertexAlpha;
            if (vertexAlpha > batchAlphaMax) batchAlphaMax = vertexAlpha;

            int vu = unchecked((int)v.U);
            int vv = unchecked((int)v.V);
            if (!batchBoundsValid)
                batchStqUnbounded = false;
            if (!currentCfg.UseUV && currentCfg.TextureEnabled)
            {
                float q = v.Q;
                float su = v.S / q * (16 << (int)((currentCfg.Tex0 >> 26) & 0xFUL));
                float tv = v.T / q * (16 << (int)((currentCfg.Tex0 >> 30) & 0xFUL));
                if (q > 0f && su > -16777216f && su < 16777216f && tv > -16777216f && tv < 16777216f)
                {
                    vu = (int)MathF.Floor(su);
                    vv = (int)MathF.Floor(tv);
                }
                else
                {
                    batchStqUnbounded = true;
                    vu = vv = 0;
                }
            }
            // Bounds are in bound-target pixels (12.4): a draw inside a container lands
            // at its page offset there (the viewport origin carries the same offset).
            int vx = v.X + (boundOffsetX << 4);
            int vy = v.Y + (boundOffsetY << 4);

            if (!batchBoundsValid)
            {
                batchBoundsValid = true;
                batchMinX = batchMaxX = vx;
                batchMinY = batchMaxY = vy;
                batchMinU = batchMaxU = vu;
                batchMinV = batchMaxV = vv;
                batchMinZ = batchMaxZ = v.Z;
                return;
            }

            if (vx < batchMinX) batchMinX = vx;
            if (vy < batchMinY) batchMinY = vy;
            if (vx > batchMaxX) batchMaxX = vx;
            if (vy > batchMaxY) batchMaxY = vy;
            if (vu < batchMinU) batchMinU = vu;
            if (vv < batchMinV) batchMinV = vv;
            if (vu > batchMaxU) batchMaxU = vu;
            if (vv > batchMaxV) batchMaxV = vv;
            if (v.Z < batchMinZ) batchMinZ = v.Z;
            if (v.Z > batchMaxZ) batchMaxZ = v.Z;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ResetBatchPrimitiveTracking()
        {
            batchSerial++;
            batchPrimitiveCount = 0;
            batchPrimitiveOverlap = false;
            batchPrimitiveTileEpoch++;
            if (batchPrimitiveTileEpoch == 0)
            {
                Array.Clear(batchPrimitiveTileEpochs);
                batchPrimitiveTileEpoch = 1;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void RecordBatchPrimitive(int first, int count,
            in VkHwVertex a, in VkHwVertex b, in VkHwVertex c, int vertexCount)
        {
            // Feedback, self-target sampling, texture shuffles, and ordered alpha-test
            // passes consume per-primitive geometry. Ordinary textured batches
            // still track their overall batch bounds through TrackBatchVertex.
            if (!cachedTrackPrimitiveSpans)
                return;

            // Spans are in bound-target pixels, like the batch bounds (TrackBatchVertex).
            int ox = boundOffsetX << 4, oy = boundOffsetY << 4;
            int ax = a.X + ox, ay = a.Y + oy, bx = b.X + ox, by = b.Y + oy, cx = c.X + ox, cy = c.Y + oy;
            int minX = ax, maxX = ax, minY = ay, maxY = ay;
            if (vertexCount >= 2)
            {
                if (bx < minX) minX = bx; if (bx > maxX) maxX = bx;
                if (by < minY) minY = by; if (by > maxY) maxY = by;
            }
            if (vertexCount >= 3)
            {
                if (cx < minX) minX = cx; if (cx > maxX) maxX = cx;
                if (cy < minY) minY = cy; if (cy > maxY) maxY = cy;
            }

            int x0 = Math.Clamp(minX >> 4, 0, 4095);
            int y0 = Math.Clamp(minY >> 4, 0, 4095);
            int x1 = Math.Clamp(((maxX + 15) >> 4) + 1, x0 + 1, 4096);
            int y1 = Math.Clamp(((maxY + 15) >> 4) + 1, y0 + 1, 4096);

            if (batchPrimitiveCount < batchPrimitiveSpans.Length)
            {
                int rawX1 = vertexCount >= 2 ? bx : ax;
                int rawY1 = vertexCount >= 2 ? by : ay;
                uint rawU1 = vertexCount >= 2 ? b.U : a.U;
                uint rawV1 = vertexCount >= 2 ? b.V : a.V;
                uint minU = Math.Min(a.U, rawU1), maxU = Math.Max(a.U, rawU1);
                uint minV = Math.Min(a.V, rawV1), maxV = Math.Max(a.V, rawV1);
                if (vertexCount >= 3)
                {
                    minU = Math.Min(minU, c.U); maxU = Math.Max(maxU, c.U);
                    minV = Math.Min(minV, c.V); maxV = Math.Max(maxV, c.V);
                }

                // Every field, in place (no temporary span copied into the slot).
                ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[batchPrimitiveCount++];
                span.First = first; span.Count = count;
                span.X0 = x0; span.Y0 = y0; span.X1 = x1; span.Y1 = y1;
                span.RawX0 = ax; span.RawY0 = ay; span.RawX1 = rawX1; span.RawY1 = rawY1;
                span.RawX2 = vertexCount >= 3 ? cx : rawX1;
                span.RawY2 = vertexCount >= 3 ? cy : rawY1;
                span.RawU0 = a.U; span.RawV0 = a.V; span.RawU1 = rawU1; span.RawV1 = rawV1;
                span.RawU2 = vertexCount >= 3 ? c.U : rawU1;
                span.RawV2 = vertexCount >= 3 ? c.V : rawV1;
                span.RawMinU = minU; span.RawMinV = minV; span.RawMaxU = maxU; span.RawMaxV = maxV;
            }
            else
            {
                batchPrimitiveOverlap = true;
                return;
            }

            // Overlap decides whether a destination-reading batch must order its primitives
            // (fullFeedbackBarrier). A two-way clamp-after batch (ClampAfter 3) is set up as a
            // hardware blend but falls back to the destination-reading shader blend at Flush
            // when it cannot be clamped per wave, so it needs the overlap answer too: without
            // it every primitive blended against the destination as it was before the batch,
            // and a later glyph's transparent texels wrote back the panel under an earlier one.
            // AFAIL two-pass batches use it too: with no two primitives on one tile, the
            // ordered passes are a single wave without claiming any pixel.
            uint clampAfter = currentDrawAnalysis.ClampAfter;
            if (!cachedNeedsFeedback && !cachedBlendNeedsLowVertexAlpha &&
                !(clampAfter == 3u || false) &&
                !(currentDrawAnalysis.TwoPassAfail && !currentDrawAnalysis.SkipPass1))
                return;
            MarkPrimitiveTiles(x0, y0, x1, y1);
        }

        // The tiles only answer "do two primitives share one?": once that is yes, the batch
        // keeps it and there is nothing left for them to say.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void MarkPrimitiveTiles(int x0, int y0, int x1, int y1)
        {
            if (batchPrimitiveOverlap)
                return;

            int tx0 = x0 >> PrimitiveTileShift;
            int ty0 = y0 >> PrimitiveTileShift;
            int tx1 = (x1 - 1) >> PrimitiveTileShift;
            int ty1 = (y1 - 1) >> PrimitiveTileShift;

            bool overlap = false;
            for (int ty = ty0; ty <= ty1 && !overlap; ty++)
            {
                int row = ty * PrimitiveTilesPerAxis;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int tile = row + tx;
                    if (batchPrimitiveTileEpochs[tile] == batchPrimitiveTileEpoch)
                    {
                        overlap = true;
                        break;
                    }
                }
            }

            if (overlap)
                batchPrimitiveOverlap = true;

            for (int ty = ty0; ty <= ty1; ty++)
            {
                int row = ty * PrimitiveTilesPerAxis;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    int tile = row + tx;
                    batchPrimitiveTileEpochs[tile] = batchPrimitiveTileEpoch;
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool SameVertex(in VkHwVertex a, in VkHwVertex b) =>
            a.X == b.X && a.Y == b.Y && a.Z == b.Z && a.Rgba == b.Rgba &&
            a.S == b.S && a.T == b.T && a.Q == b.Q &&
            a.U == b.U && a.V == b.V && a.Fog == b.Fog &&
            a.BaryX == b.BaryX && a.BaryY == b.BaryY && a.BaryZ == b.BaryZ;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint* AllocateBatchIndicesNoFlush(int indices)
        {
            int bytes = indices * sizeof(uint);
            if (!indexRing.Allocate(bytes, 4, out ulong offset, out byte* ptr))
                return null;

            if (batchIndexCount == 0)
                batchIndexOffset = offset;
            else
            {
                ulong expected = batchIndexOffset + (ulong)(batchIndexCount * sizeof(uint));
                if (offset != expected)
                    throw new InvalidOperationException("Non-contiguous reserved index append.");
            }

            return (uint*)ptr;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void SetIndexedBatchMode(bool indexed)
        {
            if (batchCount != 0 && batchIndexed != indexed)
                Flush();

            batchIndexed = indexed;
            if (!indexed)
            {
                indexedHistoryValid = false;
                stripIndexCarryValid = false;
                fanIndexCarryValid = false;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private uint FindRecentIndex(in VkHwVertex v)
        {
            if (!indexedHistoryValid)
                return uint.MaxValue;
            if (SameVertex(in v, in indexedV0)) return indexedI0;
            if (SameVertex(in v, in indexedV1)) return indexedI1;
            if (SameVertex(in v, in indexedV2)) return indexedI2;
            return uint.MaxValue;
        }

        public void AddIndexedTriangleGs(in GSVertex a, in GSVertex b, in GSVertex c)
        {
            FlushTextureReadAfterWriteHazardIfNeeded();
            if (!currentCfg.Gouraud || currentCfg.Aa1Enabled)
            {
                SetIndexedBatchMode(false);
                AddTriangleGs(in a, in b, in c);
                return;
            }

            SetBatchTopology(VkPrimitiveTopology.TriangleList);
            SetIndexedBatchMode(true);
            stripIndexCarryValid = false;
            fanIndexCarryValid = false;

            if (!AllocateIndexedAppend(3, 3, out VkHwVertex* v, out uint* idx))
                return;

            VkHwVertex va = ConvertGsVertex(in a);
            VkHwVertex vb = ConvertGsVertex(in b);
            VkHwVertex vc = ConvertGsVertex(in c);
            uint baseIndex = (uint)batchCount;
            int primitiveFirst = batchIndexCount;

            v[0] = va; v[1] = vb; v[2] = vc;
            idx[0] = baseIndex;
            idx[1] = baseIndex + 1;
            idx[2] = baseIndex + 2;

            TrackBatchVertex(in va); TrackBatchVertex(in vb); TrackBatchVertex(in vc);
            batchCount += 3;
            batchIndexCount += 3;
            RecordBatchPrimitive(primitiveFirst, 3, in va, in vb, in vc, 3);
        }

        // Strip and fan primitives arrive with only their new vertex C, except the first
        // one after the GS restarted the primitive (first == true), which also carries A
        // and B. The two trailing vertices live here, converted once: every strip/fan
        // primitive advances the window before anything can return early, so it always
        // mirrors the GS's own head/tail, and nothing is converted more than once.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddIndexedStripTriangleGs(in GSVertex a, in GSVertex b, in GSVertex c, bool odd, bool first)
        {
            if (first)
            {
                stripWindowA = ConvertGsVertex(in a);
                stripWindowB = ConvertGsVertex(in b);
            }
            VkHwVertex va = stripWindowA;
            VkHwVertex vb = stripWindowB;
            VkHwVertex vc = ConvertGsVertex(in c);
            stripWindowA = vb;
            stripWindowB = vc;

            FlushTextureReadAfterWriteHazardIfNeeded();
            if (!currentCfg.Gouraud || currentCfg.Aa1Enabled)
            {
                // AddTrianglePrepared leaves indexed mode, which drops both carries.
                if (odd)
                    AddTrianglePrepared(in vb, in va, in vc);
                else
                    AddTrianglePrepared(in va, in vb, in vc);
                return;
            }

            SetBatchTopology(VkPrimitiveTopology.TriangleList);
            SetIndexedBatchMode(true);
            fanIndexCarryValid = false;

            PrepareIndexedContinuationAppend(3, 3);

            // The indices written below assume the new vertex and index memory follow the
            // batch directly. Anything else allocated from these rings in between -- the
            // unused tail of a primitive-run reservation is the known one -- breaks that,
            // and the draw would then fetch indices and vertices nobody wrote: out of range
            // on the GPU, a device lost. Settle it the way AllocateIndexedAppend does, by
            // drawing what is there and starting again (the carry goes with the flush).
            if (batchCount != 0 &&
                (vertexRing.NextOffset(4) != batchVertexOffset + (ulong)(batchCount * sizeof(VkHwVertex)) ||
                 (batchIndexCount != 0 &&
                  indexRing.NextOffset(4) != batchIndexOffset + (ulong)(batchIndexCount * sizeof(uint)))))
                Flush();

            // PrepareIndexedContinuationAppend() may have flushed/rolled the batch, so
            // evaluate carry validity only AFTER it has established a stable append area.
            bool restart = first || !stripIndexCarryValid;
            // PrepareIndexedContinuationAppend reserved room for the restart-sized form in
            // the batch and in both rings, so what is left is the two bump allocations.
            if (batchCount == 0)
                CaptureBatchEnvironment();
            if (!vertexRing.Allocate((restart ? 3 : 1) * sizeof(VkHwVertex), 4, out ulong vertexOffset, out byte* vertexPtr) ||
                !indexRing.Allocate(3 * sizeof(uint), 4, out ulong indexOffset, out byte* indexPtr))
            {
                stripIndexCarryValid = false;
                return;
            }
            if (batchCount == 0)
                batchVertexOffset = vertexOffset;
            if (batchIndexCount == 0)
                batchIndexOffset = indexOffset;
            VkHwVertex* v = (VkHwVertex*)vertexPtr;
            uint* idx = (uint*)indexPtr;

            uint ia, ib, ic;
            if (restart)
            {
                uint baseIndex = (uint)batchCount;
                v[0] = va; v[1] = vb; v[2] = vc;
                TrackBatchVertex(in va); TrackBatchVertex(in vb); TrackBatchVertex(in vc);
                ia = baseIndex;
                ib = baseIndex + 1;
                ic = baseIndex + 2;
                stripIndexA = ib;
                stripIndexB = ic;
                stripIndexCarryValid = true;
                batchCount += 3;
            }
            else
            {
                ic = (uint)batchCount;
                v[0] = vc;
                TrackBatchVertex(in vc);
                ia = stripIndexA;
                ib = stripIndexB;
                stripIndexA = stripIndexB;
                stripIndexB = ic;
                batchCount++;
            }

            int primitiveFirst = batchIndexCount;
            idx[0] = odd ? ib : ia;
            idx[1] = odd ? ia : ib;
            idx[2] = ic;
            batchIndexCount += 3;
            RecordBatchPrimitive(primitiveFirst, 3, in va, in vb, in vc, 3);
        }

        // A run of indexed strip (kind 4) or fan (kind 5) continuation triangles -- First
        // clear -- appended exactly as AddIndexedStripTriangleGs / AddIndexedFanTriangleGs
        // append them one at a time, with what those re-check per triangle settled once for
        // the run: the texture hazard off, Gouraud without AA1, the TriangleList indexed
        // batch already open with its carry, room in the batch and both rings for every
        // triangle's restart-sized reservation, and the rings contiguous with the batch.
        // Each new vertex is converted straight into the mapped ring. Returns how many
        // triangles it took; 0 leaves them all to the per-triangle path.
        // The scissor can be larger than the programmed display without any
        // primitive reaching its edge. Grow a scanout-backed image only when this
        // batch actually touches pixels outside the current allocation. Bounding
        // boxes are GS 12.4 coordinates, with the same inclusive/exclusive rounding
        // used by Flush() for its draw-write rectangle.
        internal void PreparePrimitiveBatchExtent(PS2Vulkan.VkPendingPrim[] primitives, int count)
        {
            if (boundMappedGsPage && hasRequestedTarget && hasCfg)
            {
                // The provisional one-page mapping is valid only when the clipped
                // primitives themselves fit that *physical* page. Broad scissor
                // registers are irrelevant; drawing past the page requires the
                // ordinary independent framebuffer interpretation instead.
                int clipX0 = Math.Clamp(currentCfg.ScissorX0, 0, 2047);
                int clipY0 = Math.Clamp(currentCfg.ScissorY0, 0, 2047);
                int clipX1 = Math.Clamp(currentCfg.ScissorX1 + 1, 1, 2048);
                int clipY1 = Math.Clamp(currentCfg.ScissorY1 + 1, 1, 2048);
                int requiredWidth = 64, requiredHeight = 32;
                bool overPage = false;
                for (int i = 0; i < count; i++)
                {
                    ref PS2Vulkan.VkPendingPrim prim = ref primitives[i];
                    // Strip/fan continuations carry vertices outside this queue;
                    // they cannot be certified as a self-contained page draw.
                    if (prim.Kind >= 4)
                    {
                        overPage = true;
                        break;
                    }
                    int minX = prim.A.FixedX, maxX = prim.A.FixedX;
                    int minY = prim.A.FixedY, maxY = prim.A.FixedY;
                    if (prim.Kind != 0)
                    {
                        int x = prim.B.FixedX, y = prim.B.FixedY;
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
                    if (prim.Kind == 2)
                    {
                        int x = prim.C.FixedX, y = prim.C.FixedY;
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
                    int x0 = (minX + 15) >> 4, x1 = (maxX + 15) >> 4;
                    int y0 = (minY + 15) >> 4, y1 = (maxY + 15) >> 4;
                    if (x1 == x0) x1++;
                    if (y1 == y0) y1++;
                    if (x0 < clipX0) x0 = clipX0;
                    if (y0 < clipY0) y0 = clipY0;
                    if (x1 > clipX1) x1 = clipX1;
                    if (y1 > clipY1) y1 = clipY1;
                    if (x1 <= x0 || y1 <= y0)
                        continue;
                    if (x1 > requiredWidth) requiredWidth = x1;
                    if (y1 > requiredHeight) requiredHeight = y1;
                    if (x0 < 0 || y0 < 0 || x1 > 64 || y1 > 32)
                        overPage = true;
                }
                if (!overPage)
                    return;

                VkDrawConfig original = requestedTarget;
                // Prevent this immediate rebind from selecting the same provisional
                // page mapping; the expanded draw must use normal GS addressing.
                bypassMappedGsPageOnce = true;
                boundMappedGsPage = false;
                SetRenderTarget(original.FrameKey, Math.Max(original.TargetWidth, requiredWidth),
                    Math.Max(original.TargetHeight, requiredHeight), original.ZKey,
                    original.Fbw, original.FramePsm, original.ZPsm,
                    requestedDrawWidth, requestedDrawHeight, requestedDepthFree);
                return;
            }

            if (!hasRequestedTarget || !hasCfg || boundColor == null ||
                (boundOffsetX | boundOffsetY) != 0)
                return;

            int scX0 = Math.Clamp(currentCfg.ScissorX0, 0, 2047);
            int scY0 = Math.Clamp(currentCfg.ScissorY0, 0, 2047);
            int scX1 = Math.Clamp(currentCfg.ScissorX1 + 1, 1, 2048);
            int scY1 = Math.Clamp(currentCfg.ScissorY1 + 1, 1, 2048);
            // The render area is the intersection of the color and depth attachments.
            // A resident color image can already cover the draw while its ZBUF view was
            // created at the one-page provisional extent (a Z buffer at another base);
            // sizing against color alone left the draw clipped to the depth image's
            // first rows (Splinter Cell PT's night-vision noise pass: 32 of 448 rows).
            bool depthAttached = !boundDepthDetached && boundDepth != null;
            int extentW = depthAttached ? Math.Min(boundColor.Width, boundDepth.Width) : boundColor.Width;
            int extentH = depthAttached ? Math.Min(boundColor.Height, boundDepth.Height) : boundColor.Height;
            if (scX1 <= extentW && scY1 <= extentH)
                return;

            int width = extentW;
            int height = extentH;
            for (int i = 0; i < count; i++)
            {
                ref PS2Vulkan.VkPendingPrim prim = ref primitives[i];
                int minX = prim.C.FixedX, maxX = prim.C.FixedX;
                int minY = prim.C.FixedY, maxY = prim.C.FixedY;
                // Continuations already have their preceding strip/fan vertices
                // retained in the renderer; only C is initialized in those slots.
                if (prim.Kind <= 3 || prim.First)
                {
                    int x = prim.A.FixedX, y = prim.A.FixedY;
                    if (x < minX) minX = x; if (x > maxX) maxX = x;
                    if (y < minY) minY = y; if (y > maxY) maxY = y;
                    if (prim.Kind != 0)
                    {
                        x = prim.B.FixedX; y = prim.B.FixedY;
                        if (x < minX) minX = x; if (x > maxX) maxX = x;
                        if (y < minY) minY = y; if (y > maxY) maxY = y;
                    }
                }
                int x0 = (minX + 15) >> 4, x1 = (maxX + 15) >> 4;
                int y0 = (minY + 15) >> 4, y1 = (maxY + 15) >> 4;
                if (x1 == x0) x1++;
                if (y1 == y0) y1++;
                if (x0 < scX0) x0 = scX0;
                if (y0 < scY0) y0 = scY0;
                if (x1 > scX1) x1 = scX1;
                if (y1 > scY1) y1 = scY1;
                if (x1 <= x0 || y1 <= y0)
                    continue;
                if (x1 > width) width = x1;
                if (y1 > height) height = y1;
            }

            if (width > extentW || height > extentH)
            {
                // Never request less than the resident color extent: a smaller request
                // is the trim-overhang signal in SetRenderTarget.
                width = Math.Max(width, boundColor.Width);
                height = Math.Max(height, boundColor.Height);
                VkDrawConfig target = requestedTarget;
                SetRenderTarget(target.FrameKey, width, height,
                    target.ZKey, target.Fbw, target.FramePsm, target.ZPsm,
                    requestedDrawWidth, requestedDrawHeight, requestedDepthFree);
            }
        }

        // One compiled body per primitive kind, each inlining its own Add*Gs path, called
        // from VkPrimitiveBatch.Execute. Inlining all six into the batch loop made one ~21 KB
        // method whose speed depended on the JIT's profile data at the time it was compiled
        // (live: 71 or ~170 ns per primitive, run to run).
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void ExecPoint(ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p) => AddPointGs(in p.A, false);
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void ExecLine(ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p) => AddLineGs(in p.A, in p.B, false);
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void ExecTriangle(ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p) => AddTriangleGs(in p.A, in p.B, in p.C, false);
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void ExecSprite(ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p) => AddSpriteGs(in p.A, in p.B, false);
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void ExecStrip(ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p) => AddIndexedStripTriangleGs(in p.A, in p.B, in p.C, p.Odd, p.First);
        [MethodImpl(MethodImplOptions.NoInlining)]
        internal void ExecFan(ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p) => AddIndexedFanTriangleGs(in p.A, in p.B, in p.C, p.First);

        // The draw state lets continuation runs through at all (checked again by each run).
        internal bool ContinuationRunsPossible =>
            hasCfg && !cachedTexHazardPossible && currentCfg.Gouraud && !currentCfg.Aa1Enabled;

        // A run of indexed strip triangles, restarts included: what AddIndexedStripTriangleGs
        // does one at a time, with what it re-checks per triangle settled once. A GS vertex
        // goes to the ring as three vector stores, and the batch bounds and the primitive
        // spans are vector min/max: each scalar compare there is a branch on where a vertex
        // happens to fall, which nothing predicts.
        // GSVertex: FixedX 8, FixedY 12, Z 16, Color 20, Fog 24, S 28, T 32, Q 36, U 40, V 44.
        // VkHwVertex: X 0, Y 4, Z 8, Rgba 12, S 16, T 20, Q 24, U 28, V 32, Fog 36, Bary 40.
        private int AddIndexedStripRun(PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim* items, int start, int end)
        {
            if (!hasCfg || cachedTexHazardPossible || !currentCfg.Gouraud || currentCfg.Aa1Enabled ||
                batchTopology != VkPrimitiveTopology.TriangleList || !batchIndexed || batchCount == 0 ||
                !batchBoundsValid || (!items[start].First && !stripIndexCarryValid))
                return 0;
            int n = 0, newVertices = 0;
            while (start + n < end && items[start + n].Kind == 4)
            {
                int add = items[start + n].First ? 3 : 1;
                // Room for this triangle's restart-sized form, as the single path keeps.
                if (batchCount + newVertices + 3 > MaxBatchVertices)
                    break;
                newVertices += add;
                n++;
            }
            if (n <= 0 ||
                !vertexRing.CanAllocate((newVertices + 2) * sizeof(VkHwVertex), 4) ||
                !indexRing.CanAllocate(n * 3 * sizeof(uint), 4) ||
                vertexRing.NextOffset(4) != batchVertexOffset + (ulong)(batchCount * sizeof(VkHwVertex)) ||
                (batchIndexCount != 0 &&
                 indexRing.NextOffset(4) != batchIndexOffset + (ulong)(batchIndexCount * sizeof(uint))))
                return 0;
            if (!vertexRing.Allocate(newVertices * sizeof(VkHwVertex), 4, out _, out byte* vertexPtr) ||
                !indexRing.Allocate(n * 3 * sizeof(uint), 4, out ulong indexOffset, out byte* indexPtr))
                return 0;
            if (batchIndexCount == 0)
                batchIndexOffset = indexOffset;
            fanIndexCarryValid = false;

            byte* dst = vertexPtr;
            uint* tri = (uint*)indexPtr;
            int vertexIndex = batchCount, indexCount = batchIndexCount;
            uint ia = stripIndexA, ib = stripIndexB;

            // Everything fixed for the run.
            Vector128<int> offset = Vector128.Create(boundOffsetX << 4, boundOffsetY << 4, 0, 0);
            bool stq = !currentCfg.UseUV && currentCfg.TextureEnabled;
            Vector128<float> stScale = Vector128.Create(
                (float)(16 << (int)((currentCfg.Tex0 >> 26) & 0xFUL)),
                (float)(16 << (int)((currentCfg.Tex0 >> 30) & 0xFUL)), 0f, 0f);
            bool spans = cachedTrackPrimitiveSpans;
            bool spanUv = cachedSpanUvNeeded;
            bool tiles = cachedNeedsFeedback || cachedBlendNeedsLowVertexAlpha ||
                currentDrawAnalysis.ClampAfter == 3u ||
                (currentDrawAnalysis.TwoPassAfail && !currentDrawAnalysis.SkipPass1);

            // x, y, u, v of the batch bounds; Z and "any alpha above 0x80" beside them.
            Vector128<int> boundMin = Vector128.Create(batchMinX, batchMinY, batchMinU, batchMinV);
            Vector128<int> boundMax = Vector128.Create(batchMaxX, batchMaxY, batchMaxU, batchMaxV);
            // Z, vertex alpha.
            Vector128<uint> zMin = Vector128.Create(batchMinZ, batchAlphaMin, 0u, 0u);
            Vector128<uint> zMax = Vector128.Create(batchMaxZ, batchAlphaMax, 0u, 0u);
            uint alphaOver = 0;
            bool stqUnbounded = false;

            // The window, as bound-target x, y, and raw u, v.
            Vector128<int> wa = Vector128.Create(stripWindowA.X, stripWindowA.Y, (int)stripWindowA.U, (int)stripWindowA.V) + offset;
            Vector128<int> wb = Vector128.Create(stripWindowB.X, stripWindowB.Y, (int)stripWindowB.U, (int)stripWindowB.V) + offset;
            GSVertex* windowA = null, windowB = null;

            for (int k = 0; k < n; k++)
            {
                PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim* p = items + start + k;
                // The record eight ahead: the emulation thread wrote it on its own core.
                byte* ahead = (byte*)(p + 8);
                System.Runtime.Intrinsics.X86.Sse.Prefetch0(ahead);
                System.Runtime.Intrinsics.X86.Sse.Prefetch0(ahead + 64);
                System.Runtime.Intrinsics.X86.Sse.Prefetch0(ahead + 128);
                bool restart = p->First;
                int vertices = restart ? 3 : 1;
                GSVertex* c = &p->C;
                Vector128<int> wc = default;
                for (int w = 3 - vertices; w < 3; w++)
                {
                    GSVertex* v = w == 0 ? &p->A : w == 1 ? &p->B : c;
                    byte* raw = (byte*)v;
                    Vector128<int> front = Sse2.LoadVector128((int*)(raw + 8));   // x, y, z, colour
                    Vector128<int> tail = Sse2.LoadVector128((int*)(raw + 28));   // s, t, q, u
                    Sse2.Store((int*)dst, front);
                    Sse2.Store((int*)(dst + 16), tail);
                    int rawU = tail.GetElement(3);
                    int rawV = v->V;
                    Sse2.Store((int*)(dst + 32), Vector128.Create(rawV, (int)v->Fog, 0, 0));
                    *(int*)(dst + 48) = 0;
                    dst += sizeof(VkHwVertex);

                    uint colour = (uint)front.GetElement(3);
                    alphaOver |= 0x80u - (colour >> 24);
                    Vector128<uint> z = Vector128.Create((uint)front.GetElement(2), colour >> 24, 0u, 0u);
                    zMin = Sse41.Min(zMin, z);
                    zMax = Sse41.Max(zMax, z);

                    Vector128<int> position = Sse2.UnpackLow(front.AsInt64(), Vector128<long>.Zero).AsInt32() + offset;
                    Vector128<int> texel;
                    if (stq)
                    {
                        float q = v->Q;
                        Vector128<float> uv = Vector128.Create(v->S, v->T, 0f, 0f) / Vector128.Create(q) * stScale;
                        int inside = Sse.MoveMask(Sse.CompareGreaterThan(uv, Vector128.Create(-16777216f))) &
                            Sse.MoveMask(Sse.CompareLessThan(uv, Vector128.Create(16777216f)));
                        if (q > 0f && (inside & 3) == 3)
                            texel = Sse2.ConvertToVector128Int32WithTruncation(Sse41.Floor(uv));
                        else
                        {
                            stqUnbounded = true;
                            texel = Vector128<int>.Zero;
                        }
                    }
                    else
                        texel = Vector128.Create(rawU, rawV, 0, 0);
                    Vector128<int> tracked = Sse2.UnpackLow(position.AsInt64(), texel.AsInt64()).AsInt32();
                    boundMin = Sse41.Min(boundMin, tracked);
                    boundMax = Sse41.Max(boundMax, tracked);
                    wc = Vector128.Create(position.GetElement(0), position.GetElement(1), rawU, rawV);

                    if (restart && w == 0) wa = wc;
                    else if (restart && w == 1) wb = wc;
                }

                uint ic;
                if (restart)
                {
                    uint baseIndex = (uint)vertexIndex;
                    ia = baseIndex;
                    ib = baseIndex + 1;
                    ic = baseIndex + 2;
                    windowA = &p->A;
                    windowB = &p->B;
                }
                else
                    ic = (uint)vertexIndex;
                vertexIndex += vertices;

                uint i0 = ia, i1 = ib;
                if (p->Odd) { i0 = ib; i1 = ia; }
                tri[0] = i0;
                tri[1] = i1;
                tri[2] = ic;
                tri += 3;
                int primitiveFirst = indexCount;
                indexCount += 3;

                if (spans)
                {
                    if (batchPrimitiveCount < batchPrimitiveSpans.Length)
                    {
                        Vector128<int> lo = Sse41.Min(Sse41.Min(wa, wb), wc);
                        Vector128<int> hi = Sse41.Max(Sse41.Max(wa, wb), wc);
                        Vector128<int> topLeft = Vector128.Min(Vector128.Max(Sse2.ShiftRightArithmetic(lo, 4), Vector128<int>.Zero),
                            Vector128.Create(4095));
                        Vector128<int> bottomRight = Vector128.Min(Vector128.Max(
                            Sse2.ShiftRightArithmetic(hi + Vector128.Create(15), 4) + Vector128.Create(1),
                            topLeft + Vector128.Create(1)), Vector128.Create(4096));
                        int x0 = topLeft.GetElement(0), y0 = topLeft.GetElement(1);
                        int x1 = bottomRight.GetElement(0), y1 = bottomRight.GetElement(1);

                        ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[batchPrimitiveCount++];
                        span.First = primitiveFirst; span.Count = 3;
                        span.X0 = x0; span.Y0 = y0; span.X1 = x1; span.Y1 = y1;
                        span.RawX0 = wa.GetElement(0); span.RawY0 = wa.GetElement(1);
                        span.RawX1 = wb.GetElement(0); span.RawY1 = wb.GetElement(1);
                        span.RawX2 = wc.GetElement(0); span.RawY2 = wc.GetElement(1);
                        if (spanUv)
                        {
                            uint u0 = (uint)wa.GetElement(2), v0 = (uint)wa.GetElement(3);
                            uint u1 = (uint)wb.GetElement(2), v1 = (uint)wb.GetElement(3);
                            uint u2 = (uint)wc.GetElement(2), v2 = (uint)wc.GetElement(3);
                            span.RawU0 = u0; span.RawV0 = v0; span.RawU1 = u1; span.RawV1 = v1;
                            span.RawU2 = u2; span.RawV2 = v2;
                            span.RawMinU = Math.Min(Math.Min(u0, u1), u2); span.RawMinV = Math.Min(Math.Min(v0, v1), v2);
                            span.RawMaxU = Math.Max(Math.Max(u0, u1), u2); span.RawMaxV = Math.Max(Math.Max(v0, v1), v2);
                        }
                        if (tiles)
                            MarkPrimitiveTiles(x0, y0, x1, y1);
                    }
                    else
                        batchPrimitiveOverlap = true;
                }

                // The window moves on. The carry's two indices are its two newest vertices.
                ia = ib;
                ib = ic;
                wa = wb;
                wb = wc;
                windowA = windowB;
                windowB = c;
            }

            batchCount = vertexIndex;
            batchIndexCount = indexCount;
            stripIndexA = ia;
            stripIndexB = ib;
            stripIndexCarryValid = true;
            batchMinX = boundMin.GetElement(0); batchMinY = boundMin.GetElement(1);
            batchMinU = boundMin.GetElement(2); batchMinV = boundMin.GetElement(3);
            batchMaxX = boundMax.GetElement(0); batchMaxY = boundMax.GetElement(1);
            batchMaxU = boundMax.GetElement(2); batchMaxV = boundMax.GetElement(3);
            batchMinZ = zMin.ToScalar();
            batchMaxZ = zMax.ToScalar();
            batchAlphaMin = zMin.GetElement(1);
            batchAlphaMax = zMax.GetElement(1);
            if ((int)alphaOver < 0)
                batchHasHighSourceAlpha = true;
            if (stqUnbounded)
                batchStqUnbounded = true;
            // Past the run the window is read as vertices. A one-triangle run with no restart
            // moved only by one: its older vertex is the window's own.
            if (windowA != null)
                stripWindowA = ConvertGsVertex(in *windowA);
            else
                stripWindowA = stripWindowB;
            stripWindowB = ConvertGsVertex(in *windowB);
            return n;
        }

        internal int AddIndexedContinuationRun(PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim* items, int start, int end)
        {
            byte kind = items[start].Kind;
            bool strip = kind == 4;
            if (strip)
                return AddIndexedStripRun(items, start, end);
            if (!hasCfg || cachedTexHazardPossible || !currentCfg.Gouraud || currentCfg.Aa1Enabled ||
                batchTopology != VkPrimitiveTopology.TriangleList || !batchIndexed || batchCount == 0 ||
                (strip ? !stripIndexCarryValid : !fanIndexCarryValid))
                return 0;
            int n = 0;
            while (start + n < end && items[start + n].Kind == kind && !items[start + n].First)
                n++;
            // Per triangle: batchCount + 3 <= MaxBatchVertices, 3 vertices and 3 indices of
            // ring room -- for the last of n: batchCount + n + 2, (n + 2) vertices, n * 3 indices.
            if (batchCount + n + 2 > MaxBatchVertices)
                n = MaxBatchVertices - 2 - batchCount;
            if (n <= 0 ||
                !vertexRing.CanAllocate((n + 2) * sizeof(VkHwVertex), 4) ||
                !indexRing.CanAllocate(n * 3 * sizeof(uint), 4) ||
                vertexRing.NextOffset(4) != batchVertexOffset + (ulong)(batchCount * sizeof(VkHwVertex)) ||
                (batchIndexCount != 0 &&
                 indexRing.NextOffset(4) != batchIndexOffset + (ulong)(batchIndexCount * sizeof(uint))))
                return 0;
            if (!vertexRing.Allocate(n * sizeof(VkHwVertex), 4, out _, out byte* vertexPtr) ||
                !indexRing.Allocate(n * 3 * sizeof(uint), 4, out ulong indexOffset, out byte* indexPtr))
                return 0;
            if (batchIndexCount == 0)
                batchIndexOffset = indexOffset;
            VkHwVertex* dst = (VkHwVertex*)vertexPtr;
            uint* idx = (uint*)indexPtr;
            if (strip)
                fanIndexCarryValid = false;
            else
                stripIndexCarryValid = false;

            for (int k = 0; k < n; k++)
            {
                ref PX86.PS2Emulator.GS.PS2Vulkan.VkPendingPrim p = ref items[start + k];
                // ConvertGsVertex into a local; the ring is mapped GPU memory (write-combined:
                // never read back from it) and only receives the finished vertex.
                VkHwVertex vertex = ConvertGsVertex(in p.C);
                VkHwVertex* vc = &vertex;
                dst[k] = vertex;
                TrackBatchVertex(in *vc);
                uint newIndex = (uint)batchCount;
                int primitiveFirst = batchIndexCount;
                uint* tri = idx + k * 3;
                if (strip)
                {
                    VkHwVertex va = stripWindowA;
                    VkHwVertex vb = stripWindowB;
                    stripWindowA = vb;
                    stripWindowB = *vc;
                    uint ia = stripIndexA, ib = stripIndexB;
                    stripIndexA = ib;
                    stripIndexB = newIndex;
                    if (p.Odd) { tri[0] = ib; tri[1] = ia; }
                    else { tri[0] = ia; tri[1] = ib; }
                    tri[2] = newIndex;
                    batchCount++;
                    batchIndexCount += 3;
                    RecordBatchPrimitive(primitiveFirst, 3, in va, in vb, in *vc, 3);
                }
                else
                {
                    VkHwVertex va = fanWindowCenter;
                    VkHwVertex vb = fanWindowTail;
                    fanWindowTail = *vc;
                    tri[0] = fanCenterIndex;
                    tri[1] = fanTailIndex;
                    tri[2] = newIndex;
                    fanTailIndex = newIndex;
                    batchCount++;
                    batchIndexCount += 3;
                    RecordBatchPrimitive(primitiveFirst, 3, in va, in vb, in *vc, 3);
                }
            }
            return n;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddIndexedFanTriangleGs(in GSVertex center, in GSVertex tail, in GSVertex c, bool first)
        {
            if (first)
            {
                fanWindowCenter = ConvertGsVertex(in center);
                fanWindowTail = ConvertGsVertex(in tail);
            }
            VkHwVertex va = fanWindowCenter;
            VkHwVertex vb = fanWindowTail;
            VkHwVertex vc = ConvertGsVertex(in c);
            fanWindowTail = vc;

            FlushTextureReadAfterWriteHazardIfNeeded();
            if (!currentCfg.Gouraud || currentCfg.Aa1Enabled)
            {
                AddTrianglePrepared(in va, in vb, in vc);
                return;
            }

            SetBatchTopology(VkPrimitiveTopology.TriangleList);
            SetIndexedBatchMode(true);
            stripIndexCarryValid = false;

            PrepareIndexedContinuationAppend(3, 3);

            // The indices written below assume the new vertex and index memory follow the
            // batch directly. Anything else allocated from these rings in between -- the
            // unused tail of a primitive-run reservation is the known one -- breaks that,
            // and the draw would then fetch indices and vertices nobody wrote: out of range
            // on the GPU, a device lost. Settle it the way AllocateIndexedAppend does, by
            // drawing what is there and starting again (the carry goes with the flush).
            if (batchCount != 0 &&
                (vertexRing.NextOffset(4) != batchVertexOffset + (ulong)(batchCount * sizeof(VkHwVertex)) ||
                 (batchIndexCount != 0 &&
                  indexRing.NextOffset(4) != batchIndexOffset + (ulong)(batchIndexCount * sizeof(uint)))))
                Flush();

            // As with strips, a capacity/ring boundary destroys indices from the old
            // batch.  Decide whether to restart only after that boundary is settled.
            bool restart = first || !fanIndexCarryValid;
            // PrepareIndexedContinuationAppend reserved room for the restart-sized form in
            // the batch and in both rings, so what is left is the two bump allocations.
            if (batchCount == 0)
                CaptureBatchEnvironment();
            if (!vertexRing.Allocate((restart ? 3 : 1) * sizeof(VkHwVertex), 4, out ulong vertexOffset, out byte* vertexPtr) ||
                !indexRing.Allocate(3 * sizeof(uint), 4, out ulong indexOffset, out byte* indexPtr))
            {
                fanIndexCarryValid = false;
                return;
            }
            if (batchCount == 0)
                batchVertexOffset = vertexOffset;
            if (batchIndexCount == 0)
                batchIndexOffset = indexOffset;
            VkHwVertex* v = (VkHwVertex*)vertexPtr;
            uint* idx = (uint*)indexPtr;

            uint centerIndex, tailIndex, newIndex;
            if (restart)
            {
                uint baseIndex = (uint)batchCount;
                v[0] = va; v[1] = vb; v[2] = vc;
                TrackBatchVertex(in va); TrackBatchVertex(in vb); TrackBatchVertex(in vc);
                centerIndex = baseIndex;
                tailIndex = baseIndex + 1;
                newIndex = baseIndex + 2;
                fanCenterIndex = centerIndex;
                fanTailIndex = newIndex;
                fanIndexCarryValid = true;
                batchCount += 3;
            }
            else
            {
                newIndex = (uint)batchCount;
                v[0] = vc;
                TrackBatchVertex(in vc);
                centerIndex = fanCenterIndex;
                tailIndex = fanTailIndex;
                fanTailIndex = newIndex;
                batchCount++;
            }

            int primitiveFirst = batchIndexCount;
            idx[0] = centerIndex;
            idx[1] = tailIndex;
            idx[2] = newIndex;
            batchIndexCount += 3;
            RecordBatchPrimitive(primitiveFirst, 3, in va, in vb, in vc, 3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void FinishPrimitiveRunReservation()
        {
            if (reservedVertexPtr == null || reservedVertexBytes == 0)
                return;

            int usedBytes = reservedVertexUsed * sizeof(VkHwVertex);
            vertexRing.TryShrinkLastAllocation(reservedVertexOffset, reservedVertexBytes, usedBytes);
            reservedVertexPtr = null;
            reservedVertexCapacity = 0;
            reservedVertexUsed = 0;
            reservedVertexOffset = 0;
            reservedVertexBytes = 0;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool PreparePrimitiveRun(uint primType, int reserveVertices)
        {
            FinishPrimitiveRunReservation();
            SetBatchTopology(primType switch
            {
                0 => VkPrimitiveTopology.PointList,
                1 or 2 => VkPrimitiveTopology.LineList,
                _ => VkPrimitiveTopology.TriangleList
            });
            // Strip/fan and sprite expansion are indexed. Select the batch mode before
            // reserving mapped vertex memory so a mode-transition flush can never
            // invalidate a freshly reserved pointer.
            SetIndexedBatchMode(primType is 4u or 5u or 6u);

            // Zero means the topology path allocates exact vertices/indices itself
            // (triangle strips/fans). Do not reserve a fake mapped vertex range.
            if (reserveVertices == 0)
            {
                reservedVertexPtr = null;
                reservedVertexCapacity = 0;
                reservedVertexUsed = 0;
                return false;
            }

            if (reserveVertices < 0 || reserveVertices > MaxBatchVertices)
                return false;

            if (batchCount + reserveVertices > MaxBatchVertices)
                Flush();

            int bytes = reserveVertices * sizeof(VkHwVertex);
            int reserveIndices = primType == 6u ? (reserveVertices / 4) * 6 : 0;
            int indexBytes = reserveIndices * sizeof(uint);

            if (!vertexRing.CanAllocate(bytes, 4) ||
                (indexBytes != 0 && !indexRing.CanAllocate(indexBytes, 4)))
            {
                if (batchCount != 0 || batchIndexCount != 0)
                    Flush();
                RolloverSubmit();
            }

            if (batchCount == 0)
                CaptureBatchEnvironment();

            if (!vertexRing.Allocate(bytes, 4, out ulong offset, out byte* ptr))
                return false;
            if (indexBytes != 0 && !indexRing.CanAllocate(indexBytes, 4))
                return false;

            if (batchCount == 0)
            {
                batchVertexOffset = offset;
            }
            else
            {
                ulong expected = batchVertexOffset + (ulong)(batchCount * sizeof(VkHwVertex));
                if (offset != expected)
                {
                    // Previous run over-reserved and left a tail gap. Submit the old
                    // contiguous draw once, then begin this run at its reserved range.
                    Flush();
                    CaptureBatchEnvironment();
                    batchVertexOffset = offset;
                }
            }

            reservedVertexPtr = (VkHwVertex*)ptr;
            reservedVertexCapacity = reserveVertices;
            reservedVertexUsed = 0;
            reservedVertexOffset = offset;
            reservedVertexBytes = bytes;
            return true;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static VkHwVertex ConvertGsVertex(in GSVertex v) => new VkHwVertex
        {
            X = v.FixedX, Y = v.FixedY, Z = v.Z, Rgba = v.Color,
            S = v.S, T = v.T, Q = v.Q,
            U = unchecked((uint)v.U), V = unchecked((uint)v.V), Fog = v.Fog,
        };

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddPointGs(in GSVertex v) => AddPointPrepared(ConvertGsVertex(in v));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddPointGs(in GSVertex v, bool reserved)
        {
            VkHwVertex vv = ConvertGsVertex(in v);
            if (reserved) AddPointReserved(in vv);
            else AddPointPrepared(in vv);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddLineGs(in GSVertex a, in GSVertex b) =>
            AddLinePrepared(ConvertGsVertex(in a), ConvertGsVertex(in b));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddLineGs(in GSVertex a, in GSVertex b, bool reserved)
        {
            VkHwVertex va = ConvertGsVertex(in a);
            VkHwVertex vb = ConvertGsVertex(in b);
            if (reserved) AddLineReserved(in va, in vb);
            else AddLinePrepared(in va, in vb);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddTriangleGs(in GSVertex a, in GSVertex b, in GSVertex c) =>
            AddTrianglePrepared(ConvertGsVertex(in a), ConvertGsVertex(in b), ConvertGsVertex(in c));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddTriangleGs(in GSVertex a, in GSVertex b, in GSVertex c, bool reserved)
        {
            VkHwVertex va = ConvertGsVertex(in a);
            VkHwVertex vb = ConvertGsVertex(in b);
            VkHwVertex vc = ConvertGsVertex(in c);
            if (reserved) AddTriangleReserved(in va, in vb, in vc);
            else AddTrianglePrepared(in va, in vb, in vc);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSpriteGs(in GSVertex a, in GSVertex b) =>
            AddSpritePrepared(ConvertGsVertex(in a), ConvertGsVertex(in b));

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSpriteGs(in GSVertex a, in GSVertex b, bool reserved)
        {
            VkHwVertex va = ConvertGsVertex(in a);
            VkHwVertex vb = ConvertGsVertex(in b);
            if (reserved) AddSpriteReserved(in va, in vb);
            else AddSpritePrepared(in va, in vb);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddPointPrepared(in VkHwVertex v)
        {
            FlushTextureReadAfterWriteHazardIfNeeded();
            SetIndexedBatchMode(false);
            VkHwVertex* dst = AllocateBatchVertices(1);
            if (dst == null) return;
            dst[0] = v;
            TrackBatchVertex(in v);
            batchCount++;
            RecordBatchPrimitive(batchCount - 1, 1, in v, in v, in v, 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddLinePrepared(in VkHwVertex a, in VkHwVertex b)
        {
            FlushTextureReadAfterWriteHazardIfNeeded();
            SetIndexedBatchMode(false);
            VkHwVertex a2 = a;
            if (!currentCfg.Gouraud) a2.Rgba = b.Rgba;

            VkHwVertex* dst = AllocateBatchVertices(2);
            if (dst == null) return;
            dst[0] = a2;
            dst[1] = b;
            TrackBatchVertex(in a2);
            TrackBatchVertex(in b);
            batchCount += 2;
            RecordBatchPrimitive(batchCount - 2, 2, in a2, in b, in b, 2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddTrianglePrepared(in VkHwVertex a, in VkHwVertex b, in VkHwVertex c)
        {
            FlushTextureReadAfterWriteHazardIfNeeded();
            SetIndexedBatchMode(false);
            VkHwVertex a2 = a, b2 = b, c2 = c;
            if (!currentCfg.Gouraud)
            {
                a2.Rgba = c.Rgba;
                b2.Rgba = c.Rgba;
            }
            if (currentCfg.Aa1Enabled && currentCfg.PrimClass == 2u)
            {
                a2.BaryX = 1.0f; a2.BaryY = 0.0f; a2.BaryZ = 0.0f;
                b2.BaryX = 0.0f; b2.BaryY = 1.0f; b2.BaryZ = 0.0f;
                c2.BaryX = 0.0f; c2.BaryY = 0.0f; c2.BaryZ = 1.0f;
            }

            VkHwVertex* dst = AllocateBatchVertices(3);
            if (dst == null) return;
            dst[0] = a2;
            dst[1] = b2;
            dst[2] = c2;
            TrackBatchVertex(in a2);
            TrackBatchVertex(in b2);
            TrackBatchVertex(in c2);
            batchCount += 3;
            RecordBatchPrimitive(batchCount - 3, 3, in a2, in b2, in c2, 3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSpritePrepared(in VkHwVertex a, in VkHwVertex b)
        {
            FlushTextureReadAfterWriteHazardIfNeeded((int)Math.Min(a.U, b.U), (int)Math.Max(a.U, b.U),
                (int)Math.Min(a.V, b.V), (int)Math.Max(a.V, b.V));
            SetIndexedBatchMode(true);
            int x0 = Math.Min(a.X, b.X), x1 = Math.Max(a.X, b.X);
            int y0 = Math.Min(a.Y, b.Y), y1 = Math.Max(a.Y, b.Y);
            uint u0 = a.X <= b.X ? a.U : b.U, u1 = a.X <= b.X ? b.U : a.U;
            uint v0 = a.Y <= b.Y ? a.V : b.V, v1 = a.Y <= b.Y ? b.V : a.V;
            float s0 = a.X <= b.X ? a.S : b.S, s1 = a.X <= b.X ? b.S : a.S;
            float t0 = a.Y <= b.Y ? a.T : b.T, t1 = a.Y <= b.Y ? b.T : a.T;

            VkHwVertex tl = b; tl.X = x0; tl.Y = y0; tl.U = u0; tl.V = v0; tl.S = s0; tl.T = t0;
            VkHwVertex tr = b; tr.X = x1; tr.Y = y0; tr.U = u1; tr.V = v0; tr.S = s1; tr.T = t0;
            VkHwVertex bl = b; bl.X = x0; bl.Y = y1; bl.U = u0; bl.V = v1; bl.S = s0; bl.T = t1;
            VkHwVertex br = b; br.X = x1; br.Y = y1; br.U = u1; br.V = v1; br.S = s1; br.T = t1;
            // Each corner's GS position: above scale 1 the vertex stage snaps the corners to
            // the native pixels the sprite covers, and the fragment stage rebuilds the
            // sprite's texture mapping from these. The fragment stage measures from
            // gl_FragCoord, i.e. in bound-target pixels, while X/Y stay draw-local (the
            // viewport carries a container/mapped-page offset): give the corners the same
            // origin. Without it a draw at a nonzero page offset sampled its texture
            // shifted by that offset (Tekken 5's per-page glow passes at HD clamped to the
            // scratch page's edge column/row: smeared bands, glow shifted left).
            float gx0 = x0 * (1f / 16f) + boundOffsetX, gx1 = x1 * (1f / 16f) + boundOffsetX;
            float gy0 = y0 * (1f / 16f) + boundOffsetY, gy1 = y1 * (1f / 16f) + boundOffsetY;
            tl.BaryX = gx0; tl.BaryY = gy0; tr.BaryX = gx1; tr.BaryY = gy0;
            bl.BaryX = gx0; bl.BaryY = gy1; br.BaryX = gx1; br.BaryY = gy1;

            if (!AllocateIndexedAppend(4, 6, out VkHwVertex* dst, out uint* idx))
                return;

            uint baseIndex = (uint)batchCount;
            int primitiveFirst = batchIndexCount;
            dst[0] = tl; dst[1] = tr; dst[2] = bl; dst[3] = br;
            idx[0] = baseIndex;
            idx[1] = baseIndex + 1u;
            idx[2] = baseIndex + 2u;
            idx[3] = baseIndex + 1u;
            idx[4] = baseIndex + 3u;
            idx[5] = baseIndex + 2u;

            TrackBatchVertex(in tl); TrackBatchVertex(in tr);
            TrackBatchVertex(in bl); TrackBatchVertex(in br);
            batchCount += 4;
            batchIndexCount += 6;
            RecordBatchPrimitive(primitiveFirst, 6, in a, in b, in b, 2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddPointReserved(in VkHwVertex v)
        {
            if (reservedVertexUsed + 1 > reservedVertexCapacity) { FinishPrimitiveRunReservation(); AddPointPrepared(in v); return; }
            reservedVertexPtr[reservedVertexUsed++] = v;
            TrackBatchVertex(in v);
            batchCount++;
            RecordBatchPrimitive(batchCount - 1, 1, in v, in v, in v, 1);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddLineReserved(in VkHwVertex a, in VkHwVertex b)
        {
            if (reservedVertexUsed + 2 > reservedVertexCapacity) { FinishPrimitiveRunReservation(); AddLinePrepared(in a, in b); return; }
            VkHwVertex a2 = a;
            if (!currentCfg.Gouraud) a2.Rgba = b.Rgba;
            VkHwVertex* dst = reservedVertexPtr + reservedVertexUsed;
            dst[0] = a2;
            dst[1] = b;
            reservedVertexUsed += 2;
            TrackBatchVertex(in a2);
            TrackBatchVertex(in b);
            batchCount += 2;
            RecordBatchPrimitive(batchCount - 2, 2, in a2, in b, in b, 2);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddTriangleReserved(in VkHwVertex a, in VkHwVertex b, in VkHwVertex c)
        {
            if (reservedVertexUsed + 3 > reservedVertexCapacity) { FinishPrimitiveRunReservation(); AddTrianglePrepared(in a, in b, in c); return; }
            VkHwVertex a2 = a, b2 = b, c2 = c;
            if (!currentCfg.Gouraud)
            {
                a2.Rgba = c.Rgba;
                b2.Rgba = c.Rgba;
            }
            if (currentCfg.Aa1Enabled && currentCfg.PrimClass == 2u)
            {
                a2.BaryX = 1.0f; a2.BaryY = 0.0f; a2.BaryZ = 0.0f;
                b2.BaryX = 0.0f; b2.BaryY = 1.0f; b2.BaryZ = 0.0f;
                c2.BaryX = 0.0f; c2.BaryY = 0.0f; c2.BaryZ = 1.0f;
            }
            VkHwVertex* dst = reservedVertexPtr + reservedVertexUsed;
            dst[0] = a2;
            dst[1] = b2;
            dst[2] = c2;
            reservedVertexUsed += 3;
            TrackBatchVertex(in a2);
            TrackBatchVertex(in b2);
            TrackBatchVertex(in c2);
            batchCount += 3;
            RecordBatchPrimitive(batchCount - 3, 3, in a2, in b2, in c2, 3);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public void AddSpriteReserved(in VkHwVertex a, in VkHwVertex b)
        {
            if (reservedVertexUsed + 4 > reservedVertexCapacity) { FinishPrimitiveRunReservation(); AddSpritePrepared(in a, in b); return; }
            SetIndexedBatchMode(true);

            int x0 = Math.Min(a.X, b.X), x1 = Math.Max(a.X, b.X);
            int y0 = Math.Min(a.Y, b.Y), y1 = Math.Max(a.Y, b.Y);
            uint u0 = a.X <= b.X ? a.U : b.U, u1 = a.X <= b.X ? b.U : a.U;
            uint v0 = a.Y <= b.Y ? a.V : b.V, v1 = a.Y <= b.Y ? b.V : a.V;
            float s0 = a.X <= b.X ? a.S : b.S, s1 = a.X <= b.X ? b.S : a.S;
            float t0 = a.Y <= b.Y ? a.T : b.T, t1 = a.Y <= b.Y ? b.T : a.T;

            VkHwVertex tl = b; tl.X = x0; tl.Y = y0; tl.U = u0; tl.V = v0; tl.S = s0; tl.T = t0;
            VkHwVertex tr = b; tr.X = x1; tr.Y = y0; tr.U = u1; tr.V = v0; tr.S = s1; tr.T = t0;
            VkHwVertex bl = b; bl.X = x0; bl.Y = y1; bl.U = u0; bl.V = v1; bl.S = s0; bl.T = t1;
            VkHwVertex br = b; br.X = x1; br.Y = y1; br.U = u1; br.V = v1; br.S = s1; br.T = t1;
            // Each corner's GS position: above scale 1 the vertex stage snaps the corners to
            // the native pixels the sprite covers, and the fragment stage rebuilds the
            // sprite's texture mapping from these. The fragment stage measures from
            // gl_FragCoord, i.e. in bound-target pixels, while X/Y stay draw-local (the
            // viewport carries a container/mapped-page offset): give the corners the same
            // origin. Without it a draw at a nonzero page offset sampled its texture
            // shifted by that offset (Tekken 5's per-page glow passes at HD clamped to the
            // scratch page's edge column/row: smeared bands, glow shifted left).
            float gx0 = x0 * (1f / 16f) + boundOffsetX, gx1 = x1 * (1f / 16f) + boundOffsetX;
            float gy0 = y0 * (1f / 16f) + boundOffsetY, gy1 = y1 * (1f / 16f) + boundOffsetY;
            tl.BaryX = gx0; tl.BaryY = gy0; tr.BaryX = gx1; tr.BaryY = gy0;
            bl.BaryX = gx0; bl.BaryY = gy1; br.BaryX = gx1; br.BaryY = gy1;

            VkHwVertex* dst = reservedVertexPtr + reservedVertexUsed;
            uint baseIndex = (uint)batchCount;
            dst[0] = tl; dst[1] = tr; dst[2] = bl; dst[3] = br;
            reservedVertexUsed += 4;
            TrackBatchVertex(in tl); TrackBatchVertex(in tr);
            TrackBatchVertex(in bl); TrackBatchVertex(in br);
            batchCount += 4;

            uint* idx = AllocateBatchIndicesNoFlush(6);
            if (idx == null) return;
            int primitiveFirst = batchIndexCount;
            idx[0] = baseIndex;
            idx[1] = baseIndex + 1u;
            idx[2] = baseIndex + 2u;
            idx[3] = baseIndex + 1u;
            idx[4] = baseIndex + 3u;
            idx[5] = baseIndex + 2u;
            batchIndexCount += 6;
            RecordBatchPrimitive(primitiveFirst, 6, in a, in b, in b, 2);
        }

        public void AddPoint(in VkHwVertex v)
        {
            SetBatchTopology(VkPrimitiveTopology.PointList);
            AddPointPrepared(in v);
        }

        public void AddLine(in VkHwVertex a, in VkHwVertex b)
        {
            SetBatchTopology(VkPrimitiveTopology.LineList);
            AddLinePrepared(in a, in b);
        }

        public void AddTriangle(in VkHwVertex a, in VkHwVertex b, in VkHwVertex c)
        {
            SetBatchTopology(VkPrimitiveTopology.TriangleList);
            AddTrianglePrepared(in a, in b, in c);
        }

        public void AddSprite(in VkHwVertex a, in VkHwVertex b)
        {
            SetBatchTopology(VkPrimitiveTopology.TriangleList);
            AddSpritePrepared(in a, in b);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ResolveStaticTextureState()
        {
            ulong tex0 = currentCfg.Tex0;
            ulong tex1 = currentCfg.Tex1;
            ulong clamp = currentCfg.Clamp;
            ulong texA = currentCfg.TexA;
            ulong texClut = currentCfg.TexClut;

            ulong textureStateTex0 = tex0 & ~(0x7UL << 61);
            uint texturePsm = (uint)((tex0 >> 20) & 0x3FUL);
            bool textureIndexed = texturePsm == 0x13u || texturePsm == 0x14u ||
                texturePsm == 0x1Bu || texturePsm == 0x24u || texturePsm == 0x2Cu;
            if (!textureIndexed)
                textureStateTex0 &= ~(0x1FFFFFFUL << 37);
            ulong textureStateTexClut = textureIndexed ? texClut : 0UL;
            uint textureMmin = (uint)((tex1 >> 6) & 0x7UL);
            uint textureMxl = (uint)((tex1 >> 2) & 0x7UL);
            ulong textureStateTex1 = tex1;
            if (textureMxl == 0u || textureMmin < 2u || textureMmin > 5u)
                textureStateTex1 &= (1UL << 5) | (0x7UL << 6);

            if (hasCachedTextureState &&
                cachedTex0 == textureStateTex0 && cachedTex1 == textureStateTex1 &&
                cachedClamp == clamp && cachedTexA == texA && cachedTexClut == textureStateTexClut)
                return;

            cachedTex0 = textureStateTex0;
            cachedTex1 = textureStateTex1;
            cachedClamp = clamp;
            cachedTexA = texA;
            cachedTexClut = textureStateTexClut;

            GSState.TextureState tex = GSState.DecodeTex0(tex0);
            cachedTextureState = tex;

            uint wms = (uint)(clamp & 0x3UL);
            uint wmt = (uint)((clamp >> 2) & 0x3UL);
            uint minU = (uint)((clamp >> 4) & 0x3FFUL);
            uint maxU = (uint)((clamp >> 14) & 0x3FFUL);
            uint minV = (uint)((clamp >> 24) & 0x3FFUL);
            uint maxV = (uint)((clamp >> 34) & 0x3FFUL);

            cachedWmsWmt = wms | (wmt << 16);
            cachedMinMaxU = minU | (maxU << 16);
            cachedMinMaxV = minV | (maxV << 16);

            cachedTextureIndexed =
                tex.PSM == 0x13u || tex.PSM == 0x14u || tex.PSM == 0x1Bu ||
                tex.PSM == 0x24u || tex.PSM == 0x2Cu;

            cachedMmag = (uint)((tex1 >> 5) & 1UL);
            cachedMmin = (uint)((tex1 >> 6) & 7UL);

            cachedClutCbw = (uint)(texClut & 0x3FUL) * 64u;
            cachedClutCouCov =
                ((uint)((texClut >> 6) & 0x3FUL) * 16u) |
                ((uint)((texClut >> 12) & 0x3FFUL) << 16);

            cachedTa0 = (uint)(texA & 0xFFUL);
            cachedTa1 = (uint)((texA >> 32) & 0xFFUL);
            cachedAem = (uint)((texA >> 15) & 1UL);
            hasCachedTextureState = true;
        }

        // A render-target view offset is not automatically an equivalent texture view.
        // GS TBP0/FBP are block addresses in a swizzled layout; translating TBP0 to
        // the origin of a block inside a host image only preserves subsequent texels
        // if the entire sampled rectangle keeps the same physical-block mapping.
        // A page-aligned translation does so when the page-row pitch matches (or when
        // neither view leaves its first page row). A sub-page translation only has
        // this guarantee inside the starting block. All other cases must use the
        // GPU VRAM resolve/decode path instead of sampling a different host pixel.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool TargetRegionHasEquivalentBlockLayout(
            VkColorTarget target, uint sourceBaseBytes, uint sourceWidthPixels,
            uint sourcePsm, int sourceX, int sourceY, int width, int height)
        {
            if (width <= 0 || height <= 0)
                return false;

            uint targetBaseBlock = (target.BaseBytes >> 8) & 0x3FFFu;
            uint sourceBaseBlock = (sourceBaseBytes >> 8) & 0x3FFFu;
            uint deltaBlocks = (sourceBaseBlock - targetBaseBlock) & 0x3FFFu;
            (uint pageW, uint pageH) = PagePixelDims(sourcePsm);
            (uint targetPageW, uint targetPageH) = PagePixelDims(target.Psm);
            if (pageW != targetPageW || pageH != targetPageH)
                return false;

            if ((deltaBlocks & 31u) == 0u)
            {
                uint sourcePitchPages = Math.Max(1u, Math.Max(64u, sourceWidthPixels) / pageW);
                uint targetPitchPages = Math.Max(1u, Math.Max(64u, target.Fbw) / targetPageW);
                return sourcePitchPages == targetPitchPages ||
                    (sourceY % (int)pageH == 0 && height <= (int)pageH);
            }

            // Both origins are at the first texel of a GS block. Its intrablock
            // swizzle is identical, but crossing into an adjacent block does not
            // generally preserve the physical-block sequence.
            int blockWidth = pageW == 64u ? (pageH == 32u ? 8 : 16) : 16;
            int blockHeight = pageW == 64u ? 8 : 16;
            return width <= blockWidth && height <= blockHeight &&
                sourceX % blockWidth == 0 && sourceY % blockHeight == 0;
        }

        // ---- Flush / draw ----------------------------------------------------------

        // Depth attachments cannot be sampled as ordinary color targets under GS
        // reinterpretation semantics. Keep the operation GPU-side: resolve the exact
        // resident depth dependency into GS local memory, then let the normal texture
        // decoder interpret those typeless bytes as TEX0.PSM.
        private void ResolveResidentDepthTextureSource(uint baseBytes, uint widthPixels, uint psm,
            int requestedWidth, int requestedHeight)
        {
            CollectSurfaceCandidates(baseBytes, widthPixels, psm, requestedHeight);
            foreach (VkDepthTarget t in depthTargetCandidateScratch)
            {
                if (!t.Initialized || !t.DrawnSinceResolve)
                    continue;

                uint targetHeight = (uint)Math.Clamp(Math.Max(t.MaxDrawnY, 1), 1, t.Height);
                if (!WriteRectPagesIntersectSurface(
                    baseBytes, widthPixels, psm, 0, 0, requestedWidth, requestedHeight,
                    t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, targetHeight))
                    continue;

                t.Age = 0;
                ResolveDepthTargetToVram(t);            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private VkColorTarget ResolveCachedTargetTextureSource(uint baseBytes, uint widthPixels, uint psm,
            int requestedWidth, int requestedHeight, bool requireAlpha,
            out int sourceX, out int sourceY)
        {
            ResolveResidentDepthTextureSource(baseBytes, widthPixels, psm, requestedWidth, requestedHeight);

            // Color/depth and 16/32 storage-view changes are typeless GS local-memory
            // reinterpretations. Do not sample a normalized host attachment through the
            // wrong semantic view; materialize the overlapping resident bytes first.
            CollectSurfaceCandidates(baseBytes, widthPixels, psm, requestedHeight);
            foreach (VkColorTarget resident in colorTargetCandidateScratch)
            {
                if (!resident.Initialized ||
                    !RequiresTypelessVramReinterpretation(psm, resident.Psm))
                    continue;
                uint residentHeight = (uint)Math.Clamp(Math.Max(resident.MaxDrawnY, resident.DisplayHeight), 1, resident.Height);
                if (WriteRectPagesIntersectSurface(baseBytes, widthPixels, psm, 0, 0,
                    requestedWidth, requestedHeight, resident.BaseBytes, Math.Max(64u, resident.Fbw),
                    resident.Psm, residentHeight))
                {
                    ResolveTargetToVram(resident);
                }
            }

            bool sourceNeedsRgb = TextureSourceNeedsRgb(psm);
            bool sourceNeedsAlpha = TextureSourceNeedsAlpha(psm, requireAlpha);
            ulong generation = surfaces.Generation;
            if (hasTextureSourceCache &&
                cachedSourceBase == baseBytes &&
                cachedSourcePsm == psm &&
                cachedSourceWidthPixels == widthPixels &&
                cachedSourceRequestedWidth == requestedWidth &&
                cachedSourceRequestedHeight == requestedHeight &&
                cachedSourceRequireAlpha == requireAlpha &&
                cachedSourceSurfaceGeneration == generation &&
                cachedTargetSource != null)
            {
                // Positive lookups are revalidated below. A cached miss is NOT stable:
                // surfaces.Generation only tracks structural changes, not a previously
                // invalid target becoming valid after ordinary color/alpha draws.
                // Re-scan for that case instead of permanently returning null.
                if (cachedTargetSource.Dirty.Count != 0)
                    UpdateTargetIfDirty(cachedTargetSource);
                if (TargetPitchCompatibleForRect(cachedTargetSource, widthPixels, psm,
                        cachedTargetSourceX, cachedTargetSourceY, requestedWidth, requestedHeight) &&
                    TargetUsableForSourceRect(cachedTargetSource, cachedTargetSourceX, cachedTargetSourceY,
                        requestedWidth, requestedHeight, requireRgb: sourceNeedsRgb, requireAlpha: sourceNeedsAlpha))
                {
                    cachedTargetSource.Age = 0;
                    sourceX = cachedTargetSourceX;
                    sourceY = cachedTargetSourceY;
                    return cachedTargetSource;
                }

                hasTextureSourceCache = false;
                cachedTargetSource = null;
            }

            VkColorTarget result = null;
            int resultX = 0, resultY = 0;

            // An exact cache identity is only the first candidate. It is not guaranteed
            // to contain every texel requested from this GS base: an older/smaller view
            // can coexist with a larger target which owns the same/overlapping local-memory
            // pages. Failure of the exact candidate MUST fall through to region lookup.
            // Keep tracing out of the control-flow chain as well -- enabling diagnostics
            // must never change which target is selected.
            if (surfaces.TryGetColorExact(baseBytes, widthPixels, psm, out VkColorTarget candidate) &&
                candidate.Initialized)
            {
                bool canDirect = CanSampleTargetDirectly(psm, candidate.Psm, requireAlpha);
                bool pitchOk = TargetPitchCompatibleForRect(candidate, widthPixels, psm,
                    0, 0, requestedWidth, requestedHeight);

                if (canDirect && pitchOk)
                {
                    if (candidate.Dirty.Count != 0)
                        UpdateTargetIfDirty(candidate);

                    if (TargetUsableForSourceRect(candidate, 0, 0, requestedWidth, requestedHeight,
                        requireRgb: sourceNeedsRgb, requireAlpha: sourceNeedsAlpha))
                    {
                        result = candidate;
                    }
                }
            }

            if (result == null && TryFindTargetRegion(baseBytes, widthPixels, psm,
                requestedWidth, requestedHeight, sourceNeedsAlpha,
                out VkColorTarget regionTarget, out resultX, out resultY))
            {
                result = regionTarget;
            }

            hasTextureSourceCache = true;
            cachedSourceBase = baseBytes;
            cachedSourcePsm = psm;
            cachedSourceWidthPixels = widthPixels;
            cachedSourceRequestedWidth = requestedWidth;
            cachedSourceRequestedHeight = requestedHeight;
            cachedSourceRequireAlpha = requireAlpha;
            cachedSourceSurfaceGeneration = generation;
            cachedTargetSource = result;
            cachedTargetSourceX = resultX;
            cachedTargetSourceY = resultY;
            if (result != null)
                result.Age = 0;
            sourceX = resultX;
            sourceY = resultY;
            return result;
        }

        // The resident CT32 target holding every GS page an 8/4-bit texture rectangle
        // samples. Resolving a target to GS memory does not discard its physical pixels:
        // a clean resident image can still retain enhanced detail after the resolve.
        // Only an image with pending imported writes and no newer draws must use VRAM.
        // The shader reads the selected target's bytes through TexRead8.
        private VkColorTarget FindIndexedTextureOverlay(uint texBase, uint tbw, uint psm,
            int x0, int y0, int x1, int y1)
        {
            if (x1 <= x0 || y1 <= y0)
                return null;
            if (Diagnostics.Headless.NoOverlay) return null; // DIAG

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint texPagesPerRow = Math.Max(1u, tbw >> 1);
            uint firstPageX = (uint)x0 / pageW, lastPageX = (uint)(x1 - 1) / pageW;
            uint firstPageY = (uint)y0 / pageH, lastPageY = (uint)(y1 - 1) / pageH;
            uint basePage = texBase >> 13;
            uint spill = (texBase & 8191u) != 0u ? 1u : 0u;
            VkColorTarget best = null;
            int bestScore = int.MaxValue;
            uint bestArea = uint.MaxValue;

            foreach (VkColorTarget t in surfaces.ColorTargets)
            {
                // Byte reinterpretation requires the physical CT32 storage layout.
                // A target currently being drawn or with unresolved aliases cannot
                // supply a stable image view for this read.
                // AliasPending belongs to the cached view, but the GS write which
                // caused it belongs to individual physical pages. An offscreen
                // framebuffer can have newer writes in other pages while the page
                // being sampled is still resident and current. Rejecting the entire
                // image forces a native-VRAM read of the still-enhanced page.
                // AliasWhole means the precise dirty pages are not known.
                if (!t.Initialized || t.Psm != GSPsm.PSMCT32 ||
                    (t.BaseBytes & 8191u) != 0u ||
                    ReferenceEquals(t, boundColor) || t.AliasWhole ||
                    (t.AliasPending && t.Dirty.Count == 0))
                    continue;

                uint pitch = Math.Max(64u, t.Fbw);
                uint targetPitchPages = pitch / 64u;
                uint targetRows = (uint)Math.Max(0, t.Height / 32);
                uint targetPages = targetPitchPages * targetRows;
                if (t.Width < (int)pitch || targetPages == 0u)
                    continue;

                uint targetFirstPage = t.BaseBytes >> 13;
                uint firstPage = basePage + firstPageY * texPagesPerRow + firstPageX;
                uint lastPage = basePage + lastPageY * texPagesPerRow + lastPageX;
                if (firstPage - targetFirstPage >= targetPages ||
                    lastPage - targetFirstPage >= targetPages - spill)
                    continue;

                // The per-page dirty rectangles tell us which pixels are stale,
                // but they do not make an alias-pending image safe to sample.
                // Resolve its newer writers and import only their dirty rectangles
                // before binding it as an indexed texture. Leaving those writes
                // deferred allowed an older image view to leak stale tile contents
                // into the enhanced-resolution post-processing passes.
                if (t.AliasPending)
                {
                    if (t.Dirty.Count == 0)
                        continue;
                    // The overlay only takes GPU-rendered pages (IndexedRectHasGpuBlocks
                    // below). When no sampled page has GPU pixels now or a GPU draw among
                    // its pending writes, the import cannot change that answer: skip it.
                    // A large stale view over a texture pool (Tomb Raider AoD's 1024-wide
                    // boot surface at 0x000000 over its menu textures at 0x320000) was
                    // re-imported before every draw that sampled the pool.
                    if (!Diagnostics.Headless.OverlayAnyBlocks && !NoOverlayImportSkip && // DIAG
                        !IndexedPagesMayHoldGpu(t, basePage, texPagesPerRow, firstPageX, lastPageX,
                            firstPageY, lastPageY, spill, targetFirstPage, targetPitchPages))
                        continue;
                    UpdateTargetIfDirty(t);
                    if (t.AliasPending || t.Dirty.Count != 0 || !t.Initialized)
                        continue;
                }

                bool valid = true;
                for (uint py = firstPageY; py <= lastPageY && valid; py++)
                {
                    for (uint px = firstPageX; px <= lastPageX && valid; px++)
                    {
                        // The indexed page address names a physical GS page, not
                        // a rectangle in the indexed texture's coordinate system.
                        // Each candidate CT32 view can have a different page pitch.
                        uint page = basePage + py * texPagesPerRow + px;
                        uint rel = page - targetFirstPage;
                        if (rel >= targetPages || rel + spill >= targetPages)
                        {
                            valid = false;
                            break;
                        }

                        for (uint n = 0u; n <= spill; n++)
                        {
                            uint targetPage = rel + n;
                            int cx = (int)(targetPage % targetPitchPages) * 64;
                            int cy = (int)(targetPage / targetPitchPages) * 32;
                            if (cx + 64 > t.Width || cy + 32 > t.Height ||
                                !TargetUsableForSourceRect(t, cx, cy, 64, 32,
                                    requireRgb: true, requireAlpha: true) ||
                                IndexedOverlayPageDirty(t, cx, cy))
                            {
                                valid = false;
                                break;
                            }
                        }
                    }
                }
                // Pages holding only native-VRAM bytes (texture uploads imported into a
                // scratch framebuffer's pages) are the decoded texture: reading them
                // through the overlay only changes how they are filtered, and texture
                // pools rotating through such pages then flicker between the two paths.
                if (!valid || (!Diagnostics.Headless.OverlayAnyBlocks && // DIAG
                    !IndexedRectHasGpuBlocks(t, texBase, tbw, psm, x0, y0, x1, y1)))
                    continue;

                // Multiple GS views can cover the same physical pages. Prefer the
                // exact starting page and matching page-row stride, not whichever
                // older view happened to be enumerated first. Native-VRAM imports
                // do not make an otherwise stale view newer than an active GPU draw.
                int score = (t.BaseBytes == texBase ? 0 : 8) +
                    (targetPitchPages == texPagesPerRow ? 0 : 4) +
                    (t.DrawnSinceResolve ? 0 : 1);
                uint area = (uint)t.Width * (uint)t.Height;
                if (score < bestScore || (score == bestScore && area < bestArea))
                {
                    best = t;
                    bestScore = score;
                    bestArea = area;
                }
            }
            return best;
        }

        private static readonly bool NoOverlayImportSkip = Environment.GetEnvironmentVariable("PX86_PS2_NO_OVERLAYIMPORTSKIP") == "1"; // DIAG

        // Can any target page an indexed texture reads hold GPU-rendered pixels once the
        // target's pending writes are imported? Yes when it has GPU tiles now (VRAM
        // imports may leave them) or a pending GPU draw reaches it (a GPU page copy can
        // bring them in). Otherwise every page comes out native and the overlay is moot.
        private static bool IndexedPagesMayHoldGpu(VkColorTarget t, uint basePage, uint texPagesPerRow,
            uint firstPageX, uint lastPageX, uint firstPageY, uint lastPageY, uint spill,
            uint targetFirstPage, uint targetPitchPages)
        {
            for (uint py = firstPageY; py <= lastPageY; py++)
            {
                for (uint px = firstPageX; px <= lastPageX; px++)
                {
                    for (uint n = 0u; n <= spill; n++)
                    {
                        uint rel = basePage + py * texPagesPerRow + px + n - targetFirstPage;
                        int cx = (int)(rel % targetPitchPages) * 64;
                        int cy = (int)(rel / targetPitchPages) * 32;
                        if (t.AnyGpuIn(cx, cy, cx + 64, cy + 32))
                            return true;
                        for (int i = 0; i < t.Dirty.Count; i++)
                        {
                            DirtyRect d = t.Dirty[i];
                            if (d.GpuDraw && d.X0 < cx + 64 && d.X1 > cx && d.Y0 < cy + 32 && d.Y1 > cy)
                                return true;
                        }
                    }
                }
            }
            return false;
        }

        // Raster order -> GS block number inside a page (rows of the block grid).
        private static readonly byte[] BlockLayout32 =
        {
            0,1,4,5,16,17,20,21, 2,3,6,7,18,19,22,23,
            8,9,12,13,24,25,28,29, 10,11,14,15,26,27,30,31
        };
        private static readonly byte[] BlockLayout16 =
        {
            0,2,8,10, 1,3,9,11, 4,6,12,14, 5,7,13,15,
            16,18,24,26, 17,19,25,27, 20,22,28,30, 21,23,29,31
        };

        // Does any GS block an 8/4-bit texture rect reads hold GPU-rendered pixels in
        // the CT32 target? A CT32 8x8 tile is exactly one 256-byte block, so the
        // texture's blocks map onto the target's tiles through the block tables.
        private static bool IndexedRectHasGpuBlocks(VkColorTarget t, uint texBase, uint tbw,
            uint psm, int x0, int y0, int x1, int y1)
        {
            int blockW, blockH, blocksPerRow;
            byte[] layout;
            if (psm == GSPsm.PSMT8) { blockW = 16; blockH = 16; blocksPerRow = 8; layout = BlockLayout32; }
            else if (psm == GSPsm.PSMT4) { blockW = 32; blockH = 16; blocksPerRow = 4; layout = BlockLayout16; }
            else { blockW = 8; blockH = 8; blocksPerRow = 8; layout = BlockLayout32; } // CT32-layout lanes
            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint texPagesPerRow = Math.Max(1u, tbw >> 1);
            uint targetBlock = t.BaseBytes >> 8;
            uint targetPitchPages = Math.Max(64u, t.Fbw) / 64u;
            for (int by = y0 / blockH; by <= (y1 - 1) / blockH; by++)
            {
                uint pageY = (uint)(by * blockH) / pageH;
                int lby = (int)((uint)(by * blockH) % pageH) / blockH;
                for (int bx = x0 / blockW; bx <= (x1 - 1) / blockW; bx++)
                {
                    uint pageX = (uint)(bx * blockW) / pageW;
                    int lbx = (int)((uint)(bx * blockW) % pageW) / blockW;
                    uint block = (texBase >> 8) + (pageY * texPagesPerRow + pageX) * 32u +
                        layout[lby * blocksPerRow + lbx];
                    uint rel = block - targetBlock;
                    uint page = rel >> 5;
                    int b = (int)(rel & 31u);
                    int cx = (int)(page % targetPitchPages) * 64 + Block32OriginX[b];
                    int cy = (int)(page / targetPitchPages) * 32 + Block32OriginY[b];
                    if (t.AnyGpuIn(cx, cy, cx + 8, cy + 8))
                        return true;
                }
            }
            return false;
        }

        // A deferred writer makes only its touched GS pages stale. Testing the
        // candidate's entire Dirty collection (or AliasPending flag) rejects valid
        // pages from larger offscreen views and turns indexed channel compositing
        // into a mixture of Vulkan pixels and native-VRAM pixels. This test uses
        // the requested CT32 page coordinates, before TexRead8 reinterprets the
        // same 8192 bytes in PSMT8/PSMT4 layout.
        private static bool IndexedOverlayPageDirty(VkColorTarget target, int x, int y)
        {
            for (int i = 0; i < target.Dirty.Count; i++)
            {
                DirtyRect dirty = target.Dirty[i];
                if (RectsOverlap(x, y, x + 64, y + 32,
                    dirty.X0, dirty.Y0, dirty.X1, dirty.Y1))
                    return true;
            }
            return false;
        }

        // The non-self indexed framebuffer path is already validated by
        // FindIndexedTextureOverlay. For a self-read, only the current live CT32
        // drawing target can establish framebuffer-as-indexed-texture ownership.
        // An arbitrary *initialized* color-cache entry cannot: its pages may now
        // hold an ordinary uploaded texture, and native-pixel snapping would then
        // erase subpixel detail in otherwise correctly scaled drawing.
        private bool IndexedTextureInCurrentColorTarget(uint texBase, uint tbw, uint psm,
            int x0, int y0, int x1, int y1)
        {
            VkColorTarget t = boundColor;
            if (x1 <= x0 || y1 <= y0 || t == null || !t.Initialized ||
                t.Psm != GSPsm.PSMCT32 || !t.DrawnSinceResolve ||
                t.AliasPending || t.Dirty.Count != 0 || !t.ValidRgb ||
                (t.BaseBytes & 8191u) != 0u)
                return false;

            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint texPagesPerRow = Math.Max(1u, tbw >> 1);
            uint firstPageX = (uint)x0 / pageW, lastPageX = (uint)(x1 - 1) / pageW;
            uint firstPageY = (uint)y0 / pageH, lastPageY = (uint)(y1 - 1) / pageH;
            uint basePage = texBase >> 13;
            uint spill = (texBase & 8191u) != 0u ? 1u : 0u;
            uint targetFirstPage = t.BaseBytes >> 13;
            uint targetPitchPages = Math.Max(64u, t.Fbw) / 64u;
            uint targetRows = (uint)Math.Max(0, t.Height / 32);
            uint targetPages = targetPitchPages * targetRows;
            if (targetPages == 0u || t.Width < (int)Math.Max(64u, t.Fbw))
                return false;

            for (uint py = firstPageY; py <= lastPageY; py++)
            {
                for (uint px = firstPageX; px <= lastPageX; px++)
                {
                    uint rel = basePage + py * texPagesPerRow + px - targetFirstPage;
                    if (rel >= targetPages || rel + spill >= targetPages)
                        return false;

                    for (uint n = 0u; n <= spill; n++)
                    {
                        uint page = rel + n;
                        int x = (int)(page % targetPitchPages) * 64;
                        int y = (int)(page / targetPitchPages) * 32;
                        if (x + 64 > t.Width || y + 32 > t.Height ||
                            !TargetCoversSourceRect(t, x, y, 64, 32,
                                requireRgb: true, requireAlpha: false))
                            return false;
                    }
                }
            }
            return true;
        }

        private bool TryFindTargetRegion(uint baseBytes, uint widthPixels, uint psm,
            int requestedWidth, int requestedHeight, bool requireAlpha,
            out VkColorTarget target, out int sourceX, out int sourceY)
        {
            target = null;
            sourceX = 0;
            sourceY = 0;

            VkColorTarget best = null;
            int bestX = 0, bestY = 0;
            uint bestDeltaBlocks = uint.MaxValue;
            uint bestArea = uint.MaxValue;

            CollectSurfaceCandidates(baseBytes, widthPixels, psm, requestedHeight);
            foreach (VkColorTarget candidate in colorTargetCandidateScratch)
            {
                if (!candidate.Initialized ||
                    !CanSampleTargetDirectly(psm, candidate.Psm, requireAlpha))
                {
                    continue;
                }

                if (!TryTranslateSurfaceBase(candidate.BaseBytes, candidate.Fbw, candidate.Psm,
                    candidate.Height, baseBytes, out int x, out int y, out uint deltaBlocks))
                    continue;

                uint candidatePitch = Math.Max(64u, candidate.Fbw);
                (uint candidatePageW, uint candidatePageH) = PagePixelDims(candidate.Psm);
                uint candidatePagesPerRow = candidatePitch / candidatePageW;
                uint candidatePageRows = Math.Max(1u,
                    ((uint)Math.Max(candidate.Height, 1) + candidatePageH - 1u) / candidatePageH);
                uint candidateBlockCount = candidatePagesPerRow * candidatePageRows * 32u;
                if (deltaBlocks >= candidateBlockCount)
                    continue;

                if (x >= candidate.Width || y >= candidate.Height ||
                    !TargetPitchCompatibleForRect(candidate, widthPixels, psm, x, y, requestedWidth, requestedHeight) ||
                    !TargetRegionHasEquivalentBlockLayout(candidate, baseBytes, widthPixels,
                        psm, x, y, requestedWidth, requestedHeight))
                {
                    continue;
                }

                if (candidate.Dirty.Count != 0)
                    UpdateTargetIfDirty(candidate);
                if (!TargetUsableForSourceRect(candidate, x, y, requestedWidth, requestedHeight,
                    requireRgb: TextureSourceNeedsRgb(psm),
                    requireAlpha: TextureSourceNeedsAlpha(psm, requireAlpha)))
                {
                    continue;
                }

                // Prefer exact base, then the closest containing target in GS block
                // space, then the smallest host target. This avoids dictionary-order
                // dependent source selection when multiple cached targets overlap.
                uint area = checked((uint)Math.Max(1, candidate.Width) *
                                    (uint)Math.Max(1, candidate.Height));
                bool better =
                    deltaBlocks < bestDeltaBlocks ||
                    (deltaBlocks == bestDeltaBlocks && area < bestArea);

                if (!better)
                    continue;

                best = candidate;
                bestX = x;
                bestY = y;
                bestDeltaBlocks = deltaBlocks;
                bestArea = area;

                if (deltaBlocks == 0u)
                    break;
            }

            if (best == null)
                return false;

            target = best;
            sourceX = bestX;
            sourceY = bestY;
            return true;
        }

        // Compact channel-routing bits used by the GS texture-shuffle detector and
        // fragment shader. Keep these beside the detector so source-range edits to
        // target lookup cannot accidentally cut the support block away again.
        private const uint ShuffleRedCopy       = 1u << 0;
        private const uint ShuffleGreenCopy     = 1u << 1;
        private const uint ShuffleBlueCopy      = 1u << 2;
        private const uint ShuffleAlphaCopy     = 1u << 3;
        private const uint ShuffleRedToBlue     = 1u << 4;
        private const uint ShuffleBlueToRed     = 1u << 5;
        private const uint ShuffleGreenToAlpha  = 1u << 6;
        private const uint ShuffleAlphaToGreen  = 1u << 7;
        private const uint ShuffleBlueToAlpha   = 1u << 8;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool HasLowerOnes(uint value) =>
            value != 0u && (value & (value + 1u)) == 0u;

        private uint DetectTextureShuffleChannels(uint texturePsm, bool linearFilter)
        {
            bool spriteQuad = currentCfg.PrimClass == 3u && batchPrimitiveCount >= 1;
            bool triangleQuad = currentCfg.PrimClass == 2u && batchPrimitiveCount >= 2 &&
                (batchPrimitiveCount & 1) == 0;
            if (!currentCfg.TextureEnabled || !currentCfg.UseUV ||
                (!spriteQuad && !triangleQuad) ||
                PsmBitsPerPixel(currentCfg.FramePsm) != 16u ||
                currentCfg.AlphaBlend || currentCfg.AlphaTestEnabled || linearFilter)
            {
                return 0u;
            }

            int quadCount = spriteQuad ? batchPrimitiveCount : batchPrimitiveCount >> 1;

            bool TrianglePairFormsRect(int quad)
            {
                int first = quad * 2;
                if ((uint)(first + 1) >= (uint)batchPrimitiveCount)
                    return false;

                ref readonly BatchPrimitiveSpan a = ref batchPrimitiveSpans[first];
                ref readonly BatchPrimitiveSpan b = ref batchPrimitiveSpans[first + 1];

                int minX = Math.Min(Math.Min(a.RawX0, a.RawX1), Math.Min(a.RawX2,
                    Math.Min(Math.Min(b.RawX0, b.RawX1), b.RawX2)));
                int maxX = Math.Max(Math.Max(a.RawX0, a.RawX1), Math.Max(a.RawX2,
                    Math.Max(Math.Max(b.RawX0, b.RawX1), b.RawX2)));
                int minY = Math.Min(Math.Min(a.RawY0, a.RawY1), Math.Min(a.RawY2,
                    Math.Min(Math.Min(b.RawY0, b.RawY1), b.RawY2)));
                int maxY = Math.Max(Math.Max(a.RawY0, a.RawY1), Math.Max(a.RawY2,
                    Math.Max(Math.Max(b.RawY0, b.RawY1), b.RawY2)));
                uint minU = Math.Min(Math.Min(a.RawU0, a.RawU1), Math.Min(a.RawU2,
                    Math.Min(Math.Min(b.RawU0, b.RawU1), b.RawU2)));
                uint maxU = Math.Max(Math.Max(a.RawU0, a.RawU1), Math.Max(a.RawU2,
                    Math.Max(Math.Max(b.RawU0, b.RawU1), b.RawU2)));
                uint minV = Math.Min(Math.Min(a.RawV0, a.RawV1), Math.Min(a.RawV2,
                    Math.Min(Math.Min(b.RawV0, b.RawV1), b.RawV2)));
                uint maxV = Math.Max(Math.Max(a.RawV0, a.RawV1), Math.Max(a.RawV2,
                    Math.Max(Math.Max(b.RawV0, b.RawV1), b.RawV2)));

                if (minX == maxX || minY == maxY || minU == maxU || minV == maxV)
                    return false;

                int dstMask = 0;
                int uvMask = 0;
                void AddCorner(int x, int y, uint u, uint v)
                {
                    int dx = x == minX ? 0 : x == maxX ? 1 : -1;
                    int dy = y == minY ? 0 : y == maxY ? 1 : -1;
                    int du = u == minU ? 0 : u == maxU ? 1 : -1;
                    int dv = v == minV ? 0 : v == maxV ? 1 : -1;
                    if (dx < 0 || dy < 0 || du < 0 || dv < 0)
                    {
                        dstMask = -1;
                        uvMask = -1;
                        return;
                    }
                    dstMask |= 1 << (dy * 2 + dx);
                    uvMask |= 1 << (dv * 2 + du);
                }

                AddCorner(a.RawX0, a.RawY0, a.RawU0, a.RawV0);
                AddCorner(a.RawX1, a.RawY1, a.RawU1, a.RawV1);
                AddCorner(a.RawX2, a.RawY2, a.RawU2, a.RawV2);
                AddCorner(b.RawX0, b.RawY0, b.RawU0, b.RawV0);
                AddCorner(b.RawX1, b.RawY1, b.RawU1, b.RawV1);
                AddCorner(b.RawX2, b.RawY2, b.RawU2, b.RawV2);
                return dstMask == 0xF && uvMask == 0xF;
            }

            bool GetQuadBounds(int quad, out int qx0, out int qy0, out int qx1, out int qy1,
                out int qu0, out int qv0, out int qu1, out int qv1)
            {
                qx0 = qy0 = qx1 = qy1 = qu0 = qv0 = qu1 = qv1 = 0;
                if ((uint)quad >= (uint)quadCount)
                    return false;
                if (triangleQuad && !TrianglePairFormsRect(quad))
                    return false;

                if (spriteQuad)
                {
                    ref readonly BatchPrimitiveSpan s = ref batchPrimitiveSpans[quad];
                    qx0 = s.RawX0 >> 4; qx1 = s.RawX1 >> 4;
                    qy0 = s.RawY0 >> 4; qy1 = s.RawY1 >> 4;
                    qu0 = (int)(s.RawU0 >> 4); qu1 = (int)(s.RawU1 >> 4);
                    qv0 = (int)(s.RawV0 >> 4); qv1 = (int)(s.RawV1 >> 4);
                    return true;
                }

                ref readonly BatchPrimitiveSpan a = ref batchPrimitiveSpans[quad * 2];
                ref readonly BatchPrimitiveSpan b = ref batchPrimitiveSpans[quad * 2 + 1];
                qx0 = Math.Min(a.X0, b.X0); qx1 = Math.Max(a.X1, b.X1) - 1;
                qy0 = Math.Min(a.Y0, b.Y0); qy1 = Math.Max(a.Y1, b.Y1) - 1;
                qu0 = (int)(Math.Min(a.RawMinU, b.RawMinU) >> 4);
                qu1 = (int)(Math.Max(a.RawMaxU, b.RawMaxU) >> 4);
                qv0 = (int)(Math.Min(a.RawMinV, b.RawMinV) >> 4);
                qv1 = (int)(Math.Max(a.RawMaxV, b.RawMaxV) >> 4);
                return true;
            }

            int firstQuad = 0;
            if (!GetQuadBounds(firstQuad, out int x0, out int y0, out int x1, out int y1,
                out int u0, out int v0, out int u1, out int v1))
                return 0u;

            int firstX = Math.Abs(x1 - x0);
            bool firstIs8PixelReversal = firstX == 8 && x0 == u1 && x1 == u0;
            if (firstIs8PixelReversal)
            {
                firstQuad++;
                if (!GetQuadBounds(firstQuad, out x0, out y0, out x1, out y1,
                    out u0, out v0, out u1, out v1))
                    return 0u;
            }

            int xPixels = Math.Abs(x1 - x0);
            int yPixels = Math.Abs(y1 - y0);
            int uPixels = Math.Abs(u1 - u0);
            int vPixels = Math.Abs(v1 - v0);
            int xUOffset = Math.Abs(Math.Min(x0, x1) - Math.Min(u0, u1)) & 15;

            uint sourceBpp = PsmBitsPerPixel(texturePsm);
            bool twoPixel = xPixels == 2 && yPixels == 2 &&
                uPixels == 1 && vPixels == 1 && sourceBpp == 16u &&
                batchPrimitiveCount == 1;

            if ((xPixels != uPixels && !twoPixel) ||
                (((xPixels & 7) != 0) && !twoPixel))
                return 0u;

            uint wms = (uint)(currentCfg.Clamp & 0x3UL);
            uint minu = (uint)((currentCfg.Clamp >> 4) & 0x3FFUL);
            uint maxu = (uint)((currentCfg.Clamp >> 14) & 0x3FFUL);
            bool regionRepeat8 = wms == 3u &&
                (((minu & 8u) == 0u && HasLowerOnes(minu | 8u)) || maxu == 8u);
            bool regionRepeat16 = wms == 3u && minu == 0xFu && (maxu & 0xFu) == 0u;

            bool GetNextQuad(out int nx0, out int ny0, out int nx1, out int ny1,
                out int nu0, out int nv0, out int nu1, out int nv1) =>
                GetQuadBounds(firstQuad + 1, out nx0, out ny0, out nx1, out ny1,
                    out nu0, out nv0, out nu1, out nv1);

            bool swizzle = false;
            bool gappedSwizzle = false;
            if (xPixels == 8 && yPixels == 8 && uPixels == 8 && vPixels == 8 &&
                GetNextQuad(out int sx0, out int sy0, out int sx1, out int sy1,
                    out int su0, out int sv0, out int su1, out int sv1))
            {
                int dxyX = Math.Abs(sx0 - x0);
                int dxyY = Math.Abs(sy0 - y0);
                int duvU = Math.Abs(su0 - u0);
                int duvV = Math.Abs(sv0 - v0);
                swizzle =
                    Math.Abs(sx1 - sx0) == 8 && Math.Abs(sy1 - sy0) == 8 &&
                    Math.Abs(su1 - su0) == 8 && Math.Abs(sv1 - sv0) == 8 &&
                    dxyX == duvV && dxyY == duvU;

                if (swizzle &&
                    GetQuadBounds(firstQuad + 2, out _, out int gy0, out _, out _,
                        out _, out _, out _, out _))
                    gappedSwizzle = gy0 - sy1 == 16;
            }

            bool reverse = xUOffset == 0 && xPixels == 16 && uPixels == 16 &&
                ((x0 < x1) != (u0 < u1));
            bool offset = xUOffset == 8 && wms != 3u;
            bool copy = xUOffset == 0 &&
                currentCfg.TexBaseBytes != currentCfg.FrameKey &&
                HasLowerOnes(currentCfg.FbMask);

            bool swapColumns = xUOffset != 0 || reverse;
            uint fbMask16 = VkDrawConfig.ConvertFramebufferMask16(currentCfg.FbMask);
            bool writeRb = (fbMask16 & 0x00FFu) != 0x00FFu;
            bool writeGa = (fbMask16 & 0xFF00u) != 0xFF00u;
            uint channels = 0u;

            if (sourceBpp == 32u)
            {
                if (swizzle && currentCfg.FbMask == 0x0000FFFFu)
                    channels = ShuffleBlueToAlpha;
            }
            else if (sourceBpp == 16u)
            {
                if (regionRepeat8)
                {
                    if ((minu & 8u) == 0u)
                    {
                        if (writeRb) channels |= ShuffleRedCopy | ShuffleRedToBlue;
                        if (writeGa) channels |= ShuffleGreenCopy | ShuffleGreenToAlpha;
                    }
                    else
                    {
                        if (writeRb) channels |= ShuffleBlueCopy | ShuffleBlueToRed;
                        if (writeGa) channels |= ShuffleAlphaCopy | ShuffleAlphaToGreen;
                    }
                }
                else if (twoPixel || copy || offset || reverse ||
                         regionRepeat16 || swizzle || gappedSwizzle)
                {
                    if (swapColumns)
                    {
                        if (writeRb) channels |= ShuffleRedToBlue | ShuffleBlueToRed;
                        if (writeGa) channels |= ShuffleGreenToAlpha | ShuffleAlphaToGreen;
                    }
                    else
                    {
                        if (writeRb) channels |= ShuffleRedCopy | ShuffleBlueCopy;
                        if (writeGa) channels |= ShuffleGreenCopy | ShuffleAlphaCopy;
                    }
                }
            }

            // Eight-pixel columns only address one 16-bit channel pair.
            if (xPixels <= 8)
            {
                int xOffset = Math.Abs(Math.Min(x0, x1)) & 15;
                if (xOffset == 0)
                    channels &= ~(ShuffleBlueCopy | ShuffleRedToBlue |
                                  ShuffleAlphaCopy | ShuffleGreenToAlpha);
                else if (xOffset == 8)
                    channels &= ~(ShuffleRedCopy | ShuffleBlueToRed |
                                  ShuffleGreenCopy | ShuffleAlphaToGreen);
            }

            bool recursive = currentCfg.FrameKey == currentCfg.TexBaseBytes;
            bool mixesGroups = xUOffset == 8 && xPixels >= 16 && !regionRepeat16;
            if (!recursive && mixesGroups)
            {
                static int RoundPage(int x) => (x + 32) & ~63;
                int xPageOffset = Math.Min(x0, x1) - RoundPage(Math.Min(x0, x1));
                int uPageOffset = Math.Min(u0, u1) - RoundPage(Math.Min(u0, u1));

                if ((xPageOffset == 0 && uPageOffset == 8) ||
                    (xPageOffset == -8 && uPageOffset == 0))
                {
                    channels &= ~(ShuffleRedToBlue | ShuffleGreenToAlpha |
                                  ShuffleBlueCopy | ShuffleAlphaCopy);
                }
                else if ((xPageOffset == 8 && uPageOffset == 0) ||
                         (xPageOffset == 0 && uPageOffset == -8))
                {
                    channels &= ~(ShuffleBlueToRed | ShuffleAlphaToGreen |
                                  ShuffleRedCopy | ShuffleGreenCopy);
                }
            }

            // Recursive same-target copies of a channel to itself are redundant and
            // must not force a destination read/write dependency.
            if (recursive)
            {
                channels &= ~(ShuffleRedCopy | ShuffleGreenCopy |
                              ShuffleBlueCopy | ShuffleAlphaCopy);
            }

            return channels;
        }

        private static int MipAtlasHeight(int height, uint maxLevel)
        {
            int total = 0;
            for (int level = 0; level <= Math.Min(6u, maxLevel); level++)
                total += Math.Max(1, height >> level);
            return total;
        }

        private static void GetMipLayout(in VkDrawConfig cfg, in GSState.TextureState tex,
            uint level, out uint tbp, out uint tbw, out int width, out int height)
        {
            width = Math.Max(1, (int)tex.Width >> (int)level);
            height = Math.Max(1, (int)tex.Height >> (int)level);
            if (level == 0)
            {
                tbp = tex.TBP0;
                tbw = Math.Max(1u, tex.TBW);
                return;
            }
            ulong packed = level <= 3 ? cfg.MipTbp1 : cfg.MipTbp2;
            packed >>= (int)((level - 1) % 3) * 20;
            tbp = (uint)(packed & 0x3FFFUL);
            tbw = Math.Max(1u, (uint)((packed >> 14) & 0x3FUL));
        }

        private ulong GetMipBlockGeneration(in VkDrawConfig cfg, in GSState.TextureState tex, uint maxLevel)
        {
            ulong generation = 0;
            for (uint level = 0; level <= maxLevel; level++)
            {
                GetMipLayout(in cfg, in tex, level, out uint tbp, out uint tbw, out int w, out int h);
                generation = Math.Max(generation, GetVramBlockRectGeneration(tbp * 256u, tbw * 64u, tex.PSM, 0, 0, w, h));
            }
            return generation;
        }

        private static bool CanCacheTextureRegion(in VkDrawConfig cfg, int width, int height)
        {
            // Region modes can address outside TW/TH. Keep those on the raw GS path.
            uint modeU = (uint)(cfg.Clamp & 3), modeV = (uint)((cfg.Clamp >> 2) & 3);
            uint minU = (uint)((cfg.Clamp >> 4) & 1023), maxU = (uint)((cfg.Clamp >> 14) & 1023);
            uint minV = (uint)((cfg.Clamp >> 24) & 1023), maxV = (uint)((cfg.Clamp >> 34) & 1023);
            uint endU = modeU == 3 ? minU | maxU : Math.Max(minU, maxU);
            uint endV = modeV == 3 ? minV | maxV : Math.Max(minV, maxV);
            return (modeU < 2 || endU < width) &&
                   (modeV < 2 || endV < height);
        }

        private void ResolveMipTargetsOverlapping(in VkDrawConfig cfg, in GSState.TextureState tex, uint mxl)
        {
            uint levels = Math.Min(6u, mxl);
            for (uint level = 0; level <= levels; level++)
            {
                GetMipLayout(in cfg, in tex, level, out uint tbp, out uint tbw, out int w, out int h);
                int shift = (int)level;
                TextureAxisRange(w, 0, 0, false, (uint)(cfg.Clamp & 3),
                    (int)((cfg.Clamp >> 4) & 1023) >> shift, (int)((cfg.Clamp >> 14) & 1023) >> shift,
                    false, out _, out int x1);
                TextureAxisRange(h, 0, 0, false, (uint)((cfg.Clamp >> 2) & 3),
                    (int)((cfg.Clamp >> 24) & 1023) >> shift, (int)((cfg.Clamp >> 34) & 1023) >> shift,
                    false, out _, out int y1);
                // Decoding also reads the declared image; raw region sampling can
                // reach beyond it. Resolve the union before either consumer runs.
                ResolveTargetsOverlappingRect(tbp * 256u, tbw * 64u, tex.PSM,
                    0, 0, Math.Max(w, x1), Math.Max(h, y1));
            }
        }

        // GS pixel x is sampled at x + 0.05/16. At scale S an image pixel px samples GS
        // px/S + 0.05/16 (the vertex offset 0.5/S - 0.05/16 places it), so the SxS image
        // pixels of GS pixel x all sample inside [x, x+1), the first at the native point.
        internal const float NativePixelCenterOffset = 0.5f - (0.05f / 16.0f);

        // GS pixel edge -> image pixel edge: the first image pixel sampling at or past GS gs
        // (px/S + 0.05/16 >= gs). A GS rectangle [x0, x1) is exactly the image pixels
        // [PhysLo(x0), PhysHi(x1)); at scale 1 both are the GS value.
        private static int PhysLo(int gs) => VkSurfaceCache.RenderScale == 1f ? gs : (int)Math.Ceiling((gs - 0.05 / 16.0) * VkSurfaceCache.RenderScale);
        private static int PhysHi(int gs) => PhysLo(gs);

        // A viewport given in GS pixels: the vertex stage maps GS coordinates over the GS
        // size, so the same mapping onto the scaled image is the GS viewport times the scale.
        // A GS line is one GS pixel wide: the scale in image pixels where the device draws
        // wide lines, one pixel where it does not.
        private float DrawLineWidth() =>
            device.WideLines ? Math.Min(VkSurfaceCache.RenderScale, device.MaxLineWidth) : 1f;

        // The viewport spans the target's whole physical image: Phys(w) = ceil(w * scale),
        // not the fractional w * scale. At a fractional scale (720p: 3.2142) the driver
        // clips rasterization at the viewport's truncated edge, so the last physical
        // column and row of every image were never drawn or imported -- invisible at a
        // screen edge, but a black line at every page edge of an image assembled from
        // 64x32 page draws (Tekken 5's glow grid). Draw vertices map through
        // ViewportGsWidth/Height, the same extent in GS units, so a GS coordinate still
        // lands at exactly coordinate * scale.
        private void PhysViewport(VkCommandBuffer cmd, float x, float y, float w, float h)
        {
            float k = VkSurfaceCache.RenderScale;
            device.Api.vkCmdSetViewport(cmd, x * k, y * k, VkSurfaceCache.Phys((int)w), VkSurfaceCache.Phys((int)h), 0.0f, 1.0f);
        }

        // The draw viewport's extent in GS units (see PhysViewport).
        private static float ViewportGsExtent(int gs) =>
            VkSurfaceCache.RenderScale == 1f ? gs : (float)(VkSurfaceCache.Phys(gs) / (double)VkSurfaceCache.RenderScale);

        private void PhysScissor(VkCommandBuffer cmd, int x, int y, int w, int h)
        {
            if (VkSurfaceCache.RenderScale == 1f)
            {
                device.Api.vkCmdSetScissor(cmd, x, y, (uint)w, (uint)h);
                return;
            }
            int x0 = Math.Max(0, PhysLo(x)), y0 = Math.Max(0, PhysLo(y));
            device.Api.vkCmdSetScissor(cmd, x0, y0, (uint)Math.Max(1, PhysHi(x + w) - x0), (uint)Math.Max(1, PhysHi(y + h) - y0));
        }

        private static bool NeedsFragmentDepthClamp(in VkDrawConfig cfg, uint minZ, uint maxZ)
        {
            if (!cfg.DepthTestEnabled || cfg.PrimClass is 0u or 3u || minZ == maxZ)
                return false;
            uint limit = cfg.ZPsm switch
            {
                GSPsm.PSMZ24 => 0x00FFFFFFu,
                GSPsm.PSMZ16 or GSPsm.PSMZ16S => 0x0000FFFFu,
                _ => uint.MaxValue
            };
            return maxZ > limit;
        }

        public void Flush()
        {
            FinishPrimitiveRunReservation();
            if (Diagnostics.Headless.FlushBarrier && batchCount != 0) { EndRenderingIfOpen(); device.GlobalMemoryBarrier(); } // DIAG
            if (Diagnostics.TargetDump.Active && batchCount != 0 && boundColor != null && hasCfg && Diagnostics.TargetDump.Want()) // DIAG
            { // DIAG
                EndRenderingIfOpen(); // DIAG
                foreach (var want in Diagnostics.TargetDump.Wanted) // DIAG
                {
                    if (want.Psm >= 0x30u) // DIAG
                    {
                        foreach (VkDepthTarget zt in surfaces.DepthTargets) // DIAG
                            if (zt.BaseBytes == want.Base && Math.Max(64u, zt.Fbw) == Math.Max(64u, want.Fbw)) // DIAG
                            { // DIAG
                                Diagnostics.TargetDump.CaptureDepth(device, zt.Image, zt.PhysWidth, zt.PhysHeight, zt.BaseBytes); // DIAG
                                break; // DIAG
                            } // DIAG
                        continue; // DIAG
                    } // DIAG
                    if (want.Base != 0xFFFFFFFFu) // DIAG
                    { // DIAG
                        var sbv = new System.Text.StringBuilder($"serial {Diagnostics.TargetDump.FrameSerial - 1} want {want.Base:X} psm {want.Psm:X} fbw {want.Fbw}: bound {boundColor?.BaseBytes:X}/{boundColor?.Fbw}/{boundColor?.Width}x{boundColor?.Height}"); // DIAG
                        foreach (VkColorTarget dt in surfaces.ColorTargets) // DIAG
                            if (dt.BaseBytes == want.Base) sbv.Append($" | {dt.Fbw} psm {dt.Psm:X} {dt.Width}x{dt.Height} init {dt.Initialized}"); // DIAG
                        try { System.IO.File.AppendAllText(Diagnostics.Headless.DumpPrefix + "_tgtlookup.txt", sbv + Environment.NewLine); } catch { } // DIAG
                    } // DIAG
                    foreach (VkColorTarget dt in surfaces.ColorTargets) // DIAG
                        if (want.Base == 0xFFFFFFFFu ? ReferenceEquals(dt, boundColor) : // DIAG
                            dt.BaseBytes == want.Base && dt.Psm == want.Psm && Math.Max(64u, dt.Fbw) == Math.Max(64u, want.Fbw)) // DIAG
                        { // DIAG
                            Diagnostics.TargetDump.Capture(device, dt.Image, dt.PhysWidth, dt.PhysHeight, dt.BaseBytes); // DIAG
                            break; // DIAG
                        } // DIAG
                } // DIAG
            } // DIAG
            if (batchCount == 0 || boundColor == null || !hasCfg)
            {
                batchCount = 0;
                batchIndexCount = 0;
                batchHasHighSourceAlpha = false;
                batchAlphaMin = 255; batchAlphaMax = 0;
                batchBoundsValid = false;
                ResetBatchPrimitiveTracking();
                batchVertexOffset = 0;
                batchIndexOffset = 0;
                indexedHistoryValid = false;
                stripIndexCarryValid = false;
                fanIndexCarryValid = false;
                batchEnvironmentValid = false;
                return;
            }

            DrawCount++;

            VkDrawConfig drawCfg = batchEnvironmentValid ? batchEnvironmentCfg : currentCfg;
            DrawAnalysis drawAnalysis = batchEnvironmentValid ? batchEnvironmentAnalysis : currentDrawAnalysis;
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            // Vertices were written directly into the persistently mapped vertex ring
            // as primitives arrived. Flush only records the draw using that contiguous range.
            cmd = device.CurrentCommandBuffer; // the ring rollover may have switched buffers

            // Draw constants upload.
            float zmax = drawCfg.ZPsm switch
            {
                GSPsm.PSMZ24 => 16777215.0f,
                GSPsm.PSMZ16 => 65535.0f,
                GSPsm.PSMZ16S => 65535.0f,
                _ => 4294967295.0f,
            };
            var ubo = new DrawUbo
            {
                ResolutionScale = VkSurfaceCache.RenderScale,
                // A point or line is one GS pixel across: centred on that pixel's image
                // pixels, which sample from its native point to (S-1)/S past it.
                PointLineShift = VkSurfaceCache.RenderScale == 1f ? 0f : 0.5f - 0.5f / VkSurfaceCache.RenderScale,
                // Most sprites have real 12.4 subpixel edges. Snapping every enhanced
                // sprite back to integer GS pixels throws away that geometry detail.
                // Keep snapping only for detected pixel-exact texture-shuffle transfers.
                SpriteSnap = 0f,
                RtScaleX = 2.0f / ViewportGsExtent(boundColor.Width),
                RtScaleY = 2.0f / ViewportGsExtent(boundColor.Height),
                ZScale = 1.0f / zmax,
                PixelCenterOffset = VkSurfaceCache.RenderScale == 1f ? NativePixelCenterOffset
                    : 0.5f / VkSurfaceCache.RenderScale - (0.05f / 16.0f),
                FogR = (drawCfg.FogColor & 0xFF) / 255.0f,
                FogG = ((drawCfg.FogColor >> 8) & 0xFF) / 255.0f,
                FogB = ((drawCfg.FogColor >> 16) & 0xFF) / 255.0f,
                Ate = drawCfg.AlphaTestEnabled && !drawAnalysis.AlphaTestDecidesNothing ? 1u : 0u,
                Atst = drawCfg.AlphaTest,
                Aref = drawCfg.AlphaRef,
                Afail = drawCfg.AlphaFail,
                ScanMask = drawCfg.ScanMask,
                FogEnabled = drawCfg.FogEnabled ? 1u : 0u,
                Aa1Enabled = drawCfg.Aa1Enabled ? 1u : 0u,
                PrimClass = drawCfg.PrimClass,
            };

            VkColorTarget texSource = null;
            // A CT32 target an indexed texture is read from in place (TexRead8 overlay).
            VkColorTarget texOverlay = null;
            // Above scale 1: an 8/4-bit texture whose pages hold a resident color target
            // (TexFlags bit 256, the native-sample read).
            bool indexedFramebufferRead = false;
            bool texIsSelf = false;
            bool liveHighLaneSource = false;
            int texSourceX = 0, texSourceY = 0;
            uint flushTexPsm = (uint)((drawCfg.Tex0 >> 20) & 0x3FUL);
            uint flushTexWidth = Math.Max(64u, (uint)((drawCfg.Tex0 >> 14) & 0x3FUL) * 64u);
            uint texMxl = Math.Min(6u, (uint)((drawCfg.Tex1 >> 2) & 0x7UL));
            uint texMmin = (uint)((drawCfg.Tex1 >> 6) & 0x7UL);
            bool mipMappedTexture = drawCfg.TextureEnabled && texMxl != 0u && texMmin >= 2u && texMmin <= 5u;
            uint currentMmag = (uint)((drawCfg.Tex1 >> 5) & 1UL);
            uint currentMmin = (uint)((drawCfg.Tex1 >> 6) & 7UL);
            uint shuffleChannels = DetectTextureShuffleChannels(flushTexPsm,
                currentMmag != 0u || currentMmin == 1u || currentMmin == 4u || currentMmin == 5u);
            // While this batch's primitive spans are still recorded: the 32-bit channels a
            // 16-bit FRAME write reaches, for its aliases (PublishDrawAliases).
            batchCt16Channels = Ct16WriteCt32Channels(in drawCfg);
            bool textureShuffle = shuffleChannels != 0u;
            // The shuffle's pixel-mask operation does not by itself require a
            // native-VRAM texture. For an exact same-format, same-pitch feedback
            // read, the ordered target shadow preserves its physical pixels.
            // Different GS storage views still require a bit-exact VRAM read.
            bool residentShuffle = textureShuffle && VkSurfaceCache.RenderScale > 1f &&
                boundColor != null && drawCfg.TexBaseBytes == boundColor.BaseBytes &&
                flushTexPsm == boundColor.Psm && flushTexWidth == Math.Max(64u, boundColor.Fbw);
            if (textureShuffle && VkSurfaceCache.RenderScale > 1f)
                ubo.SpriteSnap = 1f;
            const uint textureShuffleWriteMask = 0xFu;
            int requestedTexW = 1 << (int)((drawCfg.Tex0 >> 26) & 0xFUL);
            int requestedTexH = 1 << (int)((drawCfg.Tex0 >> 30) & 0xFUL);
            bool cacheTextureRegion = CanCacheTextureRegion(in drawCfg, requestedTexW, requestedTexH);
            bool cacheMipTexture = mipMappedTexture && !textureShuffle &&
                requestedTexW <= 1024 && requestedTexH <= 1024 && cacheTextureRegion;

            // Texel rectangle this batch samples (decoded-texture path); whole image by default.
            int needX0 = 0, needY0 = 0, needX1 = int.MaxValue, needY1 = int.MaxValue;
            VkDecodedTexture decodedCurrentHit = null;
            if (drawCfg.TextureEnabled)
            {
                if (textureShuffle && !residentShuffle)
                {
                    uint shuffleHeight = 1u << (int)((drawCfg.Tex0 >> 30) & 0xFUL);
                    ResolveTargetsOverlappingRect(drawCfg.TexBaseBytes, flushTexWidth, flushTexPsm, 0, 0, (int)flushTexWidth, (int)shuffleHeight);
                }
                // Raw mip sampling reads every selected MIPTBP layer directly from GS
                // local memory. Resolve all live target/depth residents which back the
                // complete chain, not only TEX0 level 0.
                if ((mipMappedTexture && !cacheMipTexture) || !cacheTextureRegion)
                {
                    GSState.TextureState mipTex = GSState.DecodeTex0(drawCfg.Tex0);
                    ResolveMipTargetsOverlapping(in drawCfg, in mipTex, mipMappedTexture ? texMxl : 0);
                }
                else if (!cacheMipTexture && IsDepthPsm(flushTexPsm))
                {
                    ResolveTargetsOverlappingRect(drawCfg.TexBaseBytes, flushTexWidth, flushTexPsm,
                        0, 0, requestedTexW, requestedTexH);
                }
                bool requireTextureAlpha = ((drawCfg.Tex0 >> 34) & 1UL) != 0UL;

                // Coverage check only -- does not affect the shader's own UV scaling,
                // which reads the unshrunk declared TW/TH via ubo.TexWh separately.
                bool coverageUv = batchBoundsValid && drawCfg.UseUV;
                bool coverageLinear = currentMmag != 0u || currentMmin == 1u || currentMmin == 4u || currentMmin == 5u;
                int coverageW = TextureAxisExtent(requestedTexW, batchMinU, batchMaxU,
                    coverageUv, (uint)(drawCfg.Clamp & 3UL), (int)((drawCfg.Clamp >> 4) & 1023UL),
                    (int)((drawCfg.Clamp >> 14) & 1023UL), coverageLinear);
                int coverageH = TextureAxisExtent(requestedTexH, batchMinV, batchMaxV,
                    coverageUv, (uint)((drawCfg.Clamp >> 2) & 3UL), (int)((drawCfg.Clamp >> 24) & 1023UL),
                    (int)((drawCfg.Clamp >> 34) & 1023UL), coverageLinear);

                // The texels this batch samples, for the decoded-texture path. A bounded STQ
                // batch (TrackBatchVertex) is a span like a UV one, widened by a texel each
                // way for the host's float division and interpolation.
                bool sampledStq = batchBoundsValid && !drawCfg.UseUV && !batchStqUnbounded;
                int stqMargin = sampledStq ? 16 : 0;
                TextureAxisRange(requestedTexW, batchMinU - stqMargin, batchMaxU + stqMargin, coverageUv || sampledStq,
                    (uint)(drawCfg.Clamp & 3UL), (int)((drawCfg.Clamp >> 4) & 1023UL), (int)((drawCfg.Clamp >> 14) & 1023UL),
                    coverageLinear, out needX0, out needX1);
                TextureAxisRange(requestedTexH, batchMinV - stqMargin, batchMaxV + stqMargin, coverageUv || sampledStq,
                    (uint)((drawCfg.Clamp >> 2) & 3UL), (int)((drawCfg.Clamp >> 24) & 1023UL), (int)((drawCfg.Clamp >> 34) & 1023UL),
                    coverageLinear, out needY0, out needY1);

                // An 8/4-bit texture over a 32-bit target holding draws not yet in GS memory:
                // read the target's bytes in the shader (TexRead8) rather than write it back
                // and decode -- in-place 8-bit passes sample their own and each other's
                // framebuffers through PSMT8 thousands of times a frame, and every write-back
                // and decode was a render-pass break.
                if (!mipMappedTexture && !textureShuffle &&
                    (flushTexPsm == GSPsm.PSMT8 || flushTexPsm == GSPsm.PSMT4))
                {
                    texOverlay = FindIndexedTextureOverlay(drawCfg.TexBaseBytes,
                        (uint)((drawCfg.Tex0 >> 14) & 0x3FUL), flushTexPsm,
                        Math.Max(0, needX0), Math.Max(0, needY0),
                        Math.Min(requestedTexW, needX1), Math.Min(requestedTexH, needY1));
                    indexedFramebufferRead = VkSurfaceCache.RenderScale > 1f && (texOverlay != null ||
                        IndexedTextureInCurrentColorTarget(drawCfg.TexBaseBytes,
                            (uint)((drawCfg.Tex0 >> 14) & 0x3FUL), flushTexPsm,
                            Math.Max(0, needX0), Math.Max(0, needY0),
                            Math.Min(requestedTexW, needX1), Math.Min(requestedTexH, needY1)));
                    if (texOverlay != null)
                    {
                        // FindIndexedTextureOverlay proved that the requested pages
                        // contain current image pixels. Do not reconcile unrelated
                        // dirty pages here: an AliasPending view still owns its
                        // unaffected pages, and importing the whole view destroys
                        // enhanced content outside this indexed read. Normal binding
                        // still reconciles dirty pages before subsequent writes.
                        if (texOverlay.Dirty.Count != 0 && !texOverlay.AliasPending)
                            UpdateTargetIfDirty(texOverlay);
                        if (texOverlay.PendingSampleBarrier)
                        {
                            EndRenderingIfOpen();
                            BarrierTargetForSampling(texOverlay);
                        }
                    }
                }

                // At enhanced resolution a decoded GS-VRAM texture is only native-sized,
                // even when its bytes are still current. Prefer a compatible resident
                // framebuffer image first: a native decoded-cache hit otherwise masks the
                // finer pixels still held by that target after a GS-memory resolve.
                // Keep the original decoded-first route for native rendering and for
                // texture formats/operations which cannot sample a resident target.
                bool preferEnhancedTarget = VkSurfaceCache.RenderScale > 1f && texOverlay == null &&
                    !mipMappedTexture && cacheTextureRegion && (!textureShuffle || residentShuffle) &&
                    !IsDepthPsm(flushTexPsm);
                if (preferEnhancedTarget)
                {
                    texSource = ResolveCachedTargetTextureSource(drawCfg.TexBaseBytes,
                        flushTexWidth, flushTexPsm, coverageW, coverageH,
                        requireTextureAlpha, out texSourceX, out texSourceY);
                    // Keep a resident target even if it is also the current draw
                    // target. The feedback path below samples its ordered live image
                    // or high-resolution shadow; switching to a native decoded VRAM
                    // texture would destroy previously rendered subpixel detail.
                    // Native rendering keeps the existing decoded-first selection.
                    // A shuffled read must use the currently bound view only. A
                    // region match from another alias can be byte-incompatible
                    // despite covering the requested coordinates.
                    if (residentShuffle && texSource != null && !ReferenceEquals(texSource, boundColor))
                    {
                        texSource = null;
                        texSourceX = texSourceY = 0;
                    }
                }
                if (textureShuffle && residentShuffle && texSource == null)
                {
                    // The exact live view was not fully current. Preserve the
                    // original byte-accurate GS-VRAM path in that case.
                    uint shuffleHeight = 1u << (int)((drawCfg.Tex0 >> 30) & 0xFUL);
                    ResolveTargetsOverlappingRect(drawCfg.TexBaseBytes, flushTexWidth, flushTexPsm,
                        0, 0, (int)flushTexWidth, (int)shuffleHeight);
                }

                // A decoded image that is still current for every column this batch samples
                // matches GS memory. Prefer it whenever no compatible enhanced target was
                // found; ordinary cached textures still avoid unnecessary resolves/decodes.
                if (texSource == null && decodedCurrentHit == null && texOverlay == null &&
                    !mipMappedTexture && cacheTextureRegion && !textureShuffle && !IsDepthPsm(flushTexPsm))
                {
                    ResolveStaticTextureState();
                    decodedCurrentHit = FindCurrentDecodedTexture(in drawCfg, in cachedTextureState, needX0, needY0, needX1, needY1);
                }

                if (!preferEnhancedTarget && texOverlay == null && !cacheMipTexture &&
                    cacheTextureRegion && decodedCurrentHit == null)
                    texSource = ResolveCachedTargetTextureSource(drawCfg.TexBaseBytes,
                        flushTexWidth, flushTexPsm, coverageW, coverageH,
                        requireTextureAlpha, out texSourceX, out texSourceY);
                bool highLaneLinear = texSource != null && IsHighLanePsm(flushTexPsm) &&
                    (currentMmag != 0u || currentMmin == 1u || currentMmin == 4u || currentMmin == 5u);
                if (highLaneLinear && texSource != null)
                {
                    ResolveTargetToVram(texSource);
                    texSource = null;
                    texSourceX = texSourceY = 0;
                }

                if (texSource != null)
                {
                    UpdateTargetIfDirty(texSource);

                    // Revalidate after pending dirty imports: UpdateTargetIfDirty can
                    // alter channel validity without changing the cache generation.
                    if (!TargetUsableForSourceRect(texSource, texSourceX, texSourceY,
                        coverageW, coverageH,
                        requireRgb: TextureSourceNeedsRgb(flushTexPsm),
                        requireAlpha: TextureSourceNeedsAlpha(flushTexPsm, requireTextureAlpha)))
                    {
                        ResolveTargetToVram(texSource);
                        texSource = null;
                        texSourceX = texSourceY = 0;
                    }

                    if (texSource != null && mipMappedTexture)
                    {
                        ResolveTargetToVram(texSource);
                        texSource = null;
                        texSourceX = texSourceY = 0;
                    }
                    else if (texSource != null)
                    {
                        texIsSelf = ReferenceEquals(texSource, boundColor);
                        if (!texIsSelf && texSource.PendingSampleBarrier)
                        {
                            EndRenderingIfOpen();
                            BarrierTargetForSampling(texSource);
                        }
                    }
                }
            }

            VkDecodedTexture decoded = null;
            if (drawCfg.TextureEnabled)
            {
                ResolveStaticTextureState();
                GSState.TextureState tex = cachedTextureState;
                ubo.Mmag = cachedMmag;
                ubo.Mmin = cachedMmin;

                ulong mip1 = drawCfg.MipTbp1;
                ulong mip2 = drawCfg.MipTbp2;
                ubo.MipTbp1 = (uint)(mip1 & 0x3FFFUL);
                ubo.MipTbw1 = (uint)((mip1 >> 14) & 0x3FUL);
                ubo.MipTbp2 = (uint)((mip1 >> 20) & 0x3FFFUL);
                ubo.MipTbw2 = (uint)((mip1 >> 34) & 0x3FUL);
                ubo.MipTbp3 = (uint)((mip1 >> 40) & 0x3FFFUL);
                ubo.MipTbw3 = (uint)((mip1 >> 54) & 0x3FUL);
                ubo.MipTbp4 = (uint)(mip2 & 0x3FFFUL);
                ubo.MipTbw4 = (uint)((mip2 >> 14) & 0x3FUL);
                ubo.MipTbp5 = (uint)((mip2 >> 20) & 0x3FFFUL);
                ubo.MipTbw5 = (uint)((mip2 >> 34) & 0x3FUL);
                ubo.MipTbp6 = (uint)((mip2 >> 40) & 0x3FFFUL);
                ubo.MipTbw6 = (uint)((mip2 >> 54) & 0x3FUL);
                ubo.LodLcm = (uint)(drawCfg.Tex1 & 1UL);
                ubo.LodMxl = Math.Min(6u, (uint)((drawCfg.Tex1 >> 2) & 0x7UL));
                ubo.LodMtba = (uint)((drawCfg.Tex1 >> 9) & 1UL);
                uint lodL = (uint)((drawCfg.Tex1 >> 19) & 0x3UL);
                uint lodK = (uint)((drawCfg.Tex1 >> 32) & 0xFFFUL);
                ubo.LodLK = lodL | (lodK << 8);

                // Cache all addressable mip levels together; unusual region addressing
                // keeps the raw sampler and its immutable palette snapshot.
                if (texOverlay == null && texSource == null && cacheTextureRegion && (!mipMappedTexture || cacheMipTexture) && !textureShuffle)
                {
                    // A rejected live-target source does not mean GS local memory is
                    // current. Materialize any overlapping GPU-written color/depth
                    // residents before decoding TEX0 from VRAM.
                    if (decodedCurrentHit != null)
                    {
                        TouchDecodedTexture(decodedCurrentHit);
                        decoded = decodedCurrentHit;
                    }
                    else
                    {
                        decoded = GetOrDecodeTexture(in drawCfg, in tex, maxLevel: cacheMipTexture ? texMxl : 0,
                            needX0: needX0, needY0: needY0, needX1: needX1, needY1: needY1);
                    }
                }

                ubo.Tbp = tex.TBP0;
                ubo.Tbw = tex.TBW == 0 ? 1u : tex.TBW;
                ubo.TexPsm = tex.PSM;
                ubo.TexWh = tex.Width | (tex.Height << 16);
                ubo.Tcc = tex.TCC;
                ubo.Tfx = tex.TFX;
                ubo.Cbp = tex.CBP;
                ubo.Cpsm = tex.CPSM;
                ubo.Csa = tex.CSA;
                ubo.Csm = tex.CSM;
                ubo.ClutCbw = cachedClutCbw;
                ubo.ClutCouCov = cachedClutCouCov;
                ubo.WmsWmt = cachedWmsWmt;
                ubo.MinMaxU = cachedMinMaxU;
                ubo.MinMaxV = cachedMinMaxV;
                liveHighLaneSource = texSource != null && IsHighLanePsm(tex.PSM);
                ubo.TexFlags = 1u | (drawCfg.UseUV ? 2u : 0u)
                    | (texSource != null || decoded != null ? 8u : 0u)
                    | (decoded != null ? 16u : 0u)
                    | (decoded != null && cacheMipTexture ? 128u : 0u)
                    | (liveHighLaneSource ? 32u : 0u)
                    | (texSource != null && tex.PSM == GSPsm.PSMCT24 ? 64u : 0u)
                    // A texture shuffle of native GS data (VRAM or a decoded texture, not a
                    // resident upscaled target) moves exact data: every physical fragment of
                    // a GS pixel reads that pixel's native sample. Continuous UV let a 16-wide
                    // block's last column read the next 8-column group -- the other halfword
                    // (God of War II's depth-to-alpha shuffle: alpha dashes at 720p).
                    | (indexedFramebufferRead || (textureShuffle && texSource == null &&
                        VkSurfaceCache.RenderScale > 1f && !NoShuffleNativeSample) ? 256u : 0u)
                    | (texSource != null && tex.TCC != 0u &&
                        (tex.PSM == GSPsm.PSMCT16 || tex.PSM == GSPsm.PSMCT16S) ? 512u : 0u);
                ubo.Ta0 = cachedTa0;
                ubo.Ta1 = cachedTa1;
                ubo.Aem = cachedAem;
                if (decoded != null)
                {
                    ubo.RtTexW = (uint)decoded.Width;
                    ubo.RtTexH = (uint)decoded.Height;
                    // The image holds a window of the texture: fetch at texel - window.
                    ubo.TexSourceX = unchecked((uint)-decoded.WindowX0);
                    ubo.TexSourceY = unchecked((uint)-decoded.WindowY0);
                }
                else if (texSource != null)
                {
                    ubo.RtTexW = (uint)texSource.Width;
                    ubo.RtTexH = (uint)texSource.Height;
                    ubo.TexSourceX = (uint)Math.Max(0, texSourceX);
                    ubo.TexSourceY = (uint)Math.Max(0, texSourceY);

                    // The GS covers whole destination pixels for a sprite, even when its
                    // final 12.4 edge lies partway through the last covered pixel. A
                    // tiled framebuffer copy must cover every physical pixel belonging
                    // to each of those GS pixels or high-resolution gaps appear at the
                    // tile boundaries. Keep the unsnapped source UV interpolation in the
                    // fragment shader; snap coverage only for resident target copies.
                    if (VkSurfaceCache.RenderScale > 1f && drawCfg.PrimClass == 3u)
                        ubo.SpriteSnap = 1f;
                }
                else if (texOverlay != null)
                {
                    // TexRead8: target base (256-byte blocks), pitch and whole rows in pages.
                    uint overlayPitchPages = Math.Max(64u, texOverlay.Fbw) / 64u;
                    uint overlayRows = (uint)texOverlay.Height / 32u;
                    ubo.TexSourcePad1 = 0x80000000u | ((texOverlay.BaseBytes >> 8) & 0x3FFFu) |
                        ((overlayPitchPages & 0x3Fu) << 14) | ((overlayRows & 0x7Fu) << 20);
                }
            }
            // Pure blend/depth/AFAIL derivation is cached at SetState() time.
            ulong blendBits = cachedBlendBits;
            VkPipelineColorBlendAttachmentState blendState = cachedBlendState;
            float constant = cachedBlendConstant;
            bool needsFeedback = drawAnalysis.NeedsFeedback;
            uint blendFlags = cachedBlendFlags;
            uint clampAfter = drawAnalysis.ClampAfter;
            if (drawAnalysis.BlendNeedsLowVertexAlpha && batchHasHighSourceAlpha)
            {
                uint highFlags;
                (blendBits, blendState, constant, highFlags) = ResolveBlend(in drawCfg, false, drawAnalysis.AsMaxHigh);
                if ((highFlags & 1u) == 0u)
                {
                    // The high variant is a hardware blend: its clamp after the blend
                    // (two-way, per wave below) instead of the destination read.
                    blendFlags = (blendFlags & ~0x301u) | (highFlags & 0x300u);
                    clampAfter = (highFlags >> 10) & 3u;
                }
                else
                {
                    needsFeedback = true;
                    blendFlags = (blendFlags & ~0x300u) | 1u | (highFlags & 0x300u);
                    clampAfter = 0u;
                }
            }
            // A two-way clamp holds per wave of non-overlapping primitives (each pixel blends
            // once per wave): the ordered alpha-test passes form those waves, a single-pass
            // batch is split into them below, and one primitive is one wave.
            bool clampWaves = batchPrimitiveCount > 1 && batchPrimitiveCount < batchPrimitiveSpans.Length &&
                (!drawAnalysis.TwoPassAfail || !drawAnalysis.SkipPass1);
            if (clampAfter != 0u && (texIsSelf || (clampAfter == 3u && !clampWaves && batchPrimitiveCount != 1)))
            {
                // A batch sampling its own target would read the unclamped sums of its
                // earlier primitives, and a two-way clamp needs its waves: the exact
                // shader blend instead.
                (blendBits, blendState, constant, _) = ResolveBlend(in drawCfg, true, drawAnalysis.AsMaxHigh);
                needsFeedback = true;
                blendFlags = (blendFlags & ~0x300u) | 1u;
                clampAfter = 0u;
            }
            // Never compile in a draw: a hardware-blend batch whose pipelines are not built
            // yet blends in the shader meanwhile (the same equation, exactly), while the
            // background compilers build them (PrebuildPipelines).
            if (!needsFeedback)
            {
                bool predictFast = !mipMappedTexture && !textureShuffle && !texIsSelf && !liveHighLaneSource &&
                    texOverlay == null && (!drawCfg.TextureEnabled || decoded != null || texSource != null);
                if (!EnsureDrawPipelinesReady(batchTopology, blendBits, in blendState,
                        drawAnalysis.PrimaryWriteMaskVariant, drawAnalysis.AfailWriteMaskVariant, drawAnalysis.TwoPassAfail,
                        ubo.FragmentDepthClamp != 0u, predictFast))
                {
                    (blendBits, blendState, constant, _) = ResolveBlend(in drawCfg, true, drawAnalysis.AsMaxHigh);
                    needsFeedback = true;
                    blendFlags = (blendFlags & ~0x300u) | 1u;
                    clampAfter = 0u;
                    Diagnostics.Headless.PipelineFallback(); // DIAG
                }
            }
            if (StateDiffSpec != null && clampAfter == 3u && Diagnostics.Headless.VBlankNow >= StateDiffSpec[0] && Diagnostics.Headless.VBlankNow <= StateDiffSpec[1]) // DIAG
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Gray, $"[CLAMP3] alpha {drawCfg.Alpha & 0xFF:X2} fix {(drawCfg.Alpha >> 32) & 0xFF:X2} tme {(drawCfg.TextureEnabled ? 1 : 0)} tcc {(drawCfg.Tex0 >> 34) & 1} tfx {(drawCfg.Tex0 >> 35) & 3} psm {(drawCfg.Tex0 >> 20) & 0x3F:X2} cpsm {(drawCfg.Tex0 >> 51) & 0xF:X} atKnown {(drawAnalysis.AtKnown ? 1 : 0)} at {drawAnalysis.AtMin:X2}-{drawAnalysis.AtMax:X2} va {batchAlphaMin:X2}-{batchAlphaMax:X2} prims {batchPrimitiveCount}");
            if (needsFeedback) Diagnostics.FeedbackBatch(drawAnalysis.EffectiveDate, drawAnalysis.EffectiveFbMask != 0u, (cachedBlendFlags & 1u) != 0u, drawAnalysis.BlendNeedsLowVertexAlpha && batchHasHighSourceAlpha, texIsSelf, drawAnalysis.TwoPassAfail, drawCfg.Alpha); // DIAG

            // The affected GS memory region is defined by the primitive batch's
            // actual native-coordinate bounds, clipped by SCISSOR, define which target
            // pixels were touched. Do not dirty from FBP through MaxDrawnY or pretend the
            // whole scissor was drawn for a tiny icon/glyph batch.
            // Scissor and batch bounds are both in bound-target pixels (a draw inside a
            // container carries its page offset).
            int drawX0 = Math.Max(0, drawCfg.ScissorX0 + boundOffsetX);
            int drawY0 = Math.Max(0, drawCfg.ScissorY0 + boundOffsetY);
            int drawX1 = Math.Min(boundColor.Width, drawCfg.ScissorX1 + 1 + boundOffsetX);
            int drawY1 = Math.Min(boundColor.Height, drawCfg.ScissorY1 + 1 + boundOffsetY);
            //
            // Covered pixels, right/bottom exclusive: the GS samples at integer pixel
            // positions and a primitive's right/bottom edge is not drawn, so an edge
            // at 448.0 ends at row 447. Fractional edges round up to the next integer
            // (12.4 fixed point: +15 then >> 4); a batch with no extent on an axis
            // (a point, a 1-pixel line) still covers its pixel. The old ceil + 1
            // made a 640x448 frame 641x449, and its 449th line -- the first line of
            // the next page row -- was marked and resolved over whatever lived
            // there (e.g. a buffer backed up at 0x240000 under a 0x118000 frame).
            if (batchBoundsValid)
            {
                int primX0 = (batchMinX + 15) >> 4;
                int primY0 = (batchMinY + 15) >> 4;
                int primX1 = (batchMaxX + 15) >> 4;
                int primY1 = (batchMaxY + 15) >> 4;
                if (primX1 == primX0) primX1++;
                if (primY1 == primY0) primY1++;
                if (primX0 > drawX0) drawX0 = primX0;
                if (primY0 > drawY0) drawY0 = primY0;
                if (primX1 < drawX1) drawX1 = primX1;
                if (primY1 < drawY1) drawY1 = primY1;
            }
            if (drawX1 <= drawX0 || drawY1 <= drawY0)
            {
                drawX0 = Math.Max(0, drawCfg.ScissorX0 + boundOffsetX);
                drawY0 = Math.Max(0, drawCfg.ScissorY0 + boundOffsetY);
                drawX1 = Math.Min(boundColor.Width, drawCfg.ScissorX1 + 1 + boundOffsetX);
                drawY1 = Math.Min(boundColor.Height, drawCfg.ScissorY1 + 1 + boundOffsetY);
            }

            ubo.BlendA = cachedBlendA;
            ubo.BlendB = cachedBlendB;
            ubo.BlendC = cachedBlendC;
            ubo.BlendD = cachedBlendD;
            ubo.BlendFix = cachedBlendFix;
            ubo.BlendFlags = blendFlags;
            ubo.FbMask = drawAnalysis.EffectiveFbMask;
            ubo.FramePsm = drawCfg.FramePsm;
            ubo.DimxLo = (uint)(drawCfg.Dimx & 0xFFFFFFFFUL);
            ubo.DimxHi = (uint)(drawCfg.Dimx >> 32);
            ubo.DepthPsm = drawCfg.ZPsm;
            // Preserve the GS depth plane across an overflowing 16/24-bit endpoint.
            // Ordinary and constant-depth draws retain fixed-function depth output.
            ubo.FragmentDepthClamp = NeedsFragmentDepthClamp(in drawCfg, batchMinZ, batchMaxZ) ? 1u : 0u;
            ubo.Aa1DepthOnly = 0u;
            // These targets retain native 16-bit coordinates/storage. The GS addressing
            // already performs the shuffle; 32-bit lane routing here would apply it twice.
            ubo.ShuffleChannels = 0u;

            cmd = device.CurrentCommandBuffer; // texture decode may have rolled the submission over

            // Pending imports that are RGB only (Z24 writes over this view's pages) can wait
            // while draws write only the alpha byte and do not sample this image: such a
            // draw neither reads nor changes RGB, and the import later writes only RGB,
            // from GS memory as it is then. Its resolve writes only alpha (see
            // ResolveTargetToVram), so nothing stale reaches GS memory meanwhile.
            bool rgbImportWaits = !boundColor.AliasPending && boundColor.Dirty.Count != 0 &&
                boundColor.Dirty.Count <= 64 && boundColor.Psm == GSPsm.PSMCT32 &&
                drawCfg.FrameColorFormat == GSPsm.PSMCT32 &&
                (drawCfg.EffectiveFbMask & 0x00FFFFFFu) == 0x00FFFFFFu &&
                !ReferenceEquals(texSource, boundColor) && !ReferenceEquals(texOverlay, boundColor) &&
                boundColor.DirtyRgbOnly();
            if ((boundColor.AliasPending || boundColor.Dirty.Count > 0) && !rgbImportWaits)
            {
                UpdateTargetIfDirty(boundColor);
                cmd = device.CurrentCommandBuffer;
            }
            // ZTE=0 neither reads nor writes Z, and neither does ZTST=ALWAYS without an
            // effective Z write (ZMSK, or an alpha test that always fails into FB_ONLY /
            // RGB_ONLY / KEEP). Leave an inactive aliased depth view pending instead of
            // resolving its writers on every color-only draw -- strips drawn with ZTE on,
            // ALWAYS, ATST NEVER + FB_ONLY, ended the render pass ~36K times a second here.
            bool drawUsesDepth = drawCfg.DepthTestEnabled &&
                (drawAnalysis.DepthOp != VkCompareOp.Always || drawAnalysis.AfailDepthWrite ||
                 (!drawAnalysis.SkipPass1 && drawCfg.DepthWrite));
            if (drawUsesDepth && (boundDepth.AliasPending || boundDepth.Dirty.Count > 0))
            {
                UpdateTargetIfDirty(boundDepth);
                cmd = device.CurrentCommandBuffer;
            }

            // Reserve BOTH passes' uniform slots before anything is recorded for this
            // flush: a rollover is safe here, and later allocation can never fail —
            // the old mid-batch "drop the pass" path silently deleted draws on heavy
            // frames (missing UI elements, alternating half-drawn frames).
            bool twoPassAfail = drawAnalysis.TwoPassAfail;

            uint primaryWriteMaskVariant = drawAnalysis.PrimaryWriteMaskVariant;
            uint afailWriteMaskVariant = drawAnalysis.AfailWriteMaskVariant;

            bool drawReadsClutInFragment = drawCfg.TextureEnabled &&
                (liveHighLaneSource || (decoded == null && IsIndexedPsm(flushTexPsm)));
            int uboBytes = sizeof(DrawUbo);
            int uboAlign = (int)device.UboOffsetAlignment;
            // One block for both AFAIL passes: the pass is the draw's firstInstance, so no
            // draw of a wave has to rebind it.
            ulong uboOffset1 = 0;
            byte* uboPtr1 = null;
            if (!uniformRing.CanAllocateRepeated(uboBytes, uboAlign, 1) ||
                (drawReadsClutInFragment && !CanReuseClutSnapshot() && !storageRing.CanAllocate((int)ClutSizeBytes, 4)))
            {
                RolloverSubmit();
                cmd = device.CurrentCommandBuffer;
            }

            if (!uniformRing.Allocate(uboBytes, uboAlign, out uboOffset1, out uboPtr1))
            {
                batchCount = 0;
                batchIndexCount = 0;
                batchEnvironmentValid = false;
                return;
            }

            if (drawReadsClutInFragment)
            {
                ubo.ClutSnapshotBase = CaptureClutSnapshot();
                cmd = device.CurrentCommandBuffer;
            }

            bool fullFeedbackBarrier = (needsFeedback && batchPrimitiveOverlap && !FeedbackOrderFree(in drawCfg, in drawAnalysis)) ||
                (texIsSelf && batchPrimitiveCount > 1);
            // Attachment-feedback-loop layout is also the ordered overlapping tier.
            // Non-overlap batches stay in one rendering instance. Dependency-wave
            // batches use the same live attachment, but insert an explicit GPU image
            // dependency between waves so later fragments observe earlier color writes.
            bool nativeFeedbackLoop = device.HasAttachmentFeedbackLoopLayout &&
                (needsFeedback || texIsSelf);

            VkImageView feedbackView = nativeFeedbackLoop ? boundColor.View : dummyView;
            if ((needsFeedback || texIsSelf) && !fullFeedbackBarrier && !nativeFeedbackLoop)
            {
                int feedbackX0 = drawX0;
                int feedbackY0 = drawY0;
                int feedbackX1 = drawX1;
                int feedbackY1 = drawY1;

                // A framebuffer-texture feedback draw reads from the TEX0 source
                // region, which is not necessarily the destination primitive region.
                // Refresh the union so the shadow contains both destination history
                // needed by DATE/software blending and the actual self-texture source.
                if (texIsSelf)
                {
                    int texW = (int)(ubo.TexWh & 0xFFFFu);
                    int texH = (int)(ubo.TexWh >> 16);
                    int sourceX0 = texSourceX;
                    int sourceY0 = texSourceY;
                    int sourceX1 = sourceX0 + Math.Max(1, texW);
                    int sourceY1 = sourceY0 + Math.Max(1, texH);

                    feedbackX0 = Math.Min(feedbackX0, sourceX0);
                    feedbackY0 = Math.Min(feedbackY0, sourceY0);
                    feedbackX1 = Math.Max(feedbackX1, sourceX1);
                    feedbackY1 = Math.Max(feedbackY1, sourceY1);
                }

                feedbackView = RefreshFeedbackShadow(feedbackX0, feedbackY0, feedbackX1, feedbackY1);
            }

            // What this draw reads of the bound target and what it writes. DATE reads the
            // draw's own pixels. A self-sampling draw reads the texels it samples -- the
            // UV/wrap range TextureAxisRange worked out above, which is one target pixel
            // per texel when the texture and target pixel sizes agree (otherwise, and for
            // STQ, the whole declared texture). Blending reads the destination through the
            // ordered fixed-function blender, not as a sampled read.
            int feedbackReadX0 = int.MaxValue, feedbackReadY0 = int.MaxValue;
            int feedbackReadX1 = int.MinValue, feedbackReadY1 = int.MinValue;
            if (needsFeedback || !texIsSelf)
            {
                feedbackReadX0 = drawX0; feedbackReadY0 = drawY0;
                feedbackReadX1 = drawX1; feedbackReadY1 = drawY1;
            }
            if (nativeFeedbackLoop && texIsSelf)
            {
                int selfTexW = (int)(ubo.TexWh & 0xFFFFu);
                int selfTexH = (int)(ubo.TexWh >> 16);
                int sx0 = 0, sy0 = 0, sx1 = Math.Max(1, selfTexW), sy1 = Math.Max(1, selfTexH);
                bool texelIsPixel = PsmBitsPerPixel(flushTexPsm) == PsmBitsPerPixel(boundColor.Psm);
                if (texelIsPixel && needX1 != int.MaxValue && needY1 != int.MaxValue)
                {
                    sx0 = Math.Max(0, needX0); sy0 = Math.Max(0, needY0);
                    sx1 = Math.Min(sx1, needX1); sy1 = Math.Min(sy1, needY1);
                    if (sx1 <= sx0) sx1 = sx0 + 1;
                    if (sy1 <= sy0) sy1 = sy0 + 1;
                }
                feedbackReadX0 = Math.Min(feedbackReadX0, texSourceX + sx0);
                feedbackReadY0 = Math.Min(feedbackReadY0, texSourceY + sy0);
                feedbackReadX1 = Math.Max(feedbackReadX1, texSourceX + sx1);
                feedbackReadY1 = Math.Max(feedbackReadY1, texSourceY + sy1);
            }
            bool feedbackDateOnly = needsFeedback && !texIsSelf;
            if (texIsSelf) Diagnostics.SelfSampleBatch(boundColor.BaseBytes, boundColor.Fbw, boundColor.Psm, boundColor.Width, boundColor.Height, drawCfg.TexBaseBytes, flushTexPsm, flushTexWidth, ubo.TexWh, texSourceX, texSourceY, needX0, needY0, needX1, needY1, drawX0, drawY0, drawX1, drawY1, feedbackReadX0, feedbackReadY0, feedbackReadX1, feedbackReadY1, batchPrimitiveCount); // DIAG

            // Destination-only feedback drawn as ordered waves (EmitOrderedNativeFeedbackWaves):
            // overlapping primitives, all recorded, and not the AFAIL two-pass ordering,
            // whose waves start fresh epochs of their own.
            bool wavesClaimPrimitives = feedbackDateOnly && fullFeedbackBarrier &&
                batchPrimitiveCount > 1 && batchPrimitiveCount < batchPrimitiveSpans.Length &&
                !(drawAnalysis.TwoPassAfail && !drawAnalysis.SkipPass1);
            if (nativeFeedbackLoop)
                BeginNativeColorFeedbackLoop(feedbackReadX0, feedbackReadY0, feedbackReadX1, feedbackReadY1,
                    drawX0, drawY0, drawX1, drawY1, feedbackDateOnly, ubo.PrimClass, wavesClaimPrimitives);
            // A draw that reads no destination, arriving while the feedback-loop pass is open
            // on this target, draws inside it (feedback-pass-compatible pipeline) instead of
            // closing it: a stream alternating hardware-blended and destination-reading
            // draws, and every switch ended one pass and began the other (~14K/s). Its writes
            // join the pass's write lists, and it barriers if it would overwrite pixels an
            // earlier feedback draw of the pass reads (WAR). AFAIL ordered passes restart the
            // pass's coverage epoch with their own waves, so one is followed by an in-pass
            // barrier that makes all of it visible (still far cheaper than a pass switch).
            bool feedbackPassenger = !nativeFeedbackLoop && renderingOpen && renderingIsFeedback &&
                feedbackLayoutActive && feedbackLayoutImage == boundColor.Image;
            if (feedbackPassenger && (feedbackPassRectsFull ||
                    FeedbackRectsTouch(feedbackPassReadRects, feedbackPassReadCount, drawX0, drawY0, drawX1, drawY1)))
                OrderedColorFeedbackBarrier();
            bool pipelineFeedbackLoop = nativeFeedbackLoop || feedbackPassenger;
            EnsureRenderingOpen(pipelineFeedbackLoop);

            // The draw's dynamic state, each set only when the recording does not already
            // hold it (consecutive draws mostly repeat all of it).
            cmd = device.CurrentCommandBuffer;
            bool dynCurrent = dynStateValid && dynStateRecording == device.RecordingSerial;
            if (!dynCurrent || dynTopology != batchTopology)
            {
                api.vkCmdSetPrimitiveTopology(cmd, batchTopology);
                if (batchTopology == VkPrimitiveTopology.LineList)
                    api.vkCmdSetLineWidth(cmd, DrawLineWidth());
            }
            // A draw inside a container: vertices stay FBP-relative and the viewport
            // origin moves them by the page offset (whole pages, so dither and scanline
            // phases are unchanged).
            if (!dynCurrent || dynViewX != boundOffsetX || dynViewY != boundOffsetY ||
                dynViewW != boundColor.Width || dynViewH != boundColor.Height)
                PhysViewport(cmd, boundOffsetX, boundOffsetY, boundColor.Width, boundColor.Height);

            int scX = Math.Max(0, drawCfg.ScissorX0 + boundOffsetX);
            int scY = Math.Max(0, drawCfg.ScissorY0 + boundOffsetY);
            int scW = Math.Max(1, Math.Min(boundColor.Width, drawCfg.ScissorX1 + 1 + boundOffsetX) - scX);
            int scH = Math.Max(1, Math.Min(boundColor.Height, drawCfg.ScissorY1 + 1 + boundOffsetY) - scY);
            if (!dynCurrent || dynScX != scX || dynScY != scY || dynScW != scW || dynScH != scH)
                PhysScissor(cmd, scX, scY, scW, scH);
            if (Diagnostics.Headless.LogPasses && boundColor.Width == 64 && boundColor.Height == 32) // DIAG
                Diagnostics.Headless.Log($"draw sc GS {scX},{scY} {scW}x{scH} (reg {drawCfg.ScissorX0},{drawCfg.ScissorY0}-{drawCfg.ScissorX1},{drawCfg.ScissorY1}) view {boundOffsetX},{boundOffsetY} {boundColor.Width}x{boundColor.Height} dynCurrent {dynCurrent}"); // DIAG

            // Z comparison is modeled as ALWAYS when ZTE=0; effective Z writes are masked in
            // draw analysis. Both are part of the draw pipelines (EmitDrawPass).
            drawDepthOp = drawAnalysis.DepthOp;

            float* blendConstants = stackalloc float[4] { constant, constant, constant, constant };
            if (!dynCurrent || BitConverter.SingleToUInt32Bits(dynBlendConstant) != BitConverter.SingleToUInt32Bits(constant))
                api.vkCmdSetBlendConstants(cmd, blendConstants);
            dynStateValid = true;
            dynStateRecording = device.RecordingSerial;
            dynTopology = batchTopology;
            dynViewX = boundOffsetX; dynViewY = boundOffsetY; dynViewW = boundColor.Width; dynViewH = boundColor.Height;
            dynScX = scX; dynScY = scY; dynScW = scW; dynScH = scH;
            dynBlendConstant = constant;

            api.vkCmdBindVertexBuffer(cmd, 0, vertexRing.Buffer, batchVertexOffset);
            if (batchIndexed)
                api.vkCmdBindIndexBuffer(cmd, indexRing.Buffer, batchIndexOffset, VkIndexType.Uint32);
            if (fullFeedbackBarrier && !nativeFeedbackLoop && boundColor.ShadowView == VkImageView.Null)
            {
                // The first feedback wave can sample TEX0 outside its destination.
                // Initialize those source tiles too; the shadow may be newly
                // allocated or retained from a recycled target.
                int refreshX0 = drawX0, refreshY0 = drawY0;
                int refreshX1 = drawX1, refreshY1 = drawY1;
                if (texIsSelf)
                {
                    refreshX0 = Math.Min(refreshX0, texSourceX);
                    refreshY0 = Math.Min(refreshY0, texSourceY);
                    refreshX1 = Math.Max(refreshX1, texSourceX + Math.Max(1, (int)(ubo.TexWh & 0xFFFFu)));
                    refreshY1 = Math.Max(refreshY1, texSourceY + Math.Max(1, (int)(ubo.TexWh >> 16)));
                }
                feedbackView = RefreshFeedbackShadow(refreshX0, refreshY0, refreshX1, refreshY1);
            }

            VkImageView texView = decoded != null
                ? decoded.View
                : texOverlay != null
                    ? (texIsSelf ? (nativeFeedbackLoop ? boundColor.View : boundColor.ShadowView) : texOverlay.View)
                : texSource == null ? dummyView :
                    (texIsSelf ? (nativeFeedbackLoop ? boundColor.View : boundColor.ShadowView) : texSource.View);
            VkImageLayout texLayout = texIsSelf && nativeFeedbackLoop
                ? AttachmentFeedbackLoopLayout : VkImageLayout.General;
            VkDescriptorSet texSet = GetOrCreateRtTexSet(texView, linearFilter: false, texLayout);
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, drawPipelineLayout, 1, texSet);
            VkDescriptorSet feedbackSet = GetOrCreateRtTexSet(feedbackView, linearFilter: false,
                nativeFeedbackLoop ? AttachmentFeedbackLoopLayout : VkImageLayout.General);
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, drawPipelineLayout, 2, feedbackSet);

            // AFAIL two-pass: pass 1 draws alpha-test-passing fragments with full
            // writes; pass 2 draws failing fragments with AFAIL-restricted writes
            // (FB_ONLY: no Z; ZB_ONLY: no color; RGB_ONLY: no alpha, no Z).
            bool skipPass1 = drawAnalysis.SkipPass1; // NEVER: nothing passes
            // A test whose outcome the alpha ranges decide for the whole batch: one pass.
            if (twoPassAfail && !skipPass1)
            {
                int alphaOutcome = AlphaOutcome(in drawCfg, in drawAnalysis,
                    decoded != null && texSource == null && !texIsSelf && !liveHighLaneSource && texOverlay == null);
                Diagnostics.AfailOutcomes[alphaOutcome] += batchPrimitiveCount; // DIAG
                if (alphaOutcome == 1)
                    twoPassAfail = false;
                else if (alphaOutcome == 2)
                    skipPass1 = true;
            }

            bool fastSimpleShader =
                !mipMappedTexture &&
                !textureShuffle &&
                !needsFeedback &&
                !texIsSelf &&
                !liveHighLaneSource &&
                texOverlay == null &&
                (!drawCfg.TextureEnabled || decoded != null || texSource != null);
            if (Diagnostics.DrawRingArmed > 0) // DIAG
                RecordDrawDiag(in drawCfg, in ubo, fastSimpleShader, decoded, texSource,
                    texSourceX, texSourceY, texOverlay, needX0, needY0, needX1, needY1); // DIAG

            // Only the raw/mip GS texture path reads the VRAM SSBO in fragment.
            // Image-backed/decoded/untextured draws do not need compute->fragment VRAM
            // visibility even when the general TFX shader is selected for blending.
            bool drawReadsRawVram = drawCfg.TextureEnabled &&
                                    texSource == null && decoded == null;
            if (drawReadsRawVram)
                EnsureVramFragmentReadable();

            bool primaryDepthWrite = drawCfg.DepthTestEnabled && drawCfg.DepthWrite &&
                !(drawCfg.Aa1Enabled && drawCfg.PrimClass == 1u);
            bool wroteDepth = false;
            bool orderedAlphaPasses = twoPassAfail && !skipPass1 && batchPrimitiveCount > 1;
            // A single-pass two-way clamp batch: hardware blending per wave of primitives that
            // do not overlap, each followed by its clamp. Blending is ordered within the pass,
            // so this needs no destination read and no barrier -- the shader blend it replaces
            // ordered overlapping glyphs and panels (menus and HUDs) with a feedback
            // barrier per wave.
            bool clampedPerWave = clampAfter == 3u && !twoPassAfail && batchPrimitiveCount > 1;
            waveClampBits = clampAfter == 3u && !NoUpperOnlyClamp && BlendNeverNegative(in drawCfg) ? 1u : 3u;
            if (clampedPerWave)
            {
                Diagnostics.Worker.WaveBatchesClamped++; // DIAG
                int first = 0;
                // No two primitives on one 16x16 tile: one wave, no claims (as the AFAIL
                // passes below).
                if (!batchPrimitiveOverlap && !nativeFeedbackLoop && !texIsSelf &&
                    batchPrimitiveCount < batchPrimitiveSpans.Length &&
                    (feedbackPassenger || !feedbackLayoutActive))
                {
                    Diagnostics.Worker.WavesClamped++; // DIAG
                    NextFeedbackWave();
                    EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, 0u, primaryWriteMaskVariant, primaryDepthWrite,
                        batchTopology, blendBits, in blendState, fastSimpleShader, true,
                        false, false, texSourceX, texSourceY, pipelineFeedbackLoop, 0, batchPrimitiveCount);
                    EmitWaveColorClamp(0, batchPrimitiveCount, pipelineFeedbackLoop, drawX0, drawY0, drawX1, drawY1, scX, scY, scW, scH);
                    first = batchPrimitiveCount;
                }
                // Waves packed out of order, as for the AFAIL passes: a wave never holds two
                // primitives that overlap, so clamping after each wave is clamping after each
                // primitive, and fewer waves are fewer draws and clamps. (Area 51: ~70k clamp
                // waves a second, ~4 per batch.)
                int packedClampWaves = first < batchPrimitiveCount && !nativeFeedbackLoop && !texIsSelf
                    ? PackOrderedWaves(ubo.PrimClass, boundColor.Width, boundColor.Height)
                    : 0;
                if (packedClampWaves > 0)
                {
                    for (int w = 0; w < packedClampWaves; w++)
                    {
                        int elementFirst = packWaveElements[w];
                        Diagnostics.Worker.WavesClamped++; // DIAG
                        EmitDrawPass(ref ubo, uboOffset1, uboPtr1, 0u, primaryWriteMaskVariant, primaryDepthWrite,
                            batchTopology, blendBits, in blendState, fastSimpleShader, pipelineFeedbackLoop,
                            elementFirst, packWaveElements[w + 1] - elementFirst);
                        EmitWaveColorClampRect(packWaveBounds[w * 4], packWaveBounds[w * 4 + 1],
                            packWaveBounds[w * 4 + 2], packWaveBounds[w * 4 + 3],
                            pipelineFeedbackLoop, drawX0, drawY0, drawX1, drawY1, scX, scY, scW, scH);
                        waveUboWritten = true;
                    }
                    first = batchPrimitiveCount;
                }
                while (first < batchPrimitiveCount)
                {
                    Diagnostics.Worker.WavesClamped++; // DIAG
                    NextFeedbackWave();
                    int end = first;
                    while (end < batchPrimitiveCount &&
                        ClaimWaveCoverage(ref batchPrimitiveSpans[end], ubo.PrimClass,
                            boundColor.Width, boundColor.Height))
                        end++;
                    if (end == first) end++;
                    EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, 0u, primaryWriteMaskVariant, primaryDepthWrite,
                        batchTopology, blendBits, in blendState, fastSimpleShader, true,
                        false, false, texSourceX, texSourceY, pipelineFeedbackLoop, first, end);
                    EmitWaveColorClamp(first, end, pipelineFeedbackLoop, drawX0, drawY0, drawX1, drawY1, scX, scY, scW, scH);
                    first = end;
                    waveUboWritten = true;
                }
                waveUboWritten = false;
                wroteDepth = primaryDepthWrite;
            }
            else if (orderedAlphaPasses)
            {
                // Both outcomes of a primitive must retire before an overlapping
                // successor. Disjoint primitives can still share the two draw calls.
                Diagnostics.Worker.WaveBatchesAfail++; // DIAG
                Diagnostics.AfailBatch(drawCfg.AlphaTest, drawCfg.AlphaRef, drawCfg.AlphaFail, drawCfg.DepthCompare, primaryDepthWrite, primaryWriteMaskVariant, drawCfg.AlphaBlend, drawCfg.TextureEnabled, drawCfg.Tex0, batchPrimitiveCount); // DIAG
                Diagnostics.Worker.WavePrimsAfail += batchPrimitiveCount; // DIAG
                long wavesBefore = Diagnostics.Worker.WavesAfail; // DIAG
                int first = 0;
                // No two primitives on one 16x16 tile (RecordBatchPrimitive): the claims
                // below would put them all in one wave. Draw that wave without claiming --
                // when nothing reads the wave's coverage afterwards: not a destination-
                // reading or self-sampling batch, and either a passenger of the feedback
                // pass (a barrier follows) or drawn with no feedback pass open.
                if (!batchPrimitiveOverlap && !nativeFeedbackLoop && !texIsSelf &&
                    batchPrimitiveCount < batchPrimitiveSpans.Length &&
                    (feedbackPassenger || !feedbackLayoutActive))
                {
                    Diagnostics.Worker.WavesAfail++; // DIAG
                    NextFeedbackWave();
                    EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, 1u, primaryWriteMaskVariant, primaryDepthWrite,
                        batchTopology, blendBits, in blendState, fastSimpleShader, true,
                        needsFeedback || texIsSelf, texIsSelf, texSourceX, texSourceY, pipelineFeedbackLoop, 0, batchPrimitiveCount);
                    EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, 2u, afailWriteMaskVariant, drawAnalysis.AfailDepthWrite,
                        batchTopology, blendBits, in blendState, fastSimpleShader, true,
                        needsFeedback || texIsSelf, texIsSelf, texSourceX, texSourceY, pipelineFeedbackLoop, 0, batchPrimitiveCount);
                    if (clampAfter == 3u)
                        EmitWaveColorClamp(0, batchPrimitiveCount, pipelineFeedbackLoop, drawX0, drawY0, drawX1, drawY1, scX, scY, scW, scH);
                    first = batchPrimitiveCount;
                }
                // Waves packed out of order: a primitive joins the current wave when it
                // overlaps neither the wave nor any primitive it moves ahead of; the batch's
                // indices are rewritten wave by wave so each wave stays one draw range.
                int packedWaves = first < batchPrimitiveCount && !nativeFeedbackLoop && !texIsSelf && !needsFeedback
                    ? PackOrderedWaves(ubo.PrimClass, boundColor.Width, boundColor.Height)
                    : 0;
                if (packedWaves > 0)
                {
                    for (int w = 0; w < packedWaves; w++)
                    {
                        int elementFirst = packWaveElements[w];
                        int elementCount = packWaveElements[w + 1] - elementFirst;
                        Diagnostics.Worker.WavesAfail++; // DIAG
                        EmitDrawPass(ref ubo, uboOffset1, uboPtr1, 1u, primaryWriteMaskVariant, primaryDepthWrite,
                            batchTopology, blendBits, in blendState, fastSimpleShader, pipelineFeedbackLoop, elementFirst, elementCount);
                        EmitDrawPass(ref ubo, uboOffset1, uboPtr1, 2u, afailWriteMaskVariant, drawAnalysis.AfailDepthWrite,
                            batchTopology, blendBits, in blendState, fastSimpleShader, pipelineFeedbackLoop, elementFirst, elementCount);
                        if (clampAfter == 3u)
                            EmitWaveColorClampRect(packWaveBounds[w * 4], packWaveBounds[w * 4 + 1],
                                packWaveBounds[w * 4 + 2], packWaveBounds[w * 4 + 3],
                                pipelineFeedbackLoop, drawX0, drawY0, drawX1, drawY1, scX, scY, scW, scH);
                        waveUboWritten = true;
                    }
                    first = batchPrimitiveCount;
                }
                while (first < batchPrimitiveCount)
                {
                    Diagnostics.Worker.WavesAfail++; // DIAG
                    NextFeedbackWave();
                    int end = first;
                    while (end < batchPrimitiveCount &&
                        ClaimWaveCoverage(ref batchPrimitiveSpans[end], ubo.PrimClass,
                            boundColor.Width, boundColor.Height))
                    {
                        end++;
                        if (texIsSelf) break;
                    }
                    if (end == first) end++;
                    if (nativeFeedbackLoop)
                        OrderedColorFeedbackBarrier();
                    EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, 1u, primaryWriteMaskVariant, primaryDepthWrite,
                        batchTopology, blendBits, in blendState, fastSimpleShader, true,
                        needsFeedback || texIsSelf, texIsSelf, texSourceX, texSourceY, pipelineFeedbackLoop, first, end);
                    EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, 2u, afailWriteMaskVariant, drawAnalysis.AfailDepthWrite,
                        batchTopology, blendBits, in blendState, fastSimpleShader, true,
                        needsFeedback || texIsSelf, texIsSelf, texSourceX, texSourceY, pipelineFeedbackLoop, first, end);
                    if (clampAfter == 3u)
                        EmitWaveColorClamp(first, end, pipelineFeedbackLoop, drawX0, drawY0, drawX1, drawY1, scX, scY, scW, scH);
                    first = end;
                    waveUboWritten = true;
                }
                waveUboWritten = false;
                wroteDepth = primaryDepthWrite || drawAnalysis.AfailDepthWrite;
                if (Diagnostics.Worker.WavesAfail - wavesBefore == 1) Diagnostics.Worker.WaveBatchesAfailOneWave++; // DIAG
            }
            else if (!skipPass1)
            {
                EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, twoPassAfail ? 1u : 0u, primaryWriteMaskVariant, primaryDepthWrite,
                    batchTopology, blendBits, in blendState, fastSimpleShader, fullFeedbackBarrier,
                    needsFeedback || texIsSelf, texIsSelf, texSourceX, texSourceY, pipelineFeedbackLoop);
                wroteDepth |= primaryDepthWrite;
            }

            if (twoPassAfail && !orderedAlphaPasses)
            {
                EmitDrawSequence(ref ubo, uboOffset1, uboPtr1, 2u, afailWriteMaskVariant, drawAnalysis.AfailDepthWrite,
                    batchTopology, blendBits, in blendState, fastSimpleShader, fullFeedbackBarrier,
                    needsFeedback || texIsSelf, texIsSelf, texSourceX, texSourceY, pipelineFeedbackLoop);
                wroteDepth |= drawAnalysis.AfailDepthWrite;
            }

            // A monotone blend ran unclamped in the float target: clamp the batch rectangle
            // once, in the pass, by blend order (no barrier). Pixels of the rectangle the
            // batch did not reach already hold GS bytes, which the clamp leaves alone.
            uint clampChannels = (skipPass1 ? 0u : primaryWriteMaskVariant) |
                (twoPassAfail ? afailWriteMaskVariant : 0u);
            if (clampAfter != 0u && (clampChannels & 7u) != 0u && !(clampAfter == 3u && (orderedAlphaPasses || clampedPerWave)))
                EmitColorClamps(clampAfter, pipelineFeedbackLoop, drawX0, drawY0, drawX1, drawY1);

            // The pass stays open in the feedback-loop layout for the next feedback draw;
            // record what this one read and wrote for its RAW/WAR test.
            // Ordered waves already left the last wave's pixels claimed in the open
            // coverage epoch, and every earlier wave behind a barrier.
            if (nativeFeedbackLoop)
                MarkFeedbackPassDraw(feedbackReadX0, feedbackReadY0, feedbackReadX1, feedbackReadY1,
                    drawX0, drawY0, drawX1, drawY1, feedbackDateOnly, ubo.PrimClass,
                    wavesClaimed: orderedAlphaPasses ||
                        (fullFeedbackBarrier && (needsFeedback || texIsSelf) && batchPrimitiveCount > 1));
            else if (feedbackPassenger && (orderedAlphaPasses || clampedPerWave))
            {
                // Its waves restarted the coverage epoch: make every write visible instead.
                OrderedColorFeedbackBarrier();
            }
            else if (feedbackPassenger)
            {
                // Later feedback draws of the pass must see these pixels: destination-only
                // ones test the self-write rects, self-sampling ones the write rects.
                AddFeedbackRect(feedbackPassWriteRects, ref feedbackPassWriteCount, drawX0, drawY0, drawX1, drawY1);
                AddFeedbackRect(feedbackPassSelfWriteRects, ref feedbackPassSelfWriteCount, drawX0, drawY0, drawX1, drawY1);
            }

            batchCount = 0;
            batchIndexCount = 0;
            batchHasHighSourceAlpha = false;
            batchAlphaMin = 255; batchAlphaMax = 0;
            batchBoundsValid = false;
            ResetBatchPrimitiveTracking();
            batchVertexOffset = 0;
            batchIndexOffset = 0;
            indexedHistoryValid = false;
            stripIndexCarryValid = false;
            fanIndexCarryValid = false;
            boundColor.Initialized = true;
            boundColor.PendingSampleBarrier = true;
            boundDepth.Initialized = true;
            boundDepth.MaxDrawnY = Math.Max(boundDepth.MaxDrawnY, drawY1);
            bool wroteColor = DrawCanWriteColor(in drawCfg);

            // A fully masked / depth-only pass does not change color local memory.
            // Keep page generations, feedback shadows, and target-validity bounds
            // untouched unless the draw can actually write color.
            if (wroteColor)
            {
                boundColor.MaxDrawnY = Math.Max(boundColor.MaxDrawnY, drawY1);
                MarkVramRectChanged(boundColor.BaseBytes, Math.Max(64u, boundColor.Fbw), boundColor.Psm,
                    drawX0, drawY0, drawX1 - drawX0, drawY1 - drawY0);

                uint effectiveFbMask = drawCfg.EffectiveFbMask;
                if (drawCfg.FrameColorFormat != GSPsm.PSMCT32 || (effectiveFbMask & 0x00FFFFFFu) != 0x00FFFFFFu)
                    boundColor.RgbDrawnSinceResolve = true;
                if (drawCfg.FrameColorFormat == GSPsm.PSMCT16 || drawCfg.FrameColorFormat == GSPsm.PSMCT16S)
                {
                    if ((effectiveFbMask & 0x7FFFu) != 0x7FFFu)
                        boundColor.ValidRgb = true;
                    if ((effectiveFbMask & 0x8000u) == 0u)
                        boundColor.ValidAlpha = true;
                }
                else
                {
                    if ((effectiveFbMask & 0x00FFFFFFu) != 0x00FFFFFFu)
                        boundColor.ValidRgb = true;
                    if (drawCfg.FrameColorFormat != GSPsm.PSMCT24 &&
                        (effectiveFbMask & 0xFF000000u) != 0xFF000000u)
                        boundColor.ValidAlpha = true;
                }

                boundColor.MarkShadowStaleRect(drawX0, drawY0, drawX1, drawY1);
                byte resolveChannels = (byte)FramebufferWriteChannels(in drawCfg);
                if (drawCfg.FrameColorFormat == GSPsm.PSMCT16 || drawCfg.FrameColorFormat == GSPsm.PSMCT16S)
                    resolveChannels = 15; // A 16-bit GS word is stored as one packed pixel.
                boundColor.MarkDrawnRect(drawX0, drawY0, drawX1, drawY1, resolveChannels);
            }

            // The detached depth attachment is no GS memory: nothing the draw does to it is
            // a local-memory write.
            if (boundDepthDetached)
                wroteDepth = false;
            if (wroteDepth)
            {
                // Z writes are typeless GS local-memory writes too. Invalidate decoded
                // source pages immediately so a cached reinterpretation cannot survive
                // until the later depth->VRAM materialization.
                MarkVramRectChanged(boundDepth.BaseBytes, Math.Max(64u, boundDepth.Fbw), boundDepth.Psm,
                    drawX0, drawY0, drawX1 - drawX0, drawY1 - drawY0);
                boundDepth.MarkDrawnRect(drawX0, drawY0, drawX1, drawY1);
            }
            batchEnvironmentValid = false;

            // A 32-bit draw with RGB masked writes the alpha byte alone: the 8H lane.
            bool colorAlphaLaneOnly = wroteColor && drawCfg.FrameColorFormat == GSPsm.PSMCT32 &&
                (drawCfg.EffectiveFbMask & 0x00FFFFFFu) == 0x00FFFFFFu;
            bool wroteRgbLane = wroteColor && (drawCfg.FrameColorFormat == GSPsm.PSMCT16 ||
                drawCfg.FrameColorFormat == GSPsm.PSMCT16S ?
                (drawCfg.EffectiveFbMask & 0x7FFFu) != 0x7FFFu :
                (drawCfg.EffectiveFbMask & 0x00FFFFFFu) != 0x00FFFFFFu);
            bool wroteAlphaLane = wroteColor && (drawCfg.FrameColorFormat == GSPsm.PSMCT16 ||
                drawCfg.FrameColorFormat == GSPsm.PSMCT16S ?
                (drawCfg.EffectiveFbMask & 0x8000u) == 0u :
                drawCfg.FrameColorFormat != GSPsm.PSMCT24 &&
                (drawCfg.EffectiveFbMask & 0xFF000000u) != 0xFF000000u);
            byte gpuChannels = 0;
            if (wroteColor && drawCfg.FrameColorFormat == GSPsm.PSMCT32)
            {
                bool byteAligned = true;
                for (int channel = 0; channel < 4; channel++)
                {
                    uint mask = 0xFFu << (channel * 8);
                    uint covered = drawCfg.EffectiveFbMask & mask;
                    if (covered == 0u)
                        gpuChannels |= (byte)(1u << channel);
                    else if (covered != mask)
                        byteAligned = false;
                }
                if (!byteAligned)
                    gpuChannels = 0;
            }
            aliasImportChannels16 = wroteColor ? batchCt16Channels : (byte)0;
            PublishDrawAliases(wroteColor, wroteDepth, drawX0, drawY0, drawX1 - drawX0, drawY1 - drawY0,
                colorAlphaLaneOnly, wroteRgbLane, wroteAlphaLane, gpuChannels);
            aliasImportChannels16 = 0;

        }

        // The CT32 bytes a CT16/CT16S draw can change in the 32-bit view of the same GS
        // memory: within each 16x8 block, columns 0-7 are the low halfword (R, G bytes)
        // and columns 8-15 the high halfword (B, A); the 16-bit FBMSK says which byte of
        // each halfword is written. Bits 0-3 = R, G, B, A. 0 = not a 16-bit draw (or not
        // known exactly): the alias imports every channel, as before. Only these channels
        // of the 32-bit view go stale; re-reading the others from GS memory threw away
        // their internal-resolution pixels (God of War II: an alpha-only depth-to-alpha
        // shuffle re-imported the whole frame at native resolution).
        private byte aliasImportChannels16;
        private byte batchCt16Channels;
        private static readonly bool NoShuffleNativeSample = Environment.GetEnvironmentVariable("PX86_PS2_NO_SHUFFLENATIVE") == "1"; // DIAG
        private static readonly bool NoCt16AliasChannels = Environment.GetEnvironmentVariable("PX86_PS2_NO_CT16CHANNELS") == "1"; // DIAG

        private byte Ct16WriteCt32Channels(in VkDrawConfig cfg)
        {
            uint fmt = cfg.FrameColorFormat;
            // At scale 1 a full re-import is GS-exact and loses nothing: keep it there.
            if (NoCt16AliasChannels || VkSurfaceCache.RenderScale == 1f ||
                (fmt != GSPsm.PSMCT16 && fmt != GSPsm.PSMCT16S))
                return 0;
            bool lo = false, hi = false;
            if (!cachedTrackPrimitiveSpans || batchPrimitiveCount <= 0 || batchPrimitiveCount >= batchPrimitiveSpans.Length)
                lo = hi = true;
            else
            {
                bool sprites = cfg.PrimClass == 3u;
                for (int i = 0; i < batchPrimitiveCount && !(lo && hi); i++)
                {
                    ref readonly BatchPrimitiveSpan sp = ref batchPrimitiveSpans[i];
                    int minX = Math.Min(sp.RawX0, sp.RawX1), maxX = Math.Max(sp.RawX0, sp.RawX1);
                    if (!sprites)
                    {
                        minX = Math.Min(minX, sp.RawX2);
                        maxX = Math.Max(maxX, sp.RawX2);
                    }
                    // Pixels whose sample point x lies in [minX, maxX) (12.4): the GS covers
                    // ceil(min) .. ceil(max) - 1. A wider guess only adds channels.
                    int a = (minX + 15) >> 4, b = (maxX + 15) >> 4;
                    if (!sprites) { a = minX >> 4; b = ((maxX + 15) >> 4) + 1; }
                    if (b - a >= 16) { lo = hi = true; break; }
                    for (int px = a; px < b; px++)
                    {
                        if ((px & 15) < 8) lo = true; else hi = true;
                    }
                }
            }
            uint m16 = cfg.EffectiveFbMask & 0xFFFFu;
            bool lowByte = (m16 & 0x00FFu) != 0x00FFu, highByte = (m16 & 0xFF00u) != 0xFF00u;
            int ch = 0;
            if (lo) ch |= (lowByte ? 1 : 0) | (highByte ? 2 : 0);
            if (hi) ch |= (lowByte ? 4 : 0) | (highByte ? 8 : 0);
            return (byte)ch;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool RectsOverlap(int ax0, int ay0, int ax1, int ay1,
            int bx0, int by0, int bx1, int by1) =>
            ax0 < bx1 && bx0 < ax1 && ay0 < by1 && by0 < ay1;

        private void EmitDrawSequence(ref DrawUbo ubo, ulong uboOffset, byte* uboPtr,
            uint alphaPassMode, uint writeMaskVariant, bool depthWrite,
            VkPrimitiveTopology topology, ulong blendBits,
            in VkPipelineColorBlendAttachmentState blendState, bool fastSimpleShader,
            bool fullFeedbackBarrier, bool feedbackRequired, bool texIsSelf,
            int texSourceX, int texSourceY, bool nativeFeedbackLoop,
            int firstPrimitive = 0, int endPrimitive = -1)
        {
            bool subrange = endPrimitive >= 0;
            if (!subrange) endPrimitive = batchPrimitiveCount;
            if (!fullFeedbackBarrier || !feedbackRequired || batchPrimitiveCount <= 1)
            {
                if (subrange)
                    EmitFeedbackWave(ref ubo, uboOffset, uboPtr, alphaPassMode, writeMaskVariant, depthWrite,
                        topology, blendBits, in blendState, fastSimpleShader, nativeFeedbackLoop, firstPrimitive, endPrimitive);
                else
                    EmitDrawPass(ref ubo, uboOffset, uboPtr, alphaPassMode, writeMaskVariant, depthWrite,
                        topology, blendBits, in blendState, fastSimpleShader, nativeFeedbackLoop, 0, -1);
                return;
            }

            // Capable devices keep dependent feedback entirely on the live target.
            // The existing primitive-wave classifier determines where RAW dependencies
            // exist; a same-layout image dependency at each wave boundary replaces the
            // old target->shadow copy. This is queue/GPU ordering only -- no CPU readback.
            if (nativeFeedbackLoop)
            {
                EmitOrderedNativeFeedbackWaves(ref ubo, uboOffset, uboPtr, alphaPassMode,
                    writeMaskVariant, depthWrite, topology, blendBits, in blendState,
                    fastSimpleShader, texIsSelf, texSourceX, texSourceY, firstPrimitive, endPrimitive);
                return;
            }

            var api = device.Api;
            int waveStart = firstPrimitive;
            while (waveStart < endPrimitive)
            {
                NextFeedbackWave();
                int waveEnd = waveStart;
                int refreshX0 = int.MaxValue, refreshY0 = int.MaxValue;
                int refreshX1 = int.MinValue, refreshY1 = int.MinValue;

                while (waveEnd < endPrimitive)
                {
                    ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[waveEnd];
                    int fx0 = span.X0, fy0 = span.Y0, fx1 = span.X1, fy1 = span.Y1;

                    if (texIsSelf)
                    {
                        int texW = (int)(ubo.TexWh & 0xFFFFu);
                        int texH = (int)(ubo.TexWh >> 16);
                        fx0 = Math.Min(fx0, texSourceX);
                        fy0 = Math.Min(fy0, texSourceY);
                        fx1 = Math.Max(fx1, texSourceX + Math.Max(1, texW));
                        fy1 = Math.Max(fy1, texSourceY + Math.Max(1, texH));
                    }

                    if (FeedbackWaveTouches(fx0, fy0, fx1, fy1, mark: false))
                        break;

                    refreshX0 = Math.Min(refreshX0, fx0);
                    refreshY0 = Math.Min(refreshY0, fy0);
                    refreshX1 = Math.Max(refreshX1, fx1);
                    refreshY1 = Math.Max(refreshY1, fy1);
                    FeedbackWaveTouches(span.X0, span.Y0, span.X1, span.Y1, mark: true);
                    waveEnd++;
                }

                if (waveEnd == waveStart)
                {
                    ref BatchPrimitiveSpan lone = ref batchPrimitiveSpans[waveStart];
                    refreshX0 = lone.X0; refreshY0 = lone.Y0;
                    refreshX1 = lone.X1; refreshY1 = lone.Y1;
                    // The primitive is isolated because of a feedback dependency.
                    // Even in this single-primitive wave its texture can read
                    // different pixels from the ones being overwritten.
                    if (texIsSelf)
                    {
                        refreshX0 = Math.Min(refreshX0, texSourceX);
                        refreshY0 = Math.Min(refreshY0, texSourceY);
                        refreshX1 = Math.Max(refreshX1, texSourceX + Math.Max(1, (int)(ubo.TexWh & 0xFFFFu)));
                        refreshY1 = Math.Max(refreshY1, texSourceY + Math.Max(1, (int)(ubo.TexWh >> 16)));
                    }
                    waveEnd++;
                }

                VkImageView view = RefreshFeedbackShadow(
                    refreshX0, refreshY0, refreshX1, refreshY1);
                EnsureRenderingOpen();

                VkDescriptorSet feedbackSet = GetOrCreateRtTexSet(view, linearFilter: false);
                api.vkCmdBindDescriptorSets(device.CurrentCommandBuffer, VkPipelineBindPoint.Graphics,
                    drawPipelineLayout, 2, feedbackSet);

                if (texIsSelf)
                {
                    VkDescriptorSet texSet = GetOrCreateRtTexSet(view, linearFilter: false);
                    api.vkCmdBindDescriptorSets(device.CurrentCommandBuffer, VkPipelineBindPoint.Graphics,
                        drawPipelineLayout, 1, texSet);
                }

                EmitFeedbackWave(ref ubo, uboOffset, uboPtr, alphaPassMode, writeMaskVariant,
                    depthWrite, topology, blendBits, in blendState, fastSimpleShader, false, waveStart, waveEnd);
                for (int i = waveStart; i < waveEnd; i++)
                {
                    ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[i];
                    if (writeMaskVariant != 0u)
                        boundColor.MarkShadowStaleRect(span.X0, span.Y0, span.X1, span.Y1);
                }

                waveStart = waveEnd;
            }
        }

        private void EmitOrderedNativeFeedbackWaves(ref DrawUbo ubo, ulong uboOffset, byte* uboPtr,
            uint alphaPassMode, uint writeMaskVariant, bool depthWrite,
            VkPrimitiveTopology topology, ulong blendBits,
            in VkPipelineColorBlendAttachmentState blendState, bool fastSimpleShader,
            bool texIsSelf, int texSourceX, int texSourceY, int firstPrimitive, int endPrimitive)
        {
            int waveStart = firstPrimitive;
            // Destination-only feedback: BeginNativeColorFeedbackLoop already tested every
            // primitive against the pixels written since the last barrier (and barriered on
            // a hit), so the first wave continues that coverage epoch with no barrier of its
            // own. A barrier is recorded only where a primitive lands on a pixel written
            // since -- by an earlier draw or an earlier primitive of this one.
            bool continueOpenWave = !texIsSelf;
            Diagnostics.Worker.WaveBatchesFeedback++; // DIAG
            while (waveStart < endPrimitive)
            {
                Diagnostics.Worker.WavesFeedback++; // DIAG
                if (!continueOpenWave)
                    // The barrier starts a new coverage epoch. Issue it before claiming
                    // this wave so its writes remain visible to the next draw's test.
                    OrderedColorFeedbackBarrier();
                int waveEnd = waveStart;
                while (waveEnd < endPrimitive)
                {
                    ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[waveEnd];
                    if (!texIsSelf)
                    {
                        // Destination-only feedback: a primitive reads exactly the pixels
                        // it writes, so pixel coverage decides the dependency.
                        if (!ClaimWaveCoverage(ref span, ubo.PrimClass, boundColor.Width, boundColor.Height))
                            break;
                        waveEnd++;
                        continue;
                    }
                    int fx0 = span.X0, fy0 = span.Y0, fx1 = span.X1, fy1 = span.Y1;
                    {
                        int texW = (int)(ubo.TexWh & 0xFFFFu);
                        int texH = (int)(ubo.TexWh >> 16);
                        fx0 = Math.Min(fx0, texSourceX);
                        fy0 = Math.Min(fy0, texSourceY);
                        fx1 = Math.Max(fx1, texSourceX + Math.Max(1, texW));
                        fy1 = Math.Max(fy1, texSourceY + Math.Max(1, texH));
                    }

                    if (FeedbackWaveTouches(fx0, fy0, fx1, fy1, mark: false))
                        break;
                    // A live feedback image also needs WAR ordering: a later primitive
                    // must not overwrite texels an earlier primitive has yet to sample.
                    FeedbackWaveTouches(fx0, fy0, fx1, fy1, mark: true);
                    waveEnd++;
                }

                if (continueOpenWave)
                {
                    continueOpenWave = false;
                    // Nothing fit the open epoch: start a fresh wave behind a barrier.
                    if (waveEnd == waveStart)
                        continue;
                }
                else
                {
                    if (waveEnd == waveStart)
                        waveEnd++;
                }
                EnsureRenderingOpen(colorFeedbackLoop: true);

                EmitFeedbackWave(ref ubo, uboOffset, uboPtr, alphaPassMode, writeMaskVariant,
                    depthWrite, topology, blendBits, in blendState, fastSimpleShader, true, waveStart, waveEnd);
                for (int i = waveStart; i < waveEnd; i++)
                {
                    ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[i];
                    if (writeMaskVariant != 0u)
                        boundColor.MarkShadowStaleRect(span.X0, span.Y0, span.X1, span.Y1);
                }

                waveStart = waveEnd;
            }
        }

        // Pixel-exact wave classification for destination-only feedback. A primitive joins
        // the current wave unless it lands on a pixel an earlier primitive of the wave drew.
        // Coverage uses the same sample position as TfxVert. Including boundary pixels
        // conservatively prevents a shared edge from hiding a dependency. Unlike coarse
        // bounding-box tiles, this lets disjoint triangles share a wave. Sized for the GS's
        // 2048x2048 limit once, at construction.
        private const int WaveCoverageSize = 2048;
        private const int WaveCoverageWords = WaveCoverageSize / 64;
        private readonly ulong[] waveCoverage = new ulong[WaveCoverageSize * WaveCoverageWords];
        private readonly uint[] waveCoverageRowEpoch = new uint[WaveCoverageSize];
        // Words of a row cleared in its epoch: a row is cleared as far as claims reach,
        // not across the whole 2048 pixels; words past this count read as zero.
        private readonly int[] waveCoverageRowWords = new int[WaveCoverageSize];
        // Which triangle waveSpanStart/End hold (ClaimWaveCoverage reuses them for a retry).
        private int waveSpanCacheFirst = -1, waveSpanCacheCount, waveSpanCacheWidth, waveSpanCacheHeight;
        private int waveSpanCacheTop, waveSpanCacheRows, waveSpanCacheX0, waveSpanCacheY0;
        private uint waveSpanCacheEpoch;
        // Every batch's own number (ResetBatchPrimitiveTracking), for the span cache.
        private uint batchSerial;
        private readonly int[] waveSpanStart = new int[WaveCoverageSize];
        private readonly int[] waveSpanEnd = new int[WaveCoverageSize];

        // Returns false when the primitive overlaps the current wave (nothing is marked);
        // otherwise marks its pixels and returns true. primClass: 2 triangle, 3 sprite,
        // anything else uses its clipped bounding rectangle. mode: 0 test and mark, 1 test
        // only (never marks), 2 mark only (never fails), 3 test and mark whatever the test
        // found (the result is the test's).
        // The pixels of a triangle, row by row, as spans; a pixel the rasterizer could cover
        // is never left out (the bounds are widened a hair for the double arithmetic), so a
        // wave built from them can only split more than it had to. Vertices are 12.4 fixed
        // point. Sorted by y, a row's span lies between the long edge and whichever of the
        // two short edges holds its centre: two edges per row, no test of all three.
        // top = first row, rows = spans written (a row can be empty: start == end).
        internal static void TriangleWaveSpans(int x0, int y0, int x1, int y1, int x2, int y2,
            int width, int height, int[] spanStart, int[] spanEnd, out int top, out int rows)
        {
            int xt = x0, yt = y0, xm = x1, ym = y1, xb = x2, yb = y2, swap;
            if (ym < yt) { swap = xt; xt = xm; xm = swap; swap = yt; yt = ym; ym = swap; }
            if (yb < ym) { swap = xm; xm = xb; xb = swap; swap = ym; ym = yb; yb = swap; }
            if (ym < yt) { swap = xt; xt = xm; xm = swap; swap = yt; yt = ym; ym = swap; }

            top = (yt + 15) >> 4;
            if (top < 0) top = 0;
            int bottom = (yb + 15) >> 4;
            if (bottom > height) bottom = height;
            rows = 0;
            if (yb == yt)
            {
                // Flat: no edge crosses a row centre.
                for (int py = top; py < bottom; py++)
                {
                    spanStart[rows] = 0;
                    spanEnd[rows] = 0;
                    rows++;
                }
                return;
            }
            const double sampleOffset = (0.5 - NativePixelCenterOffset) * 16.0;
            double longSlope = (double)(xb - xt) / (yb - yt);
            double upperSlope = ym != yt ? (double)(xm - xt) / (ym - yt) : 0.0;
            double lowerSlope = yb != ym ? (double)(xb - xm) / (yb - ym) : 0.0;
            bool hasUpper = ym != yt, hasLower = yb != ym;
            // Both edges of a row together, as lanes: long edge, short edge.
            Vector128<double> upperBase = Vector128.Create((double)xt, xt), upperOrigin = Vector128.Create((double)yt, yt);
            Vector128<double> upperSlopes = Vector128.Create(longSlope, upperSlope);
            Vector128<double> lowerBase = Vector128.Create((double)xt, xm), lowerOrigin = Vector128.Create((double)yt, ym);
            Vector128<double> lowerSlopes = Vector128.Create(longSlope, lowerSlope);
            Vector128<double> sample = Vector128.Create(sampleOffset);
            Vector128<double> perPixel = Vector128.Create(1.0 / 16.0);
            Vector128<double> widen = Vector128.Create(-1e-9, 1e-9);
            for (int py = top; py < bottom; py++)
            {
                double yc = ((long)py << 4) + sampleOffset;
                int start = 0, end = 0;
                if (yt <= yc && yc <= yb)
                {
                    bool upper = (yc <= ym && hasUpper) || !hasLower;
                    Vector128<double> y = Vector128.Create(yc);
                    Vector128<double> xs = upper
                        ? upperBase + upperSlopes * (y - upperOrigin)
                        : lowerBase + lowerSlopes * (y - lowerOrigin);
                    Vector128<double> swapped = Sse2.Shuffle(xs, xs, 1);
                    Vector128<double> ends = Sse2.UnpackLow(Sse2.Min(xs, swapped), Sse2.Max(xs, swapped));
                    ends = (ends - sample) * perPixel + widen;
                    Vector128<int> rounded = Sse2.ConvertToVector128Int32WithTruncation(
                        Sse41.Blend(Sse41.Ceiling(ends), Sse41.Floor(ends), 2));
                    start = rounded.GetElement(0);
                    end = rounded.GetElement(1) + 1;
                    if (start < 0) start = 0;
                    if (end > width) end = width;
                    if (end < start) end = start;
                }
                spanStart[rows] = start;
                spanEnd[rows] = end;
                rows++;
            }
        }

        private bool ClaimWaveCoverage(ref BatchPrimitiveSpan span, uint primClass, int width, int height, int mode = 0)
        {
            if (width > WaveCoverageSize) width = WaveCoverageSize;
            if (height > WaveCoverageSize) height = WaveCoverageSize;
            int top, rows;

            if (primClass == 2u && span.First == waveSpanCacheFirst && span.Count == waveSpanCacheCount &&
                batchSerial == waveSpanCacheEpoch && span.RawX0 == waveSpanCacheX0 && span.RawY0 == waveSpanCacheY0 &&
                width == waveSpanCacheWidth && height == waveSpanCacheHeight)
            {
                // The same triangle again: a claim that failed is retried first thing in
                // the next wave. Its spans are still in waveSpanStart/End.
                top = waveSpanCacheTop;
                rows = waveSpanCacheRows;
            }
            else if (primClass == 2u)
            {
                TriangleWaveSpans(span.RawX0, span.RawY0, span.RawX1, span.RawY1, span.RawX2, span.RawY2,
                    width, height, waveSpanStart, waveSpanEnd, out top, out rows);
                waveSpanCacheFirst = span.First;
                waveSpanCacheCount = span.Count;
                waveSpanCacheEpoch = batchSerial;
                waveSpanCacheX0 = span.RawX0;
                waveSpanCacheY0 = span.RawY0;
                waveSpanCacheWidth = width;
                waveSpanCacheHeight = height;
                waveSpanCacheTop = top;
                waveSpanCacheRows = rows;
            }
            else
            {
                waveSpanCacheFirst = -1;
                int x0, x1, y0, y1;
                if (primClass == 3u)
                {
                    // TfxVert shifts the host centre to just after the GS integer pixel.
                    long sx0 = Math.Min(span.RawX0, span.RawX1), sx1 = Math.Max(span.RawX0, span.RawX1);
                    long sy0 = Math.Min(span.RawY0, span.RawY1), sy1 = Math.Max(span.RawY0, span.RawY1);
                    x0 = (int)((sx0 + 15) >> 4); x1 = (int)((sx1 + 15) >> 4);
                    y0 = (int)((sy0 + 15) >> 4); y1 = (int)((sy1 + 15) >> 4);
                }
                else
                {
                    x0 = span.X0; x1 = span.X1; y0 = span.Y0; y1 = span.Y1;
                }
                if (x0 < 0) x0 = 0; if (y0 < 0) y0 = 0;
                if (x1 > width) x1 = width; if (y1 > height) y1 = height;
                if (x1 <= x0 || y1 <= y0)
                    return true;

                // A rectangle: one span on every row, its word masks computed once.
                uint rectEpoch = feedbackWaveEpoch;
                int firstWord = x0 >> 6, lastWord = (x1 - 1) >> 6;
                ulong firstMask = ulong.MaxValue << (x0 & 63);
                ulong lastMask = ulong.MaxValue >> (63 - ((x1 - 1) & 63));
                bool rectHit = false;
                if (mode != 2)
                {
                    for (int y = y0; y < y1 && !rectHit; y++)
                    {
                        if (waveCoverageRowEpoch[y] != rectEpoch) continue;
                        int rowBase = y * WaveCoverageWords;
                        int validWords = Math.Min(lastWord + 1, waveCoverageRowWords[y]);
                        for (int w = firstWord; w < validWords; w++)
                        {
                            ulong mask = ulong.MaxValue;
                            if (w == firstWord) mask &= firstMask;
                            if (w == lastWord) mask &= lastMask;
                            if ((waveCoverage[rowBase + w] & mask) != 0)
                            {
                                if (mode != 3)
                                    return false;
                                rectHit = true;
                                break;
                            }
                        }
                    }
                }
                if (mode == 1)
                    return true;
                for (int y = y0; y < y1; y++)
                {
                    int rowBase = y * WaveCoverageWords;
                    if (waveCoverageRowEpoch[y] != rectEpoch)
                    {
                        waveCoverageRowEpoch[y] = rectEpoch;
                        System.Array.Clear(waveCoverage, rowBase, lastWord + 1);
                        waveCoverageRowWords[y] = lastWord + 1;
                    }
                    else if (waveCoverageRowWords[y] <= lastWord)
                    {
                        System.Array.Clear(waveCoverage, rowBase + waveCoverageRowWords[y], lastWord + 1 - waveCoverageRowWords[y]);
                        waveCoverageRowWords[y] = lastWord + 1;
                    }
                    for (int w = firstWord; w <= lastWord; w++)
                    {
                        ulong mask = ulong.MaxValue;
                        if (w == firstWord) mask &= firstMask;
                        if (w == lastWord) mask &= lastMask;
                        waveCoverage[rowBase + w] |= mask;
                    }
                }
                return !rectHit;
            }

            uint epoch = feedbackWaveEpoch;
            if (mode == 0 || mode == 3)
            {
                bool hit = false;
                // Test and mark in one walk: nearly every claim succeeds. A conflict takes
                // back the rows it marked; those bits were all clear, so clearing them
                // restores the rows exactly.
                ref ulong coverage = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(waveCoverage);
                for (int r = 0; r < rows; r++)
                {
                    int start = waveSpanStart[r], end = waveSpanEnd[r];
                    if (end <= start) continue;
                    int y = top + r;
                    int rowBase = y * WaveCoverageWords;
                    int firstWord = start >> 6, lastWord = (end - 1) >> 6;
                    ulong firstMask = ulong.MaxValue << (start & 63);
                    ulong lastMask = ulong.MaxValue >> (63 - ((end - 1) & 63));
                    if (waveCoverageRowEpoch[y] != epoch)
                    {
                        waveCoverageRowEpoch[y] = epoch;
                        System.Array.Clear(waveCoverage, rowBase, lastWord + 1);
                        waveCoverageRowWords[y] = lastWord + 1;
                    }
                    else
                    {
                        if (waveCoverageRowWords[y] <= lastWord)
                        {
                            System.Array.Clear(waveCoverage, rowBase + waveCoverageRowWords[y], lastWord + 1 - waveCoverageRowWords[y]);
                            waveCoverageRowWords[y] = lastWord + 1;
                        }
                        bool conflict;
                        if (hit)
                            conflict = false;
                        else if (firstWord == lastWord)
                            conflict = (Unsafe.Add(ref coverage, rowBase + firstWord) & firstMask & lastMask) != 0;
                        else
                        {
                            conflict = (Unsafe.Add(ref coverage, rowBase + firstWord) & firstMask) != 0 ||
                                (Unsafe.Add(ref coverage, rowBase + lastWord) & lastMask) != 0;
                            for (int w = firstWord + 1; w < lastWord && !conflict; w++)
                                conflict = Unsafe.Add(ref coverage, rowBase + w) != 0;
                        }
                        if (conflict && mode == 3)
                            hit = true;
                        else if (conflict)
                        {
                            for (int back = 0; back < r; back++)
                            {
                                int s = waveSpanStart[back], e = waveSpanEnd[back];
                                if (e <= s) continue;
                                int b = (top + back) * WaveCoverageWords;
                                int fw = s >> 6, lw = (e - 1) >> 6;
                                ulong fm = ulong.MaxValue << (s & 63), lm = ulong.MaxValue >> (63 - ((e - 1) & 63));
                                if (fw == lw)
                                    Unsafe.Add(ref coverage, b + fw) &= ~(fm & lm);
                                else
                                {
                                    Unsafe.Add(ref coverage, b + fw) &= ~fm;
                                    for (int w = fw + 1; w < lw; w++)
                                        Unsafe.Add(ref coverage, b + w) = 0;
                                    Unsafe.Add(ref coverage, b + lw) &= ~lm;
                                }
                            }
                            return false;
                        }
                    }
                    if (firstWord == lastWord)
                        Unsafe.Add(ref coverage, rowBase + firstWord) |= firstMask & lastMask;
                    else
                    {
                        Unsafe.Add(ref coverage, rowBase + firstWord) |= firstMask;
                        for (int w = firstWord + 1; w < lastWord; w++)
                            Unsafe.Add(ref coverage, rowBase + w) = ulong.MaxValue;
                        Unsafe.Add(ref coverage, rowBase + lastWord) |= lastMask;
                    }
                }
                return !hit;
            }

            // Test, then mark (one or the other only).
            for (int r = 0; r < rows && mode != 2; r++)
            {
                int start = waveSpanStart[r], end = waveSpanEnd[r];
                if (end <= start) continue;
                int y = top + r;
                if (waveCoverageRowEpoch[y] != epoch) continue;
                int rowBase = y * WaveCoverageWords;
                int lastWord = (end - 1) >> 6;
                int validWords = Math.Min(lastWord + 1, waveCoverageRowWords[y]);
                for (int w = start >> 6; w < validWords; w++)
                {
                    ulong mask = ulong.MaxValue;
                    if (w == (start >> 6)) mask &= ulong.MaxValue << (start & 63);
                    if (w == lastWord) mask &= ulong.MaxValue >> (63 - ((end - 1) & 63));
                    if ((waveCoverage[rowBase + w] & mask) != 0)
                        return false;
                }
            }
            if (mode == 1)
                return true;
            for (int r = 0; r < rows; r++)
            {
                int start = waveSpanStart[r], end = waveSpanEnd[r];
                if (end <= start) continue;
                int y = top + r;
                int rowBase = y * WaveCoverageWords;
                int lastWord = (end - 1) >> 6;
                if (waveCoverageRowEpoch[y] != epoch)
                {
                    waveCoverageRowEpoch[y] = epoch;
                    int clearWords = lastWord + 1;
                    System.Array.Clear(waveCoverage, rowBase, clearWords);
                    waveCoverageRowWords[y] = clearWords;
                }
                else if (waveCoverageRowWords[y] <= lastWord)
                {
                    System.Array.Clear(waveCoverage, rowBase + waveCoverageRowWords[y], lastWord + 1 - waveCoverageRowWords[y]);
                    waveCoverageRowWords[y] = lastWord + 1;
                }
                for (int w = start >> 6; w <= lastWord; w++)
                {
                    ulong mask = ulong.MaxValue;
                    if (w == (start >> 6)) mask &= ulong.MaxValue << (start & 63);
                    if (w == lastWord) mask &= ulong.MaxValue >> (63 - ((end - 1) & 63));
                    waveCoverage[rowBase + w] |= mask;
                }
            }
            return true;
        }

        private readonly ulong[] feedbackWaveTiles = new ulong[256 * 4];
        private readonly uint[] feedbackWaveRows = new uint[256];
        private uint feedbackWaveEpoch;

        // ---- Out-of-order wave packing (ordered AFAIL passes) -------------------------
        private readonly int[] packRemaining = new int[MaxBatchPrimitives];
        private readonly int[] packDeferred = new int[MaxBatchPrimitives];
        private readonly int[] packOrder = new int[MaxBatchPrimitives];
        private readonly int[] packWaveEnds = new int[MaxBatchPrimitives];
        // Wave w draws index elements [packWaveElements[w], packWaveElements[w + 1]) of the
        // rewritten index block; its bounds (for a per-wave clamp) in packWaveBounds.
        private readonly int[] packWaveElements = new int[MaxBatchPrimitives + 1];
        private readonly int[] packWaveBounds = new int[MaxBatchPrimitives * 4];
        private uint[] packIndexCopy = new uint[4096];
        // Deferred primitives a pass tests before it stops looking further ahead.
        private const int PackLookahead = 64;
        private static readonly bool NoWavePacking = Environment.GetEnvironmentVariable("PX86_PS2_NO_WAVEPACK") == "1"; // DIAG

        // Splits the batch's primitives into waves no two primitives of which overlap,
        // letting a primitive move ahead of earlier deferred ones it does not overlap, then
        // rewrites the batch's indices in wave order (a new index block, bound) and its
        // spans to match. Returns the wave count (wave w ends at packWaveEnds[w]), or 0
        // when the batch is not packed (the caller builds in-order waves).
        private int PackOrderedWaves(uint primClass, int width, int height)
        {
            int n = batchPrimitiveCount;
            if (NoWavePacking || !batchIndexed || n < 3 || n >= batchPrimitiveSpans.Length)
                return 0;
            // The spans must tile the index range in order (each primitive its own run).
            int expect = 0;
            for (int i = 0; i < n; i++)
            {
                ref BatchPrimitiveSpan sp = ref batchPrimitiveSpans[i];
                if (sp.First != expect || sp.Count <= 0)
                    return 0;
                expect += sp.Count;
            }
            if (expect != batchIndexCount ||
                !indexRing.CanAllocate(batchIndexCount * sizeof(uint), 4))
                return 0;

            for (int i = 0; i < n; i++)
                packRemaining[i] = i;
            int remaining = n, placed = 0, waves = 0;
            while (remaining > 0)
            {
                NextFeedbackWave();
                int deferred = 0, waveStart = placed;
                for (int k = 0; k < remaining; k++)
                {
                    int s = packRemaining[k];
                    if (deferred > PackLookahead)
                    {
                        // Stop looking ahead: the rest wait, in order, unmarked (nothing
                        // after them joins this wave).
                        packDeferred[deferred++] = s;
                        continue;
                    }
                    ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[s];
                    Diagnostics.Worker.PackCoverageTests++; // DIAG
                    // The wave's coverage also holds every primitive deferred so far in this
                    // pass: a primitive joins only clear of both -- of the wave, and of each
                    // earlier primitive it would move ahead of.
                    // Mode 3: marked either way (a deferred primitive blocks the ones after it).
                    if (ClaimWaveCoverage(ref span, primClass, width, height, mode: 3))
                    {
                        packOrder[placed++] = s;
                        continue;
                    }
                    packDeferred[deferred++] = s;
                }
                // The first primitive of a pass always fits its empty wave; if it somehow
                // did not, give up packing (nothing has been reordered yet).
                if (placed == waveStart)
                {
                    waveSpanCacheFirst = -1;
                    return 0;
                }
                packWaveEnds[waves++] = placed;
                Array.Copy(packDeferred, packRemaining, deferred);
                remaining = deferred;
            }
            waveSpanCacheFirst = -1;
            // Nothing moved: the in-order waves are the same draws.
            bool moved = false;
            for (int i = 0; i < n && !moved; i++)
                moved = packOrder[i] != i;
            // The batch's indices, read back from the write-combined ring with streaming
            // loads (16-byte aligned blocks covering the range), rewritten in wave order into
            // a new block -- unless nothing moved, when the original order already is.
            int count = batchIndexCount;
            uint* outIdx = null, indices = null;
            ulong newOffset = 0;
            if (moved)
            {
                if (packIndexCopy.Length < count + 8)
                    packIndexCopy = new uint[Math.Max(count + 8, packIndexCopy.Length * 2)];
                if (!indexRing.Allocate(count * sizeof(uint), 4, out newOffset, out byte* newPtr))
                    return 0;
                outIdx = (uint*)newPtr;
            }
            fixed (uint* copy = packIndexCopy)
            {
                if (moved)
                {
                    byte* src = indexRing.HostPointer(batchIndexOffset);
                    int lead = (int)((ulong)src & 15UL);
                    byte* aligned = src - lead;
                    int blocks = (lead + count * sizeof(uint) + 15) / 16;
                    byte* dstBytes = (byte*)copy;
                    for (int b = 0; b < blocks; b++)
                        Sse2.Store(dstBytes + b * 16, Sse41.LoadAlignedVector128NonTemporal(aligned + b * 16));
                    indices = (uint*)(dstBytes + lead);
                }
                int at = 0, i = 0;
                packWaveElements[0] = 0;
                for (int w = 0; w < waves; w++)
                {
                    int bx0 = int.MaxValue, by0 = int.MaxValue, bx1 = int.MinValue, by1 = int.MinValue;
                    for (; i < packWaveEnds[w]; i++)
                    {
                        ref BatchPrimitiveSpan sp = ref batchPrimitiveSpans[packOrder[i]];
                        if (moved)
                        {
                            uint* from = indices + sp.First;
                            if (sp.Count == 3)
                            {
                                outIdx[at] = from[0]; outIdx[at + 1] = from[1]; outIdx[at + 2] = from[2];
                            }
                            else
                            {
                                for (int c = 0; c < sp.Count; c++)
                                    outIdx[at + c] = from[c];
                            }
                        }
                        at += sp.Count;
                        bx0 = Math.Min(bx0, sp.X0); by0 = Math.Min(by0, sp.Y0);
                        bx1 = Math.Max(bx1, sp.X1); by1 = Math.Max(by1, sp.Y1);
                    }
                    packWaveElements[w + 1] = at;
                    packWaveBounds[w * 4] = bx0; packWaveBounds[w * 4 + 1] = by0;
                    packWaveBounds[w * 4 + 2] = bx1; packWaveBounds[w * 4 + 3] = by1;
                }
            }
            if (moved)
            {
                device.Api.vkCmdBindIndexBuffer(device.CurrentCommandBuffer, indexRing.Buffer, newOffset, VkIndexType.Uint32);
                Diagnostics.Worker.WavePackedBatches++; // DIAG
            }
            return waves;
        }

        private void NextFeedbackWave()
        {
            if (++feedbackWaveEpoch == 0)
            {
                Array.Clear(feedbackWaveRows);
                Array.Clear(waveCoverageRowEpoch);
                feedbackWaveEpoch = 1;
            }
        }

        // Conservative 16-pixel tiles may split extra waves, but never merge a RAW dependency.
        private bool FeedbackWaveTouches(int x0, int y0, int x1, int y1, bool mark)
        {
            int left = Math.Clamp(x0 >> 4, 0, 255), right = Math.Clamp((x1 - 1) >> 4, 0, 255);
            int top = Math.Clamp(y0 >> 4, 0, 255), bottom = Math.Clamp((y1 - 1) >> 4, 0, 255);
            for (int y = top; y <= bottom; y++)
            {
                int row = y * 4;
                if (feedbackWaveRows[y] != feedbackWaveEpoch)
                {
                    if (!mark) continue;
                    feedbackWaveRows[y] = feedbackWaveEpoch;
                    feedbackWaveTiles[row] = feedbackWaveTiles[row + 1] =
                        feedbackWaveTiles[row + 2] = feedbackWaveTiles[row + 3] = 0;
                }
                for (int word = left >> 6; word <= right >> 6; word++)
                {
                    ulong mask = ulong.MaxValue;
                    if (word == (left >> 6)) mask &= ulong.MaxValue << (left & 63);
                    if (word == (right >> 6)) mask &= ulong.MaxValue >> (63 - (right & 63));
                    if (mark) feedbackWaveTiles[row + word] |= mask;
                    else if ((feedbackWaveTiles[row + word] & mask) != 0) return true;
                }
            }
            return false;
        }

        private void EmitFeedbackWave(ref DrawUbo ubo, ulong offset, byte* ptr, uint alphaPass,
            uint mask, bool depthWrite, VkPrimitiveTopology topology, ulong blendBits,
            in VkPipelineColorBlendAttachmentState blendState, bool fastShader, bool native,
            int start, int end)
        {
            ref BatchPrimitiveSpan first = ref batchPrimitiveSpans[start];
            ref BatchPrimitiveSpan last = ref batchPrimitiveSpans[end - 1];
            EmitDrawPass(ref ubo, offset, ptr, alphaPass, mask, depthWrite, topology, blendBits,
                in blendState, fastShader, native, first.First, last.First + last.Count - first.First);
        }

        private uint CaptureClutSnapshot()
        {
            ExecutePendingClutLoads();
            if (CanReuseClutSnapshot())
                return clutSnapshotBase;
            VkGsDevice.ClutSnapshotCount++;
            if (!storageRing.Allocate((int)ClutSizeBytes, 4, out ulong offset, out _))
                throw new InvalidOperationException("Reserved CLUT snapshot allocation failed.");
            EndRenderingIfOpen();
            ClutCopyBarrier(beforeCopy: true, offset);
            var copy = new VkBufferCopy { srcOffset = 0, dstOffset = offset, size = ClutSizeBytes };
            device.Api.vkCmdCopyBuffer(device.CurrentCommandBuffer, clutBuffer, storageRing.Buffer, 1, &copy);
            // Orders both palette consumers and subsequent writes to the live CLUT.
            ClutCopyBarrier(beforeCopy: false, offset);
            clutSnapshotGeneration = clutGenerationCounter;
            clutSnapshotSubmission = device.SubmittedFrameCount;
            clutSnapshotBase = checked((uint)(offset / 4));
            clutSnapshotValid = true;
            return clutSnapshotBase;
        }

        private bool CanReuseClutSnapshot() => clutSnapshotValid &&
            clutSnapshotGeneration == clutGenerationCounter &&
            clutSnapshotSubmission == device.SubmittedFrameCount;

        private void ClutCopyBarrier(bool beforeCopy, ulong offset, [CallerLineNumber] int callerLine = 0)
        {
            var barriers = stackalloc VkBufferMemoryBarrier2[2];
            barriers[0] = new VkBufferMemoryBarrier2
            {
                buffer = clutBuffer, offset = 0, size = ClutSizeBytes,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                srcStageMask = beforeCopy ? VkPipelineStageFlags2.ComputeShader | VkPipelineStageFlags2.Copy : VkPipelineStageFlags2.Copy,
                srcAccessMask = beforeCopy ? VkAccessFlags2.ShaderStorageWrite | VkAccessFlags2.TransferWrite : VkAccessFlags2.TransferRead,
                dstStageMask = beforeCopy ? VkPipelineStageFlags2.Copy : VkPipelineStageFlags2.ComputeShader,
                dstAccessMask = beforeCopy ? VkAccessFlags2.TransferRead : VkAccessFlags2.ShaderStorageWrite,
            };
            barriers[1] = new VkBufferMemoryBarrier2
            {
                buffer = storageRing.Buffer, offset = offset, size = ClutSizeBytes,
                srcQueueFamilyIndex = uint.MaxValue, dstQueueFamilyIndex = uint.MaxValue,
                srcStageMask = VkPipelineStageFlags2.Copy, srcAccessMask = VkAccessFlags2.TransferWrite,
                dstStageMask = VkPipelineStageFlags2.FragmentShader, dstAccessMask = VkAccessFlags2.ShaderStorageRead,
            };
            var dependency = new VkDependencyInfo { bufferMemoryBarrierCount = beforeCopy ? 1u : 2u, pBufferMemoryBarriers = barriers };
            VkGsDevice.CountBarrier(callerLine);
            device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dependency);
        }

        // The draw dynamic state Flush last set in recording dynStateRecording. Dropped
        // by every auxiliary graphics pipeline bind (those pipelines declare fewer dynamic
        // states, so binding one leaves the rest undefined) and by a new recording.
        private bool dynStateValid;
        private ulong dynStateRecording;
        private VkPrimitiveTopology dynTopology;
        private int dynViewX, dynViewY, dynViewW, dynViewH;
        private int dynScX, dynScY, dynScW, dynScH;
        private VkCompareOp drawDepthOp;
        private float dynBlendConstant;

        // The clamp pipelines share drawPipelineLayout: binding one leaves the draw's
        // descriptor sets (and set 0's uniform offset) bound for the next wave's draw.
        private bool clampKeptDrawSets;
        private ulong clampKeptDrawSetsRecording;
        private static readonly bool NoClampKeepSets = Environment.GetEnvironmentVariable("PX86_PS2_NO_CLAMPKEEPSETS") == "1"; // DIAG

        private void BindAuxiliaryGraphicsPipeline(VkCommandBuffer cmd, VkPipeline pipeline, bool keepsDrawSets = false)
        {
            if (!keepsDrawSets || NoClampKeepSets)
                clampKeptDrawSets = false;
            else if (hasBoundDrawPipeline && drawUboBound)
            {
                // A clamp right after a draw. (A second clamp after the first keeps what
                // the first kept.)
                clampKeptDrawSets = true;
                clampKeptDrawSetsRecording = device.RecordingSerial;
            }
            vramFragmentReadsSinceBarrier = true;
            dynStateValid = false;
            dynDepthValid = false;
            // Imports/presentation share the graphics bind point with GS draws.
            hasBoundDrawPipeline = false;
            device.Api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, pipeline);
        }

        private void EmitDrawPass(ref DrawUbo ubo, ulong uboOffset, byte* uboPtr, uint alphaPassMode, uint writeMaskVariant, bool depthWrite,
            VkPrimitiveTopology topology, ulong blendBits, in VkPipelineColorBlendAttachmentState blendState,
            bool fastSimpleShader, bool nativeFeedbackLoop,
            int firstElement = 0, int elementCount = -1)
        {
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            // The waves of one batch draw from one uniform block: the first wave wrote it,
            // and it is ~350 bytes of write-combined memory per draw.
            if (!waveUboWritten)
                *(DrawUbo*)uboPtr = ubo;
            if (!fastSimpleShader)
                vramFragmentReadsSinceBarrier = true;

            // Depth compare/write are dynamic state (see PrebuildPipelines).
            bool depthClamp = ubo.FragmentDepthClamp != 0u;
            ulong key = DrawPipelineKey(topology, writeMaskVariant, blendBits, depthClamp, nativeFeedbackLoop, fastSimpleShader);
            VkPipeline pipeline;
            if (hasLastResolvedDrawPipeline && key == lastResolvedDrawPipelineKey)
            {
                pipeline = lastResolvedDrawPipeline;
            }
            else if (hasLastResolvedDrawPipeline && hasPriorResolvedDrawPipeline && key == priorResolvedDrawPipelineKey)
            {
                // A wave alternates its two passes' pipelines.
                pipeline = priorResolvedDrawPipeline;
                priorResolvedDrawPipeline = lastResolvedDrawPipeline;
                priorResolvedDrawPipelineKey = lastResolvedDrawPipelineKey;
                lastResolvedDrawPipeline = pipeline;
                lastResolvedDrawPipelineKey = key;
            }
            else
            {
                if (!drawPipelines.TryGetValue(key, out pipeline))
                {
                    DrainCompiledPipelines();
                    if (!drawPipelines.TryGetValue(key, out pipeline))
                    {
                        // Flush checked readiness (EnsureDrawPipelinesReady) before choosing
                        // the hardware blender; reaching here is a missed prediction.
                        Diagnostics.Headless.SyncPipelineCompile(); // DIAG
                        DrawPipelineRecipe recipe = MakeDrawRecipe(key, topology, writeMaskVariant, in blendState,
                            fastSimpleShader, nativeFeedbackLoop, depthClamp);
                        pipeline = CreateDrawPipelineFromRecipe(in recipe);
                        drawPipelines[key] = pipeline;
                        RecordDrawRecipe(in recipe);
                    }
                }

                if (hasLastResolvedDrawPipeline)
                {
                    priorResolvedDrawPipeline = lastResolvedDrawPipeline;
                    priorResolvedDrawPipelineKey = lastResolvedDrawPipelineKey;
                    hasPriorResolvedDrawPipeline = true;
                }
                lastResolvedDrawPipelineKey = key;
                lastResolvedDrawPipeline = pipeline;
                hasLastResolvedDrawPipeline = true;
            }

            // Whatever cleared this bound something else at the graphics bind point --
            // unless that was only a clamp pipeline of the same layout (sets kept).
            if (!hasBoundDrawPipeline)
            {
                if (!clampKeptDrawSets || clampKeptDrawSetsRecording != device.RecordingSerial)
                    drawUboBound = false;
                clampKeptDrawSets = false;
                dynDepthValid = false;
            }
            if (!hasBoundDrawPipeline || key != boundDrawPipelineKey)
            {
                api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Graphics, pipeline);
                boundDrawPipelineKey = key;
                hasBoundDrawPipeline = true;
            }
            if (!dynDepthValid || dynDepthRecording != device.RecordingSerial ||
                dynDepthWrite != depthWrite || dynDepthOp != drawDepthOp)
            {
                api.vkCmdSetDepthWriteEnable(cmd, depthWrite);
                api.vkCmdSetDepthCompareOp(cmd, drawDepthOp);
                dynDepthWrite = depthWrite;
                dynDepthOp = drawDepthOp;
                dynDepthRecording = device.RecordingSerial;
                dynDepthValid = true;
            }
            uint dynamicOffset = (uint)uboOffset;
            if (!drawUboBound || boundDrawUboOffset != dynamicOffset)
            {
                VkDescriptorSet set = drawDescriptorSet;
                api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, drawPipelineLayout, 0, 1, &set, 1, &dynamicOffset);
                drawUboBound = true;
                boundDrawUboOffset = dynamicOffset;
            }
            if (batchIndexed)
            {
                uint count = (uint)(elementCount < 0 ? batchIndexCount : elementCount);
                Diagnostics.GpuCategory(device, feedbackLayoutActive ? Diagnostics.GpuCatFeedback : Diagnostics.GpuCatDraw); // DIAG
                api.vkCmdDrawIndexed(cmd, count, 1, (uint)Math.Max(0, firstElement), 0, alphaPassMode);
            }
            else
            {
                uint count = (uint)(elementCount < 0 ? batchCount : elementCount);
                Diagnostics.GpuCategory(device, feedbackLayoutActive ? Diagnostics.GpuCatFeedback : Diagnostics.GpuCatDraw); // DIAG
                api.vkCmdDraw(cmd, count, 1, (uint)Math.Max(0, firstElement), alphaPassMode);
            }
            // Once per batch: it only says something was drawn.
            if (!waveUboWritten)
                System.Threading.Interlocked.Increment(ref renderedOutputGeneration);
        }

        private static uint TopologyClass(VkPrimitiveTopology topology) => topology switch
        {
            VkPrimitiveTopology.PointList => 0u,
            VkPrimitiveTopology.LineList => 1u,
            _ => 2u,
        };

        // True if any vertex in the CURRENT batch (about to be flushed) carries alpha
        // above the GS 1.0 point (0x80). Cheap: the batch is already CPU-resident and
        // capped at MaxBatchVertices.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private bool BatchHasHighSourceAlpha() => batchHasHighSourceAlpha;

        // The GS blend Cv = (A - B) * C / 128 + D, A/B/D in {Cs, Cd, 0}, C in {As, Ad, FIX}.
        //
        // An equation that reads the destination is blended by the fixed-function
        // blender wherever the blender can express it, so a draw never samples its own
        // target and overlapping primitives need no GPU barriers between them:
        //   - C = As / FIX (and Ad on a CT24 frame, which reads as 0x80), with dual-source
        //     blending: the shader splits the equation into its Cs and Cd coefficients per
        //     pixel and the blender computes Cs*o + Cd*src1 (blend bits 1, flags 0x100).
        //     Any A/B/D, PABE and As above 0x80 included.
        //   - C = Ad, or no dual source: fixed factors from {0, 1, k, 1-k} with
        //     add/subtract/reverse-subtract, k being DstAlpha, the FIX constant, or SrcAlpha
        //     when the stored alpha is As itself (blend bits 2 | factors, flags 0x300).
        // The blender works in float, so the result is the exact equation rounded once
        // rather than the GS's integer >> 7 truncation. Only range-bounded equations
        // may use it: RGBA16F does not clamp at attachment writes. What it cannot express keeps the exact shader blend that
        // reads the destination (flags 1): DATE or a partial FBMSK (which read it anyway),
        // COLCLAMP=0 wrap, 16-bit frames (quantize after blending, dither), and
        // equations needing a 1 + k factor or two negated terms without dual source.
        private (ulong, VkPipelineColorBlendAttachmentState, float, uint) ResolveBlend(in VkDrawConfig cfg, bool destinationReadAnyway,
            uint asMax)
        {
            var state = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = false,
                colorWriteMask = VkColorComponentFlags.All,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.Zero,
                alphaBlendOp = VkBlendOp.Add,
            };
            if (!cfg.AlphaBlend)
                return (0UL, state, 0.0f, 0u);

            uint a = (uint)(cfg.Alpha & 3UL);
            uint b = (uint)((cfg.Alpha >> 2) & 3UL);
            uint c = (uint)((cfg.Alpha >> 4) & 3UL);
            uint d = (uint)((cfg.Alpha >> 6) & 3UL);
            uint fix = (uint)((cfg.Alpha >> 32) & 255UL);
            bool product = a != b && !(c == 2u && fix == 0u);
            bool readsDestination = d == 1u || (product &&
                (a == 1u || b == 1u || (c == 1u && cfg.FrameColorFormat != GSPsm.PSMCT24)));
            if (!readsDestination)
                return (0UL, state, 0.0f, 0u);
            bool frame16 = cfg.FrameColorFormat == GSPsm.PSMCT16 || cfg.FrameColorFormat == GSPsm.PSMCT16S;
            if (destinationReadAnyway || frame16)
                return (0UL, state, 0.0f, 1u);

            // Clamp must happen after EACH blend, not when a later pass samples the
            // float attachment. Check both endpoints of the possible alpha range;
            // negative coefficients or a sum above one can leave the GS byte range.
            // A blend that passes stays inside 0..255, where COLCLAMP's clamp and its
            // wrap (COLCLAMP = 0) give the same byte -- so COLCLAMP no longer matters.
            int sk = product ? (a == 0u ? 1 : 0) - (b == 0u ? 1 : 0) : 0;
            int dk = product ? (a == 1u ? 1 : 0) - (b == 1u ? 1 : 0) : 0;
            int s1 = d == 0u ? 1 : 0, d1 = d == 1u ? 1 : 0;
            bool variableFactor = c == 0u || (c == 1u && cfg.FrameColorFormat != GSPsm.PSMCT24);
            // As is bounded by the draw (vertex and texel alpha); Ad by nothing.
            int factorHi = variableFactor ? (c == 0u ? (int)asMax : 255) : c == 1u ? 128 : (int)fix;
            int factorLo = variableFactor ? 0 : factorHi;
            int slo = sk * factorLo + s1 * 128, dlo = dk * factorLo + d1 * 128;
            int shi = sk * factorHi + s1 * 128, dhi = dk * factorHi + d1 * 128;
            uint clampFlags = 0u;
            if (slo < 0 || dlo < 0 || slo + dlo > 128 ||
                shi < 0 || dhi < 0 || shi + dhi > 128)
            {
                // Cd + k*Cs with D = Cd and neither A nor B = Cd: every primitive moves the
                // pixel one way (up for A = Cs, down for B = Cs, k >= 0), and clamping
                // same-sign sums after each blend equals clamping once after the batch
                // (min(min(x + a, 1) + b, 1) = min(x + a + b, 1) for a, b >= 0). So the
                // fixed-function blender runs it and one in-pass Min/Max draw clamps the
                // batch rectangle (flags 0x400 / 0x800) -- no destination read, no
                // barrier. Additive glow/particles (Cs*As + Cd, Cs*Ad + Cd) and
                // subtractive shading (Cd - Cs*As) were all feedback draws before.
                // COLCLAMP = 0 wraps instead of saturating: that stays in the shader.
                // Any other equation (Cd's coefficient not 1, e.g. (Cs - Cd) * As + Cd with
                // As above 0x80) can leave the range either way and the next blend of the
                // same pixel must see the clamped value: both clamps (0xC00), after every
                // wave of primitives that do not overlap -- Flush keeps the shader blend
                // for a batch it cannot order that way.
                if (!cfg.ColorClamp)
                    return (0UL, state, 0.0f, 1u);
                clampFlags = dk == 0 && d1 == 1 && sk != 0 ? (sk > 0 ? 0x400u : 0x800u) : 0xC00u;
            }

            bool coefficientIsDstAlpha = c == 1u && cfg.FrameColorFormat != GSPsm.PSMCT24;
            if (device.HasDualSrcBlend && !coefficientIsDstAlpha)
            {
                state.blendEnable = true;
                state.srcColorBlendFactor = VkBlendFactor.One;
                state.dstColorBlendFactor = VkBlendFactor.Src1Color;
                state.colorBlendOp = VkBlendOp.Add;
                return (1UL, state, 0.0f, 0x100u | clampFlags);
            }

            // Fixed factors. k: the coefficient's own blend factor.
            VkBlendFactor kFactor, oneMinusK;
            float constant = 0.0f;
            if (coefficientIsDstAlpha)
            {
                kFactor = VkBlendFactor.DstAlpha;
                oneMinusK = VkBlendFactor.OneMinusDstAlpha;
            }
            else if (c == 0u)
            {
                // SrcAlpha is the stored alpha: only when that is As itself, and PABE's
                // per-pixel bypass has no fixed-factor form.
                if (cfg.PabeEnabled || (cfg.FbaEnabled && cfg.FrameColorFormat != GSPsm.PSMCT24))
                    return (0UL, state, 0.0f, 1u);
                kFactor = VkBlendFactor.SrcAlpha;
                oneMinusK = VkBlendFactor.OneMinusSrcAlpha;
            }
            else
            {
                // FIX (C = 2, and the reserved 3 the GS reads the same way), or Ad on a
                // CT24 frame (0x80).
                constant = c == 1u ? 1.0f : fix / 128.0f;
                kFactor = VkBlendFactor.ConstantColor;
                oneMinusK = VkBlendFactor.OneMinusConstantColor;
            }
            if (cfg.PabeEnabled)
                return (0UL, state, 0.0f, 1u);

            // Each side's coefficient is kCoef * k + one: Cs side from A/B/D == 0, Cd side
            // from A/B/D == 1.
            // The factor for +coefficient, or for -coefficient (negated); -1 when the
            // blender has none (1 + k).
            VkBlendFactor sPos = (sk, s1) switch
            {
                (0, 0) => VkBlendFactor.Zero,
                (0, 1) => VkBlendFactor.One,
                (1, 0) => kFactor,
                (-1, 1) => oneMinusK,
                _ => (VkBlendFactor)(-1),
            };
            VkBlendFactor dPos = (dk, d1) switch
            {
                (0, 0) => VkBlendFactor.Zero,
                (0, 1) => VkBlendFactor.One,
                (1, 0) => kFactor,
                (-1, 1) => oneMinusK,
                _ => (VkBlendFactor)(-1),
            };
            VkBlendFactor sNeg = sk == -1 && s1 == 0 ? kFactor : (VkBlendFactor)(-1);
            VkBlendFactor dNeg = dk == -1 && d1 == 0 ? kFactor : (VkBlendFactor)(-1);
            VkBlendOp op;
            VkBlendFactor sf, df;
            if ((int)sPos >= 0 && (int)dPos >= 0) { op = VkBlendOp.Add; sf = sPos; df = dPos; }
            else if ((int)sPos >= 0 && (int)dNeg >= 0) { op = VkBlendOp.Subtract; sf = sPos; df = dNeg; }
            else if ((int)sNeg >= 0 && (int)dPos >= 0) { op = VkBlendOp.ReverseSubtract; sf = sNeg; df = dPos; }
            else
                return (0UL, state, 0.0f, 1u);

            state.blendEnable = true;
            state.srcColorBlendFactor = sf;
            state.dstColorBlendFactor = df;
            state.colorBlendOp = op;
            ulong bits = 2UL | ((ulong)(uint)sf << 2) | ((ulong)(uint)df << 8) | ((ulong)(uint)op << 14);
            return (bits, state, constant, 0x300u | clampFlags);
        }

        // A wave's pixels each blended once: clamp them before the next wave blends over
        // them, then restore the draw's dynamic state -- only what the clamp set and the draw
        // does not already match (the clamp pipelines leave the depth compare op and blend
        // constants dynamic, untouched).
        private void EmitWaveColorClamp(int first, int end, bool feedbackLoop, int drawX0, int drawY0, int drawX1, int drawY1,
            int scX, int scY, int scW, int scH)
        {
            int wx0 = int.MaxValue, wy0 = int.MaxValue, wx1 = int.MinValue, wy1 = int.MinValue;
            for (int i = first; i < end; i++)
            {
                ref BatchPrimitiveSpan span = ref batchPrimitiveSpans[i];
                wx0 = Math.Min(wx0, span.X0); wy0 = Math.Min(wy0, span.Y0);
                wx1 = Math.Max(wx1, span.X1); wy1 = Math.Max(wy1, span.Y1);
            }
            EmitWaveColorClampRect(wx0, wy0, wx1, wy1, feedbackLoop, drawX0, drawY0, drawX1, drawY1, scX, scY, scW, scH);
        }

        // The clamps after each wave of a two-way clamp batch: both (3), or only RGB =
        // min(RGB, 1) (1) when the equation cannot go below 0 (BlendNeverNegative).
        private uint waveClampBits = 3u;
        private static readonly bool NoUpperOnlyClamp = Environment.GetEnvironmentVariable("PX86_PS2_NO_UPPERONLYCLAMP") == "1"; // DIAG

        // (A - B) * C + D with every coefficient of Cs and Cd non-negative: A and B are
        // never a colour term subtracted (B = Cs with A != Cs, or B = Cd with A != Cd),
        // and C (As, Ad, FIX) is never negative -- the result is >= 0, so only its upper
        // end can leave the byte range. Area 51's Cd * As (0x89) shading: one clamp draw
        // per wave instead of two.
        private static bool BlendNeverNegative(in VkDrawConfig cfg)
        {
            uint a = (uint)(cfg.Alpha & 3UL);
            uint b = (uint)((cfg.Alpha >> 2) & 3UL);
            uint c = (uint)((cfg.Alpha >> 4) & 3UL);
            uint fix = (uint)((cfg.Alpha >> 32) & 255UL);
            bool product = a != b && !(c == 2u && fix == 0u);
            if (!product)
                return true;
            int sk = (a == 0u ? 1 : 0) - (b == 0u ? 1 : 0);
            int dk = (a == 1u ? 1 : 0) - (b == 1u ? 1 : 0);
            return sk >= 0 && dk >= 0;
        }

        private void EmitWaveColorClampRect(int wx0, int wy0, int wx1, int wy1, bool feedbackLoop,
            int drawX0, int drawY0, int drawX1, int drawY1, int scX, int scY, int scW, int scH)
        {
            EmitColorClamps(waveClampBits, feedbackLoop, Math.Max(wx0, drawX0), Math.Max(wy0, drawY0),
                Math.Min(wx1, drawX1), Math.Min(wy1, drawY1));
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            if (batchTopology != VkPrimitiveTopology.TriangleList)
            {
                api.vkCmdSetPrimitiveTopology(cmd, batchTopology);
                if (batchTopology == VkPrimitiveTopology.LineList)
                    api.vkCmdSetLineWidth(cmd, DrawLineWidth());
            }
            if ((boundOffsetX | boundOffsetY) != 0)
                PhysViewport(cmd, boundOffsetX, boundOffsetY, boundColor.Width, boundColor.Height);
            PhysScissor(cmd, scX, scY, scW, scH);
        }

        // [rgb max/min] x [dynamic rendering / feedback-loop variant].
        private readonly VkPipeline[] colorClampPipelines = new VkPipeline[4];

        // RGB = min(RGB, 1) (clamp bit 1) then max(RGB, 0) (bit 2) over a target rectangle,
        // in the open pass. Leaves topology, viewport, scissor and depth test changed.
        private void EmitColorClamps(uint clamp, bool feedbackLoop, int x0, int y0, int x1, int y1)
        {
            if (x1 <= x0 || y1 <= y0)
                return;
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            bool stateSet = false;
            for (uint bit = 1u; bit <= 2u; bit++)
            {
                if ((clamp & bit) == 0u)
                    continue;
                BindAuxiliaryGraphicsPipeline(cmd, EnsureColorClampPipeline(bit == 1u, feedbackLoop), keepsDrawSets: true);
                // Both clamp pipelines take these as dynamic state, so what the first set
                // holds across the second bind.
                if (!stateSet)
                {
                    api.vkCmdSetPrimitiveTopology(cmd, VkPrimitiveTopology.TriangleList);
                    PhysViewport(cmd, 0, 0, boundColor.Width, boundColor.Height);
                    PhysScissor(cmd, x0, y0, (x1 - x0), (y1 - y0));
                    api.vkCmdSetDepthTestEnable(cmd, false);
                    api.vkCmdSetDepthWriteEnable(cmd, false);
                    stateSet = true;
                }
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatClamp); // DIAG
                api.vkCmdDraw(cmd, 3, 1, 0, 0);
            }
        }

        // The batch clamp: a fullscreen triangle cut to the batch rectangle by the scissor,
        // blending 1 with MIN (or 0 with MAX) into RGB. Same rendering formats and dynamic
        // state as the draw pipelines, so it runs inside whatever pass the batch drew in.
        private VkPipeline EnsureColorClampPipeline(bool high, bool feedbackLoop)
        {
            int slot = (high ? 0 : 1) | (feedbackLoop ? 2 : 0);
            if (colorClampPipelines[slot] != VkPipeline.Null)
                return colorClampPipelines[slot];

            var api = device.Api;
            VkShaderModule vert = CreateShaderModule(ShadercNative.Compile(VkShaders.PresentVert, "present.vert", VkShaderKind.Vertex));
            VkShaderModule frag = CreateShaderModule(ShadercNative.Compile(
                high ? VkShaders.ColorClampHighFrag : VkShaders.ColorClampLowFrag,
                high ? "color_clamp_high.frag" : "color_clamp_low.frag", VkShaderKind.Fragment));
            fixed (byte* entryPoint = "main\0"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vert, pName = entryPoint };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = frag, pName = entryPoint };
                var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                var rasterization = new VkPipelineRasterizationStateCreateInfo
                {
                    polygonMode = VkPolygonMode.Fill,
                    cullMode = VkCullModeFlags.None,
                    frontFace = VkFrontFace.CounterClockwise,
                    lineWidth = 1.0f,
                };
                var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                var depthStencil = new VkPipelineDepthStencilStateCreateInfo { depthCompareOp = VkCompareOp.Always };
                var blendAttachment = new VkPipelineColorBlendAttachmentState
                {
                    blendEnable = true,
                    srcColorBlendFactor = VkBlendFactor.One,
                    dstColorBlendFactor = VkBlendFactor.One,
                    colorBlendOp = high ? VkBlendOp.Min : VkBlendOp.Max,
                    srcAlphaBlendFactor = VkBlendFactor.Zero,
                    dstAlphaBlendFactor = VkBlendFactor.One,
                    alphaBlendOp = VkBlendOp.Add,
                    colorWriteMask = VkColorComponentFlags.R | VkColorComponentFlags.G | VkColorComponentFlags.B,
                };
                var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };
                var dynamicStates = stackalloc VkDynamicState[7]
                {
                    VkDynamicState.Viewport,
                    VkDynamicState.Scissor,
                    VkDynamicState.PrimitiveTopology,
                    VkDynamicState.DepthTestEnable,
                    VkDynamicState.DepthWriteEnable,
                    VkDynamicState.DepthCompareOp,
                    VkDynamicState.BlendConstants,
                };
                var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 7, pDynamicStates = dynamicStates };
                VkFormat colorFormat = VkSurfaceCache.ColorFormat;
                var renderingCreate = new VkPipelineRenderingCreateInfo
                {
                    colorAttachmentCount = 1,
                    pColorAttachmentFormats = &colorFormat,
                    depthAttachmentFormat = VkSurfaceCache.DepthFormat,
                    stencilAttachmentFormat = VkSurfaceCache.DepthFormat,
                };
                var pipelineInfo = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &renderingCreate,
                    flags = feedbackLoop ? (VkPipelineCreateFlags)PipelineColorAttachmentFeedbackLoopBit : 0,
                    stageCount = 2,
                    pStages = stages,
                    pVertexInputState = &vertexInput,
                    pInputAssemblyState = &inputAssembly,
                    pViewportState = &viewportState,
                    pRasterizationState = &rasterization,
                    pMultisampleState = &multisample,
                    pDepthStencilState = &depthStencil,
                    pColorBlendState = &colorBlend,
                    pDynamicState = &dynamicState,
                    layout = drawPipelineLayout,
                };
                if (feedbackLoop && UseFeedbackRenderPass)
                {
                    EnsureFeedbackRenderPass();
                    pipelineInfo.pNext = null;
                    pipelineInfo.flags = 0;
                    pipelineInfo.renderPass = feedbackRenderPass;
                    pipelineInfo.subpass = 0;
                }
                CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, pipelineInfo, out colorClampPipelines[slot]),
                    "vkCreateGraphicsPipeline(color-clamp)");
            }
            api.vkDestroyShaderModule(vert);
            api.vkDestroyShaderModule(frag);
            return colorClampPipelines[slot];
        }

        // ---- Draw pipelines: never compiled while a game draws ------------------------
        //
        // A first-use vkCreateGraphicsPipelines is a synchronous driver compile (the GS
        // fragment shader is large: up to a second with a cold driver cache). No draw may
        // wait for one. Everything enumerable is built when the renderer starts: every
        // auxiliary pipeline, the depth-clamp shader variants, the destination-read
        // ("shader blend") draw pipelines for every topology class, write mask and depth
        // clamp, and every hardware-blend pipeline an earlier session needed (recipes).
        // A hardware-blend combination not built yet is compiled on background threads;
        // until it is ready its batches take the shader-blend path, which blends the same
        // equation exactly in the fragment shader (Flush, EnsureDrawPipelinesReady).
        // Depth compare/write are dynamic state (core Vulkan 1.3), not pipeline state.
        private readonly System.Collections.Concurrent.BlockingCollection<DrawPipelineRecipe> pipelineCompileQueue = new();
        private readonly System.Collections.Concurrent.ConcurrentQueue<(ulong Key, VkPipeline Pipeline, DrawPipelineRecipe Recipe)> compiledPipelines = new();
        private readonly HashSet<ulong> pipelinesCompiling = new();
        private System.Threading.Thread[] pipelineCompilers = Array.Empty<System.Threading.Thread>();
        private bool dynDepthValid;
        private bool dynDepthWrite;
        private VkCompareOp dynDepthOp;
        private ulong dynDepthRecording;

        private const ulong DrawKeyDepthClamp = 1UL << 61, DrawKeyNative = 1UL << 62, DrawKeyFast = 1UL << 63;

        private static ulong DrawPipelineKey(VkPrimitiveTopology topology, uint writeMask, ulong blendBits,
            bool depthClamp, bool nativeFeedbackLoop, bool fastSimpleShader) =>
            TopologyClass(topology) | ((ulong)writeMask << 2) | (blendBits << 6) |
            (depthClamp ? DrawKeyDepthClamp : 0UL) | (nativeFeedbackLoop ? DrawKeyNative : 0UL) |
            (fastSimpleShader ? DrawKeyFast : 0UL);

        private static DrawPipelineRecipe MakeDrawRecipe(ulong key, VkPrimitiveTopology topology, uint writeMask,
            in VkPipelineColorBlendAttachmentState blend, bool fast, bool native, bool depthClamp) => new()
            {
                Key = key,
                Topology = (int)topology,
                WriteMask = writeMask,
                Flags = (fast ? 1 : 0) | (native ? 2 : 0) | (depthClamp ? 4 : 0),
                DepthOp = VkCompareOp.Always,
                Blend = blend,
            };

        private VkPipeline CreateDrawPipelineFromRecipe(in DrawPipelineRecipe r) =>
            CreateDrawPipeline((VkPrimitiveTopology)r.Topology, in r.Blend, r.WriteMask,
                (r.Flags & 1) != 0, (r.Flags & 2) != 0, (r.Flags & 4) != 0, false, VkCompareOp.Always);

        private void RecordDrawRecipe(in DrawPipelineRecipe recipe)
        {
            lock (pipelineSaveLock)
            {
                if (drawPipelineRecipeKeys.Add(recipe.Key))
                {
                    drawPipelineRecipes.Add(recipe);
                    pipelineCacheDirty = true;
                }
            }
        }

        // GS worker: pipelines the background compilers finished.
        private void DrainCompiledPipelines()
        {
            while (compiledPipelines.TryDequeue(out var done))
            {
                drawPipelines[done.Key] = done.Pipeline;
                pipelinesCompiling.Remove(done.Key);
                RecordDrawRecipe(in done.Recipe);
            }
        }

        // GS worker: true when the pipeline exists; otherwise queues its compile.
        private bool DrawPipelineReady(VkPrimitiveTopology topology, uint writeMask, ulong blendBits,
            in VkPipelineColorBlendAttachmentState blend, bool depthClamp, bool native, bool fast)
        {
            ulong key = DrawPipelineKey(topology, writeMask, blendBits, depthClamp, native, fast);
            if (drawPipelines.ContainsKey(key))
                return true;
            if (pipelinesCompiling.Add(key))
                pipelineCompileQueue.Add(MakeDrawRecipe(key, topology, writeMask, in blend, fast, native, depthClamp));
            return false;
        }

        // GS worker, for a batch about to be drawn with the hardware blender: are all the
        // pipelines it can use built? (Both feedback-loop variants: a non-reading draw can
        // join an open feedback pass.)
        private bool EnsureDrawPipelinesReady(VkPrimitiveTopology topology, ulong blendBits,
            in VkPipelineColorBlendAttachmentState blend, uint primaryMask, uint afailMask, bool afail,
            bool depthClamp, bool fast)
        {
            DrainCompiledPipelines();
            bool ready = DrawPipelineReady(topology, primaryMask, blendBits, in blend, depthClamp, false, fast);
            if (afail)
                ready &= DrawPipelineReady(topology, afailMask, blendBits, in blend, depthClamp, false, fast);
            if (device.HasAttachmentFeedbackLoopLayout)
            {
                ready &= DrawPipelineReady(topology, primaryMask, blendBits, in blend, depthClamp, true, fast);
                if (afail)
                    ready &= DrawPipelineReady(topology, afailMask, blendBits, in blend, depthClamp, true, fast);
            }
            return ready;
        }

        private void StartPipelineCompilers()
        {
            int count = Math.Clamp(Environment.ProcessorCount / 4, 1, 4);
            pipelineCompilers = new System.Threading.Thread[count];
            for (int i = 0; i < count; i++)
            {
                pipelineCompilers[i] = new System.Threading.Thread(() =>
                {
                    foreach (DrawPipelineRecipe r in pipelineCompileQueue.GetConsumingEnumerable())
                    {
                        try
                        {
                            compiledPipelines.Enqueue((r.Key, CreateDrawPipelineFromRecipe(in r), r));
                        }
                        catch (Exception e)
                        {
                            PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[VULKAN] background pipeline compile failed: " + e.Message);
                        }
                    }
                })
                { IsBackground = true, Name = "GS pipeline compiler " + i, Priority = System.Threading.ThreadPriority.BelowNormal };
                pipelineCompilers[i].Start();
            }
        }

        private void StopPipelineCompilers()
        {
            if (!pipelineCompileQueue.IsAddingCompleted)
                pipelineCompileQueue.CompleteAdding();
            foreach (var t in pipelineCompilers)
                t.Join();
            pipelineCompilers = Array.Empty<System.Threading.Thread>();
            while (compiledPipelines.TryDequeue(out var done))
                drawPipelines[done.Key] = done.Pipeline;
        }

        // Renderer start: everything a draw can need, built before any game draw, on all
        // cores (vkCreateGraphicsPipelines and the pipeline cache are thread safe).
        private void PrebuildPipelines()
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            // Lazily created shader modules and passes, created now so the compilers
            // never race to create them.
            EnsureDepthClampModules();
            if (UseFeedbackRenderPass)
                EnsureFeedbackRenderPass();
            for (int c = 1; c < 16; c++)
            {
                EnsureImportPipeline(false, false, (byte)c);
                EnsureGpuPageCopyPipeline((byte)c);
                EnsureGpuPageCopyPipeline((byte)c, convert: true);
            }
            EnsureRawImageImportPipeline();
            EnsureDepthImportPipeline();
            for (int slot = 0; slot < 4; slot++)
                EnsureColorClampPipeline((slot & 1) == 0, (slot & 2) != 0);

            var recipes = new List<DrawPipelineRecipe>();
            var keys = new HashSet<ulong>();
            // Shader-blend fallbacks: blend off, every write mask, topology and depth clamp,
            // on the feedback path the device uses (a destination-reading batch takes the
            // attachment feedback loop whenever the device has one; Flush).
            var noBlend = new VkPipelineColorBlendAttachmentState
            {
                blendEnable = false,
                colorWriteMask = VkColorComponentFlags.All,
                srcAlphaBlendFactor = VkBlendFactor.One,
                dstAlphaBlendFactor = VkBlendFactor.Zero,
                alphaBlendOp = VkBlendOp.Add,
            };
            bool native = device.HasAttachmentFeedbackLoopLayout;
            foreach (VkPrimitiveTopology topology in new[] { VkPrimitiveTopology.PointList, VkPrimitiveTopology.LineList, VkPrimitiveTopology.TriangleList })
                for (uint mask = 0; mask < 16; mask++)
                    for (int clamp = 0; clamp < 2; clamp++)
                        for (int nat = native ? 1 : 0; nat < (native ? 2 : 1); nat++)
                        {
                            ulong key = DrawPipelineKey(topology, mask, 0UL, clamp != 0, nat != 0, false);
                            if (keys.Add(key))
                                recipes.Add(MakeDrawRecipe(key, topology, mask, in noBlend, false, nat != 0, clamp != 0));
                        }
            int fallbackCount = recipes.Count;
            // Every pipeline an earlier session needed.
            foreach (DrawPipelineRecipe saved in LoadDrawPipelineRecipes())
            {
                DrawPipelineRecipe r = saved;
                bool fast = (r.Flags & 1) != 0, nat = (r.Flags & 2) != 0, clamp = (r.Flags & 4) != 0;
                // Older recipe files keyed depth state too; depth is dynamic now.
                ulong key = DrawPipelineKey((VkPrimitiveTopology)r.Topology, r.WriteMask, (r.Key >> 6) & ((1UL << 52) - 1UL), clamp, nat, fast);
                if (!keys.Add(key))
                    continue;
                recipes.Add(MakeDrawRecipe(key, (VkPrimitiveTopology)r.Topology, r.WriteMask, in r.Blend, fast, nat, clamp));
            }

            var built = new VkPipeline[recipes.Count];
            System.Threading.Tasks.Parallel.For(0, recipes.Count,
                new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) },
                i => { DrawPipelineRecipe r = recipes[i]; built[i] = CreateDrawPipelineFromRecipe(in r); });
            for (int i = 0; i < recipes.Count; i++)
            {
                drawPipelines[recipes[i].Key] = built[i];
                if (i >= fallbackCount)
                    RecordDrawRecipe(recipes[i]);
            }
            PX86.ConsoleOutput.PrintLine(ConsoleColor.DarkCyan,
                $"[VULKAN] built {recipes.Count} draw pipelines ({fallbackCount} shader-blend, {recipes.Count - fallbackCount} from earlier sessions) in {System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
            StartPipelineCompilers();
        }

        private List<DrawPipelineRecipe> LoadDrawPipelineRecipes()
        {
            var list = new List<DrawPipelineRecipe>();
            byte[] data;
            try
            {
                var file = new System.IO.FileInfo(DrawPipelineRecipePath);
                if (!file.Exists || file.Length < 8 || file.Length > 16 * 1024 * 1024)
                    return list;
                data = System.IO.File.ReadAllBytes(file.FullName);
            }
            catch (System.IO.IOException) { return list; }
            catch (UnauthorizedAccessException) { return list; }
            int size = sizeof(DrawPipelineRecipe);
            if (BitConverter.ToUInt32(data, 0) != DrawPipelineRecipeMagic || BitConverter.ToInt32(data, 4) != size)
                return list;
            fixed (byte* bytes = data)
                for (int offset = 8; offset + size <= data.Length; offset += size)
                    list.Add(*(DrawPipelineRecipe*)(bytes + offset));
            return list;
        }

        private void EnsureDepthClampModules()
        {
            for (int fast = 0; fast < 2; fast++)
            {
                ref VkShaderModule clamped = ref (fast != 0 ? ref tfxFragFastDepthClampModule : ref tfxFragDepthClampModule);
                if (clamped != VkShaderModule.Null)
                    continue;
                string source = fast != 0 ? VkShaders.TfxFragFast : VkShaders.TfxFrag;
                source = source.Replace("#version 450", device.HasDualSrcBlend
                    ? "#version 450\n#define GS_DUAL_SOURCE\n#define GS_FRAGMENT_DEPTH_CLAMP"
                    : "#version 450\n#define GS_FRAGMENT_DEPTH_CLAMP", StringComparison.Ordinal);
                clamped = CreateShaderModule(ShadercNative.Compile(source,
                    fast != 0 ? "tfx_fast_depth_clamp.frag" : "tfx_depth_clamp.frag", VkShaderKind.Fragment));
            }
        }

        private VkPipeline CreateDrawPipeline(VkPrimitiveTopology topology,
            in VkPipelineColorBlendAttachmentState blendState, uint writeMaskVariant,
            bool fastSimpleShader, bool nativeFeedbackLoop, bool fragmentDepthClamp,
            bool depthWrite, VkCompareOp depthOp)
        {
            var api = device.Api;
            VkShaderModule fragment = fastSimpleShader ? tfxFragFastModule : tfxFragModule;
            if (fragmentDepthClamp)
            {
                ref VkShaderModule clamped = ref (fastSimpleShader ? ref tfxFragFastDepthClampModule : ref tfxFragDepthClampModule);
                if (clamped == VkShaderModule.Null)
                {
                    string source = fastSimpleShader ? VkShaders.TfxFragFast : VkShaders.TfxFrag;
                    source = source.Replace("#version 450", device.HasDualSrcBlend
                        ? "#version 450\n#define GS_DUAL_SOURCE\n#define GS_FRAGMENT_DEPTH_CLAMP"
                        : "#version 450\n#define GS_FRAGMENT_DEPTH_CLAMP", StringComparison.Ordinal);
                    clamped = CreateShaderModule(ShadercNative.Compile(source,
                        fastSimpleShader ? "tfx_fast_depth_clamp.frag" : "tfx_depth_clamp.frag", VkShaderKind.Fragment));
                }
                fragment = clamped;
            }
            fixed (byte* entryPoint = "main\0"u8)
            {
                var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = tfxVertModule, pName = entryPoint };
                stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragment, pName = entryPoint };

                var binding = new VkVertexInputBindingDescription
                {
                    binding = 0,
                    stride = (uint)sizeof(VkHwVertex),
                    inputRate = VkVertexInputRate.Vertex,
                };
                var attributes = stackalloc VkVertexInputAttributeDescription[7];
                attributes[0] = new VkVertexInputAttributeDescription { location = 0, binding = 0, format = VkFormat.R32G32Sint, offset = 0 };     // native GS fixed XY
                attributes[1] = new VkVertexInputAttributeDescription { location = 1, binding = 0, format = VkFormat.R32Uint, offset = 8 };        // z
                attributes[2] = new VkVertexInputAttributeDescription { location = 2, binding = 0, format = VkFormat.R8G8B8A8Uint, offset = 12 };  // color
                attributes[3] = new VkVertexInputAttributeDescription { location = 3, binding = 0, format = VkFormat.R32G32B32Sfloat, offset = 16 }; // stq
                attributes[4] = new VkVertexInputAttributeDescription { location = 4, binding = 0, format = VkFormat.R32G32Uint, offset = 28 };    // native GS fixed UV
                attributes[5] = new VkVertexInputAttributeDescription { location = 5, binding = 0, format = VkFormat.R32Uint, offset = 36 };       // fog
                attributes[6] = new VkVertexInputAttributeDescription { location = 6, binding = 0, format = VkFormat.R32G32B32Sfloat, offset = 40 }; // AA1 barycentric
                var vertexInput = new VkPipelineVertexInputStateCreateInfo
                {
                    vertexBindingDescriptionCount = 1,
                    pVertexBindingDescriptions = &binding,
                    vertexAttributeDescriptionCount = 7,
                    pVertexAttributeDescriptions = attributes,
                };

                var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = topology };
                var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                var rasterization = new VkPipelineRasterizationStateCreateInfo
                {
                    polygonMode = VkPolygonMode.Fill,
                    cullMode = VkCullModeFlags.None,
                    frontFace = VkFrontFace.CounterClockwise,
                    lineWidth = 1.0f,
                };
                var lineRasterState = new VkPipelineRasterizationLineStateCreateInfo
                {
                    lineRasterizationMode = VkLineRasterizationMode.Bresenham,
                };
                if (topology == VkPrimitiveTopology.LineList && device.HasBresenhamLines)
                    rasterization.pNext = &lineRasterState;
                var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                var depthStencil = new VkPipelineDepthStencilStateCreateInfo
                {
                    depthTestEnable = true,
                    depthWriteEnable = depthWrite,
                    depthCompareOp = depthOp,
                };
                VkPipelineColorBlendAttachmentState blendAttachment = blendState;
                blendAttachment.colorWriteMask = (VkColorComponentFlags)writeMaskVariant;
                var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };

                var dynamicStates = stackalloc VkDynamicState[7]
                {
                    VkDynamicState.Viewport,
                    VkDynamicState.Scissor,
                    VkDynamicState.PrimitiveTopology,
                    VkDynamicState.BlendConstants,
                    VkDynamicState.LineWidth,
                    VkDynamicState.DepthWriteEnable,
                    VkDynamicState.DepthCompareOp,
                };
                var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 7, pDynamicStates = dynamicStates };

                VkFormat colorFormat = VkSurfaceCache.ColorFormat;
                var renderingCreate = new VkPipelineRenderingCreateInfo
                {
                    colorAttachmentCount = 1,
                    pColorAttachmentFormats = &colorFormat,
                    depthAttachmentFormat = VkSurfaceCache.DepthFormat,
                    stencilAttachmentFormat = VkSurfaceCache.DepthFormat,
                };

                var pipelineInfo = new VkGraphicsPipelineCreateInfo
                {
                    pNext = &renderingCreate,
                    flags = nativeFeedbackLoop
                        ? (VkPipelineCreateFlags)PipelineColorAttachmentFeedbackLoopBit
                        : 0,
                    stageCount = 2,
                    pStages = stages,
                    pVertexInputState = &vertexInput,
                    pInputAssemblyState = &inputAssembly,
                    pViewportState = &viewportState,
                    pRasterizationState = &rasterization,
                    pMultisampleState = &multisample,
                    pDepthStencilState = &depthStencil,
                    pColorBlendState = &colorBlend,
                    pDynamicState = &dynamicState,
                    layout = drawPipelineLayout,
                };
                // Feedback draws run inside the classic feedback render pass. There the
                // feedback loop is declared by the subpass dependency and attachment layout;
                // the feedback-loop pipeline flag is for dynamic rendering only.
                if (nativeFeedbackLoop && UseFeedbackRenderPass)
                {
                    EnsureFeedbackRenderPass();
                    pipelineInfo.pNext = null;
                    pipelineInfo.flags = 0;
                    pipelineInfo.renderPass = feedbackRenderPass;
                    pipelineInfo.subpass = 0;
                }
                long compileStart = System.Diagnostics.Stopwatch.GetTimestamp(); // DIAG
                CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, pipelineInfo, out VkPipeline pipeline), "vkCreateGraphicsPipeline(tfx)");
                Diagnostics.Headless.PipelineCompiled(System.Diagnostics.Stopwatch.GetTimestamp() - compileStart); // DIAG
                return pipeline;
            }
        }

        // VK_EXT_attachment_feedback_loop_layout. Numeric values keep compatibility
        // with Vortice revisions which expose the feature struct before naming every
        // extension enum member.
        private static readonly VkImageLayout AttachmentFeedbackLoopLayout = (VkImageLayout)1000339000;
        private const uint PipelineColorAttachmentFeedbackLoopBit = 0x02000000u;

        private bool feedbackLayoutActive;
        private VkImage feedbackLayoutImage;
        private bool renderingIsFeedback;

        private VkRenderPass feedbackRenderPass;
        private readonly Dictionary<(int, int, int, int), VkFramebuffer> feedbackFramebuffers = new();
        private bool renderingIsClassicPass;
        private bool UseFeedbackRenderPass => device.HasAttachmentFeedbackLoopLayout && device.HasImagelessFramebuffer;

        private void EnsureFeedbackRenderPass()
        {
            if (feedbackRenderPass != VkRenderPass.Null)
                return;
            var attachments = stackalloc VkAttachmentDescription2[2];
            attachments[0] = new VkAttachmentDescription2
            {
                format = VkSurfaceCache.ColorFormat,
                samples = VkSampleCountFlags.Count1,
                loadOp = VkAttachmentLoadOp.Load,
                storeOp = VkAttachmentStoreOp.Store,
                stencilLoadOp = VkAttachmentLoadOp.DontCare,
                stencilStoreOp = VkAttachmentStoreOp.DontCare,
                initialLayout = AttachmentFeedbackLoopLayout,
                finalLayout = AttachmentFeedbackLoopLayout,
            };
            attachments[1] = new VkAttachmentDescription2
            {
                format = VkSurfaceCache.DepthFormat,
                samples = VkSampleCountFlags.Count1,
                loadOp = VkAttachmentLoadOp.Load,
                storeOp = VkAttachmentStoreOp.Store,
                stencilLoadOp = VkAttachmentLoadOp.Load,
                stencilStoreOp = VkAttachmentStoreOp.Store,
                initialLayout = VkImageLayout.General,
                finalLayout = VkImageLayout.General,
            };
            var colorRef = new VkAttachmentReference2
            {
                attachment = 0,
                layout = AttachmentFeedbackLoopLayout,
                aspectMask = VkImageAspectFlags.Color,
            };
            var depthRef = new VkAttachmentReference2
            {
                attachment = 1,
                layout = VkImageLayout.General,
                aspectMask = VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil,
            };
            var subpass = new VkSubpassDescription2
            {
                pipelineBindPoint = VkPipelineBindPoint.Graphics,
                colorAttachmentCount = 1,
                pColorAttachments = &colorRef,
                pDepthStencilAttachment = &depthRef,
            };
            // Framebuffer-space self-dependency (BY_REGION is required for one), covering
            // exactly the in-pass barrier OrderedColorFeedbackBarrier issues.
            var dependency = new VkSubpassDependency2
            {
                srcSubpass = 0,
                dstSubpass = 0,
                srcStageMask = VkPipelineStageFlags.ColorAttachmentOutput,
                dstStageMask = VkPipelineStageFlags.FragmentShader | VkPipelineStageFlags.ColorAttachmentOutput,
                srcAccessMask = VkAccessFlags.ColorAttachmentWrite | VkAccessFlags.ColorAttachmentRead,
                dstAccessMask = VkAccessFlags.ShaderRead | VkAccessFlags.ColorAttachmentRead | VkAccessFlags.ColorAttachmentWrite,
                dependencyFlags = VkDependencyFlags.ByRegion | VkDependencyFlags.FeedbackLoopEXT,
            };
            var info = new VkRenderPassCreateInfo2
            {
                attachmentCount = 2,
                pAttachments = attachments,
                subpassCount = 1,
                pSubpasses = &subpass,
                dependencyCount = 1,
                pDependencies = &dependency,
            };
            CheckResult(device.Api.vkCreateRenderPass2(in info, null, out feedbackRenderPass), "vkCreateRenderPass2(feedback)");
        }

        private VkFramebuffer GetFeedbackFramebuffer(int colorW, int colorH, int depthW, int depthH)
        {
            var key = (colorW, colorH, depthW, depthH);
            if (feedbackFramebuffers.TryGetValue(key, out VkFramebuffer existing))
                return existing;

            VkFormat colorFormat = VkSurfaceCache.ColorFormat;
            VkFormat depthFormat = VkSurfaceCache.DepthFormat;
            var images = stackalloc VkFramebufferAttachmentImageInfo[2];
            images[0] = new VkFramebufferAttachmentImageInfo
            {
                usage = VkSurfaceCache.ColorTargetUsage(device),
                width = (uint)colorW,
                height = (uint)colorH,
                layerCount = 1,
                viewFormatCount = 1,
                pViewFormats = &colorFormat,
            };
            images[1] = new VkFramebufferAttachmentImageInfo
            {
                usage = VkSurfaceCache.DepthTargetUsage,
                width = (uint)depthW,
                height = (uint)depthH,
                layerCount = 1,
                viewFormatCount = 1,
                pViewFormats = &depthFormat,
            };
            var attachmentsInfo = new VkFramebufferAttachmentsCreateInfo
            {
                attachmentImageInfoCount = 2,
                pAttachmentImageInfos = images,
            };
            var info = new VkFramebufferCreateInfo
            {
                pNext = &attachmentsInfo,
                flags = VkFramebufferCreateFlags.Imageless,
                renderPass = feedbackRenderPass,
                attachmentCount = 2,
                width = (uint)Math.Min(colorW, depthW),
                height = (uint)Math.Min(colorH, depthH),
                layers = 1,
            };
            VkFramebuffer framebuffer;
            CheckResult(device.Api.vkCreateFramebuffer(&info, &framebuffer), "vkCreateFramebuffer(feedback)");
            feedbackFramebuffers[key] = framebuffer;
            return framebuffer;
        }

        // Opens the classic feedback pass on the bound targets (already in their layouts).
        private void BeginClassicFeedbackPass()
        {
            EnsureFeedbackRenderPass();
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            // The images' own (scaled) sizes: the framebuffer and the pass cover every image
            // pixel, not the GS-sized corner of a scaled image.
            int width = Math.Min(boundColor.PhysWidth, boundDepth.PhysWidth);
            int height = Math.Min(boundColor.PhysHeight, boundDepth.PhysHeight);
            VkFramebuffer framebuffer = GetFeedbackFramebuffer(
                boundColor.PhysWidth, boundColor.PhysHeight, boundDepth.PhysWidth, boundDepth.PhysHeight);

            var views = stackalloc VkImageView[2];
            views[0] = boundColor.View;
            views[1] = boundDepth.View;
            var attachmentBegin = new VkRenderPassAttachmentBeginInfo { attachmentCount = 2, pAttachments = views };
            var begin = new VkRenderPassBeginInfo
            {
                pNext = &attachmentBegin,
                renderPass = feedbackRenderPass,
                framebuffer = framebuffer,
                renderArea = new VkRect2D(0, 0, (uint)width, (uint)height),
            };
            var subpassBegin = new VkSubpassBeginInfo { contents = VkSubpassContents.Inline };
            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRenderPass2(cmd, &begin, &subpassBegin);

            // A first use clears, as the dynamic pass's CLEAR load op does: GS local memory
            // starts at zero (alpha included) and depth at 0.
            if (!boundColor.Initialized || !boundDepth.Initialized)
            {
                var clears = stackalloc VkClearAttachment[2];
                uint clearCount = 0;
                if (!boundColor.Initialized)
                    clears[clearCount++] = new VkClearAttachment
                    {
                        aspectMask = VkImageAspectFlags.Color,
                        colorAttachment = 0,
                        clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 0.0f),
                    };
                if (!boundDepth.Initialized)
                    clears[clearCount++] = new VkClearAttachment
                    {
                        aspectMask = VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil,
                        clearValue = new VkClearValue(0.0f, 0),
                    };
                var rect = new VkClearRect
                {
                    rect = new VkRect2D(0, 0, (uint)width, (uint)height),
                    baseArrayLayer = 0,
                    layerCount = 1,
                };
                api.vkCmdClearAttachments(cmd, clearCount, clears, 1, &rect);
            }
        }
        // Exact read/write rectangles of the draws in the open feedback pass since its last
        // ordering barrier: all draws, and the self-sampling draws alone (a DATE draw is
        // tested against other DATE draws pixel-exactly on the wave coverage bitmap, so it
        // only needs the self-sampling rectangles). A full list makes the next test report
        // a conflict, which barriers and starts the lists over.
        private const int FeedbackPassRectCap = 256;
        private readonly int[] feedbackPassReadRects = new int[FeedbackPassRectCap * 4];
        private readonly int[] feedbackPassWriteRects = new int[FeedbackPassRectCap * 4];
        private readonly int[] feedbackPassSelfReadRects = new int[FeedbackPassRectCap * 4];
        private readonly int[] feedbackPassSelfWriteRects = new int[FeedbackPassRectCap * 4];
        private int feedbackPassReadCount, feedbackPassWriteCount;
        private int feedbackPassSelfReadCount, feedbackPassSelfWriteCount;
        private bool feedbackPassRectsFull;
        // Set when a DATE draw's primitive spans were truncated: its pixels are not all on
        // the coverage bitmap, so the next DATE draw must order against it.
        private bool feedbackPassCoverageIncomplete;

        private void ResetFeedbackPassRects()
        {
            feedbackPassReadCount = feedbackPassWriteCount = 0;
            feedbackPassSelfReadCount = feedbackPassSelfWriteCount = 0;
            feedbackPassRectsFull = false;
        }

        private static bool FeedbackRectsTouch(int[] rects, int count, int x0, int y0, int x1, int y1)
        {
            if (x1 <= x0 || y1 <= y0)
                return false;
            for (int i = 0, o = 0; i < count; i++, o += 4)
            {
                if (x0 < rects[o + 2] && rects[o] < x1 && y0 < rects[o + 3] && rects[o + 1] < y1)
                    return true;
            }
            return false;
        }

        private void AddFeedbackRect(int[] rects, ref int count, int x0, int y0, int x1, int y1)
        {
            if (x1 <= x0 || y1 <= y0)
                return;
            if (count == FeedbackPassRectCap)
            {
                feedbackPassRectsFull = true;
                return;
            }
            int o = count * 4;
            rects[o] = x0; rects[o + 1] = y0; rects[o + 2] = x1; rects[o + 3] = y1;
            count++;
        }

        // Enters (or continues) the feedback pass for a draw that reads readRect of the
        // bound target and writes writeRect of it. dateOnly: a destination-only draw
        // (DATE, not sampling the target), whose primitives read exactly the pixels they
        // write -- tested pixel-exactly against the earlier DATE draws of the pass.
        private void BeginNativeColorFeedbackLoop(int rx0, int ry0, int rx1, int ry1,
            int wx0, int wy0, int wx1, int wy1, bool dateOnly, uint primClass,
            bool wavesClaimPrimitives = false)
        {
            if (feedbackLayoutActive && feedbackLayoutImage == boundColor.Image)
            {
                bool conflict;
                if (dateOnly)
                {
                    conflict = feedbackPassRectsFull || feedbackPassCoverageIncomplete ||
                        FeedbackRectsTouch(feedbackPassSelfWriteRects, feedbackPassSelfWriteCount, wx0, wy0, wx1, wy1) ||
                        FeedbackRectsTouch(feedbackPassSelfReadRects, feedbackPassSelfReadCount, wx0, wy0, wx1, wy1);
                    // Ordered waves claim every primitive against this same open coverage
                    // and barrier at the first one that lands on an earlier pixel, so for
                    // them this pre-test only rasterized each primitive a second time.
                    for (int i = 0; !conflict && !wavesClaimPrimitives && i < batchPrimitiveCount; i++)
                        conflict = !ClaimWaveCoverage(ref batchPrimitiveSpans[i], primClass,
                            boundColor.Width, boundColor.Height, mode: 1);
                }
                else
                {
                    conflict = feedbackPassRectsFull ||
                        FeedbackRectsTouch(feedbackPassWriteRects, feedbackPassWriteCount, rx0, ry0, rx1, ry1) ||
                        FeedbackRectsTouch(feedbackPassReadRects, feedbackPassReadCount, wx0, wy0, wx1, wy1);
                }
                if (conflict)
                    OrderedColorFeedbackBarrier();
                return;
            }

            EndRenderingIfOpen();
            device.ImageBarrier(boundColor.Image, VkImageLayout.General, AttachmentFeedbackLoopLayout,
                VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.ColorAttachmentRead,
                VkPipelineStageFlags2.ColorAttachmentOutput | VkPipelineStageFlags2.FragmentShader,
                VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.ColorAttachmentRead |
                VkAccessFlags2.ShaderSampledRead);
            feedbackLayoutActive = true;
            feedbackLayoutImage = boundColor.Image;
            ResetFeedbackPassRects();
            NextFeedbackWave();
            feedbackPassCoverageIncomplete = false;
        }

        // Records what a feedback draw read and wrote, after it was emitted.
        private void MarkFeedbackPassDraw(int rx0, int ry0, int rx1, int ry1,
            int wx0, int wy0, int wx1, int wy1, bool dateOnly, uint primClass, bool wavesClaimed)
        {
            AddFeedbackRect(feedbackPassReadRects, ref feedbackPassReadCount, rx0, ry0, rx1, ry1);
            AddFeedbackRect(feedbackPassWriteRects, ref feedbackPassWriteCount, wx0, wy0, wx1, wy1);
            if (!dateOnly)
            {
                AddFeedbackRect(feedbackPassSelfReadRects, ref feedbackPassSelfReadCount, rx0, ry0, rx1, ry1);
                AddFeedbackRect(feedbackPassSelfWriteRects, ref feedbackPassSelfWriteCount, wx0, wy0, wx1, wy1);
                return;
            }
            // The spans array holds every primitive only while it is not full.
            if (batchPrimitiveCount >= batchPrimitiveSpans.Length)
                feedbackPassCoverageIncomplete = true;
            // Writes before the last barrier are visible already; the waves claimed the
            // rest. Re-marking the whole draw only manufactured conflicts.
            if (wavesClaimed)
                return;
            for (int i = 0; i < batchPrimitiveCount; i++)
                ClaimWaveCoverage(ref batchPrimitiveSpans[i], primClass,
                    boundColor.Width, boundColor.Height, mode: 2);
        }

        // Makes every write of the feedback pass so far visible to later reads, staying in
        // the feedback-loop layout (the pass is closed raw; the next EnsureRenderingOpen
        // reopens it in the same layout).
        private void OrderedColorFeedbackBarrier([CallerLineNumber] int callerLine = 0)
        {
            if (renderingOpen && renderingIsClassicPass)
            {
                // Inside the classic feedback pass: the subpass self-dependency makes this
                // barrier legal here, so the pass stays open.
                var inPass = new VkImageMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
                    srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
                    dstStageMask = VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ColorAttachmentOutput,
                    dstAccessMask = VkAccessFlags2.ShaderRead | VkAccessFlags2.ColorAttachmentRead |
                        VkAccessFlags2.ColorAttachmentWrite,
                    oldLayout = AttachmentFeedbackLoopLayout,
                    newLayout = AttachmentFeedbackLoopLayout,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    image = boundColor.Image,
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                };
                var inPassDependency = new VkDependencyInfo
                {
                    dependencyFlags = VkDependencyFlags.ByRegion | VkDependencyFlags.FeedbackLoopEXT,
                    imageMemoryBarrierCount = 1,
                    pImageMemoryBarriers = &inPass,
                };
                VkGsDevice.CountBarrier(callerLine);
                device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &inPassDependency);
                ResetFeedbackPassRects();
                NextFeedbackWave();
                feedbackPassCoverageIncomplete = false;
                return;
            }
            if (renderingOpen)
            {
                Diagnostics.RenderBreakByLine[callerLine & 16383]++; // DIAG
                EndOpenPassRaw();
            }
            device.ImageBarrier(boundColor.Image,
                AttachmentFeedbackLoopLayout, AttachmentFeedbackLoopLayout,
                VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ShaderSampledRead | VkAccessFlags2.ColorAttachmentRead |
                VkAccessFlags2.ColorAttachmentWrite);
            ResetFeedbackPassRects();
            NextFeedbackWave();
            feedbackPassCoverageIncomplete = false;
        }

        // Ends whichever kind of pass is open, without touching layouts.
        private void EndOpenPassRaw()
        {
            if (renderingIsClassicPass)
            {
                var subpassEnd = new VkSubpassEndInfo();
                device.Api.vkCmdEndRenderPass2(device.CurrentCommandBuffer, &subpassEnd);
            }
            else
            {
                device.Api.vkCmdEndRendering(device.CurrentCommandBuffer);
            }
            renderingOpen = false;
            renderingIsClassicPass = false;
        }

        // Returns the feedback-pass target to General. Called only from EndRenderingIfOpen.
        private void ExitFeedbackLayout()
        {
            device.ImageBarrier(feedbackLayoutImage, AttachmentFeedbackLoopLayout, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput | VkPipelineStageFlags2.FragmentShader,
                VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.ColorAttachmentRead |
                VkAccessFlags2.ShaderSampledRead,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            feedbackLayoutActive = false;
            feedbackLayoutImage = VkImage.Null;
        }

        // ---- Dynamic-rendering pass lifetime ----------------------------------------

        private void EnsureRenderingOpen(bool colorFeedbackLoop = false)
        {
            if (renderingOpen)
            {
                if (renderingIsFeedback == colorFeedbackLoop)
                    return;
                EndRenderingIfOpen();
            }
            // A normal pass needs the target out of the feedback-loop layout.
            if (!colorFeedbackLoop && feedbackLayoutActive)
                EndRenderingIfOpen();

            if (colorFeedbackLoop && UseFeedbackRenderPass)
            {
                BeginClassicFeedbackPass();
                renderingOpen = true;
                renderingIsFeedback = true;
                renderingIsClassicPass = true;
                return;
            }

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                imageView = boundColor.View,
                imageLayout = colorFeedbackLoop ? AttachmentFeedbackLoopLayout : VkImageLayout.General,
                loadOp = boundColor.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                // GS local memory resets to zero — including alpha. A synthetic 1.0
                // alpha would read as destination-alpha MSB set and invert every DATE
                // decision against a fresh target.
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 0.0f),
            };
            var depthAttachment = new VkRenderingAttachmentInfo
            {
                imageView = boundDepth.View,
                imageLayout = VkImageLayout.General,
                loadOp = boundDepth.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.0f, 0), // GS depth clears to 0 (GEQUAL passes everything)
            };
            var renderingInfo = new VkRenderingInfo
            {
                // Cached color and depth views grow independently. The render area
                // must fit both attachments (VkRenderingInfo 06079/06080).
                renderArea = new VkRect2D(0, 0,
                    (uint)Math.Min(boundColor.PhysWidth, boundDepth.PhysWidth),
                    (uint)Math.Min(boundColor.PhysHeight, boundDepth.PhysHeight)),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colorAttachment,
                pDepthAttachment = &depthAttachment,
                pStencilAttachment = &depthAttachment,
            };
            VkGsDevice.CmdRenderPassCount++;
            if (Diagnostics.Headless.LogPasses && boundColor.Width == 64 && boundColor.Height == 32) // DIAG
                Diagnostics.Headless.Log($"pass color {boundColor.BaseBytes:X} {boundColor.Width}x{boundColor.Height} phys {boundColor.PhysWidth}x{boundColor.PhysHeight} depth {boundDepth.BaseBytes:X} {boundDepth.Width}x{boundDepth.Height} phys {boundDepth.PhysWidth}x{boundDepth.PhysHeight} detached {boundDepthDetached} area {renderingInfo.renderArea.extent.width}x{renderingInfo.renderArea.extent.height} off {boundOffsetX},{boundOffsetY}"); // DIAG
            api.vkCmdBeginRendering(cmd, &renderingInfo);
            renderingOpen = true;
            renderingIsFeedback = colorFeedbackLoop;
            renderingIsClassicPass = false;
        }

        private void EndRenderingIfOpen([CallerLineNumber] int callerLine = 0) // DIAG callerLine
        {
            if (renderingOpen)
            {
                Diagnostics.RenderBreakByLine[callerLine & 16383]++; // DIAG
                EndOpenPassRaw();
            }
            if (feedbackLayoutActive)
                ExitFeedbackLayout();
        }

        // ---- Present ----------------------------------------------------------------

        // PCRTC merge present: circuit 1 over circuit 2 or BGCOLOR per PMODE. Each
        // circuit presents from its render target when one exists, else directly from
        // GS VRAM (image-only content: FMVs, raw load screens), else the background.
        // Display lookup uses the GS display circuit rather than the generic texture-
        // source region lookup. PCRTC output computes its vertical target
        // offset from the display framebuffer's FBW after resolving the containing target.
        // In particular, it does not require the target's render pitch to equal DISPFB.FBW.
        private bool TryFindDisplayTargetRegion(in PresentCircuit circuit,
            out VkColorTarget target, out int sourceX, out int sourceY)
        {
            target = null;
            sourceX = 0;
            sourceY = 0;

            if (!circuit.Enabled || circuit.WidthPixels == 0)
                return false;

            int scanW = Math.Max(1, circuit.Width);
            int scanH = Math.Max(1, circuit.Height);
            VkColorTarget exact = null;
            if (surfaces.TryGetColor(circuit.TargetKey, out VkColorTarget sameBase) &&
                sameBase.Initialized &&
                CanSampleTargetDirectly(circuit.Psm, sameBase.Psm, requireAlpha: false) &&
                circuit.Dbx >= 0 && circuit.Dby >= 0 &&
                circuit.Dbx + scanW <= sameBase.Width &&
                circuit.Dby + scanH <= sameBase.Height &&
                TargetPitchCompatibleForRect(sameBase, circuit.WidthPixels, circuit.Psm,
                    circuit.Dbx, circuit.Dby, scanW, scanH))
            {
                exact = sameBase;
                // An exact view already owning all scanout pixels is authoritative.
                // A native-VRAM import at the same address is not equivalent to a
                // resident GPU draw, however: another framebuffer view can still
                // contain the enhanced pixels when this one was only imported.
                if (!exact.AliasPending && exact.Dirty.Count == 0 &&
                    exact.MaxDrawnY > 0 &&
                    TargetCoversSourceRect(exact, circuit.Dbx, circuit.Dby, scanW, scanH))
                {
                    target = exact;
                    return true;
                }
            }

            VkColorTarget best = null;
            int bestX = 0, bestY = 0;
            int bestPriority = int.MaxValue;
            uint bestDelta = uint.MaxValue;
            uint bestArea = uint.MaxValue;

            CollectSurfaceCandidates(circuit.TargetKey, circuit.WidthPixels, circuit.Psm,
                Math.Max(1, circuit.VramHeight));
            foreach (VkColorTarget candidate in colorTargetCandidateScratch)
            {
                if (!candidate.Initialized ||
                    !CanSampleTargetDirectly(circuit.Psm, candidate.Psm, requireAlpha: false))
                    continue;

                if (!TryTranslateSurfaceBase(candidate.BaseBytes, candidate.Fbw, candidate.Psm,
                    candidate.Height, circuit.TargetKey, out int x, out int y, out uint deltaBlocks))
                    continue;

                (uint pageW, uint pageH) = PagePixelDims(candidate.Psm);
                uint pagesPerRow = Math.Max(1u, Math.Max(64u, candidate.Fbw) / pageW);
                uint pageRows = Math.Max(1u, ((uint)Math.Max(candidate.Height, 1) + pageH - 1u) / pageH);
                if (deltaBlocks >= pagesPerRow * pageRows * 32u)
                    continue;

                int scanX = x + circuit.Dbx;
                int scanY = y + circuit.Dby;
                if (scanX < 0 || scanY < 0 ||
                    scanX + scanW > candidate.Width ||
                    scanY + scanH > candidate.Height ||
                    !TargetPitchCompatibleForRect(candidate, circuit.WidthPixels, circuit.Psm,
                        scanX, scanY, scanW, scanH) ||
                    !TargetRegionHasEquivalentBlockLayout(candidate, circuit.TargetKey,
                        circuit.WidthPixels, circuit.Psm, x, y, scanW, scanH))
                    continue;

                // A matching GS address alone says nothing about where the current
                // pixels live. Prefer a complete, clean GPU-drawn image to a view
                // with outstanding alias writes or missing pixels which would need
                // to be reconstructed from native GS memory at presentation time.
                bool clean = !candidate.AliasPending && candidate.Dirty.Count == 0;
                bool complete = clean && TargetCoversSourceRect(candidate, scanX, scanY, scanW, scanH);
                // A partially drawn enhanced image is still preferable to a
                // native-only import: missing bands can be imported separately.
                int priority = !clean ? 4 :
                    (candidate.MaxDrawnY > 0 ? (complete ? 0 : 1) : (complete ? 2 : 3));
                uint area = checked((uint)Math.Max(1, candidate.Width) *
                                    (uint)Math.Max(1, candidate.Height));
                if (priority > bestPriority ||
                    (priority == bestPriority && (deltaBlocks > bestDelta ||
                    (deltaBlocks == bestDelta && area >= bestArea))))
                    continue;

                best = candidate;
                bestX = x;
                bestY = y;
                bestPriority = priority;
                bestDelta = deltaBlocks;
                bestArea = area;
            }

            // Preserve exact-address selection when there is no more complete
            // alternative. The original missing-rectangle/alias import logic then
            // handles valid native-only frames and partially drawn scanout buffers.
            if (exact != null)
            {
                bool exactClean = !exact.AliasPending && exact.Dirty.Count == 0;
                bool exactComplete = exactClean &&
                    TargetCoversSourceRect(exact, circuit.Dbx, circuit.Dby, scanW, scanH);
                int exactPriority = !exactClean ? 4 :
                    (exact.MaxDrawnY > 0 ? (exactComplete ? 0 : 1) : (exactComplete ? 2 : 3));
                if (best == null || bestPriority >= exactPriority)
                {
                    target = exact;
                    return true;
                }
            }

            if (best == null)
                return false;
            target = best;
            sourceX = bestX;
            sourceY = bestY;
            return true;
        }

        private static void QueueMissingTargetRect(VkColorTarget target, int x0, int y0, int x1, int y1, uint sourceWidth)
        {
            x0 = Math.Clamp(x0, 0, target.Width);
            y0 = Math.Clamp(y0, 0, target.Height);
            x1 = Math.Clamp(x1, x0, target.Width);
            y1 = Math.Clamp(y1, y0, target.Height);
            byte required = target.Psm == GSPsm.PSMCT24 ? (byte)7 : (byte)15;
            if (x1 <= x0 || y1 <= y0 ||
                target.MissingValidChannels(x0, y0, x1, y1, required) == 0)
                return;

            // A global union hides holes within the image. Only import the
            // channel lanes actually absent at each GS pixel; importing all of
            // RGB would overwrite other valid enhanced-resolution lanes.
            uint pitch = Math.Max(64u, target.Fbw);
            for (int y = y0; y < y1; y++)
            {
                int x = x0;
                while (x < x1)
                {
                    // Whole 8x8 tiles that hold every required channel are skipped at once.
                    if (target.TileFullAt(x, y, required))
                    {
                        x = Math.Min(x1, (x | 7) + 1);
                        continue;
                    }
                    byte missing = target.MissingValidChannelsAt(x, y, required);
                    if (missing == 0)
                    {
                        x++;
                        continue;
                    }
                    int start = x++;
                    while (x < x1 &&
                        target.MissingValidChannelsAt(x, y, required) == missing)
                        x++;
                    target.AddDirtyRect(new DirtyRect
                    {
                        X0 = start, Y0 = y, X1 = x, Y1 = y + 1,
                        SrcBaseBytes = target.BaseBytes, SrcWidthPixels = pitch,
                        SrcPsm = target.Psm, SrcX0 = start, SrcY0 = y,
                        Rgb = (missing & 7) != 0, Alpha = (missing & 8) != 0,
                        ImportChannels = missing
                    });
                }
            }
        }

        private VkColorTarget PrepareDetachedPresentView(int slot, in PresentCircuit circuit,
            VkCommandBuffer cmd)
        {
            if (!circuit.Enabled || circuit.WidthPixels == 0)
                return null;

            ulong signature = circuit.DispFbBase |
                ((ulong)Math.Max(64u, circuit.WidthPixels) << 22) |
                ((ulong)(circuit.Psm & 0x3Fu) << 44) |
                ((ulong)(Math.Max(1, circuit.Width) & 0x7FF) << 50);
            int way0 = slot * 2, way1 = way0 + 1;
            int width = Math.Clamp(Math.Max((int)Math.Max(64u, circuit.WidthPixels), circuit.Dbx + Math.Max(1, circuit.Width)), 1, 2048);
            int height = Math.Clamp(Math.Max(1, circuit.Dby + Math.Max(1, circuit.Height)), 1, 2048);

            // Way 0 is the most recently used view of this circuit.
            VkColorTarget target;
            if (presentAliases[way0] != null && presentAliasSignatures[way0] == signature &&
                presentAliases[way0].Width >= width && presentAliases[way0].Height >= height)
            {
                target = presentAliases[way0];
            }
            else if (presentAliases[way1] != null && presentAliasSignatures[way1] == signature &&
                presentAliases[way1].Width >= width && presentAliases[way1].Height >= height)
            {
                target = presentAliases[way1];
                presentAliases[way1] = presentAliases[way0];
                presentAliasSignatures[way1] = presentAliasSignatures[way0];
                presentAliases[way0] = target;
                presentAliasSignatures[way0] = signature;
            }
            else
            {
                if (presentAliases[way1] != null)
                    surfaces.RetireDetachedColor(presentAliases[way1]);
                presentAliases[way1] = presentAliases[way0];
                presentAliasSignatures[way1] = presentAliasSignatures[way0];
                target = surfaces.CreateDetachedColor(circuit.DispFbBase, width, height,
                    circuit.WidthPixels, circuit.Psm, cmd);
                presentAliases[way0] = target;
                presentAliasSignatures[way0] = signature;
            }

            target.ClearDirty();
            target.AddDirtyRect(new DirtyRect
            {
                X0 = 0, Y0 = 0, X1 = width, Y1 = height,
                SrcBaseBytes = circuit.DispFbBase,
                SrcWidthPixels = circuit.WidthPixels,
                SrcPsm = circuit.Psm,
                SrcX0 = 0, SrcY0 = 0,
                Rgb = true, Alpha = circuit.Psm != GSPsm.PSMCT24
            });
            UpdateTargetIfDirty(target);
            target.Age = 0;
            return target;
        }

        // DIAG: one drawn batch into the F10 draw ring.
        private void RecordDrawDiag(in VkDrawConfig cfg, in DrawUbo ubo, bool fastSimpleShader,
            VkDecodedTexture decoded, VkColorTarget texSource,
            int texSourceX, int texSourceY, VkColorTarget texOverlay, int needX0, int needY0, int needX1, int needY1)
        {
            ref Diagnostics.DrawRecord r = ref Diagnostics.DrawRing[Diagnostics.DrawRingPos & (Diagnostics.DrawRing.Length - 1)];
            Diagnostics.DrawRingPos++;
            r.Kind = 0;
            r.Serial = Diagnostics.TargetDump.FrameSerial - 1; // DIAG
            r.FrameKey = cfg.FrameKey; r.Fbw = cfg.Fbw; r.FramePsm = cfg.FramePsm; r.FbMask = cfg.FbMask;
            r.ZKey = cfg.ZKey; r.ZPsm = cfg.ZPsm;
            r.BoundBase = boundColor != null ? boundColor.BaseBytes : 0xFFFFFFFFu;
            r.BoundW = boundColor != null ? boundColor.Width : 0;
            r.BoundH = boundColor != null ? boundColor.Height : 0;
            r.BoundPhysW = boundColor != null ? boundColor.PhysWidth : 0;
            r.BoundPhysH = boundColor != null ? boundColor.PhysHeight : 0;
            r.FieldMode = cfg.InterlacedFieldMode;
            r.PrimClass = cfg.PrimClass;
            r.OffX = boundOffsetX; r.OffY = boundOffsetY;
            r.Flags = (cfg.AlphaBlend ? 1u : 0u) | (cfg.TextureEnabled ? 2u : 0u) | (cfg.UseUV ? 4u : 0u) |
                (cfg.DepthTestEnabled ? 8u : 0u) | (cfg.DepthWrite ? 16u : 0u) | ((cfg.DepthCompare & 3u) << 8) |
                (cfg.AlphaTestEnabled ? 1u << 12 : 0u) | ((cfg.AlphaTest & 7u) << 13) | ((cfg.AlphaFail & 3u) << 16) |
                (cfg.DateEnabled ? 1u << 18 : 0u) | ((cfg.DateMode & 1u) << 19) | ((cfg.AlphaRef & 0xFFu) << 24);
            r.Tex0 = cfg.Tex0; r.Tex1 = cfg.Tex1; r.Clamp = cfg.Clamp; r.Alpha = cfg.Alpha;
            r.SrcKind = !cfg.TextureEnabled ? 0 : decoded != null ? 1 : texSource != null ? 2 : texOverlay != null ? 3 : 4;
            VkColorTarget st = texSource ?? texOverlay;
            r.SrcBase = 0; r.SrcFbw = 0; r.SrcPsm = 0; r.SrcW = r.SrcH = r.SrcX = r.SrcY = 0;
            if (decoded != null)
            {
                r.SrcBase = cfg.TexBaseBytes;
                r.SrcW = decoded.Width; r.SrcH = decoded.Height; r.SrcX = decoded.WindowX0; r.SrcY = decoded.WindowY0;
            }
            else if (st != null)
            {
                r.SrcBase = st.BaseBytes; r.SrcFbw = st.Fbw; r.SrcPsm = st.Psm;
                r.SrcW = st.Width; r.SrcH = st.Height; r.SrcX = texSourceX; r.SrcY = texSourceY;
            }
            r.NeedX0 = needX0; r.NeedY0 = needY0; r.NeedX1 = needX1; r.NeedY1 = needY1;
            r.SrcState = st != null ? (st.DrawnSinceResolve ? 1u : 0u) | (st.AliasPending ? 2u : 0u) | (st.Dirty.Count != 0 ? 4u : 0u) : 0u;
            r.LiveBase = 0xFFFFFFFFu; r.LiveFbw = 0; r.LivePsm = 0; r.LiveState = 0;
            if (cfg.TextureEnabled)
            {
                uint livePsm = (uint)((cfg.Tex0 >> 20) & 0x3FUL);
                uint liveWidth = Math.Max(64u, (uint)((cfg.Tex0 >> 14) & 0x3FUL) * 64u);
                int liveX0 = Math.Max(0, needX0), liveY0 = Math.Max(0, needY0);
                int liveX1 = Math.Min(1 << (int)((cfg.Tex0 >> 26) & 0xFUL), needX1);
                int liveY1 = Math.Min(1 << (int)((cfg.Tex0 >> 30) & 0xFUL), needY1);
                if (liveX1 > liveX0 && liveY1 > liveY0)
                {
                    foreach (VkColorTarget t in surfaces.ColorTargets)
                    {
                        if (ReferenceEquals(t, st) || !t.Initialized || !(t.DrawnSinceResolve || t.AliasPending) ||
                            !HasSharedBits(livePsm, t.Psm) ||
                            !WriteRectPagesIntersectSurface(cfg.TexBaseBytes, liveWidth, livePsm, liveX0, liveY0,
                                liveX1 - liveX0, liveY1 - liveY0, t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, (uint)Math.Max(1, t.Height)))
                            continue;
                        r.LiveBase = t.BaseBytes; r.LiveFbw = t.Fbw; r.LivePsm = t.Psm;
                        r.LiveState = (t.DrawnSinceResolve ? 1u : 0u) | (t.AliasPending ? 2u : 0u) | (ReferenceEquals(t, boundColor) ? 8u : 0u);
                        break;
                    }
                }
            }
            r.MinX = batchMinX; r.MinY = batchMinY; r.MaxX = batchMaxX; r.MaxY = batchMaxY;
            r.MinU = batchMinU; r.MinV = batchMinV; r.MaxU = batchMaxU; r.MaxV = batchMaxV;
            r.Vertices = batchCount; r.Indices = batchIndexCount;
            r.StqUnbounded = batchStqUnbounded;
            r.DrawScale = ubo.ResolutionScale;
            r.SpriteSnap = ubo.SpriteSnap;
            r.DrawMmag = ubo.Mmag;
            r.DrawMmin = ubo.Mmin;
            r.DrawMxl = ubo.LodMxl;
            r.DrawTexFlags = ubo.TexFlags;
            r.DrawWriteMask = ubo.FbMask;
            r.DrawBlendFlags = ubo.BlendFlags;
            r.DrawFastVariant = fastSimpleShader ? 1u : 0u;
            r.DrawCurrentTex1Low = (uint)currentCfg.Tex1;
            r.TargetContentFlags = boundColor == null ? 0u :
                (boundColor.Initialized ? 1u : 0u) |
                (boundColor.HasValid ? 2u : 0u) |
                (boundColor.DrawnSinceResolve ? 4u : 0u) |
                (boundColor.AliasPending ? 8u : 0u) |
                (boundColor.ValidRgb ? 16u : 0u) |
                (boundColor.ValidAlpha ? 32u : 0u);
            r.TargetDirtyRects = boundColor?.Dirty.Count ?? 0;
        }

        // DIAG: what one circuit of this present asked for and the target that answered.
        private static void RecordPresentDiag(int c, in PresentCircuit circuit, VkColorTarget t, int sourceX, int sourceY)
        {
            int[] p = Diagnostics.PresentCircuitInfo;
            int o = c * 22;
            p[o] = circuit.Enabled ? 1 : 0;
            p[o + 1] = (int)circuit.DispFbBase;
            p[o + 2] = (int)circuit.WidthPixels;
            p[o + 3] = (int)circuit.Psm;
            p[o + 4] = circuit.Dbx;
            p[o + 5] = circuit.Dby;
            p[o + 6] = circuit.Width;
            p[o + 7] = circuit.Height;
            p[o + 8] = t != null ? 1 : 0;
            p[o + 20] = t?.PhysWidth ?? 0;
            p[o + 21] = t?.PhysHeight ?? 0;
            if (t == null)
                return;
            p[o + 9] = (int)t.BaseBytes;
            p[o + 10] = (int)t.Fbw;
            p[o + 11] = (int)t.Psm;
            p[o + 12] = t.Width;
            p[o + 13] = t.Height;
            p[o + 14] = sourceX;
            p[o + 15] = sourceY;
            p[o + 16] = (t.HasValid ? 1 << 16 : 0) | (t.ValidX0 & 0xFFFF);
            p[o + 17] = (Math.Min(t.Dirty.Count, 0xFFFF) << 16) | (t.ValidY0 & 0xFFFF);
            p[o + 18] = t.ValidX1 & 0xFFFF;
            p[o + 19] = t.ValidY1 & 0xFFFF;
        }

        // An internal resolution or genuine GS display-mode change. Every target
        // holds GS memory's newest pixels or older ones, so
        // the targets are first resolved -- exactly what a savestate capture does -- and GS
        // memory becomes the whole picture. Then every target is retired, at any size, with
        // the present aliases and the bound pair, and the scale changes: the next draw or
        // present re-creates what it needs at the new size from GS memory (the render-target
        // epoch makes the front end bind its target again). Nothing guest-visible changes.
        private void ApplyRenderScaleBeforeDraw(int pictureLines, bool modeChanged,
            bool keepCurrentScale, bool forceCacheRebuild)
        {
            RequireInitialized();
            device.BeginRecording();
            EnsureTransientFrameSlotFresh();
            if (batchCount != 0)
                Flush();
            EndRenderingIfOpen();
            // A GS display-mode transition may occur before the Browser renders its
            // next (possibly static) image. Waiting for PresentDisplay means its
            // first draw is made at the previous scale and then resolved to native
            // VRAM by the late target retirement. Apply at the FIFO draw boundary.
            // Preserve the requested scale across packet resets. Only actual
            // video-mode/scale changes retire enhanced framebuffer allocations.
            PresentCircuit active = new PresentCircuit { Enabled = pictureLines > 0, PictureLines = pictureLines };
            PresentCircuit inactive = default;
            ApplyRequestedRenderScale(in active, in inactive, modeChanged, keepCurrentScale,
                forceCacheRebuild: forceCacheRebuild);
        }

        private void ApplyRequestedRenderScale(in PresentCircuit circuit1, in PresentCircuit circuit2,
            bool forceModeRebuild = false, bool keepCurrentScale = false,
            bool physicalMismatch = false, bool forceCacheRebuild = false)
        {
            float requested = keepCurrentScale ? VkSurfaceCache.RenderScale : VkSurfaceCache.RequestedRenderScale;
            int lines = VkSurfaceCache.RequestedRenderLines;
            bool hasDisplay = circuit1.Enabled || circuit2.Enabled;
            PresentCircuit display = circuit1.Enabled ? circuit1 : circuit2;
            int pictureLines = display.PictureLines;
            // Blank/disabled display circuits cannot establish the active video size.
            if (lines > 0 && !keepCurrentScale)
                requested = hasDisplay && pictureLines > 0
                    ? Math.Clamp((float)lines / pictureLines, 1f, 8f)
                    : VkSurfaceCache.RenderScale;

            // GS timing and display layout writes can require a fresh target binding,
            // but do not alter the physical size of resident framebuffer pixels when
            // the effective render scale remains unchanged. Resolving/retiring those
            // targets here would convert their enhanced pixels back to native VRAM,
            // permanently losing detail until a settings toggle rebuilds them.
            bool modeChanged = forceModeRebuild;

            // DISPLAY fields can alternate by one field line during interlaced
            // programming. Their subpixel scale variation does not justify
            // resolving and retiring an otherwise live enhanced framebuffer.
            // A mode notification may still invalidate draw bindings below.
            bool scaleChanged = requested != VkSurfaceCache.RenderScale &&
                !(lines > 0 && appliedRenderLines == lines &&
                  Math.Abs(requested - VkSurfaceCache.RenderScale) <= VkSurfaceCache.RenderScale / 128f);

            // In particular, CSR.RESET calls ApplyRenderScaleBeforeDraw(0, true)
            // before a valid display is programmed. That notification MUST NOT
            // retire already enhanced views. Physical image-size mismatches are
            // handled independently by the explicit repair call below.
            if (!scaleChanged && !physicalMismatch && !forceCacheRebuild)
            {
                if (modeChanged)
                {
                    cachedTargetSource = null;
                    cachedTargetSourceX = cachedTargetSourceY = 0;
                    hasTextureSourceCache = false;
                    BumpRenderTargetEpoch();
                }
                appliedRenderLines = lines;
                return;
            }

            // Only an effective scale change or a verified physical allocation
            // mismatch requires resolving GS memory and re-creating all views.
            ResolveTargetsOverlapping(0, (uint)VramSizeBytes);
            EndRenderingIfOpen();
            for (int alias = 0; alias < presentAliases.Length; alias++)
            {
                if (presentAliases[alias] != null)
                    surfaces.RetireDetachedColor(presentAliases[alias]);
                presentAliases[alias] = null;
                presentAliasSignatures[alias] = 0;
            }
            boundColor = null;
            boundDepth = null;
            boundColorKey = uint.MaxValue;
            boundDepthKey = uint.MaxValue;
            cachedTargetSource = null;
            cachedTargetSourceX = cachedTargetSourceY = 0;
            hasTextureSourceCache = false;
            surfaces.ClearForColdBoot();
            Diagnostics.Headless.ScaleChanges++; // DIAG
            VkSurfaceCache.RenderScale = requested;
            appliedRenderLines = lines;
            BumpRenderTargetEpoch();
        }

        // Rebuild all resident views together if an old physical-size allocation
        // survives a mode/scale transition. Resolving before retirement preserves
        // GS-local-memory semantics; the next draw imports into correctly scaled
        // images. Do not use physical image copies across unequal scale factors.
        private void RebuildMismatchedPhysicalTargets()
        {
            PresentCircuit none = default;
            ApplyRequestedRenderScale(in none, in none, true, false, true);
        }

        public void PresentDisplay(in PresentCircuit circuit1, in PresentCircuit circuit2,
            bool slbg, bool mmod, byte alp, uint backgroundArgb)
        {
            RequireInitialized();
            lastSolidArgb = backgroundArgb;
            device.BeginRecording();
            EnsureTransientFrameSlotFresh();
            hasBoundDrawPipeline = false;
            EnsureVramCleared();
            // VSYNC/present consumes all prior GS draws.
            if (batchCount != 0)
                Flush();
            
            EndRenderingIfOpen();
            ApplyRequestedRenderScale(in circuit1, in circuit2);
            // Presentation can be the first consumer of a framebuffer after a GS
            // mode transition, including a static Browser screen with no new draw.
            // Validate actual Vulkan sizes, not only native framebuffer dimensions.
            bool physicalMismatch = false;
            foreach (VkColorTarget target in surfaces.ColorTargets)
            {
                if (target.PhysWidth != VkSurfaceCache.Phys(target.Width) ||
                    target.PhysHeight != VkSurfaceCache.Phys(target.Height))
                {
                    physicalMismatch = true;
                    break;
                }
            }
            if (!physicalMismatch)
            {
                foreach (VkDepthTarget target in surfaces.DepthTargets)
                {
                    if (target.PhysWidth != VkSurfaceCache.Phys(target.Width) ||
                        target.PhysHeight != VkSurfaceCache.Phys(target.Height))
                    {
                        physicalMismatch = true;
                        break;
                    }
                }
            }
            if (physicalMismatch)
                RebuildMismatchedPhysicalTargets();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            int t1SourceX = 0, t1SourceY = 0;
            int t2SourceX = 0, t2SourceY = 0;

            if (circuit1.Enabled)
                ResolveResidentDepthTextureSource(circuit1.DispFbBase, circuit1.WidthPixels,
                    circuit1.Psm, Math.Max(1, circuit1.Width), Math.Max(1, circuit1.Height));
            if (!slbg && circuit2.Enabled)
                ResolveResidentDepthTextureSource(circuit2.DispFbBase, circuit2.WidthPixels,
                    circuit2.Psm, Math.Max(1, circuit2.Width), Math.Max(1, circuit2.Height));

            VkColorTarget t1;
            if (!TryFindDisplayTargetRegion(in circuit1, out t1, out t1SourceX, out t1SourceY))
            {
                ResolveTargetsOverlappingRect(circuit1.DispFbBase, circuit1.WidthPixels, circuit1.Psm,
                    circuit1.Dbx, circuit1.Dby, Math.Max(1, circuit1.Width), Math.Max(1, circuit1.Height));
                cmd = device.CurrentCommandBuffer;
                if (!TryFindDisplayTargetRegion(in circuit1, out t1, out t1SourceX, out t1SourceY))
                    t1 = EnsurePresentTarget(0, in circuit1, cmd);
            }

            VkColorTarget t2 = null;
            if (!slbg && !TryFindDisplayTargetRegion(in circuit2, out t2, out t2SourceX, out t2SourceY))
            {
                ResolveTargetsOverlappingRect(circuit2.DispFbBase, circuit2.WidthPixels, circuit2.Psm,
                    circuit2.Dbx, circuit2.Dby, Math.Max(1, circuit2.Width), Math.Max(1, circuit2.Height));
                cmd = device.CurrentCommandBuffer;
                if (!TryFindDisplayTargetRegion(in circuit2, out t2, out t2SourceX, out t2SourceY))
                    t2 = EnsurePresentTarget(1, in circuit2, cmd);
            }

            if (t1 != null &&
                !ReferenceEquals(t1, presentAliases[0]) && !ReferenceEquals(t1, presentAliases[1]) &&
                (!surfaces.TryGetColor(t1.BaseBytes, out VkColorTarget current1) ||
                 !ReferenceEquals(current1, t1)))
            {
                t1SourceX = t1SourceY = 0;
                if (!TryFindDisplayTargetRegion(in circuit1, out t1, out t1SourceX, out t1SourceY))
                    t1 = EnsurePresentTarget(0, in circuit1, device.CurrentCommandBuffer);
            }

            if (t2 != null &&
                !ReferenceEquals(t2, presentAliases[2]) && !ReferenceEquals(t2, presentAliases[3]) &&
                (!surfaces.TryGetColor(t2.BaseBytes, out VkColorTarget current2) ||
                 !ReferenceEquals(current2, t2)))
            {
                t2SourceX = t2SourceY = 0;
                if (!TryFindDisplayTargetRegion(in circuit2, out t2, out t2SourceX, out t2SourceY))
                    t2 = EnsurePresentTarget(1, in circuit2, device.CurrentCommandBuffer);
            }

            bool incompatibleCircuitViews = circuit1.Enabled && circuit2.Enabled && !slbg &&
                circuit1.TargetKey == circuit2.TargetKey &&
                (Math.Max(64u, circuit1.WidthPixels) != Math.Max(64u, circuit2.WidthPixels) ||
                 GetSurfaceViewClass(circuit1.Psm) != GetSurfaceViewClass(circuit2.Psm));
            if (incompatibleCircuitViews)
            {
                // Simultaneous DISPFB interpretations of one GS base must have correct
                // native backing. Resolving the original targets does not destroy their
                // enhanced images. Keep a circuit's own valid, compatible image where
                // possible; only a circuit needing reinterpretation gets a detached view.
                ResolveTargetsOverlappingRect(circuit1.DispFbBase, circuit1.WidthPixels, circuit1.Psm,
                    circuit1.Dbx, circuit1.Dby, Math.Max(1, circuit1.Width), Math.Max(1, circuit1.Height));
                ResolveTargetsOverlappingRect(circuit2.DispFbBase, circuit2.WidthPixels, circuit2.Psm,
                    circuit2.Dbx, circuit2.Dby, Math.Max(1, circuit2.Width), Math.Max(1, circuit2.Height));

                int sx1 = t1SourceX + circuit1.Dbx;
                int sy1 = t1SourceY + circuit1.Dby;
                bool keep1 = t1 != null && !t1.AliasPending && t1.Dirty.Count == 0 &&
                    CanSampleTargetDirectly(circuit1.Psm, t1.Psm, requireAlpha: !mmod) &&
                    TargetPitchCompatibleForRect(t1, circuit1.WidthPixels, circuit1.Psm,
                        sx1, sy1, Math.Max(1, circuit1.Width), Math.Max(1, circuit1.Height)) &&
                    TargetCoversSourceRect(t1, sx1, sy1, circuit1.Width, circuit1.Height,
                        requireAlpha: !mmod);
                int sx2 = t2SourceX + circuit2.Dbx;
                int sy2 = t2SourceY + circuit2.Dby;
                bool keep2 = t2 != null && !t2.AliasPending && t2.Dirty.Count == 0 &&
                    CanSampleTargetDirectly(circuit2.Psm, t2.Psm) &&
                    TargetPitchCompatibleForRect(t2, circuit2.WidthPixels, circuit2.Psm,
                        sx2, sy2, Math.Max(1, circuit2.Width), Math.Max(1, circuit2.Height)) &&
                    TargetCoversSourceRect(t2, sx2, sy2, circuit2.Width, circuit2.Height);

                if (!keep1)
                {
                    t1 = PrepareDetachedPresentView(0, in circuit1, device.CurrentCommandBuffer);
                    t1SourceX = t1SourceY = 0;
                }
                if (!keep2)
                {
                    t2 = PrepareDetachedPresentView(1, in circuit2, device.CurrentCommandBuffer);
                    t2SourceX = t2SourceY = 0;
                }
            }

            cmd = device.CurrentCommandBuffer;

            Diagnostics.TargetDump.OnPresent(); // DIAG
            ref Diagnostics.DrawRecord presentRecord = ref Diagnostics.DrawRing[Diagnostics.DrawRingPos & (Diagnostics.DrawRing.Length - 1)]; // DIAG
            Diagnostics.DrawRingPos++; // DIAG
            Diagnostics.PresentCount++; // DIAG
            presentRecord.Kind = 1; presentRecord.FrameKey = circuit1.DispFbBase; presentRecord.Fbw = circuit1.WidthPixels; presentRecord.FramePsm = circuit1.Psm; // DIAG
            RecordPresentDiag(0, in circuit1, t1, t1SourceX, t1SourceY); // DIAG
            RecordPresentDiag(1, in circuit2, t2, t2SourceX, t2SourceY); // DIAG
            Diagnostics.PresentMergeInfo = (slbg ? 1 : 0) | (mmod ? 2 : 0) | (incompatibleCircuitViews ? 4 : 0) | (alp << 8); // DIAG
            if (Diagnostics.DrawRingArmed > 0 && --Diagnostics.DrawRingArmed == 0) // DIAG
                Diagnostics.WriteDrawRing(); // DIAG

            if (t1 != null)
            {
                int sx = Math.Max(0, t1SourceX + circuit1.Dbx);
                int sy = Math.Max(0, t1SourceY + circuit1.Dby);
                int sw = Math.Max(1, circuit1.Width);
                int sh = Math.Max(1, circuit1.Height);
                if (!TargetCoversSourceRect(t1, sx, sy, sw, sh))
                {
                    Array.Copy(Diagnostics.PresentCircuitInfo, Diagnostics.PresentUncoveredInfo, Diagnostics.PresentCircuitInfo.Length); // DIAG
                    Diagnostics.PresentUncoveredMerge = Diagnostics.PresentMergeInfo; // DIAG
                    Diagnostics.PresentUncoveredCount++; // DIAG
                    QueueMissingTargetRect(t1, sx, sy, sx + sw, sy + sh, circuit1.WidthPixels);
                }
            }

            if (t2 != null)
            {
                int sx = Math.Max(0, t2SourceX + circuit2.Dbx);
                int sy = Math.Max(0, t2SourceY + circuit2.Dby);
                int sw = Math.Max(1, circuit2.Width);
                int sh = Math.Max(1, circuit2.Height);
                if (!TargetCoversSourceRect(t2, sx, sy, sw, sh))
                {
                    Array.Copy(Diagnostics.PresentCircuitInfo, Diagnostics.PresentUncoveredInfo, Diagnostics.PresentCircuitInfo.Length); // DIAG
                    Diagnostics.PresentUncoveredMerge = Diagnostics.PresentMergeInfo; // DIAG
                    Diagnostics.PresentUncoveredCount++; // DIAG
                    QueueMissingTargetRect(t2, sx, sy, sx + sw, sy + sh, circuit2.WidthPixels);
                }
            }

            UpdateTargetIfDirty(t1);
            if (t2 != null && !ReferenceEquals(t2, t1))
                UpdateTargetIfDirty(t2);

            cmd = device.CurrentCommandBuffer;

            uint mode1 = t1 != null ? 1u : 0u;
            uint mode2 = t2 != null ? 1u : 0u;

            // PCRTC samples both source circuits in the same fragment stage; transition
            // both pending color writes with one dependency call.
            BarrierPresentTargetsForSampling(t1, t2);

            (int cw, int ch) = ClientSize(device.SwapchainWidth, device.SwapchainHeight);
            if (!device.AcquireSwapchainImage(cw, ch))
            {
                device.EndFrameAndPresent();
                return;
            }

            device.TransitionSwapchainForRendering();

            float br = ((backgroundArgb >> 16) & 0xFF) / 255.0f;
            float bg = ((backgroundArgb >> 8) & 0xFF) / 255.0f;
            float bb = (backgroundArgb & 0xFF) / 255.0f;

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                imageView = device.CurrentSwapchainView,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                // Letterbox/pillarbox bars outside the picture rect; the present shader
                // fills the picture itself (BGCOLOR included).
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 1.0f),
            };
            var renderingInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)device.SwapchainWidth, (uint)device.SwapchainHeight),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colorAttachment,
            };
            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &renderingInfo);

            // The GS can change its display resolution at runtime. Preserve the
            // active display circuit's framebuffer pixel aspect rather than forcing 4:3.
            // Field-mode source heights are halved for sampling, not for presentation.
            if (circuit1.Enabled || circuit2.Enabled)
            {
                PresentCircuit source = circuit1.Enabled ? circuit1 : circuit2;
                if (source.PictureAspectW != 0 && source.PictureAspectH != 0)
                {
                    pictureSourceWidth = source.PictureAspectW;
                    pictureSourceHeight = source.PictureAspectH;
                }
                else
                {
                    pictureSourceWidth = Math.Max(1, source.Width);
                    pictureSourceHeight = Math.Max(1, source.Height * (source.FieldMode ? 2 : 1));
                }
            }

            int picW = device.SwapchainWidth;
            int picH = device.SwapchainHeight;
            if ((long)picW * pictureSourceHeight > (long)picH * pictureSourceWidth)
                picW = Math.Max(1, (int)((long)picH * pictureSourceWidth / pictureSourceHeight));
            else
                picH = Math.Max(1, (int)((long)picW * pictureSourceHeight / pictureSourceWidth));
            int picX = (device.SwapchainWidth - picW) / 2;
            int picY = (device.SwapchainHeight - picH) / 2;

            // Always run the merge pass: with both circuits off it fills the picture
            // rect with BGCOLOR and still draws the window-relative metrics overlay.
            {
                EnsurePresentPipeline();
                BindAuxiliaryGraphicsPipeline(cmd, presentPipeline);
                api.vkCmdSetViewport(cmd, 0, 0, device.SwapchainWidth, device.SwapchainHeight, 0.0f, 1.0f);
                api.vkCmdSetScissor(cmd, 0, 0, (uint)device.SwapchainWidth, (uint)device.SwapchainHeight);

                VkImageView view1 = t1?.View ?? dummyView;
                VkImageView view2 = t2?.View ?? dummyView;
                VkDescriptorSet set = AllocatePresentSet(view1, view2);
                api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, presentPipelineLayout, 0, set);
                if ((overlayState & 1u) != 0u)
                    UploadMetricsOverlayText();
                else
                    overlayTextBaseIndex = 0u;

                // Mode 1 rect = normalized source rect in the target; mode 2 rect =
                // DBX/DBY offset + display size in VRAM pixels.
                // Clamp the sampled rect to the target's ACTUAL allocated bounds --
                // circuit.Width/Height is the requested display size, which can be
                // larger than what the target has actually grown to if a present
                // races ahead of the draws still building it up (real regression:
                // this clamp was previously dropped, letting R1W/R1H exceed 1.0 and
                // sample far outside the target).
                int r1x = 0, r1y = 0, r1w = 1, r1h = 1;
                int r2x = 0, r2y = 0, r2w = 1, r2h = 1;
                if (mode1 == 1)
                {
                    r1x = Math.Clamp(t1SourceX + circuit1.Dbx, 0, Math.Max(0, t1.Width - 1));
                    r1y = Math.Clamp(t1SourceY + circuit1.Dby, 0, Math.Max(0, t1.Height - 1));
                    r1w = Math.Max(1, Math.Min(Math.Max(1, circuit1.Width), t1.Width - r1x));
                    r1h = Math.Max(1, Math.Min(Math.Max(1, circuit1.Height), t1.Height - r1y));
                }
                if (mode2 == 1)
                {
                    r2x = Math.Clamp(t2SourceX + circuit2.Dbx, 0, Math.Max(0, t2.Width - 1));
                    r2y = Math.Clamp(t2SourceY + circuit2.Dby, 0, Math.Max(0, t2.Height - 1));
                    r2w = Math.Max(1, Math.Min(Math.Max(1, circuit2.Width), t2.Width - r2x));
                    r2h = Math.Max(1, Math.Min(Math.Max(1, circuit2.Height), t2.Height - r2y));
                }

                var push = new PresentPush
                {
                    R1X = mode1 == 1 ? (float)r1x * VkSurfaceCache.RenderScale / t1.PhysWidth : circuit1.Dbx,
                    R1Y = mode1 == 1 ? (float)r1y * VkSurfaceCache.RenderScale / t1.PhysHeight : circuit1.Dby,
                    R1W = mode1 == 1 ? (float)r1w * VkSurfaceCache.RenderScale / t1.PhysWidth : circuit1.VramWidth,
                    R1H = mode1 == 1 ? (float)r1h * VkSurfaceCache.RenderScale / t1.PhysHeight : circuit1.VramHeight,
                    R2X = mode2 == 1 ? (float)r2x * VkSurfaceCache.RenderScale / t2.PhysWidth : circuit2.Dbx,
                    R2Y = mode2 == 1 ? (float)r2y * VkSurfaceCache.RenderScale / t2.PhysHeight : circuit2.Dby,
                    R2W = mode2 == 1 ? (float)r2w * VkSurfaceCache.RenderScale / t2.PhysWidth : circuit2.VramWidth,
                    R2H = mode2 == 1 ? (float)r2h * VkSurfaceCache.RenderScale / t2.PhysHeight : circuit2.VramHeight,
                    // PCRTC merge ALP is a 0-255 fraction (0xFF = fully opaque circuit 1),
                    // NOT the pixel-pipeline 0x80=1.0 convention. Dividing by 128 overshoots
                    // to ~1.99 at max ALP, and the present shader's mix() extrapolates that
                    // into over-brightness (the inverted "pop bright then settle" fade).
                    // Matches the DX11 renderer's alp/255 PCRTC merge factor.
                    BgR = br, BgG = bg, BgB = bb, BgA = alp / 255.0f,
                    Mode1 = mode1,
                    Mode2 = mode2,
                    Slbg = slbg ? 1u : 0u,
                    Mmod = mmod ? 1u : 0u,
                    V1Base = circuit1.DispFbBase,
                    V1WidthPx = circuit1.WidthPixels,
                    V1Psm = circuit1.Psm,
                    V1Pad = circuit1.FieldMode ? 1u : 0u,
                    V2Base = circuit2.DispFbBase,
                    V2WidthPx = circuit2.WidthPixels,
                    V2Psm = circuit2.Psm,
                    V2Pad = circuit2.FieldMode ? 1u : 0u,
                    OverlayViewport = ((uint)Math.Min(65535, device.SwapchainWidth) & 0xFFFFu) | ((uint)Math.Min(65535, device.SwapchainHeight) << 16),
                    OverlayRates0 = (overlayVbs10 & 0xFFFFu) | (overlayFps10 << 16),
                    OverlayRates1 = (overlayEe10 & 0xFFFFu) | (overlayIop10 << 16),
                    OverlayState = overlayState,
                    OverlayMaxRates = overlayMaxRates,
                    OverlayRecomp = overlayRecomp,
                    OverlayVifGif = overlayVifGif,
                    OverlayOd = overlayOd,
                    OverlayTextBase = overlayTextBaseIndex,
                    OverlayTextColumns = VkHardwareRenderer.OverlayTextColumns,
                    OverlayTextRows = VkHardwareRenderer.OverlayTextRows,
                    OverlayTextPad = 0,
                    D1X = circuit1.OutputX, D1Y = circuit1.OutputY,
                    D1W = circuit1.OutputWidth, D1H = circuit1.OutputHeight,
                    D2X = circuit2.OutputX, D2Y = circuit2.OutputY,
                    D2W = circuit2.OutputWidth, D2H = circuit2.OutputHeight,
                    PicX = picX, PicY = picY, PicW = picW, PicH = picH,
                };
                api.vkCmdPushConstants(cmd, presentPipelineLayout, VkShaderStageFlags.Fragment, 0, (uint)sizeof(PresentPush), &push);
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatPresent); // DIAG
                api.vkCmdDraw(cmd, 3, 1, 0, 0);
            }

            api.vkCmdEndRendering(cmd);

            AgeAndRetireUnusedTargets(t1, t2);
            SavePipelinesInBackgroundIfDirty();
            presentCount++;
            ulong presentedBefore = device.PresentedFrameCount;
            Diagnostics.Headless.RecordDump(device, cmd); // DIAG
            device.TransitionSwapchainForPresent();
            device.EndFrameAndPresent();
            Diagnostics.Headless.WriteDump(device); // DIAG
            Diagnostics.TargetDump.Flush(device); // DIAG
            // Count once after a successful host present, never from draw batches or
            // EE VBlank sampling. Repeating the same GS work/configuration is not new output.
            RecordPresentedOutput(device.PresentedFrameCount != presentedBefore,
                in circuit1, in circuit2, slbg, mmod, alp, backgroundArgb);
        }

        private VkColorTarget EnsurePresentTarget(int slot, in PresentCircuit circuit, VkCommandBuffer cmd)
        {
            if (!circuit.Enabled || circuit.WidthPixels == 0)
                return null;

            int w = Math.Max((int)Math.Max(64u, circuit.WidthPixels), circuit.Dbx + circuit.VramWidth);
            // Only the rows the picture shows: a display area taller than the shown raster
            // (Area 51: DBY 1 + a 512-row area over 448 shown lines) grew the frame buffer to
            // 513 rows, its last row the first of the other display buffer 512 rows on --
            // and every draw at the top of either buffer then marked the other one dirty.
            int dispH = Math.Max(1, circuit.Dby + circuit.VramHeight);
            // What the picture shows of it: the rows this buffer owns for presentation.
            int shownH = Math.Max(1, circuit.Dby + ShownRows(in circuit));
            uint pitch = Math.Max(64u, circuit.WidthPixels);

            VkColorTarget existing = null;
            if (surfaces.TryGetColor(circuit.TargetKey, out existing))
            {
                bool storageCompatible =
                    existing.Psm == circuit.Psm ||
                    (existing.Psm == GSPsm.PSMCT32 && circuit.Psm == GSPsm.PSMCT24) ||
                    (existing.Psm == GSPsm.PSMCT24 && circuit.Psm == GSPsm.PSMCT32);
                bool pitchCompatible = Math.Max(64u, existing.Fbw) == pitch;

                if (!storageCompatible || !pitchCompatible)
                {
                    // DISPFB may reinterpret the same FRAME base through a different
                    // pitch or storage class. Presentation must not evict that FRAME's
                    // resident scaled image: a later draw or another circuit can still
                    // use its high-resolution pixels. Materialize its native GS pixels
                    // for the incompatible display view, but keep the live target.
                    if (existing.DrawnSinceResolve)
                        ResolveTargetToVram(existing);
                    return PrepareDetachedPresentView(slot, in circuit, device.CurrentCommandBuffer);
                }
            }

            // Allocated to the whole display area (presentation samples it), imported only
            // where the picture shows: an imported overscan row is a valid row, and a valid
            // row is one the alias tracker treats as this buffer's memory.
            VkColorTarget target = surfaces.GetOrCreateColor(
                circuit.TargetKey, w, dispH, circuit.WidthPixels, circuit.Psm, cmd,
                NoShownRowsTarget ? int.MaxValue : shownH);
            target.Initialized = true;
            target.DisplayHeight = Math.Max(target.DisplayHeight, shownH);

            // Presentation never invalidates pixels that are already resident.
            // A new or partly drawn target needs only the GS-memory regions outside
            // its valid rectangle; any overlapping writer has already queued its own
            // dirty rectangles through the shared-memory alias tracker.
            // Only the shown rows: overscan rows the picture never shows (still sampled, at
            // the bottom edge, off the output) are not imported, so they never count as
            // pixels this buffer owns -- the alias tracker keys off DisplayHeight and the
            // valid rect -- and the other display buffer they overlap is left alone.
            QueueMissingTargetRect(target, 0, 0, Math.Min(target.Width, w),
                Math.Min(target.Height, shownH), circuit.WidthPixels);

            return target;
        }

        // Refreshes the bound target's feedback shadow: end the pass, copy the batch's
        // scissor rect of the target into its shadow image, and re-establish attachment
        // access. The draw then samples the shadow — never the live attachment
        // (feedback loops device-lose on drivers without ROAA/interlock; those tiers
        // later remove this copy). Copying only the scissor rect keeps DATE-heavy UI
        // batches from paying a full-target copy each flush.
        private VkImageView RefreshFeedbackShadow(int sx0, int sy0, int sx1, int sy1)
        {
            if (boundColor.ShadowImage == VkImage.Null)
            {
                EndRenderingIfOpen();
                boundColor.ShadowImage = device.CreateImage2D(VkSurfaceCache.ColorFormat, boundColor.PhysWidth, boundColor.PhysHeight,
                    VkImageUsageFlags.Sampled | VkImageUsageFlags.TransferDst, out boundColor.ShadowMemory);
                boundColor.ShadowView = device.CreateImageView(boundColor.ShadowImage, VkSurfaceCache.ColorFormat, VkImageAspectFlags.Color);
                device.ImageBarrier(boundColor.ShadowImage, VkImageLayout.Undefined, VkImageLayout.General,
                    VkPipelineStageFlags2.None, VkAccessFlags2.None,
                    VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            }

            // A pooled target may retain its allocated shadow image even after the
            // image's previous contents have been invalidated. Never treat its old
            // tiles as current just because the image handle already exists.
            if (!boundColor.ShadowValid)
            {
                boundColor.ShadowValid = true;
                boundColor.MarkAllShadowTilesDirty();
            }

            sx0 = Math.Clamp(sx0, 0, boundColor.Width);
            sy0 = Math.Clamp(sy0, 0, boundColor.Height);
            sx1 = Math.Clamp(sx1, 0, boundColor.Width);
            sy1 = Math.Clamp(sy1, 0, boundColor.Height);

            if (boundColor.ShadowDirtyTileCount == 0 || sx1 <= sx0 || sy1 <= sy0)
                return boundColor.ShadowView;

            int tilesX = Math.Max(1,
                (boundColor.Width + VkColorTarget.ShadowTileW - 1) / VkColorTarget.ShadowTileW);
            int tilesY = Math.Max(1,
                (boundColor.Height + VkColorTarget.ShadowTileH - 1) / VkColorTarget.ShadowTileH);
            bool[] dirtyBits = boundColor.ShadowDirtyTileBits;
            if (dirtyBits == null)
                return boundColor.ShadowView;

            int tx0 = Math.Max(0, sx0 / VkColorTarget.ShadowTileW);
            int ty0 = Math.Max(0, sy0 / VkColorTarget.ShadowTileH);
            int tx1 = Math.Min(tilesX - 1, (sx1 - 1) / VkColorTarget.ShadowTileW);
            int ty1 = Math.Min(tilesY - 1, (sy1 - 1) / VkColorTarget.ShadowTileH);

            bool any = false;
            for (int ty = ty0; ty <= ty1 && !any; ty++)
            {
                int row = ty * tilesX;
                for (int tx = tx0; tx <= tx1; tx++)
                {
                    if (dirtyBits[row + tx])
                    {
                        any = true;
                        break;
                    }
                }
            }

            if (!any)
                return boundColor.ShadowView;

            EndRenderingIfOpen();
            device.ImageBarrier(boundColor.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead);

            for (int ty = ty0; ty <= ty1; ty++)
            {
                int row = ty * tilesX;
                int tx = tx0;
                while (tx <= tx1)
                {
                    while (tx <= tx1 && !dirtyBits[row + tx])
                        tx++;
                    if (tx > tx1)
                        break;

                    int firstTx = tx;
                    while (tx <= tx1 && dirtyBits[row + tx])
                        tx++;
                    int lastTx = tx - 1;

                    // Merge identical horizontal dirty runs through consecutive tile
                    // rows. UI feedback commonly dirties rectangular glyph/icon bands;
                    // one copy rectangle is substantially cheaper than one copy command
                    // for every 32-pixel tile row.
                    int lastTy = ty;
                    while (lastTy < ty1)
                    {
                        int nextRow = (lastTy + 1) * tilesX;
                        bool fullRun = true;
                        for (int testTx = firstTx; testTx <= lastTx; testTx++)
                        {
                            if (!dirtyBits[nextRow + testTx])
                            {
                                fullRun = false;
                                break;
                            }
                        }
                        if (!fullRun)
                            break;
                        lastTy++;
                    }

                    int x = firstTx * VkColorTarget.ShadowTileW;
                    int y = ty * VkColorTarget.ShadowTileH;
                    int xEnd = Math.Min(boundColor.Width,
                        (lastTx + 1) * VkColorTarget.ShadowTileW);
                    int yEnd = Math.Min(boundColor.Height,
                        (lastTy + 1) * VkColorTarget.ShadowTileH);
                    int px0 = PhysLo(x), py0 = PhysLo(y);
                    device.ImageCopyRect(boundColor.Image, boundColor.ShadowImage,
                        px0, py0, Math.Min(boundColor.PhysWidth, PhysHi(xEnd)) - px0, Math.Min(boundColor.PhysHeight, PhysHi(yEnd)) - py0);

                    for (int clearTy = ty; clearTy <= lastTy; clearTy++)
                    {
                        int clearRow = clearTy * tilesX;
                        for (int clearTx = firstTx; clearTx <= lastTx; clearTx++)
                        {
                            int tile = clearRow + clearTx;
                            if (dirtyBits[tile])
                            {
                                dirtyBits[tile] = false;
                                boundColor.ShadowDirtyTileCount--;
                            }
                        }
                    }
                }
            }

            device.ImageBarrier(boundColor.ShadowImage, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferWrite,
                VkPipelineStageFlags2.FragmentShader, VkAccessFlags2.ShaderSampledRead);
            device.ImageBarrier(boundColor.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.Copy, VkAccessFlags2.TransferRead,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite | VkAccessFlags2.ColorAttachmentRead);

            if (boundColor.ShadowDirtyTileCount == 0)
                boundColor.ShadowStaleAny = false;
            return boundColor.ShadowView;
        }

        private VkPipeline EnsureImportPipeline(bool alphaOnly, bool rgbOnly = false, byte exactChannels = 0)
        {
            byte channels = exactChannels != 0 ? exactChannels :
                (byte)(alphaOnly ? 8 : rgbOnly ? 7 : 15);
            ref VkPipeline slot = ref importPipelines[channels];
            if (slot != VkPipeline.Null)
                return slot;

            var api = device.Api;
            VkShaderModule vert = CreateShaderModule(ShadercNative.Compile(VkShaders.PresentVert, "present.vert", VkShaderKind.Vertex));
            VkShaderModule frag = CreateShaderModule(ShadercNative.Compile(VkShaders.VramImportFrag, "vram_import.frag", VkShaderKind.Fragment));
            try
            {
                fixed (byte* entryPoint = "main\0"u8)
                {
                    var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                    stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vert, pName = entryPoint };
                    stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = frag, pName = entryPoint };
                    var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                    var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                    var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                    var rasterization = new VkPipelineRasterizationStateCreateInfo
                    {
                        polygonMode = VkPolygonMode.Fill,
                        cullMode = VkCullModeFlags.None,
                        frontFace = VkFrontFace.CounterClockwise,
                        lineWidth = 1.0f,
                    };
                    var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                    var blendAttachment = new VkPipelineColorBlendAttachmentState
                    {
                        colorWriteMask = (VkColorComponentFlags)channels,
                    };
                    var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };
                    var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                    var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                    VkFormat colorFormat = VkSurfaceCache.ColorFormat;
                    var renderingCreate = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat };
                    var pipelineInfo = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &renderingCreate,
                        stageCount = 2,
                        pStages = stages,
                        pVertexInputState = &vertexInput,
                        pInputAssemblyState = &inputAssembly,
                        pViewportState = &viewportState,
                        pRasterizationState = &rasterization,
                        pMultisampleState = &multisample,
                        pColorBlendState = &colorBlend,
                        pDynamicState = &dynamicState,
                        layout = importPipelineLayout,
                    };
                    CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, pipelineInfo, out slot), "vkCreateGraphicsPipeline(import)");
                }
            }
            finally
            {
                api.vkDestroyShaderModule(vert);
                api.vkDestroyShaderModule(frag);
            }
            return slot;
        }

        private VkPipeline EnsureRawImageImportPipeline()
        {
            if (rawImageImportPipeline != VkPipeline.Null)
                return rawImageImportPipeline;

            var api = device.Api;
            VkShaderModule vert = CreateShaderModule(ShadercNative.Compile(VkShaders.PresentVert, "present.vert", VkShaderKind.Vertex));
            VkShaderModule frag = CreateShaderModule(ShadercNative.Compile(VkShaders.RawImageImportFrag, "raw_image_import.frag", VkShaderKind.Fragment));
            try
            {
                fixed (byte* entryPoint = "main\0"u8)
                {
                    var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                    stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vert, pName = entryPoint };
                    stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = frag, pName = entryPoint };
                    var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                    var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                    var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                    var rasterization = new VkPipelineRasterizationStateCreateInfo
                    {
                        polygonMode = VkPolygonMode.Fill,
                        cullMode = VkCullModeFlags.None,
                        frontFace = VkFrontFace.CounterClockwise,
                        lineWidth = 1.0f,
                    };
                    var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                    var blendAttachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
                    var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };
                    var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                    var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                    VkFormat colorFormat = VkSurfaceCache.ColorFormat;
                    var renderingCreate = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat };
                    var pipelineInfo = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &renderingCreate,
                        stageCount = 2,
                        pStages = stages,
                        pVertexInputState = &vertexInput,
                        pInputAssemblyState = &inputAssembly,
                        pViewportState = &viewportState,
                        pRasterizationState = &rasterization,
                        pMultisampleState = &multisample,
                        pColorBlendState = &colorBlend,
                        pDynamicState = &dynamicState,
                        layout = importPipelineLayout,
                    };
                    CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, pipelineInfo, out rawImageImportPipeline),
                        "vkCreateGraphicsPipeline(raw-image-import)");
                }
            }
            finally
            {
                api.vkDestroyShaderModule(vert);
                api.vkDestroyShaderModule(frag);
            }

            return rawImageImportPipeline;
        }

        private VkPipeline EnsureDepthImportPipeline()
        {
            if (depthImportPipeline != VkPipeline.Null)
                return depthImportPipeline;

            var api = device.Api;
            VkShaderModule vert = CreateShaderModule(ShadercNative.Compile(VkShaders.PresentVert, "present.vert", VkShaderKind.Vertex));
            VkShaderModule frag = CreateShaderModule(ShadercNative.Compile(VkShaders.VramDepthImportFrag, "vram_depth_import.frag", VkShaderKind.Fragment));
            try
            {
                fixed (byte* entryPoint = "main\0"u8)
                {
                    var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                    stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vert, pName = entryPoint };
                    stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = frag, pName = entryPoint };
                    var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                    var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                    var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                    var rasterization = new VkPipelineRasterizationStateCreateInfo
                    {
                        polygonMode = VkPolygonMode.Fill,
                        cullMode = VkCullModeFlags.None,
                        frontFace = VkFrontFace.CounterClockwise,
                        lineWidth = 1.0f,
                    };
                    var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                    var depthStencil = new VkPipelineDepthStencilStateCreateInfo
                    {
                        depthTestEnable = true,
                        depthWriteEnable = true,
                        depthCompareOp = VkCompareOp.Always,
                    };
                    var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                    var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                    VkFormat depthFormat = VkSurfaceCache.DepthFormat;
                    var renderingCreate = new VkPipelineRenderingCreateInfo { depthAttachmentFormat = depthFormat };
                    var pipelineInfo = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &renderingCreate,
                        stageCount = 2,
                        pStages = stages,
                        pVertexInputState = &vertexInput,
                        pInputAssemblyState = &inputAssembly,
                        pViewportState = &viewportState,
                        pRasterizationState = &rasterization,
                        pMultisampleState = &multisample,
                        pDepthStencilState = &depthStencil,
                        pDynamicState = &dynamicState,
                        layout = importPipelineLayout,
                    };
                    CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, pipelineInfo, out depthImportPipeline),
                        "vkCreateGraphicsPipeline(depth-import)");
                }
            }
            finally
            {
                api.vkDestroyShaderModule(vert);
                api.vkDestroyShaderModule(frag);
            }

            return depthImportPipeline;
        }

        // Draws a freshly-streamed VRAM rect into the overlapping target, making the
        // target the current version of the page (keeps present/texture source stable).
        // alphaOnly delivers destination-alpha history from foreign-pitch streams
        // without touching RGB (the pitch-scrambled color reread must never be shown).
        private void ImportVramRectToTarget(VkColorTarget target, uint baseBytes, uint widthPixels, uint psm, int x, int y, int w, int h, bool alphaOnly = false)
        {
            VkPipeline pipeline = EnsureImportPipeline(alphaOnly);
            EndRenderingIfOpen();
            EnsureVramFragmentReadable();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite);

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                imageView = target.View,
                imageLayout = VkImageLayout.General,
                loadOp = target.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 0.0f),
            };
            var renderingInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)target.PhysWidth, (uint)target.PhysHeight),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colorAttachment,
            };
            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &renderingInfo);
            BindAuxiliaryGraphicsPipeline(cmd, pipeline);
            PhysViewport(cmd, 0, 0, target.Width, target.Height);
            int cx = Math.Clamp(x, 0, target.Width - 1);
            int cy = Math.Clamp(y, 0, target.Height - 1);
            int cw = Math.Max(1, Math.Min(target.Width - cx, w));
            int ch = Math.Max(1, Math.Min(target.Height - cy, h));
            PhysScissor(cmd, cx, cy, cw, ch);
            VkDescriptorSet set = importDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics, importPipelineLayout, 0, 1, &set, 0, null);
            var push = new ImportPush { BaseBytes = baseBytes, WidthPixels = widthPixels == 0 ? 64u : widthPixels, Psm = psm, SourceX = 0, SourceY = 0 };
            push.Scale = VkSurfaceCache.RenderScale;
            api.vkCmdPushConstants(cmd, importPipelineLayout, VkShaderStageFlags.Fragment, 0, (uint)sizeof(ImportPush), &push);
            Diagnostics.GpuCategory(device, Diagnostics.GpuCatImport); // DIAG
            api.vkCmdDraw(cmd, 3, 1, 0, 0);
            api.vkCmdEndRendering(cmd);

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.AllCommands, VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);

            target.Initialized = true;
            target.PendingSampleBarrier = true;
            // This pulled bytes FROM VRAM into the target, the opposite direction of a
            // GPU draw — do NOT mark it as content needing resolve back to VRAM (that
            // would just redundantly write these same bytes back). Still extends Valid
            // and invalidates the feedback shadow, since the target's pixels changed.
            if (!target.HasValid)
            {
                target.HasValid = true;
                target.ValidX0 = x; target.ValidY0 = y; target.ValidX1 = x + w; target.ValidY1 = y + h;
            }
            else
            {
                if (x < target.ValidX0) target.ValidX0 = x;
                if (y < target.ValidY0) target.ValidY0 = y;
                if (x + w > target.ValidX1) target.ValidX1 = x + w;
                if (y + h > target.ValidY1) target.ValidY1 = y + h;
            }
            if (alphaOnly)
                target.ValidAlpha = true;
            else
            {
                target.ValidRgb = true;
                target.ValidAlpha = true;
            }
            target.MarkValidRect(x, y, x + w, y + h, (byte)(alphaOnly ? 8 : 15));
            target.MarkShadowStaleRect(x, y, x + w, y + h);
            if (!alphaOnly)
                target.ClearGpuRect(x, y, x + w, y + h);
        }

        // Views at different GS pitches can own the same 8 KiB page. Reading it through
        // native VRAM throws away all enhanced subpixels. Import the actual GPU page,
        // preserving the destination channels not written by the source FRAME mask.
        private VkPipeline EnsureGpuPageCopyPipeline(byte channels, bool convert = false)
        {
            int index = channels + (convert ? 16 : 0);
            if (gpuPageCopyPipelines[index] != VkPipeline.Null)
                return gpuPageCopyPipelines[index];

            var api = device.Api;
            if (gpuPageCopyLayout == VkPipelineLayout.Null)
            {
                VkDescriptorSetLayout layout = drawTexSetLayout;
                var range = new VkPushConstantRange
                {
                    stageFlags = VkShaderStageFlags.Fragment,
                    size = (uint)sizeof(GpuPageCopyPush)
                };
                var layoutInfo = new VkPipelineLayoutCreateInfo
                {
                    setLayoutCount = 1, pSetLayouts = &layout,
                    pushConstantRangeCount = 1, pPushConstantRanges = &range
                };
                CheckResult(api.vkCreatePipelineLayout(in layoutInfo, out gpuPageCopyLayout),
                    "vkCreatePipelineLayout(gpu-page-copy)");
            }

            VkShaderModule vert = CreateShaderModule(ShadercNative.Compile(VkShaders.PresentVert,
                "gpu_page_copy.vert", VkShaderKind.Vertex));
            VkShaderModule frag = CreateShaderModule(convert
                ? (viewConvertSpirv ??= ShadercNative.Compile(VkShaders.ViewConvertFrag, "view_convert.frag", VkShaderKind.Fragment))
                : ShadercNative.Compile(VkShaders.GpuPageCopyFrag, "gpu_page_copy.frag", VkShaderKind.Fragment));
            try
            {
                fixed (byte* entry = "main\0"u8)
                {
                    var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                    stages[0] = new VkPipelineShaderStageCreateInfo
                    {
                        stage = VkShaderStageFlags.Vertex, module = vert, pName = entry
                    };
                    stages[1] = new VkPipelineShaderStageCreateInfo
                    {
                        stage = VkShaderStageFlags.Fragment, module = frag, pName = entry
                    };
                    var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                    var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo
                    {
                        topology = VkPrimitiveTopology.TriangleList
                    };
                    var viewport = new VkPipelineViewportStateCreateInfo
                    {
                        viewportCount = 1, scissorCount = 1
                    };
                    var raster = new VkPipelineRasterizationStateCreateInfo
                    {
                        polygonMode = VkPolygonMode.Fill,
                        cullMode = VkCullModeFlags.None,
                        frontFace = VkFrontFace.CounterClockwise,
                        lineWidth = 1.0f
                    };
                    var multisample = new VkPipelineMultisampleStateCreateInfo
                    {
                        rasterizationSamples = VkSampleCountFlags.Count1
                    };
                    var blendAttachment = new VkPipelineColorBlendAttachmentState
                    {
                        colorWriteMask =
                            ((channels & 1) != 0 ? VkColorComponentFlags.R : 0) |
                            ((channels & 2) != 0 ? VkColorComponentFlags.G : 0) |
                            ((channels & 4) != 0 ? VkColorComponentFlags.B : 0) |
                            ((channels & 8) != 0 ? VkColorComponentFlags.A : 0)
                    };
                    var blend = new VkPipelineColorBlendStateCreateInfo
                    {
                        attachmentCount = 1, pAttachments = &blendAttachment
                    };
                    var dynamics = stackalloc VkDynamicState[2]
                    {
                        VkDynamicState.Viewport, VkDynamicState.Scissor
                    };
                    var dynamicState = new VkPipelineDynamicStateCreateInfo
                    {
                        dynamicStateCount = 2, pDynamicStates = dynamics
                    };
                    VkFormat format = VkSurfaceCache.ColorFormat;
                    var rendering = new VkPipelineRenderingCreateInfo
                    {
                        colorAttachmentCount = 1, pColorAttachmentFormats = &format
                    };
                    var info = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &rendering, stageCount = 2, pStages = stages,
                        pVertexInputState = &vertexInput,
                        pInputAssemblyState = &inputAssembly,
                        pViewportState = &viewport,
                        pRasterizationState = &raster,
                        pMultisampleState = &multisample,
                        pColorBlendState = &blend,
                        pDynamicState = &dynamicState,
                        layout = gpuPageCopyLayout
                    };
                    CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, info, out gpuPageCopyPipelines[index]),
                        "vkCreateGraphicsPipeline(gpu-page-copy)");
                }
            }
            finally
            {
                api.vkDestroyShaderModule(vert);
                api.vkDestroyShaderModule(frag);
            }
            return gpuPageCopyPipelines[index];
        }

        // Existing GPU images can contain newer, enhanced-resolution pages than GS
        // memory. In particular, a freshly created view with a different FBW must
        // import those pages from its live producer BEFORE it is drawn to. Otherwise
        // a native VRAM import bakes a one-page discontinuity into the first image.
        // Only an actual GPU write can prove which resident view supplied a page.
        // A new view does not gain ownership merely by sharing a GS address with
        // some initialized image: scratch buffers can reuse those addresses with
        // unrelated framebuffer pitches and different RGB/alpha writers.
        private bool TryQueueGpuPageCopy(VkColorTarget dest, DirtyRect rect, int x, int y, bool dryRun = false)
        {
            if (!rect.GpuDraw || rect.GpuChannels == 0 || rect.GpuSource == null ||
                dest.Psm != GSPsm.PSMCT32 || (dest.BaseBytes & 8191u) != 0u ||
                x < 0 || y < 0 || x + 64 > dest.Width || y + 32 > dest.Height ||
                (x & 63) != 0 || (y & 31) != 0)
                return false;

            // A page is an 8 KiB physical GS allocation. Its original producer
            // can be a wide resident attachment when a 64-pitch draw was mapped
            // directly into it. Looking up an exact 64-pitch target loses that
            // producer and needlessly reimports the page from native GS VRAM.
            VkColorTarget source = rect.GpuSource;
            uint pagesPerRow = Math.Max(64u, dest.Fbw) / 64u;
            uint pageIndex = (uint)(y / 32) * pagesPerRow + (uint)(x / 64);
            uint pageBase = (dest.BaseBytes + pageIndex * 8192u) & 0x3FFFFFu;
            if (ReferenceEquals(source, dest) || !source.Initialized ||
                source.Psm != GSPsm.PSMCT32 || source.AliasPending ||
                source.Dirty.Count != 0 || !source.HasValid ||
                source.PhysWidth != VkSurfaceCache.Phys(source.Width) ||
                source.PhysHeight != VkSurfaceCache.Phys(source.Height) ||
                !TryTranslateSurfaceBase(source.BaseBytes, source.Fbw, source.Psm,
                    source.Height, pageBase, out int sourceX, out int sourceY,
                    out uint deltaBlocks) ||
                (deltaBlocks & 31u) != 0u || (sourceX & 63) != 0 ||
                (sourceY & 31) != 0 || sourceX + 64 > source.Width ||
                sourceY + 32 > source.Height ||
                sourceX < source.ValidX0 || sourceY < source.ValidY0 ||
                sourceX + 64 > source.ValidX1 || sourceY + 32 > source.ValidY1 ||
                source.MissingValidChannels(sourceX, sourceY,
                    sourceX + 64, sourceY + 32, rect.GpuChannels) != 0)
                return false;

            // The part of the page the rect covers (all of it for an aligned rect).
            int cx0 = Math.Clamp(rect.X0, x, x + 64), cy0 = Math.Clamp(rect.Y0, y, y + 32);
            int cx1 = Math.Clamp(rect.X1, x, x + 64), cy1 = Math.Clamp(rect.Y1, y, y + 32);
            if (cx1 <= cx0 || cy1 <= cy0)
                return false;
            if (dryRun)
                return true;
            Diagnostics.RingEvent(7, dest.BaseBytes, source.BaseBytes, dest.Fbw, dest.Psm, cx0, cy0, sourceX, sourceY, rect.GpuChannels); // DIAG
            gpuPageCopies.Add(new GpuPageCopy
            {
                Source = source, X = cx0, Y = cy0,
                SourceX = sourceX, SourceY = sourceY,
                Channels = rect.GpuChannels,
                W = cx1 - cx0, H = cy1 - cy0, PageX = x, PageY = y
            });
            return true;
        }

        // A 16-bit draw into GS pages a 32-bit view also covers (or the reverse) used to
        // reach that view only through native GS memory: resolve, then re-import every
        // written page at native resolution (God of War II's CT16 copy/shuffle passes
        // turned its HD frame into native-resolution, colour-fringed pixels). When the
        // writer's own view is current for the whole page, convert it on the GPU at the
        // internal resolution instead (ViewConvertFrag). Native resolution keeps the exact
        // VRAM import.
        private static readonly bool NoSubPageCopy = Environment.GetEnvironmentVariable("PX86_PS2_NO_SUBPAGECOPY") == "1"; // DIAG
        private static readonly bool NoCt16AliasAlpha = Environment.GetEnvironmentVariable("PX86_PS2_NO_CT16ALIASALPHA") == "1"; // DIAG
        private static readonly bool NoViewConvert = Environment.GetEnvironmentVariable("PX86_PS2_NO_VIEWCONVERT") == "1"; // DIAG
        private static byte[] viewConvertSpirv;

        private static int ViewConvertMode(uint destPsm, uint sourcePsm)
        {
            if (destPsm == GSPsm.PSMCT32)
                return sourcePsm == GSPsm.PSMCT16 ? 0 : sourcePsm == GSPsm.PSMCT16S ? 1 : -1;
            if (sourcePsm == GSPsm.PSMCT32)
                return destPsm == GSPsm.PSMCT16 ? 2 : destPsm == GSPsm.PSMCT16S ? 3 : -1;
            return -1;
        }

        private static readonly bool ViewConvertNative = Environment.GetEnvironmentVariable("PX86_PS2_VIEWCONVERT_NATIVE") == "1"; // DIAG
        private static readonly int ViewConvertModeMask = int.TryParse(Environment.GetEnvironmentVariable("PX86_PS2_VIEWCONVERT_MODES"), out int m) ? m : 15; // DIAG

        private static bool ViewConvertCandidate(VkColorTarget dest, in DirtyRect rect)
        {
            if (NoViewConvert || (VkSurfaceCache.RenderScale <= 1f && !ViewConvertNative) || !rect.GpuDraw || rect.GpuSource == null ||
                (dest.BaseBytes & 8191u) != 0u)
                return false;
            int mode = ViewConvertMode(dest.Psm, rect.GpuSource.Psm);
            return mode >= 0 && (ViewConvertModeMask & (1 << mode)) != 0;
        }

        // page = the part of one destination page (origin pageX, pageY) to convert.
        private bool TryQueueViewConvert(VkColorTarget dest, in DirtyRect page, int pageX, int pageY)
        {
            VkColorTarget source = page.GpuSource;
            int mode = source != null ? ViewConvertMode(dest.Psm, source.Psm) : -1;
            if (mode < 0 || ReferenceEquals(source, dest))
                return false;
            (uint pw, uint ph) = PagePixelDims(dest.Psm);
            (uint spw, uint sph) = PagePixelDims(source.Psm);
            int x0 = Math.Max(0, page.X0), y0 = Math.Max(0, page.Y0);
            int x1 = Math.Min(dest.Width, page.X1), y1 = Math.Min(dest.Height, page.Y1);
            if (x1 <= x0 || y1 <= y0 || pageX < 0 || pageY < 0)
                return false;
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, dest.Fbw) / pw);
            uint pageIndex = (uint)pageY / ph * pagesPerRow + (uint)pageX / pw;
            uint pageBase = (dest.BaseBytes + pageIndex * 8192u) & 0x3FFFFFu;
            // The writer's view must hold the whole page, current and at the internal
            // resolution: every destination pixel gathers bytes from all over it.
            if (!source.Initialized || source.AliasPending ||
                source.Dirty.Count != 0 || !source.HasValid ||
                source.PhysWidth != VkSurfaceCache.Phys(source.Width) ||
                source.PhysHeight != VkSurfaceCache.Phys(source.Height) ||
                !TryTranslateSurfaceBase(source.BaseBytes, source.Fbw, source.Psm,
                    source.Height, pageBase, out int sourceX, out int sourceY,
                    out uint deltaBlocks) ||
                (deltaBlocks & 31u) != 0u || sourceX % (int)spw != 0 || sourceY % (int)sph != 0 ||
                sourceX + (int)spw > source.Width || sourceY + (int)sph > source.Height ||
                sourceX < source.ValidX0 || sourceY < source.ValidY0 ||
                sourceX + (int)spw > source.ValidX1 || sourceY + (int)sph > source.ValidY1 ||
                source.MissingValidChannels(sourceX, sourceY,
                    sourceX + (int)spw, sourceY + (int)sph, 15) != 0)
                return false;
            // 32-bit destination: only the bytes the 16-bit draw reached (the others keep
            // their own internal-resolution pixels). 16-bit destination: every field of a
            // pixel can mix bytes the 32-bit draw wrote with ones it kept, and the source
            // view is current for all of them.
            byte channels = dest.Psm == GSPsm.PSMCT32
                ? (page.ImportChannels != 0 ? page.ImportChannels : (byte)((page.Rgb ? 7 : 0) | (page.Alpha ? 8 : 0)))
                : (byte)15;
            if (channels == 0)
                return false;
            Diagnostics.RingEvent(7, dest.BaseBytes, source.BaseBytes, dest.Fbw, dest.Psm | (source.Psm << 8) | 0x10000u, x0, y0, sourceX, sourceY, channels); // DIAG
            gpuPageCopies.Add(new GpuPageCopy
            {
                Source = source, X = x0, Y = y0, W = x1 - x0, H = y1 - y0,
                PageX = pageX, PageY = pageY,
                SourceX = sourceX, SourceY = sourceY,
                Channels = channels, Mode = (byte)(mode + 1)
            });
            return true;
        }

        private void ImportGpuPageCopies(VkColorTarget dest)
        {
            if (gpuPageCopies.Count == 0)
                return;

            EndRenderingIfOpen();
            hasBoundDrawPipeline = false;
            dynStateValid = false;
            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            for (int i = 0; i < gpuPageCopies.Count; i++)
                BarrierTargetForSampling(gpuPageCopies[i].Source);
            device.ImageBarrier(dest.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite);

            var attachment = new VkRenderingAttachmentInfo
            {
                imageView = dest.View,
                imageLayout = VkImageLayout.General,
                loadOp = dest.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 0.0f)
            };
            var rendering = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)dest.PhysWidth, (uint)dest.PhysHeight),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &attachment
            };
            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &rendering);
            PhysViewport(cmd, 0, 0, dest.Width, dest.Height);
            VkPipeline pipeline = VkPipeline.Null;
            VkDescriptorSet currentSet = VkDescriptorSet.Null;
            for (int i = 0; i < gpuPageCopies.Count; i++)
            {
                GpuPageCopy copy = gpuPageCopies[i];
                VkColorTarget source = copy.Source;
                VkPipeline wanted = EnsureGpuPageCopyPipeline(copy.Channels, copy.Mode != 0);
                if (pipeline != wanted)
                {
                    BindAuxiliaryGraphicsPipeline(cmd, wanted);
                    pipeline = wanted;
                }
                VkDescriptorSet set = GetOrCreateRtTexSet(source.View, linearFilter: false);
                if (set != currentSet)
                {
                    api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics,
                        gpuPageCopyLayout, 0, 1, &set, 0, null);
                    currentSet = set;
                }
                PhysScissor(cmd, copy.X, copy.Y, copy.W, copy.H);
                var push = new GpuPageCopyPush
                {
                    DestX = copy.PageX, DestY = copy.PageY,
                    SourceX = copy.SourceX, SourceY = copy.SourceY,
                    Scale = VkSurfaceCache.RenderScale,
                    SourceWidth = source.PhysWidth, SourceHeight = source.PhysHeight,
                    Pad = copy.Mode == 0 ? 0f : copy.Mode - 1
                };
                api.vkCmdPushConstants(cmd, gpuPageCopyLayout, VkShaderStageFlags.Fragment,
                    0, (uint)sizeof(GpuPageCopyPush), &push);
                api.vkCmdDraw(cmd, 3, 1, 0, 0);

                int cx1 = copy.X + copy.W, cy1 = copy.Y + copy.H;
                if (!dest.HasValid)
                {
                    dest.HasValid = true;
                    dest.ValidX0 = copy.X; dest.ValidY0 = copy.Y;
                    dest.ValidX1 = cx1; dest.ValidY1 = cy1;
                }
                else
                {
                    dest.ValidX0 = Math.Min(dest.ValidX0, copy.X);
                    dest.ValidY0 = Math.Min(dest.ValidY0, copy.Y);
                    dest.ValidX1 = Math.Max(dest.ValidX1, cx1);
                    dest.ValidY1 = Math.Max(dest.ValidY1, cy1);
                }
                if ((copy.Channels & 7) != 0) dest.ValidRgb = true;
                if ((copy.Channels & 8) != 0) dest.ValidAlpha = true;
                dest.MarkValidRect(copy.X, copy.Y, cx1, cy1, copy.Channels);
                dest.MarkShadowStaleRect(copy.X, copy.Y, cx1, cy1);
                dest.MarkGpuRect(copy.X, copy.Y, cx1, cy1);
            }
            api.vkCmdEndRendering(cmd);
            device.ImageBarrier(dest.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);
            dest.Initialized = true;
            dest.PendingSampleBarrier = true;
            gpuPageCopies.Clear();
        }

        // Would ImportGpuAliasOrVram bring every pending write into dest by GPU page
        // copies alone -- no GS-memory read, the copied channels the only ones dest lacks?
        // Then the writers need not reach GS memory first: that resolve (a compute pass
        // and its barriers) bought nothing but VRAM coherence, which every VRAM consumer
        // restores itself from the writers' DrawnSinceResolve. A per-channel shuffle
        // (Tekken 5: ~130 steps a frame, each writing a few rows of one page and reading
        // them back through another view) resolved its target before every step.
        private bool AliasImportIsGpuOnly(VkColorTarget dest)
        {
            if (NoAliasResolveSkip || dest.AliasWhole || dest.Dirty.Count == 0 ||
                dest.Psm != GSPsm.PSMCT32 || (dest.BaseBytes & 8191u) != 0u || !dest.Initialized)
                return false;
            for (int i = 0; i < dest.Dirty.Count; i++)
            {
                DirtyRect rect = dest.Dirty[i];
                if (!rect.GpuDraw || rect.GpuChannels == 0 || rect.GpuSource == null ||
                    rect.X0 < 0 || rect.Y0 < 0 || rect.X1 <= rect.X0 || rect.Y1 <= rect.Y0 ||
                    ViewConvertCandidate(dest, in rect))
                    return false;
                if ((dest.MissingValidChannels(rect.X0, rect.Y0, rect.X1, rect.Y1) & ~rect.GpuChannels) != 0)
                    return false;
                for (int y = rect.Y0 / 32 * 32; y < rect.Y1; y += 32)
                {
                    for (int x = rect.X0 / 64 * 64; x < rect.X1; x += 64)
                    {
                        DirtyRect page = rect;
                        page.X0 = Math.Max(rect.X0, x); page.Y0 = Math.Max(rect.Y0, y);
                        page.X1 = Math.Min(rect.X1, x + 64); page.Y1 = Math.Min(rect.Y1, y + 32);
                        if (!TryQueueGpuPageCopy(dest, page, x, y, dryRun: true))
                            return false;
                    }
                }
            }
            return true;
        }

        private static readonly bool NoAliasResolveSkip = NoSubPageCopy ||
            Environment.GetEnvironmentVariable("PX86_PS2_NO_ALIASRESOLVESKIP") == "1"; // DIAG

        private void ImportGpuAliasOrVram(VkColorTarget dest)
        {
            gpuPageCopies.Clear();
            gpuPageVramFallback.Clear();
            vramFallbackPending.Clear();
            // Dirty records are in guest write order. Never group every VRAM read
            // before every GPU copy: the earlier GPU page can then overwrite a
            // newer transfer or a different framebuffer view's write.
            for (int i = 0; i < dest.Dirty.Count; i++)
            {
                DirtyRect rect = dest.Dirty[i];
                // Part of a page copies too (the scissor keeps the copy inside the rect):
                // a pass drawing a few rows of a page at a time -- Tekken 5's per-channel
                // shuffle steps, 64x30 each -- went through GS memory at native resolution
                // for every step instead.
                bool pageCopy = rect.GpuDraw && rect.GpuChannels != 0 &&
                    dest.Psm == GSPsm.PSMCT32 &&
                    (!NoSubPageCopy ||
                     ((rect.X0 & 63) == 0 && (rect.Y0 & 31) == 0 &&
                      (rect.X1 & 63) == 0 && (rect.Y1 & 31) == 0));
                bool convert = ViewConvertCandidate(dest, in rect);
                if ((!pageCopy && !convert) || rect.X0 < 0 || rect.Y0 < 0)
                {
                    // Copies queued before it go first; then it waits with the GS-memory
                    // imports that follow it, all in one pass.
                    ImportGpuPageCopies(dest);
                    QueueVramFallback(dest, rect);
                    continue;
                }

                (uint pageWu, uint pageHu) = PagePixelDims(dest.Psm);
                int pageW = (int)pageWu, pageH = (int)pageHu;
                for (int y = rect.Y0 / pageH * pageH; y < rect.Y1; y += pageH)
                {
                    for (int x = rect.X0 / pageW * pageW; x < rect.X1; x += pageW)
                    {
                        // The part of the rect inside this destination page (all of the
                        // page for an aligned page copy).
                        DirtyRect page = rect;
                        page.X0 = Math.Max(rect.X0, x); page.Y0 = Math.Max(rect.Y0, y);
                        page.X1 = Math.Min(rect.X1, x + pageW); page.Y1 = Math.Min(rect.Y1, y + pageH);
                        page.SrcX0 += page.X0 - rect.X0;
                        page.SrcY0 += page.Y0 - rect.Y0;
                        if (!(pageCopy && TryQueueGpuPageCopy(dest, page, x, y)) &&
                            !(convert && TryQueueViewConvert(dest, in page, x, y)))
                        {
                            ImportGpuPageCopies(dest);
                            QueueVramFallback(dest, page);
                            continue;
                        }
                        // A copy was queued: the GS-memory imports before it run first (it
                        // executes later, with the copies), and the validity test below sees
                        // their channels.
                        FlushVramFallback(dest);

                        // A byte-masked copy only owns its supplied channels.
                        // Initialize missing channels from native GS local memory
                        // WITHOUT overwriting channels already present in this view.
                        GpuPageCopy queued = gpuPageCopies[gpuPageCopies.Count - 1];
                        int qx0 = queued.X, qy0 = queued.Y, qx1 = queued.X + queued.W, qy1 = queued.Y + queued.H;
                        byte missing = dest.MissingValidChannels(qx0, qy0, qx1, qy1);
                        byte queuedChannels = queued.Channels;
                        // Copies earlier in this batch have not yet run, so their
                        // channels are absent from the validity map. Do not import
                        // those lanes from VRAM over their enhanced GPU values. (Only
                        // when something is missing beyond this copy's own channels: the
                        // scan is over every queued copy, quadratic in a long batch.)
                        for (int q = 0; (missing & ~queuedChannels) != 0 && q < gpuPageCopies.Count - 1; q++)
                        {
                            GpuPageCopy preceding = gpuPageCopies[q];
                            if (preceding.X <= qx0 && preceding.Y <= qy0 &&
                                preceding.X + preceding.W >= qx1 && preceding.Y + preceding.H >= qy1)
                                queuedChannels |= preceding.Channels;
                        }
                        byte baseChannels = (byte)(missing & ~queuedChannels);
                        if (baseChannels != 0)
                        {
                            // The latest queued copy has not executed. Complete
                            // preceding copies, import just the missing byte lanes,
                            // then restore the copy to keep guest write order.
                            int last = gpuPageCopies.Count - 1;
                            GpuPageCopy copy = gpuPageCopies[last];
                            gpuPageCopies.RemoveAt(last);
                            ImportGpuPageCopies(dest);
                            DirtyRect basePage = page;
                            basePage.X0 = qx0; basePage.Y0 = qy0;
                            basePage.X1 = qx1; basePage.Y1 = qy1;
                            basePage.Rgb = (baseChannels & 7) != 0;
                            basePage.Alpha = (baseChannels & 8) != 0;
                            basePage.GpuDraw = false;
                            basePage.GpuChannels = 0;
                            basePage.ImportChannels = baseChannels;
                            basePage.GpuSource = null;
                            basePage.SrcBaseBytes = dest.BaseBytes;
                            basePage.SrcWidthPixels = Math.Max(64u, dest.Fbw);
                            basePage.SrcPsm = dest.Psm;
                            basePage.SrcX0 = qx0;
                            basePage.SrcY0 = qy0;
                            gpuPageVramFallback.Add(basePage);
                            ImportVramRectsToTarget(dest, gpuPageVramFallback);
                            gpuPageVramFallback.Clear();
                            gpuPageCopies.Add(copy);
                        }
                    }
                }
            }
            // At most one kind is pending (queuing either runs the other first).
            FlushVramFallback(dest);
            ImportGpuPageCopies(dest);
        }

        // GS-memory imports waiting to run as one pass (ImportGpuAliasOrVram). Every one
        // of them used to be its own pass and barrier pair: Area 51's main target took
        // ~36 dirty rects per update, split per page -- 50k import passes a second.
        private readonly List<DirtyRect> vramFallbackPending = new();

        private void QueueVramFallback(VkColorTarget dest, in DirtyRect rect)
        {
            if (NoImportBatch)
            {
                gpuPageVramFallback.Add(rect);
                ImportVramRectsToTarget(dest, gpuPageVramFallback);
                gpuPageVramFallback.Clear();
                return;
            }
            vramFallbackPending.Add(rect);
        }

        private void FlushVramFallback(VkColorTarget dest)
        {
            if (vramFallbackPending.Count == 0)
                return;
            if (!NoImportCoalesce)
                CoalesceVramImports(vramFallbackPending);
            ImportVramRectsToTarget(dest, vramFallbackPending);
            vramFallbackPending.Clear();
        }

        private static readonly bool NoOrderFreeFeedback = Environment.GetEnvironmentVariable("PX86_PS2_NO_ORDERFREEFEEDBACK") == "1"; // DIAG

        // Does a destination-reading batch whose primitives overlap come out the same in any
        // primitive order? It does when its only destination read is FBMSK keeping bits
        // of the byte it writes, it writes just the top bits of alpha (RGB wholly masked), and
        // every primitive puts the same value there: untextured, every vertex alpha agreeing on
        // the written bits (so every interpolated alpha does too), no AA1 coverage alpha, no
        // DATE, no Z write, no two-pass AFAIL. A pixel then ends as (old & kept) | value
        // however often and in whatever order it is written, so no wave needs to wait for an
        // earlier one: the batch draws as one, reading the destination as it was. (Area 51's
        // shadow tiles: alpha-nibble masks, ~14k ordered feedback barriers a second.)
        private bool FeedbackOrderFree(in VkDrawConfig cfg, in DrawAnalysis analysis)
        {
            if (NoOrderFreeFeedback || analysis.EffectiveDate || analysis.TwoPassAfail ||
                cfg.TextureEnabled || cfg.Aa1Enabled || cfg.FrameColorFormat != GSPsm.PSMCT32 ||
                (cfg.DepthTestEnabled && cfg.DepthWrite))
                return false;
            uint mask = cfg.EffectiveFbMask;
            if ((mask & 0x00FFFFFFu) != 0x00FFFFFFu)
                return false;
            uint written = ~(mask >> 24) & 0xFFu;
            // The written bits are the top ones (0x80, 0xC0, ... 0xFF): an interval of alphas
            // agreeing at both ends agrees throughout.
            if (written == 0u || ((written + (written & (0u - written))) & 0xFFu) != 0u)
                return false;
            return (batchAlphaMin & written) == (batchAlphaMax & written);
        }

        private static readonly bool NoShownRowsTarget = Environment.GetEnvironmentVariable("PX86_PS2_NO_SHOWNROWS") == "1"; // DIAG

        // The frame-buffer rows a display circuit's picture actually shows: its display area
        // capped to the shown raster (PictureLines). A display area taller than the raster
        // (Area 51: DBY 1 + 512 rows over 448 shown lines) is overscan nobody sees; sizing
        // the present target to it made the frame buffer 513 rows tall, its last row the
        // first of the other display buffer, so every draw at the top of either buffer
        // marked the other dirty (thousands of imports a frame).
        private static int ShownRows(in PresentCircuit circuit) =>
            Math.Max(1, circuit.PictureLines > 0 && !NoShownRowsTarget
                ? Math.Min(circuit.VramHeight, circuit.PictureLines) : circuit.VramHeight);
        private static readonly bool NoImportCoalesce = Environment.GetEnvironmentVariable("PX86_PS2_NO_IMPORTCOALESCE") == "1"; // DIAG

        // The channels ImportVramRectsToTarget writes for a rect.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static byte ImportedChannels(in DirtyRect d) =>
            d.ImportChannels != 0 ? d.ImportChannels :
            d.GpuDraw && d.GpuChannels != 0 ? d.GpuChannels :
            (byte)((d.Rgb ? 7 : 0) | (d.Alpha ? 8 : 0));

        // One pass of GS-memory imports all read GS memory as it is when the pass runs, not as
        // it was when each write happened. When every rect reads it through the same mapping,
        // a pixel's channel comes out the same whichever rect imports it, so the order is
        // irrelevant and the set reduces to its coverage: identical or contained rects fold into
        // one with the union of their channels, and neighbours with equal channels join. Area 51
        // re-imported its 128x128 shadow tiles page by page four times over (RGB, alpha, all,
        // alpha) before each draw into them: ~16k import draws a frame. With mappings that
        // differ, a later rect can overwrite an earlier one, and the list is left as it is.
        private static readonly Dictionary<(int, int, int, int), int> coalesceIndex = new();

        private static void CoalesceVramImports(List<DirtyRect> rects)
        {
            int n = rects.Count;
            if (n < 2)
                return;
            Span<DirtyRect> list = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(rects);
            ref DirtyRect first = ref list[0];
            int dx = first.SrcX0 - first.X0, dy = first.SrcY0 - first.Y0;
            for (int i = 1; i < n; i++)
            {
                ref DirtyRect r = ref list[i];
                if (r.SrcBaseBytes != first.SrcBaseBytes || Math.Max(64u, r.SrcWidthPixels) != Math.Max(64u, first.SrcWidthPixels) ||
                    r.SrcPsm != first.SrcPsm || r.SrcX0 - r.X0 != dx || r.SrcY0 - r.Y0 != dy)
                    return;
            }
            // Channels into ImportChannels (what the import reads first), so a merged rect
            // carries the union whatever its other fields say.
            for (int i = 0; i < n; i++)
                list[i].ImportChannels = ImportedChannels(in list[i]);
            // Identical rects first, by hash: a batch can hold a thousand marks of one row.
            int count = 0;
            coalesceIndex.Clear();
            for (int i = 0; i < n; i++)
            {
                var key = (list[i].X0, list[i].Y0, list[i].X1, list[i].Y1);
                if (coalesceIndex.TryGetValue(key, out int at))
                    list[at].ImportChannels |= list[i].ImportChannels;
                else
                {
                    coalesceIndex[key] = count;
                    list[count++] = list[i];
                }
            }
            // Containment and joins among what is left (few rects once duplicates are gone;
            // bounded so a pathological batch stays linear).
            bool changed = count <= 256;
            while (changed)
            {
                changed = false;
                for (int i = 0; i < count; i++)
                {
                    for (int j = i + 1; j < count; j++)
                    {
                        ref DirtyRect a = ref list[i];
                        ref DirtyRect b = ref list[j];
                        bool same = a.X0 == b.X0 && a.Y0 == b.Y0 && a.X1 == b.X1 && a.Y1 == b.Y1;
                        bool aHoldsB = a.X0 <= b.X0 && a.Y0 <= b.Y0 && a.X1 >= b.X1 && a.Y1 >= b.Y1 &&
                            (b.ImportChannels & ~a.ImportChannels) == 0;
                        bool bHoldsA = b.X0 <= a.X0 && b.Y0 <= a.Y0 && b.X1 >= a.X1 && b.Y1 >= a.Y1 &&
                            (a.ImportChannels & ~b.ImportChannels) == 0;
                        bool join = a.ImportChannels == b.ImportChannels &&
                            ((a.Y0 == b.Y0 && a.Y1 == b.Y1 && (a.X1 == b.X0 || b.X1 == a.X0)) ||
                             (a.X0 == b.X0 && a.X1 == b.X1 && (a.Y1 == b.Y0 || b.Y1 == a.Y0)));
                        if (!same && !aHoldsB && !bHoldsA && !join)
                            continue;
                        if (same)
                            a.ImportChannels |= b.ImportChannels;
                        else if (bHoldsA)
                            a = b;
                        else if (join)
                        {
                            a.X0 = Math.Min(a.X0, b.X0); a.Y0 = Math.Min(a.Y0, b.Y0);
                            a.X1 = Math.Max(a.X1, b.X1); a.Y1 = Math.Max(a.Y1, b.Y1);
                        }
                        a.SrcX0 = a.X0 + dx;
                        a.SrcY0 = a.Y0 + dy;
                        // b goes: the last rect takes its place.
                        list[j] = list[count - 1];
                        count--;
                        j--;
                        changed = true;
                    }
                }
            }
            if (count != n)
                rects.RemoveRange(count, n - count);
            for (int i = 0; i < count; i++)
            {
                byte c = list[i].ImportChannels;
                list[i].Rgb = (c & 7) != 0;
                list[i].Alpha = (c & 8) != 0;
            }
        }

        private static readonly bool NoImportBatch = Environment.GetEnvironmentVariable("PX86_PS2_NO_IMPORTBATCH") == "1"; // DIAG

        private void ImportVramRectsToTarget(VkColorTarget target, List<DirtyRect> dirty)
        {
            if (target == null || dirty == null || dirty.Count == 0)
                return;

            EndRenderingIfOpen();
            EnsureVramFragmentReadable();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite);

            var colorAttachment = new VkRenderingAttachmentInfo
            {
                imageView = target.View,
                imageLayout = VkImageLayout.General,
                loadOp = target.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(0.0f, 0.0f, 0.0f, 0.0f),
            };
            var renderingInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)target.PhysWidth, (uint)target.PhysHeight),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colorAttachment,
            };

            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &renderingInfo);
            // The viewport changes here even when every dirty rect turns out empty and no
            // import pipeline is bound: the draw's cached dynamic state no longer holds.
            dynStateValid = false;
            PhysViewport(cmd, 0, 0, target.Width, target.Height);

            VkDescriptorSet set = importDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics,
                importPipelineLayout, 0, 1, &set, 0, null);

            VkPipeline lastPipeline = VkPipeline.Null;
            for (int i = 0; i < dirty.Count; i++)
            {
                DirtyRect d = dirty[i];
                int x = d.X0;
                int y = d.Y0;
                int w = d.X1 - d.X0;
                int h = d.Y1 - d.Y0;
                if (w <= 0 || h <= 0)
                    continue;
                if (StaleReadCheck) // DIAG
                    CheckStaleVramRead(d.SrcWidthPixels != 0 ? d.SrcBaseBytes : target.BaseBytes,
                        d.SrcWidthPixels != 0 ? d.SrcWidthPixels : target.Fbw, d.SrcWidthPixels != 0 ? d.SrcPsm : target.Psm,
                        d.SrcWidthPixels != 0 ? d.SrcX0 : x, d.SrcWidthPixels != 0 ? d.SrcY0 : y, w, h, target);

                byte channels = d.ImportChannels != 0 ? d.ImportChannels :
                    d.GpuDraw && d.GpuChannels != 0 ? d.GpuChannels :
                    (byte)((d.Rgb ? 7 : 0) | (d.Alpha ? 8 : 0));
                if (channels == 0)
                    continue;
                VkPipeline pipeline = EnsureImportPipeline(false, exactChannels: channels);
                if (pipeline != lastPipeline)
                {
                    BindAuxiliaryGraphicsPipeline(cmd, pipeline);
                    lastPipeline = pipeline;
                }

                int cx = Math.Clamp(x, 0, target.Width - 1);
                int cy = Math.Clamp(y, 0, target.Height - 1);
                int cw = Math.Max(1, Math.Min(target.Width - cx, w));
                int ch = Math.Max(1, Math.Min(target.Height - cy, h));
                PhysScissor(cmd, cx, cy, cw, ch);

                var push = new ImportPush
                {
                    BaseBytes = d.SrcBaseBytes,
                    WidthPixels = Math.Max(64u, d.SrcWidthPixels),
                    Psm = d.SrcPsm,
                    SourceX = d.SrcX0 - d.X0,
                    SourceY = d.SrcY0 - d.Y0
                };
                push.Scale = VkSurfaceCache.RenderScale;
                api.vkCmdPushConstants(cmd, importPipelineLayout,
                    VkShaderStageFlags.Fragment, 0, (uint)sizeof(ImportPush), &push);
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatImport); // DIAG
                Diagnostics.RingEvent(6, target.BaseBytes, d.SrcBaseBytes, Math.Max(64u, target.Fbw), target.Psm | (d.SrcPsm << 8) | ((uint)channels << 16), cx, cy, cw, ch, Math.Max(64u, d.SrcWidthPixels)); // DIAG
                api.vkCmdDraw(cmd, 3, 1, 0, 0);

                if (!target.HasValid)
                {
                    target.HasValid = true;
                    target.ValidX0 = x;
                    target.ValidY0 = y;
                    target.ValidX1 = x + w;
                    target.ValidY1 = y + h;
                }
                else
                {
                    if (x < target.ValidX0) target.ValidX0 = x;
                    if (y < target.ValidY0) target.ValidY0 = y;
                    if (x + w > target.ValidX1) target.ValidX1 = x + w;
                    if (y + h > target.ValidY1) target.ValidY1 = y + h;
                }

                if ((channels & 7) != 0) target.ValidRgb = true;
                if ((channels & 8) != 0) target.ValidAlpha = true;
                target.MarkValidRect(x, y, x + w, y + h, channels);
                target.MarkShadowStaleRect(x, y, x + w, y + h);
                if ((channels & 7) == 7 && ((channels & 8) != 0 || target.Psm == GSPsm.PSMCT24))
                    target.ClearGpuRect(x, y, x + w, y + h);
            }

            api.vkCmdEndRendering(cmd);

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput,
                VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite);

            target.Initialized = true;
            target.PendingSampleBarrier = true;
        }

        // Per-flush texture/feedback set from the current frame slot's transient pool
        // (reset when the slot is reused). Exhaustion degrades to the fallback set —
        // a visual glitch, never a crash.
        private VkDescriptorSet GetOrCreateRtTexSet(VkImageView view, bool linearFilter,
            VkImageLayout imageLayout = VkImageLayout.General)
        {
            int slot = device.CurrentFrameSlot;
            var cache = rtTexSetCaches[slot];

            var key = (view, linearFilter, imageLayout);
            if (cache.TryGetValue(key, out VkDescriptorSet cached))
                return cached;

            var api = device.Api;
            VkDescriptorSetLayout layout = drawTexSetLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = transientPools[slot],
                descriptorSetCount = 1,
                pSetLayouts = &layout,
            };
            if (api.vkAllocateDescriptorSets(in allocInfo, out VkDescriptorSet set) != VkResult.Success)
            {
                return fallbackTexSet;
            }
            var info = new VkDescriptorImageInfo
            {
                sampler = linearFilter ? linearSampler : nearestSampler,
                imageView = view,
                imageLayout = imageLayout,
            };
            var write = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &info,
            };
            api.vkUpdateDescriptorSets(write);
            cache[key] = set;
            return set;
        }

        private void BarrierTargetForSampling(VkColorTarget target)
        {
            if (target == null || !target.PendingSampleBarrier)
                return;
            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.ColorAttachmentOutput, VkAccessFlags2.ColorAttachmentWrite,
                VkPipelineStageFlags2.FragmentShader | VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead);
            target.PendingSampleBarrier = false;
        }

        private void BarrierPresentTargetsForSampling(VkColorTarget first, VkColorTarget second, [CallerLineNumber] int callerLine = 0)
        {
            bool firstPending = first != null && first.PendingSampleBarrier;
            bool secondPending = second != null && second.PendingSampleBarrier &&
                                 !ReferenceEquals(first, second);
            int count = (firstPending ? 1 : 0) + (secondPending ? 1 : 0);
            if (count == 0)
                return;

            VkImageMemoryBarrier2* barriers = stackalloc VkImageMemoryBarrier2[2];
            int index = 0;

            if (firstPending)
            {
                barriers[index++] = new VkImageMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
                    srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
                    dstStageMask = VkPipelineStageFlags2.FragmentShader,
                    dstAccessMask = VkAccessFlags2.ShaderSampledRead,
                    oldLayout = VkImageLayout.General,
                    newLayout = VkImageLayout.General,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    image = first.Image,
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                };
                first.PendingSampleBarrier = false;
            }

            if (secondPending)
            {
                barriers[index++] = new VkImageMemoryBarrier2
                {
                    srcStageMask = VkPipelineStageFlags2.ColorAttachmentOutput,
                    srcAccessMask = VkAccessFlags2.ColorAttachmentWrite,
                    dstStageMask = VkPipelineStageFlags2.FragmentShader,
                    dstAccessMask = VkAccessFlags2.ShaderSampledRead,
                    oldLayout = VkImageLayout.General,
                    newLayout = VkImageLayout.General,
                    srcQueueFamilyIndex = uint.MaxValue,
                    dstQueueFamilyIndex = uint.MaxValue,
                    image = second.Image,
                    subresourceRange = new VkImageSubresourceRange(VkImageAspectFlags.Color, 0, 1, 0, 1),
                };
                second.PendingSampleBarrier = false;
            }

            var dep = new VkDependencyInfo
            {
                imageMemoryBarrierCount = (uint)count,
                pImageMemoryBarriers = barriers,
            };
            VkGsDevice.CountBarrier(callerLine);
            device.Api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dep);
        }

        private VkDescriptorSet GetOrCreateResolveSet(VkImageView sourceView, ref VkDescriptorSet owned)
        {
            if (owned != VkDescriptorSet.Null)
                return owned;

            var api = device.Api;
            VkDescriptorSetLayout layout = resolveSetLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = resolvePool,
                descriptorSetCount = 1,
                pSetLayouts = &layout,
            };
            CheckResult(api.vkAllocateDescriptorSets(in allocInfo, out VkDescriptorSet set),
                "vkAllocateDescriptorSets(resolve-persistent)");

            var vramInfo = new VkDescriptorBufferInfo
            {
                buffer = vramBuffer,
                offset = 0,
                range = VramSizeBytes
            };
            var vramWrite = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &vramInfo,
            };
            api.vkUpdateDescriptorSets(vramWrite);

            var srcInfo = new VkDescriptorImageInfo
            {
                sampler = nearestSampler,
                imageView = sourceView,
                imageLayout = VkImageLayout.General,
            };
            var srcWrite = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &srcInfo,
            };
            api.vkUpdateDescriptorSets(srcWrite);

            owned = set;
            return set;
        }

        private static readonly bool NoResolveBarrierSkip = Environment.GetEnvironmentVariable("PX86_PS2_NO_RESOLVEBARRIERSKIP") == "1"; // DIAG

        // Does resolve region i need a barrier after the regions dispatched since the last
        // one (regions[from..i))? In a 32-bit format every GS pixel is its own word, so a
        // region that overlaps none of them shares no word with them. 16-bit formats pack
        // two pixels per word: always. A burst of small HUD regions resolved at once (35
        // in a Tekken 5 frame) put a full pipeline barrier between every pair.
        private static bool ResolveNeedsBarrier(List<ResolveRegion> regions, ref int from, int i, uint psm)
        {
            bool word32 = psm == GSPsm.PSMCT32 || psm == GSPsm.PSMCT24 ||
                psm == GSPsm.PSMZ32 || psm == GSPsm.PSMZ24;
            bool overlaps = NoResolveBarrierSkip || !word32 || i - from > 64;
            ResolveRegion r = regions[i];
            for (int k = from; k < i && !overlaps; k++)
            {
                ResolveRegion p = regions[k];
                overlaps = r.X0 < p.X1 && p.X0 < r.X1 && r.Y0 < p.Y1 && p.Y0 < r.Y1;
            }
            if (overlaps)
                from = i;
            return overlaps;
        }

        private void ResolveTargetToVram(VkColorTarget t, bool manageVramBarrier = true)
        {
            if (t == null || !t.Initialized || !t.DrawnSinceResolve)
                return;
            if (pendingClutLoadCount != 0)
            {
                (uint wFirst, uint wCount) = ResolveRectPageSpan(t.BaseBytes, t.Fbw, t.Psm, t.ResolveY0, t.ResolveY1, t.Height);
                ExecutePendingClutLoadsBeforeWrite(wFirst, wCount);
            }

            // RGB-only imports may wait during an alpha-only draw. No RGB pixels
            // from the attachment may overwrite those newer local-memory bytes.
            bool alphaOnly = t.Psm == GSPsm.PSMCT32 && !t.RgbDrawnSinceResolve;
            if (!alphaOnly || t.AliasPending || !t.DirtyRgbOnly())
                UpdateTargetIfDirty(t);

            t.Age = 0;
            uint pitch = Math.Max(64u, t.Fbw);
            int maxResolveX = Math.Min(t.Width, (int)pitch);
            if (t.ResolveRegions.Count == 0)
            {
                t.DrawnSinceResolve = false;
                t.RgbDrawnSinceResolve = false;
                return;
            }

            EndRenderingIfOpen();
            BarrierTargetForSampling(t);
            if (manageVramBarrier)
                VramWritersToComputeBarrier();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            VkDescriptorSet set = GetOrCreateResolveSet(t.View, ref t.ResolveSet);
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, resolvePipeline);
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, resolvePipelineLayout, 0, 1, &set, 0, null);
            bool dispatched = false;
            int barrierFrom = 0;
            for (int i = 0; i < t.ResolveRegions.Count; i++)
            {
                ResolveRegion rect = t.ResolveRegions[i];
                int rx0 = Math.Clamp(rect.X0, 0, maxResolveX);
                int ry0 = Math.Clamp(rect.Y0, 0, t.Height);
                int rx1 = Math.Clamp(rect.X1, rx0, maxResolveX);
                int ry1 = Math.Clamp(rect.Y1, ry0, t.Height);
                uint w = (uint)(rx1 - rx0);
                uint h = (uint)(ry1 - ry0);
                if (w == 0 || h == 0)
                    continue;

                // Separate dispatches can update different byte lanes of the same
                // GS word. Make each atomic read/modify/write visible to the next --
                // only when this one can reach a word an earlier one wrote since the last
                // barrier (ResolveNeedsBarrier).
                if (dispatched && ResolveNeedsBarrier(t.ResolveRegions, ref barrierFrom, i, t.Psm))
                    device.GlobalMemoryBarrier();
                var push = new ResolvePush
                {
                    BaseBytes = t.BaseBytes, WidthPixels = pitch, Psm = t.Psm,
                    X = (uint)rx0, Y = (uint)ry0, Width = w, Height = h,
                    Scale = VkSurfaceCache.RenderScale, Channels = rect.Channels
                };
                Diagnostics.RingEvent(5, t.BaseBytes, 0, pitch, t.Psm, rx0, ry0, (int)w, (int)h, rect.Channels); // DIAG
                api.vkCmdPushConstants(cmd, resolvePipelineLayout, VkShaderStageFlags.Compute,
                    0, (uint)sizeof(ResolvePush), &push);
                VkGsDevice.CmdDispatchCount++;
                vramOtherOps++;
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatResolve); // DIAG
                api.vkCmdDispatch(cmd, (w + 7) / 8, (h + 7) / 8, 1);
                dispatched = true;
                MarkVramRectChanged(t.BaseBytes, pitch, t.Psm, rx0, ry0, (int)w, (int)h);
            }
            if (manageVramBarrier && dispatched)
                vramComputeWritesPendingFragment = true;
            t.ResolveRegions.Clear();
            t.DrawnSinceResolve = false;
            t.RgbDrawnSinceResolve = false;
        }

        private void BarrierDepthForSampling(VkDepthTarget target)
        {
            if (target == null)
                return;

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                VkAccessFlags2.DepthStencilAttachmentWrite,
                VkPipelineStageFlags2.ComputeShader, VkAccessFlags2.ShaderSampledRead,
                // The backing image is D32_SFLOAT_S8_UINT (both depth and stencil aspects).
                // Without separateDepthStencilLayouts, a whole-image layout transition must
                // include both aspect bits in subresourceRange.aspectMask or it's a spec
                // violation (VUID-VkImageMemoryBarrier2-image-03320) -- caught via
                // PS2_VK_VALIDATION=1 while chasing a silent native crash a few seconds into
                // any run with real depth-target activity (The Punisher boot, post vsync fix).
                VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil);
        }

        // Depth targets are resident GPU copies of GS local-memory Z pages just like
        // color targets are resident framebuffer pages. Resolve only the Z rectangle
        // written since the last local-memory read. Fixed-function depth remains the
        // fast path; this conversion is paid only on a real GS-memory dependency.
        private void ResolveDepthTargetToVram(VkDepthTarget t, bool manageVramBarrier = true)
        {
            if (t == null || !t.Initialized || !t.DrawnSinceResolve)
                return;
            if (pendingClutLoadCount != 0)
            {
                (uint wFirst, uint wCount) = ResolveRectPageSpan(t.BaseBytes, t.Fbw, t.Psm, t.ResolveY0, t.ResolveY1, t.Height);
                ExecutePendingClutLoadsBeforeWrite(wFirst, wCount);
            }

            UpdateTargetIfDirty(t);
            t.Age = 0;
            if (t.ResolveRegions.Count == 0)
            {
                t.DrawnSinceResolve = false;
                return;
            }

            EndRenderingIfOpen();
            BarrierDepthForSampling(t);
            if (manageVramBarrier)
                VramWritersToComputeBarrier();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            VkDescriptorSet set = GetOrCreateResolveSet(t.DepthReadView, ref t.ResolveSet);
            api.vkCmdBindPipeline(cmd, VkPipelineBindPoint.Compute, depthResolvePipeline);
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Compute, resolvePipelineLayout, 0, 1, &set, 0, null);
            uint pitch = Math.Max(64u, t.Fbw);
            bool dispatched = false;
            int barrierFrom = 0;
            for (int i = 0; i < t.ResolveRegions.Count; i++)
            {
                ResolveRegion rect = t.ResolveRegions[i];
                int rx0 = Math.Clamp(rect.X0, 0, t.Width);
                int ry0 = Math.Clamp(rect.Y0, 0, t.Height);
                int rx1 = Math.Clamp(rect.X1, rx0, t.Width);
                int ry1 = Math.Clamp(rect.Y1, ry0, t.Height);
                uint w = (uint)(rx1 - rx0);
                uint h = (uint)(ry1 - ry0);
                if (w == 0 || h == 0)
                    continue;

                if (dispatched && ResolveNeedsBarrier(t.ResolveRegions, ref barrierFrom, i, t.Psm))
                    device.GlobalMemoryBarrier();
                var push = new ResolvePush
                {
                    BaseBytes = t.BaseBytes, WidthPixels = pitch, Psm = t.Psm,
                    X = (uint)rx0, Y = (uint)ry0, Width = w, Height = h,
                    Scale = VkSurfaceCache.RenderScale, Channels = 15
                };
                api.vkCmdPushConstants(cmd, resolvePipelineLayout, VkShaderStageFlags.Compute,
                    0, (uint)sizeof(ResolvePush), &push);
                VkGsDevice.CmdDispatchCount++;
                vramOtherOps++;
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatResolve); // DIAG
                api.vkCmdDispatch(cmd, (w + 7) / 8, (h + 7) / 8, 1);
                dispatched = true;
                MarkVramRectChanged(t.BaseBytes, pitch, t.Psm, rx0, ry0, (int)w, (int)h);
            }
            if (manageVramBarrier && dispatched)
                vramComputeWritesPendingFragment = true;
            t.ResolveRegions.Clear();
            t.DrawnSinceResolve = false;
        }

        // Resolve dirty resident targets which overlap a linear local-memory range.
        // CLUT loads use this form because their source walk may be CSM/TEXCLUT-driven
        // rather than a conventional rectangular texture footprint. Two scans avoid
        // allocating List<T> in this hot coherence path while retaining one VRAM
        // compute barrier pair around the complete resolve batch.
        // The GS pages a resolve writes: the rows of the rectangle drawn since the last one
        // (a resolve writes that rectangle only). A source outside them needs no resolve,
        // however far the target's extent reaches.
        private static (uint First, uint Count) ResolveRectPageSpan(uint baseBytes, uint fbw, uint psm,
            int resolveY0, int resolveY1, int height)
        {
            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, Math.Max(64u, fbw) / pageW);
            int y0 = Math.Clamp(resolveY0, 0, Math.Max(0, height - 1));
            int y1 = Math.Clamp(resolveY1, y0 + 1, Math.Max(y0 + 1, height));
            uint row0 = (uint)y0 / pageH, row1 = (uint)(y1 - 1) / pageH;
            // One page row more: a rectangle wider than the pitch spills into the next.
            return ((((baseBytes >> 13) + row0 * pagesPerRow) & 511u), (row1 - row0 + 2u) * pagesPerRow);
        }

        private void ResolveTargetsOverlapping(uint baseBytes, uint sizeBytes)
        {
            uint firstPage = (baseBytes >> 13) & 511u;
            uint pageOffset = baseBytes & 8191u;
            uint pageCount = Math.Max(1u,
                (pageOffset + Math.Max(1u, sizeBytes) + 8191u) >> 13);

            CollectSurfaceCandidatesPages(firstPage, pageCount);

            bool any = false;
            for (int i = 0; i < colorTargetCandidateScratch.Count; i++)
            {
                VkColorTarget t = colorTargetCandidateScratch[i];
                if (!t.Initialized || !t.DrawnSinceResolve)
                    continue;
                (uint tFirst, uint tCount) = ResolveRectPageSpan(t.BaseBytes, t.Fbw, t.Psm, t.ResolveY0, t.ResolveY1, t.Height);
                if (PageSpansIntersect(firstPage, pageCount, tFirst, tCount))
                {
                    any = true;
                    break;
                }
            }
            if (!any)
            {
                for (int i = 0; i < depthTargetCandidateScratch.Count; i++)
                {
                    VkDepthTarget t = depthTargetCandidateScratch[i];
                    if (!t.Initialized || !t.DrawnSinceResolve)
                        continue;
                    (uint tFirst, uint tCount) = ResolveRectPageSpan(t.BaseBytes, t.Fbw, t.Psm, t.ResolveY0, t.ResolveY1, t.Height);
                    if (PageSpansIntersect(firstPage, pageCount, tFirst, tCount))
                    {
                        any = true;
                        break;
                    }
                }
            }
            if (!any)
                return;

            EndRenderingIfOpen();
            VramWritersToComputeBarrier();

            for (int i = 0; i < colorTargetCandidateScratch.Count; i++)
            {
                VkColorTarget t = colorTargetCandidateScratch[i];
                if (!t.Initialized || !t.DrawnSinceResolve)
                    continue;
                (uint tFirst, uint tCount) = ResolveRectPageSpan(t.BaseBytes, t.Fbw, t.Psm, t.ResolveY0, t.ResolveY1, t.Height);
                if (PageSpansIntersect(firstPage, pageCount, tFirst, tCount))
                    ResolveTargetToVram(t, manageVramBarrier: false);
            }

            for (int i = 0; i < depthTargetCandidateScratch.Count; i++)
            {
                VkDepthTarget t = depthTargetCandidateScratch[i];
                if (!t.Initialized || !t.DrawnSinceResolve)
                    continue;
                (uint tFirst, uint tCount) = ResolveRectPageSpan(t.BaseBytes, t.Fbw, t.Psm, t.ResolveY0, t.ResolveY1, t.Height);
                if (PageSpansIntersect(firstPage, pageCount, tFirst, tCount))
                    ResolveDepthTargetToVram(t, manageVramBarrier: false);
            }

            vramComputeWritesPendingFragment = true;
        }

        // Rectangular GS source coherence. This uses the source's own PSM/TBW page walk
        // instead of pretending a swizzled texture is a contiguous byte interval. It is
        // shared by texture decode, mip/raw reads, shuffle reads, and local-to-local copy.
        // DIAG: PX86_PS2_STALEREAD=1 -- report GS-memory reads (decode, CLUT load, import)
        // whose pages hold unresolved GPU draws of another target: the read sees older
        // bytes than the GPU holds.
        private static readonly bool StaleReadCheck = Environment.GetEnvironmentVariable("PX86_PS2_STALEREAD") == "1"; // DIAG
        private static readonly bool NoBindSelfSkip = Environment.GetEnvironmentVariable("PX86_PS2_NO_BINDSELFSKIP") == "1"; // DIAG
        private int staleReadLogLeft = 80; // DIAG
        private readonly HashSet<long> staleReadSeen = new(); // DIAG
        private void CheckStaleVramRead(uint baseBytes, uint pitch, uint psm, int x, int y, int w, int h,
            object except, [CallerLineNumber] int callerLine = 0) // DIAG
        {
            if (!StaleReadCheck || w <= 0 || h <= 0 || x < 0 || y < 0)
                return;
            pitch = Math.Max(64u, pitch);
            foreach (VkColorTarget t in surfaces.ColorTargets)
            {
                if (!t.Initialized || !t.DrawnSinceResolve || ReferenceEquals(t, except) || !HasSharedBits(psm, t.Psm))
                    continue;
                if (StaleHit(baseBytes, pitch, psm, x, y, w, h, t.BaseBytes, t.Fbw, t.Psm, t.ResolveRegions, out ResolveRegion r))
                {
                    LogStale(callerLine, baseBytes, pitch, psm, x, y, w, h, "C", t.BaseBytes, t.Fbw, t.Psm, r, ReferenceEquals(t, boundColor));
                    return;
                }
            }
            foreach (VkDepthTarget t in surfaces.DepthTargets)
            {
                if (!t.Initialized || !t.DrawnSinceResolve || ReferenceEquals(t, except) || !HasSharedBits(psm, t.Psm))
                    continue;
                if (StaleHit(baseBytes, pitch, psm, x, y, w, h, t.BaseBytes, t.Fbw, t.Psm, t.ResolveRegions, out ResolveRegion r))
                {
                    LogStale(callerLine, baseBytes, pitch, psm, x, y, w, h, "Z", t.BaseBytes, t.Fbw, t.Psm, r, ReferenceEquals(t, boundDepth));
                    return;
                }
            }
        }

        private bool StaleHit(uint baseBytes, uint pitch, uint psm, int x, int y, int w, int h,
            uint tBase, uint tFbw, uint tPsm, List<ResolveRegion> regions, out ResolveRegion hit) // DIAG
        {
            uint tPitch = Math.Max(64u, tFbw);
            foreach (ResolveRegion r in regions)
            {
                if (r.X1 <= r.X0 || r.Y1 <= r.Y0) continue;
                if (WriteRectPagesIntersectSurface(tBase, tPitch, tPsm, r.X0, r.Y0, r.X1 - r.X0, r.Y1 - r.Y0,
                        baseBytes, pitch, psm, (uint)(y + h)) &&
                    WriteRectPagesIntersectSurface(baseBytes, pitch, psm, x, y, w, h,
                        tBase, tPitch, tPsm, (uint)r.Y1))
                {
                    hit = r;
                    return true;
                }
            }
            hit = default;
            return false;
        }

        private void LogStale(int callerLine, uint baseBytes, uint pitch, uint psm, int x, int y, int w, int h,
            string kind, uint tBase, uint tFbw, uint tPsm, ResolveRegion r, bool bound) // DIAG
        {
            Diagnostics.StaleVramReads++;
            if (staleReadLogLeft <= 0 || !staleReadSeen.Add(((long)callerLine << 48) ^ ((long)baseBytes << 24) ^ tBase))
                return;
            staleReadLogLeft--;
            PX86.ConsoleOutput.PrintLine(ConsoleColor.Gray,
                $"[STALE] vb {Diagnostics.Headless.VBlankNow} line {callerLine} read 0x{baseBytes:X6} w {pitch} psm {psm:X2} ({x},{y}) {w}x{h} <- {kind} 0x{tBase:X6} fbw {tFbw} psm {tPsm:X2} region ({r.X0},{r.Y0})-({r.X1},{r.Y1}) ch {r.Channels:X} bound {(bound ? 1 : 0)}");
        }

        private bool ResolveTargetsOverlappingRect(uint baseBytes, uint widthPixels, uint psm,
            int x, int y, int width, int height, bool preserveAllocatedTargets = false,
            [CallerLineNumber] int callerLine = 0, VkColorTarget exceptColor = null, VkDepthTarget exceptDepth = null)
        {
            if (width <= 0 || height <= 0)
                return false;

            CollectSurfaceCandidates(baseBytes, widthPixels, psm, y + height);

            bool any = false;
            for (int i = 0; i < colorTargetCandidateScratch.Count; i++)
            {
                VkColorTarget t = colorTargetCandidateScratch[i];
                if (t.Initialized && t.DrawnSinceResolve && !ReferenceEquals(t, exceptColor) &&
                    WriteRectPagesIntersectSurface(baseBytes, widthPixels, psm, x, y, width, height,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                        (uint)(preserveAllocatedTargets ? t.Height :
                            Math.Clamp(Math.Max(t.MaxDrawnY, t.DisplayHeight), 1, t.Height))))
                {
                    any = true;
                    break;
                }
            }
            if (!any)
            {
                for (int i = 0; i < depthTargetCandidateScratch.Count; i++)
                {
                    VkDepthTarget t = depthTargetCandidateScratch[i];
                    if (t.Initialized && t.DrawnSinceResolve && !ReferenceEquals(t, exceptDepth) &&
                        WriteRectPagesIntersectSurface(baseBytes, widthPixels, psm, x, y, width, height,
                            t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                            (uint)(preserveAllocatedTargets ? t.Height :
                                Math.Clamp(Math.Max(t.MaxDrawnY, 1), 1, t.Height))))
                    {
                        any = true;
                        break;
                    }
                }
            }
            if (!any)
                return false;

            EndRenderingIfOpen(callerLine);
            VramWritersToComputeBarrier();

            for (int i = 0; i < colorTargetCandidateScratch.Count; i++)
            {
                VkColorTarget t = colorTargetCandidateScratch[i];
                if (t.Initialized && t.DrawnSinceResolve && !ReferenceEquals(t, exceptColor) &&
                    WriteRectPagesIntersectSurface(baseBytes, widthPixels, psm, x, y, width, height,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                        (uint)(preserveAllocatedTargets ? t.Height :
                            Math.Clamp(Math.Max(t.MaxDrawnY, t.DisplayHeight), 1, t.Height))))
                    ResolveTargetToVram(t, manageVramBarrier: false);
            }

            for (int i = 0; i < depthTargetCandidateScratch.Count; i++)
            {
                VkDepthTarget t = depthTargetCandidateScratch[i];
                if (t.Initialized && t.DrawnSinceResolve && !ReferenceEquals(t, exceptDepth) &&
                    WriteRectPagesIntersectSurface(baseBytes, widthPixels, psm, x, y, width, height,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                        (uint)(preserveAllocatedTargets ? t.Height :
                            Math.Clamp(Math.Max(t.MaxDrawnY, 1), 1, t.Height))))
                    ResolveDepthTargetToVram(t, manageVramBarrier: false);
            }

            vramComputeWritesPendingFragment = true;
            return true;
        }

        internal static bool DrawCanWriteColor(in VkDrawConfig cfg)
        {
            uint storageMask = cfg.FrameColorFormat switch
            {
                GSPsm.PSMCT16 or GSPsm.PSMCT16S => 0xFFFFu,
                GSPsm.PSMCT24 => 0xFFFFFFu,
                _ => uint.MaxValue
            };
            if ((cfg.EffectiveFbMask & storageMask) == storageMask)
                return false;
            return !cfg.AlphaTestEnabled || cfg.AlphaTest != 0u ||
                cfg.AlphaFail == 1u || cfg.AlphaFail == 3u;
        }

        private bool HasDrawAlias(uint baseBytes, uint pitch, uint psm, int x, int y, int w, int h,
            VkColorTarget colorWriter, VkDepthTarget depthWriter)
        {
            CollectSurfaceCandidatesRect(baseBytes, pitch, psm, x, y, w, h);
            foreach (VkColorTarget t in colorTargetCandidateScratch)
                if (!ReferenceEquals(t, colorWriter) && HasSharedBits(psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(baseBytes, pitch, psm, x, y, w, h,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, (uint)t.Height))
                    return true;
            foreach (VkDepthTarget t in depthTargetCandidateScratch)
                if (!ReferenceEquals(t, depthWriter) && HasSharedBits(psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(baseBytes, pitch, psm, x, y, w, h,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, (uint)t.Height))
                    return true;
            return false;
        }

        private void PreserveDrawAliases(uint baseBytes, uint pitch, uint psm, int x, int y, int w, int h,
            VkColorTarget colorWriter, VkDepthTarget depthWriter)
        {
            CollectSurfaceCandidatesRect(baseBytes, pitch, psm, x, y, w, h);
            foreach (VkColorTarget t in colorTargetCandidateScratch)
                if (!ReferenceEquals(t, colorWriter) && HasSharedBits(psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(baseBytes, pitch, psm, x, y, w, h,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, (uint)t.Height))
                    ResolveTargetToVram(t);
            foreach (VkDepthTarget t in depthTargetCandidateScratch)
                if (!ReferenceEquals(t, depthWriter) && HasSharedBits(psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(baseBytes, pitch, psm, x, y, w, h,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, (uint)t.Height))
                    ResolveDepthTargetToVram(t);
        }

        // Whether any other surface shares a GS page with the bound color / depth target.
        // A draw lies inside its targets, so with no page shared there is nothing it can
        // alias and both exact candidate walks are skipped. Recomputed only when the
        // bound pair or the surface page index changes.
        private ulong drawAliasCacheGeneration = ulong.MaxValue;
        private VkColorTarget drawAliasCacheColor;
        private VkDepthTarget drawAliasCacheDepth;
        private bool drawAliasColorShared, drawAliasDepthShared;

        private void RefreshDrawAliasCache()
        {
            EnsureSurfacePageIndex();
            if (drawAliasCacheGeneration == indexedSurfaceGeneration &&
                ReferenceEquals(drawAliasCacheColor, boundColor) && ReferenceEquals(drawAliasCacheDepth, boundDepth))
                return;
            drawAliasCacheGeneration = indexedSurfaceGeneration;
            drawAliasCacheColor = boundColor;
            drawAliasCacheDepth = boundDepth;
            drawAliasColorShared = SurfacePagesShared(boundColor.BaseBytes, boundColor.Fbw, boundColor.Psm,
                boundColor.Height, boundColor, null);
            drawAliasDepthShared = SurfacePagesShared(boundDepth.BaseBytes, boundDepth.Fbw, boundDepth.Psm,
                boundDepth.Height, null, boundDepth);
        }

        // Any color/depth surface other than the excluded ones subscribed to a page of
        // this surface (one extra page row: a draw wider than the pitch spills into it).
        private bool SurfacePagesShared(uint baseBytes, uint fbw, uint psm, int height,
            VkColorTarget exceptColor, VkDepthTarget exceptDepth)
        {
            uint pitch = Math.Max(64u, fbw);
            (uint pageW, uint pageH) = PagePixelDims(psm);
            uint pagesPerRow = Math.Max(1u, pitch / pageW);
            (uint first, uint count) = PageSpan(baseBytes, pitch, psm, (uint)Math.Max(1, height));
            count = Math.Min(512u, count + pagesPerRow);
            for (uint i = 0; i < count; i++)
            {
                int page = (int)((first + i) & 511u);
                List<VkColorTarget> colors = colorTargetPageUsers[page];
                for (int j = 0; j < colors.Count; j++)
                    if (!ReferenceEquals(colors[j], exceptColor))
                        return true;
                List<VkDepthTarget> depths = depthTargetPageUsers[page];
                for (int j = 0; j < depths.Count; j++)
                    if (!ReferenceEquals(depths[j], exceptDepth))
                        return true;
            }
            return false;
        }

        private void PublishDrawAliases(bool wroteColor, bool wroteDepth, int x, int y, int w, int h,
            bool colorAlphaLaneOnly, bool colorWriteRgb, bool colorWriteAlpha, byte gpuChannels)
        {
            VkColorTarget color = boundColor;
            VkDepthTarget depth = boundDepth;
            RefreshDrawAliasCache();
            uint colorPitch = Math.Max(64u, color.Fbw);
            uint depthPitch = Math.Max(64u, depth.Fbw);
            bool colorAlias = wroteColor && drawAliasColorShared &&
                HasDrawAlias(color.BaseBytes, colorPitch, color.Psm, x, y, w, h, color, null);
            bool depthAlias = wroteDepth && drawAliasDepthShared &&
                HasDrawAlias(depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h, null, depth);
            if (!colorAlias && !depthAlias)
                return;

            // The draw writes color and depth over this same rectangle only, so the two
            // writes alias when their pages meet within rows [0, y + h) -- never because of
            // an attachment's allocation margin. A depth view grown by an inclusive
            // 640/448 scissor (641x449) reaches one page row into the color buffer right
            // after it; testing against its allocated height retired the bound color
            // target on every Z-writing draw (~900 recreations a second).
            uint writtenRows = (uint)Math.Max(1, y + h);
            bool simultaneousAlias = wroteColor && wroteDepth &&
                (WriteRectPagesIntersectSurface(color.BaseBytes, colorPitch, color.Psm, x, y, w, h,
                    depth.BaseBytes, depthPitch, depth.Psm, writtenRows) ||
                 WriteRectPagesIntersectSurface(depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h,
                    color.BaseBytes, colorPitch, color.Psm, writtenRows));
            if (!simultaneousAlias)
            {
                DeferDrawAliases(wroteColor, wroteDepth, x, y, w, h,
                    colorWriteRgb, colorWriteAlpha, gpuChannels);
                hasTextureSourceCache = false;
                return;
            }

            // Preserve older alias contents outside this draw, then publish the newest
            // attachments. All invalidated views can subsequently rebuild from VRAM.
            // Either write may invalidate the other attachment, even when only the
            // depth rectangle overlaps color (a split color/depth framebuffer clear).
            PreserveDrawAliases(color.BaseBytes, colorPitch, color.Psm, x, y, w, h, color, depth);
            PreserveDrawAliases(depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h, color, depth);
            ResolveTargetToVram(color);
            ResolveDepthTargetToVram(depth);
            // Neither attachment re-imports its own write: each was just resolved, so the
            // import would copy back what it holds (and a whole-view write retired it).
            // The color write reaches the depth view only through bits that view keeps:
            // an alpha-byte write (8H lane) leaves a 24-bit Z buffer untouched.
            bool colorReachesDepth = HasSharedBits(colorAlphaLaneOnly ? GSPsm.PSMT8H : color.Psm, depth.Psm);
            InvalidateVideoMem(color.BaseBytes, colorPitch, color.Psm, x, y, w, h,
                skipExactColorTarget: true, skipDepth: colorReachesDepth ? null : depth);
            InvalidateVideoMem(depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h, skipDepth: depth);
            hasTextureSourceCache = false;
        }

        private readonly List<VkColorTarget> drawAliasColors = new(128);
        private readonly List<VkDepthTarget> drawAliasDepths = new(128);
        private bool mayHaveDeferredAliasWrites;

        private bool ResolveDeferredWritersBeforeWrite(uint baseBytes, uint pitch, uint psm,
            int x, int y, int width, int height)
        {
            // A transfer is newer than every draw a resident target has not written back yet.
            // Those draws reach GS memory first; otherwise the target keeps them as pending,
            // and its next resolve (a readback, a texture read, a copy source) writes the
            // older pixels over the transfer -- a buffer backed up at 0x240000 came
            // back as the depth buffer drawn before it. Targets with nothing pending are
            // skipped inside, so this costs a resolve only when one is actually owed.
            // InvalidateVideoMem tests the allocation, not just the drawn rows, and
            // may retire the whole view for an incompatible write into its margin.
            // Preserve pending pixels before that retirement, even when the write
            // itself does not intersect them. The resolve still copies only its
            // existing Resolve rectangle; texture reads retain the narrower test.
            return ResolveTargetsOverlappingRect(baseBytes, pitch, psm, x, y, width, height,
                preserveAllocatedTargets: true);
        }

        private void CollectDrawAliases(uint baseBytes, uint pitch, uint psm, int x, int y, int w, int h,
            VkColorTarget colorWriter, VkDepthTarget depthWriter)
        {
            CollectSurfaceCandidatesRect(baseBytes, pitch, psm, x, y, w, h);
            foreach (VkColorTarget t in colorTargetCandidateScratch)
            {
                if (ReferenceEquals(t, colorWriter) || !t.Initialized || !HasSharedBits(psm, t.Psm))
                    continue;
                // The allocated image can be much taller than the GS region drawn into it.
                // A small effect buffer at another GS address must not invalidate this
                // resident image merely because its unused allocation pages overlap.
                // Use the same drawn/display footprint as deferred writer resolution.
                uint targetRows = (uint)Math.Clamp(Math.Max(Math.Max(t.MaxDrawnY, t.DisplayHeight), t.HasValid ? t.ValidY1 : 0), 1, t.Height);
                if (WriteRectPagesIntersectSurface(baseBytes, pitch, psm, x, y, w, h,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, targetRows) &&
                    !drawAliasColors.Contains(t))
                    drawAliasColors.Add(t);
            }
            foreach (VkDepthTarget t in depthTargetCandidateScratch)
                if (!ReferenceEquals(t, depthWriter) && t.Initialized && HasSharedBits(psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(baseBytes, pitch, psm, x, y, w, h,
                        t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, (uint)t.Height) && !drawAliasDepths.Contains(t))
                    drawAliasDepths.Add(t);
        }

        private static readonly bool NoAliasSkip = Environment.GetEnvironmentVariable("PX86_PS2_NO_ALIASSKIP") == "1"; // DIAG

        // The identity of one writer's contribution to an alias view (AliasSkipState).
        private static ulong AliasSkipKey(uint kind, uint baseBytes, uint pitch, uint psm, bool rgb, bool alpha,
            byte gpuChannels, byte importChannels) =>
            baseBytes | ((ulong)(pitch & 0xFFFFu) << 22) | ((ulong)(psm & 0x3Fu) << 38) | ((ulong)kind << 44) |
            ((rgb ? 1UL : 0UL) << 45) | ((alpha ? 1UL : 0UL) << 46) | ((ulong)gpuChannels << 47) | ((ulong)importChannels << 55);

        private void DeferDrawAliases(bool wroteColor, bool wroteDepth, int x, int y, int w, int h,
            bool colorWriteRgb, bool colorWriteAlpha, byte gpuChannels)
        {
            drawAliasColors.Clear();
            drawAliasDepths.Clear();
            VkColorTarget color = wroteColor ? boundColor : null;
            VkDepthTarget depth = wroteDepth ? boundDepth : null;
            if (color != null)
                CollectDrawAliases(color.BaseBytes, Math.Max(64u, color.Fbw), color.Psm, x, y, w, h, color, depth);
            if (depth != null)
                CollectDrawAliases(depth.BaseBytes, Math.Max(64u, depth.Fbw), depth.Psm, x, y, w, h, color, depth);
            mayHaveDeferredAliasWrites |= drawAliasColors.Count != 0 || drawAliasDepths.Count != 0;
            // Preserve older alias pixels before deferring the newer writer. Already
            // deferred views cannot contain independent newer draws.
            uint colorPitch = color != null ? Math.Max(64u, color.Fbw) : 0u;
            uint depthPitch = depth != null ? Math.Max(64u, depth.Fbw) : 0u;
            foreach (VkColorTarget t in drawAliasColors)
            {
                if (!t.AliasPending) ResolveTargetToVram(t);
                t.AliasPending = true;
                // Only the blocks this draw reaches go stale in t: other surfaces' draws
                // into GS pages t also covers (an effect buffer inside a display buffer's
                // allocation) leave the rest of t -- drawn at the internal resolution --
                // exactly as it is. Re-reading the whole of t from GS memory replaced
                // every pixel of it with native ones.
                uint tPitch = Math.Max(64u, t.Fbw);
                uint targetRows = (uint)Math.Clamp(Math.Max(Math.Max(t.MaxDrawnY, t.DisplayHeight), t.HasValid ? t.ValidY1 : 0), 1, t.Height);
                // A 16-bit view of a 32-bit write: every byte of a 32-bit pixel lands in a
                // 16-bit pixel's colour, and the G and A bytes (the high byte of each
                // halfword) carry its alpha bit. A G-only write (God of War II's shadow
                // mask, later shuffled into alpha through CT16 copies) must re-read the
                // 16-bit view's alpha too, or the mask never reaches it.
                // The draw's own channel mask (gpuChannels) means nothing in that view.
                bool rgb16 = colorWriteRgb, alpha16 = colorWriteAlpha;
                byte aliasGpuChannels = gpuChannels;
                if (color != null && (t.Psm == GSPsm.PSMCT16 || t.Psm == GSPsm.PSMCT16S) &&
                    (color.Psm == GSPsm.PSMCT32 || color.Psm == GSPsm.PSMCT24) && !NoCt16AliasAlpha)
                {
                    rgb16 = alpha16 = colorWriteRgb || colorWriteAlpha;
                    aliasGpuChannels = 0;
                }
                if (!t.AliasWhole && color != null && HasSharedBits(color.Psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(color.BaseBytes, colorPitch, color.Psm, x, y, w, h,
                        t.BaseBytes, tPitch, t.Psm, targetRows))
                {
                    byte importCh = (t.Psm == GSPsm.PSMCT32 || t.Psm == GSPsm.PSMCT24) ? aliasImportChannels16 : (byte)0;
                    ulong key = AliasSkipKey(0, color.BaseBytes, colorPitch, color.Psm, rgb16, alpha16, aliasGpuChannels, importCh);
                    int before = t.DirtyVersion;
                    if (NoAliasSkip || !t.AliasSkip.Covers(before, key, color, x, y, x + w, y + h))
                    {
                        if (!AddTranslatedDirtyBlocks(t, color.BaseBytes, colorPitch, color.Psm, x, y, w, h,
                                rgb16, alpha16, gpuDraw: true,
                                gpuChannels: aliasGpuChannels, gpuSource: color) &&
                            !AddTouchedPagesDirty(t, color.BaseBytes, colorPitch, color.Psm, x, y, w, h,
                                rgb16, alpha16, gpuDraw: true,
                                gpuChannels: aliasGpuChannels, gpuSource: color,
                                importChannels: importCh))
                            t.AliasWhole = true;
                        else
                            t.AliasSkip.Record(before, t.DirtyVersion, key, color, x, y, x + w, y + h);
                    }
                    else
                        Diagnostics.AliasMarksSkipped++; // DIAG
                }
                if (!t.AliasWhole && depth != null && HasSharedBits(depth.Psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h,
                        t.BaseBytes, tPitch, t.Psm, targetRows))
                {
                    ulong key = AliasSkipKey(1, depth.BaseBytes, depthPitch, depth.Psm, true, true, 0, 0);
                    int before = t.DirtyVersion;
                    if (NoAliasSkip || !t.AliasSkip.Covers(before, key, null, x, y, x + w, y + h))
                    {
                        if (!AddTranslatedDirtyBlocks(t, depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h) &&
                            !AddTouchedPagesDirty(t, depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h))
                            t.AliasWhole = true;
                        else
                            t.AliasSkip.Record(before, t.DirtyVersion, key, null, x, y, x + w, y + h);
                    }
                    else
                        Diagnostics.AliasMarksSkipped++; // DIAG
                }
                // A large group of aliases is cheaper to reconcile as a single
                // full view than to keep accumulating unbounded dirty rectangles.
                if (t.Dirty.Count > 1024)
                    t.AliasWhole = true;
                Diagnostics.TargetEvent(3, t.BaseBytes, x, y, x + w, y + h, (int)(color != null ? color.BaseBytes : depth.BaseBytes), (int)(color != null ? color.Psm : depth.Psm), 0); // DIAG
            }
            foreach (VkDepthTarget t in drawAliasDepths)
            {
                if (!t.AliasPending) ResolveDepthTargetToVram(t);
                t.AliasPending = true;
                // A color write over part of a resident Z target only replaces the
                // GS blocks reached by that write. Translating those blocks preserves
                // untouched high-resolution depth pixels instead of importing the
                // entire Z attachment from native-resolution GS memory.
                uint tPitch = Math.Max(64u, t.Fbw);
                if (!t.AliasWhole && color != null && HasSharedBits(color.Psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(color.BaseBytes, colorPitch, color.Psm, x, y, w, h,
                        t.BaseBytes, tPitch, t.Psm, (uint)t.Height))
                {
                    ulong key = AliasSkipKey(0, color.BaseBytes, colorPitch, color.Psm, true, true, 0, 0);
                    int before = t.DirtyVersion;
                    if (NoAliasSkip || !t.AliasSkip.Covers(before, key, null, x, y, x + w, y + h))
                    {
                        if (!AddTranslatedDirtyBlocks(t, color.BaseBytes, colorPitch, color.Psm, x, y, w, h) &&
                            !AddTouchedPagesDirty(t, color.BaseBytes, colorPitch, color.Psm, x, y, w, h))
                            t.AliasWhole = true;
                        else
                            t.AliasSkip.Record(before, t.DirtyVersion, key, null, x, y, x + w, y + h);
                    }
                    else
                        Diagnostics.AliasMarksSkipped++; // DIAG
                }
                if (!t.AliasWhole && depth != null && HasSharedBits(depth.Psm, t.Psm) &&
                    WriteRectPagesIntersectSurface(depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h,
                        t.BaseBytes, tPitch, t.Psm, (uint)t.Height))
                {
                    ulong key = AliasSkipKey(1, depth.BaseBytes, depthPitch, depth.Psm, true, true, 0, 0);
                    int before = t.DirtyVersion;
                    if (NoAliasSkip || !t.AliasSkip.Covers(before, key, null, x, y, x + w, y + h))
                    {
                        if (!AddTranslatedDirtyBlocks(t, depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h) &&
                            !AddTouchedPagesDirty(t, depth.BaseBytes, depthPitch, depth.Psm, x, y, w, h))
                            t.AliasWhole = true;
                        else
                            t.AliasSkip.Record(before, t.DirtyVersion, key, null, x, y, x + w, y + h);
                    }
                    else
                        Diagnostics.AliasMarksSkipped++; // DIAG
                }
                // A large group of aliases is cheaper to reconcile as a single
                // full view than to keep accumulating unbounded dirty rectangles.
                if (t.Dirty.Count > 1024)
                    t.AliasWhole = true;
            }
        }

        // Deferred-alias reconciliation can run from UpdateTargetIfDirty() while a caller
        // is already iterating colorTargetCandidateScratch/depthTargetCandidateScratch.
        // Do NOT route this through ResolveTargetsOverlappingRect(): that routine calls
        // CollectSurfaceCandidates(), which clears/repopulates those shared scratch lists
        // and invalidates the outer enumeration (and, with index loops, silently changes
        // the candidate set mid-scan). Walk the stable page-user index directly instead.
        private void ResolveDeferredAliasWriters(uint baseBytes, uint pitch, uint psm, int width, int height,
            int callerLine = 0)
        {
            if (width <= 0 || height <= 0)
                return;

            EnsureSurfacePageIndex();

            uint sourcePitch = Math.Max(64u, pitch);
            (uint firstPage, uint pageCount) = PageSpan(baseBytes, sourcePitch, psm, (uint)height);
            pageCount = Math.Min(512u, Math.Max(1u, pageCount));

            bool any = false;
            for (uint pageOffset = 0; pageOffset < pageCount && !any; pageOffset++)
            {
                int page = (int)((firstPage + pageOffset) & 511u);
                List<VkColorTarget> colorUsers = colorTargetPageUsers[page];
                for (int i = 0; i < colorUsers.Count; i++)
                {
                    VkColorTarget t = colorUsers[i];
                    if (t.Initialized && t.DrawnSinceResolve &&
                        WriteRectPagesIntersectSurface(baseBytes, sourcePitch, psm, 0, 0, width, height,
                            t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                            (uint)Math.Clamp(Math.Max(Math.Max(t.MaxDrawnY, t.DisplayHeight), t.HasValid ? t.ValidY1 : 0), 1, t.Height)))
                    {
                        any = true;
                        break;
                    }
                }

                if (any)
                    break;

                List<VkDepthTarget> depthUsers = depthTargetPageUsers[page];
                for (int i = 0; i < depthUsers.Count; i++)
                {
                    VkDepthTarget t = depthUsers[i];
                    if (t.Initialized && t.DrawnSinceResolve &&
                        WriteRectPagesIntersectSurface(baseBytes, sourcePitch, psm, 0, 0, width, height,
                            t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                            (uint)Math.Clamp(Math.Max(t.MaxDrawnY, 1), 1, t.Height)))
                    {
                        any = true;
                        break;
                    }
                }
            }

            if (!any)
                return;

            // Ctrl+F10 attributes this break to the UpdateTargetIfDirty call that owed it.
            EndRenderingIfOpen(callerLine);
            VramWritersToComputeBarrier();

            // A target can appear in more than one page-user list. The first resolve
            // clears DrawnSinceResolve, so later appearances are naturally skipped
            // without a HashSet, allocation, or another shared scratch collection.
            for (uint pageOffset = 0; pageOffset < pageCount; pageOffset++)
            {
                int page = (int)((firstPage + pageOffset) & 511u);
                List<VkColorTarget> colorUsers = colorTargetPageUsers[page];
                for (int i = 0; i < colorUsers.Count; i++)
                {
                    VkColorTarget t = colorUsers[i];
                    if (t.Initialized && t.DrawnSinceResolve &&
                        WriteRectPagesIntersectSurface(baseBytes, sourcePitch, psm, 0, 0, width, height,
                            t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                            (uint)Math.Clamp(Math.Max(Math.Max(t.MaxDrawnY, t.DisplayHeight), t.HasValid ? t.ValidY1 : 0), 1, t.Height)))
                    {
                        ResolveTargetToVram(t, manageVramBarrier: false);
                    }
                }

                List<VkDepthTarget> depthUsers = depthTargetPageUsers[page];
                for (int i = 0; i < depthUsers.Count; i++)
                {
                    VkDepthTarget t = depthUsers[i];
                    if (t.Initialized && t.DrawnSinceResolve &&
                        WriteRectPagesIntersectSurface(baseBytes, sourcePitch, psm, 0, 0, width, height,
                            t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm,
                            (uint)Math.Clamp(Math.Max(t.MaxDrawnY, 1), 1, t.Height)))
                    {
                        ResolveDepthTargetToVram(t, manageVramBarrier: false);
                    }
                }
            }

            vramComputeWritesPendingFragment = true;
        }

        private DirtyRect ResolveDeferredAlias(uint baseBytes, uint pitch, uint psm, int width, int height,
            int callerLine = 0)
        {
            ResolveDeferredAliasWriters(baseBytes, pitch, psm, width, height, callerLine);
            return new DirtyRect
            {
                X1 = width, Y1 = height, SrcBaseBytes = baseBytes,
                SrcWidthPixels = Math.Max(64u, pitch), SrcPsm = psm, Rgb = true, Alpha = true
            };
        }

        // Transfers invalidate physical GS memory. Equal XY coordinates identify
        // the same pixels only when both views share base, pitch and layout.
        private void InvalidateVideoMem(uint baseBytes, uint widthPixels, uint psm, int x, int y, int w, int h, bool skipExactColorTarget = false,
            VkDepthTarget skipDepth = null,
            [System.Runtime.CompilerServices.CallerLineNumber] int callerLine = 0)
        {
            // Transfers can update image-only output without issuing a GS draw.
            if (w > 0 && h > 0)
                Interlocked.Increment(ref renderedOutputGeneration);
            CollectSurfaceCandidates(baseBytes, widthPixels, psm, y + h);
            invalidateColorKeyScratch.Clear();
            foreach (VkColorTarget t in colorTargetCandidateScratch)
            {
                if (!t.Initialized || !HasSharedBits(psm, t.Psm))
                    continue;

                if (skipExactColorTarget &&
                    t.BaseBytes == baseBytes &&
                    Math.Max(64u, t.Fbw) == Math.Max(64u, widthPixels) &&
                    CanSampleTargetDirectly(psm, t.Psm, requireAlpha: false))
                    continue;

                // Use the target's full allocated capacity here, not how much of it has
                // been confirmed-drawn/imported so far (MaxDrawnY/DisplayHeight). This is
                // an address-space relevance check -- does this write even land inside the
                // target's own extent -- not a "was this row already meaningful" check. A
                // banded multi-transfer image (each band its own independent BITBLTBUF/
                // TRXDIR, landing at successively lower Y offsets) has bands below whatever
                // has been imported/drawn so far get silently excluded here if a shrunken
                // height is used: their rows fall outside the clamped range, the page-span
                // intersect test never matches, and InvalidateVideoMem never marks the
                // target dirty for that band -- the bytes reach VRAM correctly but never
                // reach the target the present path actually reads from.
                if (!WriteRectPagesIntersectSurface(
                    baseBytes, widthPixels, psm, x, y, w, h,
                    t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, (uint)Math.Max(1, t.Height)))
                    continue;
                Diagnostics.RingEvent(4, t.BaseBytes, baseBytes, widthPixels, psm, t.Dirty.Count, 0, callerLine, 0, 0); // DIAG

                if (!HasCompatibleBits(psm, t.Psm) && !IsHighLanePsm(psm))
                {
                    // A write in another format with the same block geometry (a Z32/Z24
                    // draw or upload over a 32-bit color view, Z16 over 16-bit color):
                    // GS memory is typeless, so the blocks it reached are re-read through
                    // the target's own format, as depth views take color writes below.
                    // Retiring the view instead rebuilt the whole image on every such
                    // write -- hundreds of allocations a second when color and depth
                    // share pages.
                    int translatedStart = t.Dirty.Count;
                    if (AddTranslatedDirtyBlocks(t, baseBytes, widthPixels, psm, x, y, w, h) ||
                        AddTouchedPagesDirty(t, baseBytes, widthPixels, psm, x, y, w, h))
                    {
                        for (int di = translatedStart; di < t.Dirty.Count; di++)
                        {
                            DirtyRect d = t.Dirty[di];
                            if (t.FullRectDirty(d.X0, d.Y0, d.X1, d.Y1))
                            {
                                Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                                invalidateColorKeyScratch.Add(t.BaseBytes);
                                break;
                            }
                        }
                        continue;
                    }

                    // A write whose format isn't directly compatible with this target's
                    // format (not equal, not one of the CT32<->CT24 / CT16<->CT16S /
                    // Z32<->Z24 / Z16<->Z16S pairs) means the target's content is stale --
                    // e.g. a BIOS/loading-screen IMAGE write in a different PSM than
                    // whatever last occupied this address. Retire it here so a later
                    // lookup recreates it from the authoritative VRAM bytes under the new
                    // format -- otherwise new bytes reach VRAM successfully but the
                    // present target never updates or rebuilds, showing black/stale
                    // content indefinitely.
                    {
                        Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                        invalidateColorKeyScratch.Add(t.BaseBytes);
                    }
                    continue;
                }

                if (RequiresTypelessVramReinterpretation(psm, t.Psm) && !IsHighLanePsm(psm))
                {
                    // Color targets cannot import a depth-swizzled write by target XY:
                    // Z layouts use a different block permutation inside the same page.
                    // Retire the color view; later source lookup recreates it from the
                    // authoritative typeless VRAM bytes under the requested PSM.
                    {
                        Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                        invalidateColorKeyScratch.Add(t.BaseBytes);
                    }
                    continue;
                }

                if (baseBytes == t.BaseBytes && Math.Max(64u, widthPixels) == Math.Max(64u, t.Fbw))
                {
                    int rx0 = Math.Max(0, x), ry0 = Math.Max(0, y);
                    int rx1 = Math.Min(t.Width, x + w), ry1 = Math.Min(t.Height, y + h);
                    if (rx1 <= rx0 || ry1 <= ry0)
                        continue;

                    bool highLane = IsHighLanePsm(psm);
                    t.AddDirtyRect(new DirtyRect
                    {
                        X0 = rx0, Y0 = ry0, X1 = rx1, Y1 = ry1,
                        SrcBaseBytes = baseBytes,
                        SrcWidthPixels = widthPixels,
                        SrcPsm = psm,
                        SrcX0 = rx0,
                        SrcY0 = ry0,
                        Rgb = !highLane,
                        Alpha = psm != GSPsm.PSMCT24 && psm != GSPsm.PSMZ24
                    });

                    // High-lane writes only replace the CT32 upper byte. They never
                    // constitute a full color-target replacement and must preserve RGB.
                    if (!highLane && t.FullRectDirty(rx0, ry0, rx1, ry1))
                        {
                            Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                            invalidateColorKeyScratch.Add(t.BaseBytes);
                        }
                }
                else
                {
                    if (IsHighLanePsm(psm))
                    {
                        // High-lane aliases preserve RGB and replace only the CT32 upper
                        // byte. The proven page-band translator is color-rect based and
                        // cannot safely move lane masks across a different base.
                        {
                            Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                            invalidateColorKeyScratch.Add(t.BaseBytes);
                        }
                        continue;
                    }

                    // Translate all compatible aliases through physical GS blocks,
                    // even when both base and pitch differ. Page overlap alone does
                    // not replace the target: a wrapped upload may only touch its
                    // allocation margin while its visible pixels remain GPU-owned.
                    int dirtyStart = t.Dirty.Count;
                    if (!AddTranslatedDirtyBlocks(t, baseBytes, widthPixels, psm, x, y, w, h))
                    {
                        {
                            Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                            invalidateColorKeyScratch.Add(t.BaseBytes);
                        }
                        continue;
                    }

                    for (int di = dirtyStart; di < t.Dirty.Count; di++)
                    {
                        DirtyRect d = t.Dirty[di];
                        if (t.FullRectDirty(d.X0, d.Y0, d.X1, d.Y1))
                        {
                            {
                                Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                                invalidateColorKeyScratch.Add(t.BaseBytes);
                            }
                            break;
                        }
                    }
                }
            }
            // A view that keeps absorbing writes it never draws or shows (a stale render
            // target in a texture-streaming area) collects hundreds of dirty rectangles,
            // and every later write scans them all (Ratchet: 1026 on one target, ~12% of
            // the GS worker). With no unresolved GPU pixels it owns nothing GS memory does
            // not: retire it, and a later use re-imports it whole.
            foreach (VkColorTarget t in colorTargetCandidateScratch)
            {
                if (t.Dirty.Count > 256 && t.Initialized && !t.DrawnSinceResolve &&
                    !ReferenceEquals(t, boundColor) &&
                    surfaces.TryGetColor(t.BaseBytes, out VkColorTarget primary) && ReferenceEquals(primary, t) &&
                    !invalidateColorKeyScratch.Contains(t.BaseBytes))
                {
                    Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                    invalidateColorKeyScratch.Add(t.BaseBytes);
                }
            }
            // GS local memory is typeless. Reconcile overlapping writes into resident
            // depth attachments through the same physical-block translation used by
            // color targets. Unsupported lane layouts remain conservative.
            invalidateDepthKeyScratch.Clear();
            foreach (VkDepthTarget t in depthTargetCandidateScratch)
            {
                if (!t.Initialized || ReferenceEquals(t, skipDepth))
                    continue;

                uint targetHeight = (uint)Math.Max(1, t.Height);
                if (!WriteRectPagesIntersectSurface(
                    baseBytes, widthPixels, psm, x, y, w, h,
                    t.BaseBytes, Math.Max(64u, t.Fbw), t.Psm, targetHeight))
                    continue;

                if (IsHighLanePsm(psm) ||
                    (!AddTranslatedDirtyBlocks(t, baseBytes, widthPixels, psm, x, y, w, h) &&
                     !AddTouchedPagesDirty(t, baseBytes, widthPixels, psm, x, y, w, h)))
                {
                    // High-lane writes are masked updates of a containing 32-bit word.
                    // The depth importer consumes complete depth values; retire the
                    // resident Z view instead of converting a 4/8-bit lane into Z.
                    {
                        Diagnostics.SurfaceInvalidation(baseBytes, widthPixels, psm, w, h, t.BaseBytes, callerLine); // DIAG
                        invalidateDepthKeyScratch.Add(t.BaseBytes);
                    }
                }
            }

            if (invalidateDepthKeyScratch.Count != 0)
            {
                foreach (uint k in invalidateDepthKeyScratch)
                {
                    if (k == boundDepthKey && boundDepth != null && !boundDepthDetached)
                    {
                        if (batchCount != 0)
                            Flush();
                        EndRenderingIfOpen();
                        BumpRenderTargetEpoch();
                    }
                    surfaces.RemoveDepth(k);
                }
            }

            if (invalidateColorKeyScratch.Count != 0)
            {
                foreach (uint k in invalidateColorKeyScratch)
                {
                    if (k == boundColorKey && boundColor != null)
                    {
                        if (batchCount != 0)
                        {
                            Flush();
                        }
                        EndRenderingIfOpen();
                        BumpRenderTargetEpoch();
                    }
                    surfaces.RemoveColor(k);
                }
            }

        }


        private void ImportVramRectsToDepthTarget(VkDepthTarget target, List<DirtyRect> dirty)
        {
            if (target == null || dirty == null || dirty.Count == 0)
                return;

            EndRenderingIfOpen();
            hasBoundDrawPipeline = false;
            EnsureVramFragmentReadable();

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                VkAccessFlags2.DepthStencilAttachmentWrite,
                // See BarrierDepthForSampling: whole-image transition needs both aspects.
                VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil);

            var depthAttachment = new VkRenderingAttachmentInfo
            {
                imageView = target.View,
                imageLayout = VkImageLayout.General,
                loadOp = target.Initialized ? VkAttachmentLoadOp.Load : VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue { depthStencil = new VkClearDepthStencilValue(0.0f, 0) },
            };
            var renderingInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)target.PhysWidth, (uint)target.PhysHeight),
                layerCount = 1,
                pDepthAttachment = &depthAttachment,
            };

            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &renderingInfo);
            BindAuxiliaryGraphicsPipeline(cmd, EnsureDepthImportPipeline());
            PhysViewport(cmd, 0, 0, target.Width, target.Height);

            VkDescriptorSet set = importDescriptorSet;
            api.vkCmdBindDescriptorSets(cmd, VkPipelineBindPoint.Graphics,
                importPipelineLayout, 0, 1, &set, 0, null);

            for (int i = 0; i < dirty.Count; i++)
            {
                DirtyRect d = dirty[i];
                int x = d.X0, y = d.Y0;
                int w = d.X1 - d.X0, h = d.Y1 - d.Y0;
                if (w <= 0 || h <= 0)
                    continue;
                if (StaleReadCheck) // DIAG
                    CheckStaleVramRead(d.SrcWidthPixels != 0 ? d.SrcBaseBytes : target.BaseBytes,
                        d.SrcWidthPixels != 0 ? d.SrcWidthPixels : target.Fbw, d.SrcWidthPixels != 0 ? d.SrcPsm : target.Psm,
                        d.SrcWidthPixels != 0 ? d.SrcX0 : x, d.SrcWidthPixels != 0 ? d.SrcY0 : y, w, h, target);

                int cx = Math.Clamp(x, 0, target.Width - 1);
                int cy = Math.Clamp(y, 0, target.Height - 1);
                int cw = Math.Max(1, Math.Min(target.Width - cx, w));
                int ch = Math.Max(1, Math.Min(target.Height - cy, h));
                PhysScissor(cmd, cx, cy, cw, ch);

                var push = new ImportPush
                {
                    BaseBytes = d.SrcBaseBytes,
                    WidthPixels = Math.Max(64u, d.SrcWidthPixels),
                    Psm = d.SrcPsm,
                    SourceX = d.SrcX0 - d.X0,
                    SourceY = d.SrcY0 - d.Y0
                };
                push.Scale = VkSurfaceCache.RenderScale;
                api.vkCmdPushConstants(cmd, importPipelineLayout,
                    VkShaderStageFlags.Fragment, 0, (uint)sizeof(ImportPush), &push);
                Diagnostics.GpuCategory(device, Diagnostics.GpuCatImport); // DIAG
                Diagnostics.RingEvent(6, target.BaseBytes, d.SrcBaseBytes, Math.Max(64u, target.Fbw), target.Psm | (d.SrcPsm << 8) | (15u << 16), cx, cy, cw, ch, Math.Max(64u, d.SrcWidthPixels)); // DIAG
                api.vkCmdDraw(cmd, 3, 1, 0, 0);
            }

            api.vkCmdEndRendering(cmd);

            device.ImageBarrier(target.Image, VkImageLayout.General, VkImageLayout.General,
                VkPipelineStageFlags2.EarlyFragmentTests | VkPipelineStageFlags2.LateFragmentTests,
                VkAccessFlags2.DepthStencilAttachmentWrite,
                VkPipelineStageFlags2.AllCommands,
                VkAccessFlags2.MemoryRead | VkAccessFlags2.MemoryWrite,
                // See BarrierDepthForSampling: whole-image transition needs both aspects.
                VkImageAspectFlags.Depth | VkImageAspectFlags.Stencil);

            target.Initialized = true;
            // A partial import leaves GPU-written depth outside the imported
            // rectangles pending; preserve its resolve extent just like color.
        }

        private void UpdateTargetIfDirty(VkDepthTarget t, [CallerLineNumber] int callerLine = 0)
        {
            if (t != null && t.AliasPending)
            {
                DirtyRect rect = ResolveDeferredAlias(t.BaseBytes, t.Fbw, t.Psm, t.Width, t.Height, callerLine);
                t.AliasPending = false;
                if (t.AliasWhole)
                {
                    // A mismatched GS block layout could not be translated; only
                    // then is a full typeless local-memory import required.
                    t.ClearDirty();
                    t.AddDirtyRect(rect);
                }
                t.AliasWhole = false;
            }
            if (t == null || t.Dirty.Count == 0)
                return;

            t.Age = 0;
            Diagnostics.TargetUpdateCalls[16384 + (callerLine & 16383)]++; // DIAG (depth: 16384 + line)
            Diagnostics.TargetUpdateRects[16384 + (callerLine & 16383)] += t.Dirty.Count; // DIAG
            ImportVramRectsToDepthTarget(t, t.Dirty);
            t.ClearDirty();
        }

        private void UpdateTargetIfDirty(VkColorTarget t, [CallerLineNumber] int callerLine = 0)
        {
            if (t != null && (t.AliasPending || t.Dirty.Count != 0))
                Diagnostics.RingEvent(9, t.BaseBytes, 0, t.Fbw, t.Psm, callerLine, t.Dirty.Count, t.AliasPending ? 1 : 0, 0, 0); // DIAG
            if (t != null && t.AliasPending)
            {
                // The writers reach GS memory first; then only the blocks they wrote are
                // re-read (all of t when one of them could not be translated). Not when
                // GPU page copies alone bring every write in (AliasImportIsGpuOnly).
                DirtyRect rect = AliasImportIsGpuOnly(t)
                    ? default
                    : ResolveDeferredAlias(t.BaseBytes, t.Fbw, t.Psm, t.Width, t.Height, callerLine);
                Diagnostics.TargetEvent(1, t.BaseBytes, rect.X0, rect.Y0, t.AliasWhole ? rect.X1 : 0, t.AliasWhole ? rect.Y1 : 0, 0, 0, callerLine); // DIAG
                t.AliasPending = false;
                if (t.AliasWhole)
                {
                    t.ClearDirty();
                    t.AddDirtyRect(rect);
                }
                t.AliasWhole = false;
            }
            if (t == null || t.Dirty.Count == 0)
                return;

            t.Age = 0;
            Diagnostics.TargetUpdateCalls[callerLine & 16383]++; // DIAG
            Diagnostics.TargetUpdateRects[callerLine & 16383] += t.Dirty.Count; // DIAG
            { int ux0 = int.MaxValue, uy0 = int.MaxValue, ux1 = 0, uy1 = 0; foreach (DirtyRect d in t.Dirty) { ux0 = Math.Min(ux0, d.X0); uy0 = Math.Min(uy0, d.Y0); ux1 = Math.Max(ux1, d.X1); uy1 = Math.Max(uy1, d.Y1); } Diagnostics.TargetEvent(2, t.BaseBytes, ux0, uy0, ux1, uy1, t.Dirty.Count, 0, callerLine); } // DIAG
            ImportGpuAliasOrVram(t);
            t.ClearDirty();
        }

        private VkDescriptorSet AllocatePresentSet(VkImageView view1, VkImageView view2)
        {
            int slot = device.CurrentFrameSlot;
            var cache = presentSetCaches[slot];

            var key = (view1, view2);
            if (cache.TryGetValue(key, out VkDescriptorSet cached))
                return cached;

            var api = device.Api;
            VkDescriptorSetLayout layout = presentSetLayout;
            var allocInfo = new VkDescriptorSetAllocateInfo
            {
                descriptorPool = transientPools[slot],
                descriptorSetCount = 1,
                pSetLayouts = &layout,
            };
            if (api.vkAllocateDescriptorSets(in allocInfo, out VkDescriptorSet set) != VkResult.Success)
            {
                return presentFallbackSet;
            }

            var info1 = new VkDescriptorImageInfo
            {
                sampler = linearSampler,
                imageView = view1,
                imageLayout = VkImageLayout.General
            };
            var info2 = new VkDescriptorImageInfo
            {
                sampler = linearSampler,
                imageView = view2,
                imageLayout = VkImageLayout.General
            };
            var write1 = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 0,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &info1,
            };
            var write2 = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 1,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.CombinedImageSampler,
                pImageInfo = &info2,
            };
            var vramInfo = new VkDescriptorBufferInfo
            {
                buffer = vramBuffer,
                offset = 0,
                range = VramSizeBytes
            };
            var overlayTextInfo = new VkDescriptorBufferInfo
            {
                buffer = overlayTextBuffer,
                offset = 0,
                range = OverlayTextBytesPerFrame * VkGsDevice.FramesInFlight
            };
            var write3 = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 2,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &vramInfo,
            };
            var write4 = new VkWriteDescriptorSet
            {
                dstSet = set,
                dstBinding = 3,
                descriptorCount = 1,
                descriptorType = VkDescriptorType.StorageBuffer,
                pBufferInfo = &overlayTextInfo,
            };
            api.vkUpdateDescriptorSets(write1);
            api.vkUpdateDescriptorSets(write2);
            api.vkUpdateDescriptorSets(write3);
            api.vkUpdateDescriptorSets(write4);

            cache.Add(key, set);
            return set;
        }

        private void EnsurePresentPipeline()
        {
            if (presentPipeline != VkPipeline.Null && presentPipelineFormat == device.SwapchainFormat)
                return;
            if (presentPipeline != VkPipeline.Null)
            {
                device.WaitIdle();
                device.Api.vkDestroyPipeline(presentPipeline);
                presentPipeline = VkPipeline.Null;
            }

            var api = device.Api;
            VkShaderModule vert = CreateShaderModule(ShadercNative.Compile(VkShaders.PresentVert, "present.vert", VkShaderKind.Vertex));
            VkShaderModule frag = CreateShaderModule(ShadercNative.Compile(VkShaders.PresentMergeFrag, "present_merge.frag", VkShaderKind.Fragment));
            try
            {
                fixed (byte* entryPoint = "main\0"u8)
                {
                    var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                    stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vert, pName = entryPoint };
                    stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = frag, pName = entryPoint };

                    var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                    var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                    var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                    var rasterization = new VkPipelineRasterizationStateCreateInfo
                    {
                        polygonMode = VkPolygonMode.Fill,
                        cullMode = VkCullModeFlags.None,
                        frontFace = VkFrontFace.CounterClockwise,
                        lineWidth = 1.0f,
                    };
                    var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                    var blendAttachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
                    var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };
                    var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                    var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                    VkFormat colorFormat = device.SwapchainFormat;
                    var renderingCreate = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat };
                    var pipelineInfo = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &renderingCreate,
                        stageCount = 2,
                        pStages = stages,
                        pVertexInputState = &vertexInput,
                        pInputAssemblyState = &inputAssembly,
                        pViewportState = &viewportState,
                        pRasterizationState = &rasterization,
                        pMultisampleState = &multisample,
                        pColorBlendState = &colorBlend,
                        pDynamicState = &dynamicState,
                        layout = presentPipelineLayout,
                    };
                    CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, pipelineInfo, out presentPipeline), "vkCreateGraphicsPipeline(present)");
                    presentPipelineFormat = colorFormat;
                }
            }
            finally
            {
                api.vkDestroyShaderModule(vert);
                api.vkDestroyShaderModule(frag);
            }
        }

        // Solid-background present (no enabled circuit / no target yet).
        public void PresentSolid(uint backgroundArgb, int width, int height)
        {
            PresentDisplay(default, default, slbg: false, mmod: false, alp: 0, backgroundArgb);
        }

        // Bring-up self-test: clear + shader-generated triangle straight to the swapchain.
        public void PresentTestTriangle(uint backgroundArgb)
        {
            RequireInitialized();
            device.BeginRecording();
            EndRenderingIfOpen();
            EnsureTransientFrameSlotFresh();
            hasBoundDrawPipeline = false;

            var api = device.Api;
            VkCommandBuffer cmd = device.CurrentCommandBuffer;
            (int cw, int ch) = ClientSize(device.SwapchainWidth, device.SwapchainHeight);
            if (!device.AcquireSwapchainImage(cw, ch))
            {
                device.EndFrameAndPresent();
                return;
            }
            device.TransitionSwapchainForRendering();

            float a = ((backgroundArgb >> 24) & 0xFF) / 255.0f;
            float r = ((backgroundArgb >> 16) & 0xFF) / 255.0f;
            float g = ((backgroundArgb >> 8) & 0xFF) / 255.0f;
            float b = (backgroundArgb & 0xFF) / 255.0f;
            var colorAttachment = new VkRenderingAttachmentInfo
            {
                imageView = device.CurrentSwapchainView,
                imageLayout = VkImageLayout.ColorAttachmentOptimal,
                loadOp = VkAttachmentLoadOp.Clear,
                storeOp = VkAttachmentStoreOp.Store,
                clearValue = new VkClearValue(r, g, b, a),
            };
            var renderingInfo = new VkRenderingInfo
            {
                renderArea = new VkRect2D(0, 0, (uint)device.SwapchainWidth, (uint)device.SwapchainHeight),
                layerCount = 1,
                colorAttachmentCount = 1,
                pColorAttachments = &colorAttachment,
            };
            VkGsDevice.CmdRenderPassCount++;
            api.vkCmdBeginRendering(cmd, &renderingInfo);

            EnsureTrianglePipeline();
            BindAuxiliaryGraphicsPipeline(cmd, trianglePipeline);
            api.vkCmdSetViewport(cmd, 0, 0, device.SwapchainWidth, device.SwapchainHeight, 0.0f, 1.0f);
            api.vkCmdSetScissor(cmd, 0, 0, (uint)device.SwapchainWidth, (uint)device.SwapchainHeight);
            api.vkCmdDraw(cmd, 3, 1, 0, 0);

            api.vkCmdEndRendering(cmd);
            device.TransitionSwapchainForPresent();
            device.EndFrameAndPresent();
        }

        private VkPipelineLayout trianglePipelineLayout;
        private VkPipeline trianglePipeline;
        private VkFormat trianglePipelineFormat;

        private void EnsureTrianglePipeline()
        {
            if (trianglePipeline != VkPipeline.Null && trianglePipelineFormat == device.SwapchainFormat)
                return;

            var api = device.Api;
            byte[] vertSpv = ShadercNative.Compile(VkShaders.TestTriangleVert, "test_triangle.vert", VkShaderKind.Vertex);
            byte[] fragSpv = ShadercNative.Compile(VkShaders.TestTriangleFrag, "test_triangle.frag", VkShaderKind.Fragment);
            VkShaderModule vertModule = CreateShaderModule(vertSpv);
            VkShaderModule fragModule = CreateShaderModule(fragSpv);
            try
            {
                if (trianglePipelineLayout == VkPipelineLayout.Null)
                {
                    var layoutInfo = new VkPipelineLayoutCreateInfo();
                    CheckResult(api.vkCreatePipelineLayout(in layoutInfo, out trianglePipelineLayout), "vkCreatePipelineLayout(triangle)");
                }

                fixed (byte* entryPoint = "main\0"u8)
                {
                    var stages = stackalloc VkPipelineShaderStageCreateInfo[2];
                    stages[0] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Vertex, module = vertModule, pName = entryPoint };
                    stages[1] = new VkPipelineShaderStageCreateInfo { stage = VkShaderStageFlags.Fragment, module = fragModule, pName = entryPoint };
                    var vertexInput = new VkPipelineVertexInputStateCreateInfo();
                    var inputAssembly = new VkPipelineInputAssemblyStateCreateInfo { topology = VkPrimitiveTopology.TriangleList };
                    var viewportState = new VkPipelineViewportStateCreateInfo { viewportCount = 1, scissorCount = 1 };
                    var rasterization = new VkPipelineRasterizationStateCreateInfo
                    {
                        polygonMode = VkPolygonMode.Fill,
                        cullMode = VkCullModeFlags.None,
                        frontFace = VkFrontFace.CounterClockwise,
                        lineWidth = 1.0f,
                    };
                    var multisample = new VkPipelineMultisampleStateCreateInfo { rasterizationSamples = VkSampleCountFlags.Count1 };
                    var blendAttachment = new VkPipelineColorBlendAttachmentState { colorWriteMask = VkColorComponentFlags.All };
                    var colorBlend = new VkPipelineColorBlendStateCreateInfo { attachmentCount = 1, pAttachments = &blendAttachment };
                    var dynamicStates = stackalloc VkDynamicState[2] { VkDynamicState.Viewport, VkDynamicState.Scissor };
                    var dynamicState = new VkPipelineDynamicStateCreateInfo { dynamicStateCount = 2, pDynamicStates = dynamicStates };
                    VkFormat colorFormat = device.SwapchainFormat;
                    var renderingCreate = new VkPipelineRenderingCreateInfo { colorAttachmentCount = 1, pColorAttachmentFormats = &colorFormat };
                    var pipelineInfo = new VkGraphicsPipelineCreateInfo
                    {
                        pNext = &renderingCreate,
                        stageCount = 2,
                        pStages = stages,
                        pVertexInputState = &vertexInput,
                        pInputAssemblyState = &inputAssembly,
                        pViewportState = &viewportState,
                        pRasterizationState = &rasterization,
                        pMultisampleState = &multisample,
                        pColorBlendState = &colorBlend,
                        pDynamicState = &dynamicState,
                        layout = trianglePipelineLayout,
                    };
                    CheckResult(api.vkCreateGraphicsPipeline(pipelineCache, pipelineInfo, out trianglePipeline), "vkCreateGraphicsPipeline(triangle)");
                    trianglePipelineFormat = colorFormat;
                }
            }
            finally
            {
                api.vkDestroyShaderModule(vertModule);
                api.vkDestroyShaderModule(fragModule);
            }
        }

        public void RefreshWindow()
        {
            if (Initialized)
                PresentSolid(lastSolidArgb, 640, 448);
        }

        public void NoteSurfaceResized()
        {
            device?.NoteSurfaceResized();
        }

        private static void CheckResult(VkResult result, string what)
        {
            if (result != VkResult.Success)
                throw new InvalidOperationException($"{what} failed: {result}");
        }

        private void RequireInitialized()
        {
            if (!Initialized)
                throw new InvalidOperationException(FailureReason ?? "Vulkan GS is not initialized.");
        }

        public void Dispose()
        {
            Initialized = false;
            StopGpuWorker();
            StopPipelineCompilers();
            // Statics that would keep this renderer (and all it holds) reachable after Stop.
            if (ReferenceEquals(VkImageTransferQueue.Consumer, this))
                VkImageTransferQueue.Consumer = null;
            if (device == null)
                return;

            // Never tear down PS2 resources while an open command buffer can
            // still reference them (shared or standalone device).
            if (device.FrameOpen)
            {
                EndRenderingIfOpen();
                device.EndFrameAndPresent();
            }
            // Deferred decoded-texture releases live on the shared VkGsDevice,
            // not on this renderer. Some still contain descriptor sets allocated
            // from decodePool; flush them before that pool is destroyed below.
            device.FlushDeferredDestroysAfterIdle();
            var api = device.Api;
            
            foreach (VkPipeline p in drawPipelines.Values)
                api.vkDestroyPipeline(p);
            drawPipelines.Clear();
            hasLastResolvedDrawPipeline = false;
            hasPriorResolvedDrawPipeline = false;
            for (int slot = 0; slot < colorClampPipelines.Length; slot++)
            {
                if (colorClampPipelines[slot] != VkPipeline.Null)
                    api.vkDestroyPipeline(colorClampPipelines[slot]);
                colorClampPipelines[slot] = VkPipeline.Null;
            }
            foreach (VkFramebuffer framebuffer in feedbackFramebuffers.Values)
                api.vkDestroyFramebuffer(framebuffer);
            feedbackFramebuffers.Clear();
            if (feedbackRenderPass != VkRenderPass.Null) { api.vkDestroyRenderPass(feedbackRenderPass); feedbackRenderPass = VkRenderPass.Null; }
            if (trianglePipeline != VkPipeline.Null) { api.vkDestroyPipeline(trianglePipeline); trianglePipeline = VkPipeline.Null; }
            if (trianglePipelineLayout != VkPipelineLayout.Null) { api.vkDestroyPipelineLayout(trianglePipelineLayout); trianglePipelineLayout = VkPipelineLayout.Null; }
            if (presentPipeline != VkPipeline.Null) { api.vkDestroyPipeline(presentPipeline); presentPipeline = VkPipeline.Null; }
            if (presentPipelineLayout != VkPipelineLayout.Null) { api.vkDestroyPipelineLayout(presentPipelineLayout); presentPipelineLayout = VkPipelineLayout.Null; }
            if (presentSetLayout != VkDescriptorSetLayout.Null) { api.vkDestroyDescriptorSetLayout(presentSetLayout); presentSetLayout = VkDescriptorSetLayout.Null; }
            if (drawPipelineLayout != VkPipelineLayout.Null) { api.vkDestroyPipelineLayout(drawPipelineLayout); drawPipelineLayout = VkPipelineLayout.Null; }
            if (drawSetLayout != VkDescriptorSetLayout.Null) { api.vkDestroyDescriptorSetLayout(drawSetLayout); drawSetLayout = VkDescriptorSetLayout.Null; }
            if (drawTexSetLayout != VkDescriptorSetLayout.Null) { api.vkDestroyDescriptorSetLayout(drawTexSetLayout); drawTexSetLayout = VkDescriptorSetLayout.Null; }
            if (nearestSampler != VkSampler.Null) { api.vkDestroySampler(nearestSampler); nearestSampler = VkSampler.Null; }
            if (staticDescriptorPool != VkDescriptorPool.Null) { api.vkDestroyDescriptorPool(staticDescriptorPool); staticDescriptorPool = VkDescriptorPool.Null; }
            for (int i = 0; i < transientPools.Length; i++)
                if (transientPools[i] != VkDescriptorPool.Null) { api.vkDestroyDescriptorPool(transientPools[i]); transientPools[i] = VkDescriptorPool.Null; }
            if (tfxVertModule != VkShaderModule.Null) { api.vkDestroyShaderModule(tfxVertModule); tfxVertModule = VkShaderModule.Null; }
            if (tfxFragModule != VkShaderModule.Null) { api.vkDestroyShaderModule(tfxFragModule); tfxFragModule = VkShaderModule.Null; }
            if (tfxFragFastModule != VkShaderModule.Null) { api.vkDestroyShaderModule(tfxFragFastModule); tfxFragFastModule = VkShaderModule.Null; }
            if (tfxFragDepthClampModule != VkShaderModule.Null) { api.vkDestroyShaderModule(tfxFragDepthClampModule); tfxFragDepthClampModule = VkShaderModule.Null; }
            if (tfxFragFastDepthClampModule != VkShaderModule.Null) { api.vkDestroyShaderModule(tfxFragFastDepthClampModule); tfxFragFastDepthClampModule = VkShaderModule.Null; }
            if (linearSampler != VkSampler.Null) { api.vkDestroySampler(linearSampler); linearSampler = VkSampler.Null; }
            if (imageTransferPipeline != VkPipeline.Null) { api.vkDestroyPipeline(imageTransferPipeline); imageTransferPipeline = VkPipeline.Null; }
            if (imageDownloadPipeline != VkPipeline.Null) { api.vkDestroyPipeline(imageDownloadPipeline); imageDownloadPipeline = VkPipeline.Null; }
            if (localToLocalPipeline != VkPipeline.Null) { api.vkDestroyPipeline(localToLocalPipeline); localToLocalPipeline = VkPipeline.Null; }
            if (computePipelineLayout != VkPipelineLayout.Null) { api.vkDestroyPipelineLayout(computePipelineLayout); computePipelineLayout = VkPipelineLayout.Null; }
            if (computeSetLayout != VkDescriptorSetLayout.Null) { api.vkDestroyDescriptorSetLayout(computeSetLayout); computeSetLayout = VkDescriptorSetLayout.Null; }
            ClearDecodedTextures(immediate: true);
            if (textureDecodePipeline != VkPipeline.Null) { api.vkDestroyPipeline(textureDecodePipeline); textureDecodePipeline = VkPipeline.Null; }
            if (clutLoadPipeline != VkPipeline.Null) { api.vkDestroyPipeline(clutLoadPipeline); clutLoadPipeline = VkPipeline.Null; }
            if (decodePipelineLayout != VkPipelineLayout.Null) { api.vkDestroyPipelineLayout(decodePipelineLayout); decodePipelineLayout = VkPipelineLayout.Null; }
            if (decodeSetLayout != VkDescriptorSetLayout.Null) { api.vkDestroyDescriptorSetLayout(decodeSetLayout); decodeSetLayout = VkDescriptorSetLayout.Null; }
            if (decodePool != VkDescriptorPool.Null) { api.vkDestroyDescriptorPool(decodePool); decodePool = VkDescriptorPool.Null; }
            if (surfaces != null)
                surfaces.ResolveSetPool = VkDescriptorPool.Null; // destroying the pool frees every target's set
            if (resolvePool != VkDescriptorPool.Null) { api.vkDestroyDescriptorPool(resolvePool); resolvePool = VkDescriptorPool.Null; }
            for (int i = 0; i < gpuPageCopyPipelines.Length; i++)
            {
                if (gpuPageCopyPipelines[i] != VkPipeline.Null)
                    api.vkDestroyPipeline(gpuPageCopyPipelines[i]);
                gpuPageCopyPipelines[i] = VkPipeline.Null;
            }
            if (gpuPageCopyLayout != VkPipelineLayout.Null)
            {
                api.vkDestroyPipelineLayout(gpuPageCopyLayout);
                gpuPageCopyLayout = VkPipelineLayout.Null;
            }
            for (int i = 0; i < importPipelines.Length; i++)
            {
                if (importPipelines[i] != VkPipeline.Null)
                    api.vkDestroyPipeline(importPipelines[i]);
                importPipelines[i] = VkPipeline.Null;
            }
            if (rawImageImportPipeline != VkPipeline.Null) { api.vkDestroyPipeline(rawImageImportPipeline); rawImageImportPipeline = VkPipeline.Null; }
            if (depthImportPipeline != VkPipeline.Null) { api.vkDestroyPipeline(depthImportPipeline); depthImportPipeline = VkPipeline.Null; }
            if (importPipelineLayout != VkPipelineLayout.Null) { api.vkDestroyPipelineLayout(importPipelineLayout); importPipelineLayout = VkPipelineLayout.Null; }
            if (importSetLayout != VkDescriptorSetLayout.Null) { api.vkDestroyDescriptorSetLayout(importSetLayout); importSetLayout = VkDescriptorSetLayout.Null; }
            if (depthResolvePipeline != VkPipeline.Null) { api.vkDestroyPipeline(depthResolvePipeline); depthResolvePipeline = VkPipeline.Null; }
            if (resolvePipeline != VkPipeline.Null) { api.vkDestroyPipeline(resolvePipeline); resolvePipeline = VkPipeline.Null; }
            if (resolvePipelineLayout != VkPipelineLayout.Null) { api.vkDestroyPipelineLayout(resolvePipelineLayout); resolvePipelineLayout = VkPipelineLayout.Null; }
            if (resolveSetLayout != VkDescriptorSetLayout.Null) { api.vkDestroyDescriptorSetLayout(resolveSetLayout); resolveSetLayout = VkDescriptorSetLayout.Null; }
            if (dummyView != VkImageView.Null) { api.vkDestroyImageView(dummyView); dummyView = VkImageView.Null; }
            if (dummyImage != VkImage.Null) { device.DestroyImage(dummyImage); api.vkFreeMemory(dummyMemory); dummyImage = VkImage.Null; }
            if (vramBuffer != VkBuffer.Null) { api.vkDestroyBuffer(vramBuffer); api.vkFreeMemory(vramMemory); vramBuffer = VkBuffer.Null; }
            if (downloadBuffer != VkBuffer.Null) { api.vkDestroyBuffer(downloadBuffer); api.vkFreeMemory(downloadMemory); downloadBuffer = VkBuffer.Null; downloadMapped = null; }
            if (clutBuffer != VkBuffer.Null) { api.vkDestroyBuffer(clutBuffer); api.vkFreeMemory(clutMemory); clutBuffer = VkBuffer.Null; }
            if (overlayTextBuffer != VkBuffer.Null) { api.vkDestroyBuffer(overlayTextBuffer); api.vkFreeMemory(overlayTextMemory); overlayTextBuffer = VkBuffer.Null; overlayTextMemory = VkDeviceMemory.Null; overlayTextMapped = null; }
            pipelineSaveTask?.Wait();
            if (pipelineCache != VkPipelineCache.Null)
            {
                SavePipelineCache();
                lock (pipelineSaveLock)
                    SaveDrawPipelineRecipes(drawPipelineRecipes.ToArray());
                api.vkDestroyPipelineCache(pipelineCache);
                pipelineCache = VkPipelineCache.Null;
            }
            for (int alias = 0; alias < presentAliases.Length; alias++)
            {
                if (presentAliases[alias] != null)
                    surfaces.RetireDetachedColor(presentAliases[alias]);
                presentAliases[alias] = null;
                presentAliasSignatures[alias] = 0;
            }
            surfaces?.Dispose();
            surfaces = null;
            vertexRing?.Dispose();
            indexRing?.Dispose();
            uniformRing?.Dispose();
            storageRing?.Dispose();
            vertexRing = null;
            indexRing = null;
            uniformRing = null;
            storageRing = null;
            device.Dispose();
            device = null;
        }
    }
}
