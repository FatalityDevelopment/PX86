using PX86;
using PX86.PS2Emulator.HWController;
using PX86.PS2Emulator.Memory;
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace PX86.PS2Emulator.GS
{
    internal unsafe partial class PS2Vulkan
    {
        public static PS2Vulkan instance;



        private uint[] previousInterlacedFieldArgb = Array.Empty<uint>();
        private uint[] currentInterlacedFieldArgb = Array.Empty<uint>();
        private int previousInterlacedFieldWidth;
        private int previousInterlacedFieldHeight;

        // Window lifetime belongs to the platform-neutral GS manager.
        private readonly GraphicsSystem host;
        private readonly Video video;
        internal readonly GSState state = new GSState();
        // The vertex FIFO, at an address that never moves: the native GS front end steps it
        // in place.
        private unsafe PrimitiveStream* primitiveStreamPtr = (PrimitiveStream*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(PrimitiveStream));
        private unsafe ref PrimitiveStream primitiveStream => ref *primitiveStreamPtr;

        // --- Render backend selection. Selected once by constructor.
        // Software mode keeps the original software GS path intact.
        // OpenGL mode must not fall through into software/GDI presentation. ---
        private Vulkan.VkHardwareRenderer vkRendererRef;
        internal Vulkan.VkHardwareRenderer vkRenderer
        {
            get => vkRendererRef;
            set
            {
                vkRendererRef = value;
                front->HasRenderer = value != null ? 1 : 0;
                front->Epoch = value != null ? value.RenderTargetEpochPtr : null;
                front->ClutElide = value != null ? value.ClutElideKeyPtr : null;
                if (value != null)
                    value.PrimitiveBatchPool = vkPrimBatchPool;
                GsHandoff[0] = value != null ? (long)value.Shared : 0;
                GsHandoff[1] = value != null ? (long)value.GpuRing : 0;
                GsHandoff[2] = value != null ? (long)value.GpuRingDataBase : 0;
                GsHandoff[3] = (long)front;
                GsHandoff[4] = (long)frontExtra;
                GsHandoff[5] = (long)Vulkan.VkSurfaceCache.RequestedNative;
            }
        }
        // What the emitted GS front end reaches the GS worker through (process lifetime):
        // [0] the renderer's RendererShared, [1] its job ring words, [2] the ring's slots,
        // [3] this front state. [0] is 0 while there is no renderer.
        internal static readonly long* GsHandoff = (long*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(8, 8);
        private GsRenderMode renderModeValue;
        internal GsRenderMode renderMode
        {
            get => renderModeValue;
            set { renderModeValue = value; front->VkEnabled = value == GsRenderMode.Vulkan ? 1 : 0; }
        }
        private bool vkDisposed { get => System.Threading.Volatile.Read(ref front->VkDisposed) != 0; set => System.Threading.Volatile.Write(ref front->VkDisposed, value ? 1 : 0); }
        private string vkInitFailureReason = string.Empty;
        private bool vkFrameActive { get => front->VkFrameActive != 0; set => front->VkFrameActive = value ? 1 : 0; }
        private bool vkEnabled => renderMode == GsRenderMode.Vulkan;

        // Vulkan draw-state cache. GS register writes invalidate these flags at the exact
        // point the architectural state changes; the first following primitive refreshes
        // the affected renderer state before appending vertices. This removes repeated
        // target sizing/binding and VkDrawConfig reconstruction from unchanged primitive
        // runs without moving a GS state transition across a draw boundary.
        //
        // The flags live in native memory: the native GS front end decides from them
        // whether a primitive needs the target bound or the state applied at all.

        private unsafe DrawCacheFlags* drawFlags = NewDrawCacheFlags();

        private static unsafe DrawCacheFlags* NewDrawCacheFlags()
        {
            var flags = (DrawCacheFlags*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)sizeof(DrawCacheFlags));
            flags->DrawTargetDirty = true;
            flags->TexturedConfigDirty = true;
            flags->UntexturedConfigDirty = true;
            flags->SeenRenderTargetEpoch = ulong.MaxValue;
            return flags;
        }

        private unsafe ref bool vkDrawTargetDirty => ref drawFlags->DrawTargetDirty;
        private unsafe ref bool vkTexturedConfigDirty => ref drawFlags->TexturedConfigDirty;
        private unsafe ref bool vkUntexturedConfigDirty => ref drawFlags->UntexturedConfigDirty;
        private unsafe ref bool vkHasAppliedConfig => ref drawFlags->HasAppliedConfig;
        private unsafe ref bool vkLastConfigWasUntextured => ref drawFlags->LastConfigWasUntextured;
        private uint vkLastBoundTargetKey = uint.MaxValue;
        private int vkLastBoundTargetW = -1, vkLastBoundTargetH = -1;
        private uint vkLastBoundTargetZKey, vkLastBoundTargetFbw, vkLastBoundTargetPsm, vkLastBoundTargetZPsm;
        private int vkLastBoundDrawW, vkLastBoundDrawH;
        private bool vkLastBoundDepthFree;
        private unsafe ref ulong vkSeenRenderTargetEpoch => ref drawFlags->SeenRenderTargetEpoch;
        // Last config actually applied for each variant, so VkApplyState can use
        // VkDrawConfig.SameAs() (the same hardware-accurate "did anything a draw would
        // observe actually change" comparison the GPU-thread renderer already runs
        // internally) BEFORE flushing/enqueueing, not after paying for it.
        private ref Vulkan.VkDrawConfig vkLastTexturedCfg => ref frontExtra->LastTexturedCfg;
        private ref bool vkHasLastTexturedCfg => ref frontExtra->HasLastTexturedCfg;
        private Vulkan.VkDrawConfig vkLastUntexturedCfg;
        private bool vkHasLastUntexturedCfg;

        // Per-vertex EnqueueGpuJob (closure alloc + ConcurrentQueue op + semaphore
        // signal, every single point/line/triangle/sprite) was the actual GPU-worker
        // slowdown: real geometry is dominated by indexed triangle strips/fans, i.e.
        // one job per triangle. State/target stay fixed across long vertex runs
        // (that's exactly what vkTexturedConfigDirty/vkDrawTargetDirty already track),
        // so buffer primitives on the EE thread in exact submission order and hand the
        // whole run to the GPU thread as ONE job right before state/target actually
        // changes. AddIndexedStripTriangleGs/AddIndexedFanTriangleGs carry renderer-side
        // strip/fan continuation state keyed off Odd/First, so order must be exact --
        // a single ordered buffer replayed by one job preserves that exactly.

        // The producer buffer is swapped with the GPU worker at flush time. Keep both
        // sides on ArrayPool so texture/state-heavy scenes do not allocate large
        // VkPendingPrim arrays every flush.
        //
        // Initial/replacement rent size: measured directly (PS2_VK_FLUSHREASON=1),
        // real flushes average ~1-2 primitives (state/target changes are frequent in
        // menu/UI content, per VkBindDrawTarget/VkApplyState's own dirty-
        // check comments -- that's real, correct, hardware-accurate behavior, not a
        // bug to fix there). Renting a fixed 8192-capacity (~1.2MB, since each
        // VkPendingPrim holds three ~48-byte GSVertex fields) buffer for a 1-2
        // primitive batch was measured as the dominant source of a ~40-80MB/s managed
        // GC-churn rate (confirmed via GC.GetAllocatedBytesForCurrentThread bisection
        // down to this exact call site) -- ArrayPool.Shared's per-size-class free list
        // was exhausted by the real flush rate long before the GPU worker thread
        // (itself under 10% saturated -- not the bottleneck) could return enough
        // buffers, so most Rent(8192) calls fell back to a fresh allocation. 256 gives
        // ~130x headroom over the measured average with the SAME safe grow-on-demand
        // doubling below still handling any genuinely large batch.
        private const int VkPendInitialCapacity = 512;
        // The front end runs on the GPU worker and a flushed batch is drawn there before the
        // next fills: two at most are out at once.
        private const int VkPrimBatchPoolSize = 64;
        // Batch hand-off, emulation thread -> GPU worker and back. This was a Monitor
        // with Wait/Pulse, which measured 5.2% of the emulation thread in
        // Monitor.Enter_Slowpath: the lock is taken once per batch hand-off, so its
        // cost scales with primitive count and it contends with the worker on every
        // single batch.
        //
        // The emulation thread only ever rents. Returned batches go on a free STACK, so
        // a rent takes the batch returned last -- the one still in cache. (A FIFO ring
        // handed out the batch returned ~1000 batches ago: every primitive the front end
        // wrote went to cold memory, cycling the whole pool; measured 56-96 ns/vertex vs
        // 23 hot in tools/GsFrontDiff kernelbench.) Every batch is made at initialization:
        // nothing is allocated while the game runs.
        //
        // The stack is a Treiber stack with ONE popper (the renter), which makes it
        // ABA-free: a node can only come back after the popper itself took it. The
        // counters are free-running: return - rent is the number of batches on the stack.
        // A return pushes first, then counts, so a renter that sees return != rent always
        // finds a node. When there is no worker thread at all, Execute (and so the
        // return) runs inline on the renting thread, equally safe.
        private VkPrimitiveBatch[] vkPrimBatchPool;   // every batch, in creation order (by Index)
        // The free batches by index, in native memory (front->BatchFreeRing) so emitted code
        // can rent and the worker can return: one renter, one returner, free-running counters.
        private ref int vkPrimBatchRent => ref front->BatchRent;
        private ref int vkPrimBatchReturn => ref front->BatchReturn;
        // Set by the renter only while it is blocked on an empty pool, with the return count
        // it waits for; the returner that reaches it signals the event, so an ordinary
        // hand-off pays nothing for it.
        private int vkPrimBatchRenterWaiting;
        private int vkPrimBatchWaitTarget;
        // Batches a starved renter waits to have back before it runs again.
        private const int VkPrimBatchRefill = 32;
        private readonly ManualResetEventSlim vkPrimBatchReturned = new ManualResetEventSlim(false);
        private VkPrimitiveBatch vkPendBatchRef;
        private VkPrimitiveBatch vkPendBatch
        {
            // The pending batch is front->BatchIndex: emitted code may swap it (a native flush).
            get => front->BatchIndex >= 0 && vkPrimBatchPool != null ? vkPrimBatchPool[front->BatchIndex] : vkPendBatchRef;
            set
            {
                vkPendBatchRef = value;
                front->BatchIndex = value != null ? value.Index : -1;
                front->PendItems = value != null ? (VkPendingPrim*)System.Runtime.CompilerServices.Unsafe.AsPointer(
                    ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(value.Items)) : null;
                front->PendCapacity = value != null ? value.Items.Length : 0;
            }
        }
        private ref int vkPendCount => ref front->PendCount;

        internal sealed class VkPrimitiveBatch
        {
            private readonly PS2Vulkan owner;
            internal readonly VkPendingPrim[] Items;
            internal int Count;
            internal readonly int Index;          // in vkPrimBatchPool and front->BatchItems

            public VkPrimitiveBatch(PS2Vulkan owner, int capacity, int index)
            {
                this.owner = owner;
                Index = index;
                // Pinned: the native GS front end writes primitives straight into it.
                Items = GC.AllocateArray<VkPendingPrim>(capacity, pinned: true);
            }

            // No protected region: it would keep every live local spilled across the
            // whole primitive loop, on every batch.
            internal unsafe void Execute(Vulkan.VkHardwareRenderer renderer)
            {
                ref VkPendingPrim items = ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(Items);
                // Pinned: the strip/fan continuation runs read it by address.
                VkPendingPrim* itemsPtr = (VkPendingPrim*)System.Runtime.CompilerServices.Unsafe.AsPointer(ref items);
                renderer.PreparePrimitiveBatchExtent(Items, Count);
                bool runs = renderer.ContinuationRunsPossible;
                for (int i = 0; i < Count; i++)
                {
                    ref VkPendingPrim p = ref System.Runtime.CompilerServices.Unsafe.Add(ref items, i);
                    if (runs && (p.Kind == 4 || (p.Kind == 5 && !p.First)))
                    {
                        int taken = renderer.AddIndexedContinuationRun(itemsPtr, i, Count);
                        if (taken != 0)
                        {
                            i += taken - 1;
                            continue;
                        }
                    }
                    if (p.Kind == 3 && i + 1 < Count && itemsPtr[i + 1].Kind == 3)
                    {
                        int taken = renderer.AddIndexedSpriteRun(itemsPtr, i, Count);
                        if (taken != 0)
                        {
                            i += taken - 1;
                            continue;
                        }
                    }
                    // Each kind's path is its own compiled method (see VkHardwareRenderer.ExecPoint).
                    switch (p.Kind)
                    {
                        case 0: renderer.ExecPoint(ref p); break;
                        case 1: renderer.ExecLine(ref p); break;
                        case 2: renderer.ExecTriangle(ref p); break;
                        case 3: renderer.ExecSprite(ref p); break;
                        case 4: renderer.ExecStrip(ref p); break;
                        case 5: renderer.ExecFan(ref p); break;
                    }
                }
                Release();
            }

            internal void Release() => owner.ReturnVkPrimitiveBatch(this);
        }

        private void InitializeVkPrimitiveBatchPool()
        {
            vkPrimBatchPool = new VkPrimitiveBatch[VkPrimBatchPoolSize];
            if (front->BatchFreeRing == null)
            {
                front->BatchFreeRing = (int*)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)VkPrimBatchPoolSize, sizeof(int));
                front->BatchItems = (VkPendingPrim**)System.Runtime.InteropServices.NativeMemory.AllocZeroed((nuint)VkPrimBatchPoolSize, (nuint)sizeof(VkPendingPrim*));
            }
            for (int i = 0; i < VkPrimBatchPoolSize; i++)
            {
                VkPrimitiveBatch batch = new VkPrimitiveBatch(this, VkPendInitialCapacity, i);
                vkPrimBatchPool[i] = batch;
                front->BatchItems[i] = (VkPendingPrim*)System.Runtime.CompilerServices.Unsafe.AsPointer(
                    ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(batch.Items));
                // A stack, as before: the last created on top, and a returned batch is the next
                // one rented (its lines are the warmest).
                front->BatchFreeRing[i] = i - 1;
            }
            front->BatchFreeTop = VkPrimBatchPoolSize - 1;
            vkPrimBatchRent = 0;
            vkPrimBatchReturn = VkPrimBatchPoolSize;
            if (vkRenderer != null)
                vkRenderer.PrimitiveBatchPool = vkPrimBatchPool;
            vkPendBatch = RentVkPrimitiveBatch();
        }

        // Time the emulation thread spent waiting for the GPU worker to hand a primitive
        // batch back -- the worker is the limiter whenever this is non-zero. Read by the
        // title-bar rate window.
        internal static long PrimBatchWaitTicks;
        private long titlePrimWaitTicks, titleImageWaitTicks, titleGpuBusyTicks;
        private long titleFenceTicks, titleSubmits, titleDraws;
        private readonly long[] titleJobKindTicks = new long[16];
        private long titleBarriers, titleDispatches, titlePasses;
        private long titleClutLoads, titleClutSnaps, titleDecodes, titleUploads, titleReadbacks, titleReadbackTicks;
        private string gpuDebugText = "GPU: -";
        private string systemMetricsText = string.Empty;

        private VkPrimitiveBatch RentVkPrimitiveBatch()
        {
            int rent = vkPrimBatchRent;
            if (rent == Volatile.Read(ref vkPrimBatchReturn))
            {
                // Every batch is in flight: the worker is the limiter and this thread is a
                // whole pool ahead of it. Block -- no spinning -- until a refill's worth has
                // come back. Waiting for each single batch (spin, then the event) woke this
                // thread for every return, about every 15 us: it held a core spinning while
                // the worker it waits on needed it, and the worker paid an event Set per
                // batch. (Never SpinWait's Sleep(1) escalation either: a ~15.6 ms tick.)
                long waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (vkRenderer != null && vkRenderer.IsGpuWorkerThread)
                {
                    // The front end on the worker: the batches come back from jobs it runs.
                    while (rent == Volatile.Read(ref vkPrimBatchReturn) && vkRenderer.RunOneGpuJobInline()) { }
                    PrimBatchWaitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - waitStart;
                    goto rentReady;
                }
                // The worker returns batches; it may be parked below its wake batch.
                vkRenderer?.WakeGpuWorker();
                int target = rent + VkPrimBatchRefill;
                // Dekker pairing with ReturnVkPrimitiveBatch: publish the target and the
                // waiter (full fence), then re-check the count. Either this sees the count
                // reached, or the return that reaches it sees the waiter and sets the event.
                vkPrimBatchReturned.Reset();
                vkPrimBatchWaitTarget = target;
                Interlocked.Exchange(ref vkPrimBatchRenterWaiting, 1);
                while (Volatile.Read(ref vkPrimBatchReturn) - target < 0)
                    vkPrimBatchReturned.Wait();
                Volatile.Write(ref vkPrimBatchRenterWaiting, 0);
                PrimBatchWaitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - waitStart;
            }
        rentReady:

            // Pop. One popper, so no ABA; the CAS only retries when a return pushed in between.
            int top, next;
            do
            {
                top = Volatile.Read(ref front->BatchFreeTop);
                next = front->BatchFreeRing[top];
            }
            while (Interlocked.CompareExchange(ref front->BatchFreeTop, next, top) != top);
            VkPrimitiveBatch batch = vkPrimBatchPool[top];
            Volatile.Write(ref vkPrimBatchRent, rent + 1);
            batch.Count = 0;
            return batch;
        }

        private void ReturnVkPrimitiveBatch(VkPrimitiveBatch batch)
        {
            batch.Count = 0;
            // Push, then count (see the pool comment).
            int top;
            do
            {
                top = Volatile.Read(ref front->BatchFreeTop);
                front->BatchFreeRing[batch.Index] = top;
            }
            while (Interlocked.CompareExchange(ref front->BatchFreeTop, batch.Index, top) != top);
            // Full fence: the count is visible before the waiter flag is read (see
            // RentVkPrimitiveBatch).
            int returned = Interlocked.Increment(ref vkPrimBatchReturn);
            if (Volatile.Read(ref vkPrimBatchRenterWaiting) != 0 && returned - Volatile.Read(ref vkPrimBatchWaitTarget) >= 0)
                vkPrimBatchReturned.Set();
        }

        // How far one present moves the GIF toward its vsync point. The guest's timing follows
        // it, so it is a number of its own, not a pool's size.
        private const int VulkanPresentDrainBudgetIdle = 127;

        private int VulkanPresentDrainBudget()
        {
            int primitiveRoom = unchecked(Volatile.Read(ref vkPrimBatchReturn) - vkPrimBatchRent);
            int imageRoom = Vulkan.VkImageTransferQueue.AvailableCount;
            // A REGLIST qword can issue two GS writes. Leave room for the final
            // primitive/upload handoff so catch-up does not enter a pool wait.
            return Math.Clamp(Math.Min(primitiveRoom - 1, imageRoom - 1) / 2, 0, 4096);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void VkQueuePrim(byte kind, in GSVertex a, in GSVertex b, in GSVertex c, bool odd = false, bool first = false)
        {
            if (vkPendCount == vkPendBatch.Items.Length)
                VkFlushPendingPrims();

            // Write directly into the array slot instead of constructing a temporary
            // VkPendingPrim and copying it in -- one struct copy (three ~48-byte GSVertex
            // fields each) instead of two, on the single hottest per-primitive call in
            // the pipeline.
            ref VkPendingPrim slot = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(vkPendBatch.Items), vkPendCount++);
            slot.Kind = kind;
            slot.A = a;
            slot.B = b;
            slot.C = c;
            slot.Odd = odd;
            slot.First = first;
        }

        private void VkFlushPendingPrims()
        {
            if (vkPendCount == 0)
                return;

            VkPrimitiveBatch batch = vkPendBatch;
            batch.Count = vkPendCount;
            vkPendBatch = RentVkPrimitiveBatch();
            vkPendCount = 0;
            vkRenderer.EnqueuePrimitiveBatch(batch);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private unsafe void VkQueueClutLoadIfNeeded(ulong tex0, ulong texclut)
        {
            if (!vkEnabled || vkRenderer == null || !VkTex0RequestsClutLoad(tex0))
                return;
            // A repeat of the request the worker last received, its palette unwritten since:
            // a no-op there (see VkHardwareRenderer.EnqueueQueueClutLoad).
            if (!vkImageTransferQueue.HasUnpublishedData &&
                *vkRenderer.ClutElideKeyPtr == (tex0 & ClutRequestMask))
            {
                return;
            }

            VkFlushPendingPrims();
            if (vkImageTransferQueue.HasUnpublishedData)
                FlushVulkanImageTransferRowsForGifInterleave();
            ulong tex0Copy = tex0;
            ulong texclutCopy = texclut;
            vkRenderer.EnqueueQueueClutLoad(tex0Copy, texclutCopy);
            // Rows of a host->local transfer still arriving reach VRAM after this load: a
            // repeat of it must reach the worker if they can rewrite the palette.
            if ((trxdir & 0x3UL) == 0 && trxRemainingPixels != 0)
                vkRenderer.NoteVramWriteForClutElide(trxDstBaseBytes, trxDstWidthPixels, trxDstPsm,
                    trxDstX, trxDstY, trxWidth, trxHeight);
        }

        public GsRenderMode RenderMode => renderMode;

        public bool Headless => !rendererEnabled;
        private bool rendererEnabled = true;

        private const uint GS_PMODE = 0x0000;
        private const uint GS_SMODE1 = 0x0010;
        private const uint GS_SMODE2 = 0x0020;
        private const uint GS_SRFSH = 0x0030;
        private const uint GS_SYNCH1 = 0x0040;
        private const uint GS_SYNCH2 = 0x0050;
        private const uint GS_SYNCV = 0x0060;
        private const uint GS_DISPFB1 = 0x0070;
        private const uint GS_DISPLAY1 = 0x0080;
        private const uint GS_DISPFB2 = 0x0090;
        private const uint GS_DISPLAY2 = 0x00A0;
        private const uint GS_EXTBUF = 0x00B0;
        private const uint GS_EXTDATA = 0x00C0;
        private const uint GS_EXTWRITE = 0x00D0;
        private const uint GS_BGCOLOR = 0x00E0;
        private const uint GS_CSR = 0x1000;
        private const uint GS_IMR = 0x1010;
        private const uint GS_BUSDIR = 0x1040;
        private const uint GS_SIGLBLID = 0x1080;

        private const ulong CSR_SIGNAL = 1UL << 0;
        private const ulong CSR_FINISH = 1UL << 1;
        private const ulong CSR_HSINT = 1UL << 2;
        private const ulong CSR_VSINT = 1UL << 3;
        private const ulong CSR_EDWINT = 1UL << 4;
        private const ulong CSR_RESET = 1UL << 9;
        private const ulong CSR_FIELD = 1UL << 13;
        private const ulong CSR_FIFO_EMPTY = 1UL << 14;
        private const ulong CSR_READ_ID_REV = 0x551B0000UL;

        private volatile bool signalPending; // Second SIGNAL waiting for acknowledgement of the first.
        private uint stallSigId;
        private uint stallSigMask;
        // GIF retirement and EE acknowledgement share guest event state. Vulkan
        // jobs do not own or re-publish these notifications.
        private bool gsFinishPending { get => System.Threading.Volatile.Read(ref front->GsFinishPending) != 0; set => System.Threading.Volatile.Write(ref front->GsFinishPending, value ? 1 : 0); }
        public bool HasPendingGsFinish => gsFinishPending;
        private volatile bool gsFinishFired;
        private readonly object finishStateLock = new();

        private unsafe ref ulong trxdir => ref state.VertexRegs->TRXDIR;
        private unsafe ref ulong bitbltbuf => ref state.VertexRegs->BITBLTBUF;
        private unsafe ref ulong trxpos => ref state.VertexRegs->TRXPOS;
        private unsafe ref ulong trxreg => ref state.VertexRegs->TRXREG;
        private unsafe ref uint trxRemainingPixels => ref state.VertexRegs->TRXREMAINING;
        private uint trxSrcBaseBytes, trxSrcWidthPixels, trxSrcX, trxSrcY, trxSrcPsm;

        // TRXDIR=1 (local->host) download cursor. The EE drains this rectangle
        // through the VIF1 reverse FIFO (CHCR.DIR=0 DMA); pixels are packed into
        // the qword stream at their native PSM bit width, row-major over the
        // TRXREG rectangle, exactly mirroring the host->local IMAGE format.
        private uint trxReadX, trxReadY;
        private ulong trxReadBitBuf;
        private int trxReadBitCount;
        private bool trxReadActive;
        private bool trxDirXReverse, trxDirYReverse;
        // Armed TRXDIR=1 download in Vulkan mode: the GPU-serialized transfer stream.
        private unsafe uint* trxDownloadStream;
        private unsafe uint* trxDownloadImage;
        private uint trxDownloadWords, trxDownloadPos, trxDownloadImageWidth;
        private uint trxDstBaseBytes, trxDstWidthPixels, trxDstX, trxDstY, trxWidth, trxHeight, trxWriteX, trxWriteY, trxDstPsm;
        private uint trxDstBlockBase, trxDstGsWidth;
        private uint image24Pending;
        private int image24PendingBytes;
        // Not readonly: swapped out for a fresh instance (instead of .Clear()'d in place,
        // or read-then-mutated across a job boundary) whenever ownership needs to hand
        // off to the GPU worker thread -- UploadImageTransferQueue's internal
        // BeginRecording() shares the same VkGsDevice command-buffer/frame-slot state
        // every other GPU-thread job now owns, so this can never be touched from the EE
        // thread and the GPU thread at overlapping times, even briefly. Confirmed the
        // hard way: an unswapped, still-shared-instance version of this crashed with a
        // native access violation inside BeginRecording on the very first real test run.
        private Vulkan.VkImageTransferQueue vkImageTransferQueueRef = Vulkan.VkImageTransferQueue.Rent();
        private Vulkan.VkImageTransferQueue vkImageTransferQueue
        {
            get => vkImageTransferQueueRef;
            set { vkImageTransferQueueRef = value; front->ImageActive = value != null ? value.ActiveSlot : null; }
        }
        private byte[] vkPendingRestoreStateRef;
        private byte[] vkPendingRestoreState
        {
            get => vkPendingRestoreStateRef;
            set { vkPendingRestoreStateRef = value; front->HasPendingRestore = value != null ? 1 : 0; }
        }
        private int vkPendingRestoreVramOffset;

        // Per-frame composite tracker. When an image transfer lands on a page that backs a
        // GL render target, the EXACT written rectangle is queued here (per framebuffer base)
        // — CHEAP, no decode/GL on the GIF path. The rects are decoded and uploaded into their
        // FBOs once per frame at present time (FlushPendingComposites), so the FBO holds
        // primitives AND transfers coherently like the software path keeps everything in VRAM.
        //
        // We store EXACT rects, never a coalesced bounding box: in GL mode primitive draws go
        // to the FBO only, NOT to VRAM, so VRAM for a render-target page is black wherever a
        // primitive (but no transfer) drew. A bounding box would decode those primitive-only
        // gaps as black and stomp the FBO's primitives — that blacked out the whole boot.
        // Each transfer rect is fully written to VRAM, so decoding it back is correct.
        //
        // Per-transfer decode+upload throttled streaming loads into a deadlock, so this MUST
        // stay once-per-frame.
        private struct CompositeRect
        {
            public uint SrcWidthPixels;
            public uint SrcPsm;
            public int X, Y, W, H;
        }
        private readonly Dictionary<uint, List<CompositeRect>> pendingComposites = new Dictionary<uint, List<CompositeRect>>();
        private int pendingCompositeRectCount;
        private const int MaxPendingCompositeRects = 4096;

        private uint gsRegLogCount;
        private uint gsPackedTraceCount;
        private uint gsAdcCullTraceCount;
        private uint gsAdFbp70TraceCount;
        private uint gsVertexTraceCount;
        private uint gsDisplayVertexTraceCount;
        private uint gsTransferTraceCount;
        private uint currentTransferIndex;
        private uint currentTransferNonZeroPixels;
        private uint currentTransferNonZeroQwords;
        private uint currentTransferFirstNonZero;
        private ulong currentTransferFirstQword;
        private uint presentedPixelWriteCount;
        private bool frameDirty { get => front->FrameDirty != 0; set => front->FrameDirty = value ? 1 : 0; }
        private bool displaySelectionDirty;
        private bool pendingVulkanVblankPresent;
        private VulkanDisplaySnapshot pendingVulkanDisplay;
        private ref bool vkScaleModeDirty => ref frontExtra->ScaleModeDirty;
        private ref int vkSameScaleRebuildRequested => ref frontExtra->SameScaleRebuildRequested;

        // Ctrl+F9 explicitly rebuilds the framebuffer cache at the current
        // resolution. Bit 1 is independent of ordinary GS/GIF revalidation.
        public void RequestSameScaleRebuild() => Interlocked.Or(ref vkSameScaleRebuildRequested, 2);

        // GIF CTRL.RST invalidates bindings but does not discard enhanced pixels.
        // In stream order: the first draw or present after it takes the request.
        public void NotifyGifReset()
        {
            if (QueueFront)
            {
                QueueSimple(FrontRecord.GifReset);
                return;
            }
            if (vkEnabled && vkRenderer != null)
                Interlocked.Or(ref vkSameScaleRebuildRequested, 1);
        }

        private ref int vkQueuedRenderLines => ref frontExtra->QueuedRenderLines;
        private ref float vkQueuedRenderScale => ref frontExtra->QueuedRenderScale;
        // For fixed-height output, the physical scale depends on DISPLAY's
        // programmed picture height as well as the requested setting.
        private int vkQueuedPictureLines = -1;
        private ref bool vkPictureGeometryDirty => ref frontExtra->PictureGeometryDirty;

        private bool VulkanPictureScaleChanged(int pictureLines, int requestedLines)
        {
            if (requestedLines <= 0 || pictureLines <= 0)
                return false;
            if (vkQueuedPictureLines <= 0)
                return true;
            // A one-line interlace/field difference is within the renderer's
            // established 1/128 scale tolerance; don't repeatedly resize images.
            double oldScale = (double)requestedLines / vkQueuedPictureLines;
            double newScale = (double)requestedLines / pictureLines;
            return Math.Abs(newScale - oldScale) > oldScale / 128.0;
        }

        private struct VulkanDisplaySnapshot
        {
            internal GSState.DisplayCircuit Circuit1, Circuit2;
            internal ulong Pmode, Smode2, Background, Extbuf, Extwrite;
        }
        private readonly HashSet<uint> populatedFrameBases = new HashSet<uint>();

        public bool ShowDirty { get; set; } = false;

        private int frameSkipInterval;
        private ulong gsFrameSerial;
        private bool rasterizeCurrentFrame { get => front->RasterizeCurrentFrame != 0; set => front->RasterizeCurrentFrame = value ? 1 : 0; }
        private bool usesDisplayFlipBoundaries;

        private long fpsWindowStartMilliseconds;
        private ulong fpsWindowStartGeneratedFrames;
        private ulong fpsWindowStartVblanks;
        private bool displayRegistersWritten;
        private ulong internalFrameCount;
        private ulong fpsWindowStartInternalFrames;
        private long generatedFrameCount;
        private double currentGeneratedFps;
        private double currentVblankRate;
        private double currentEeMips;
        private double currentIopMips;
        private double currentVu0mVips;
        private double currentVu1mVips;
        private string eeInstructionRateText = "0.0 IPS";
        private string iopInstructionRateText = "0.0 IPS";
        private int csrFieldBit;

        public EE.EE eeCpu;
        public IOP.IOP iopCpu;

        public void linkEE(ref EE.EE cpu) => eeCpu = cpu;
        public void linkIOP(ref IOP.IOP cpu) => iopCpu = cpu;

        public double CurrentPresentFps => currentGeneratedFps;
        public double CurrentGeneratedFps => currentGeneratedFps;
        public double CurrentVblankRate => currentVblankRate;
        public double CurrentEeMips => currentEeMips;
        public double CurrentIopMips => currentIopMips;
        public double CurrentVu0mVips => currentVu0mVips;
        public double CurrentVu1mVips => currentVu1mVips;
        public double CurrentVblankFps => video.NominalFieldRateHz;
        public double NominalVideoFieldRate => video.NominalFieldRateHz;

        public void SetFrameSkip(int frames)
        {
            frameSkipInterval = frames <= 0 ? 0 : frames;
            rasterizeCurrentFrame = ShouldRasterizeFrame(gsFrameSerial);
        }


        private bool ShouldRasterizeFrame(ulong serial)
        {
            if (frameSkipInterval <= 0)
                return true;

            ulong period = (ulong)frameSkipInterval + 1UL;
            // An odd period alternates which side of a two-buffer flip is rendered.
            // If the requested period is even, extend it by one rather than starving
            // the same display page forever.
            if ((period & 1UL) == 0)
                period++;
            return (serial % period) == 0;
        }

        // Debug speed mode.  This keeps GIF/GS register/vertex state moving but
        // can skip the expensive software rasterizer and only submit a host blit
        // every N completed frame boundaries.  This is for deep emulation debug
        // runs where CPU/DMAC/VIF/VU progress matters more than visual output.
        private bool noRender { get => System.Threading.Volatile.Read(ref front->NoRender) != 0; set => System.Threading.Volatile.Write(ref front->NoRender, value ? 1 : 0); }
        private bool debugGraphicsLightMode { get => front->DebugGraphicsLightMode != 0; set => front->DebugGraphicsLightMode = value ? 1 : 0; }
        private bool debugSkipPrimitiveRasterization { get => front->DebugSkipPrimitiveRasterization != 0; set => front->DebugSkipPrimitiveRasterization = value ? 1 : 0; }
        private bool debugRenderCurrentFrame { get => front->DebugRenderCurrentFrame != 0; set => front->DebugRenderCurrentFrame = value ? 1 : 0; }
        private int debugPresentFrameInterval = 30;
        private ulong debugCompletedFrameCount;

        // Host presentation throttle.  Presenting every primitive/register write
        // is far too slow, but relying only on GS FINISH/VBlank can leave the Win32
        // window stale until an expose/minimize event.  Keep GS drawing fully
        // asynchronous and submit at most one host blit per interval while dirty.
        private long nextHostPresentTicks;
        private const long HostPresentIntervalTicks = TimeSpan.TicksPerSecond / 60;

        public uint PixelWriteCount => presentedPixelWriteCount;
        public ulong CurrentPrim => System.Threading.Volatile.Read(ref state.PRIM);
        public bool InVBlank => video.InVBlank;
        public bool FrameReady => video.FrameReady;
        public int Scanline => video.Scanline;
        // Timing API: one increment per emulated GS vblank-start event. Consumers
        // that need PS2 video time, such as CDVD RTC, should use this rather than
        // debug/display counters.
        public ulong VBlankStartCount => video.VBlankStartCount;

        public bool IsPalVideoMode => video.IsPalMode;
        public HWController.CycleVideoMode VideoMode => video.Mode;
        public ulong RefreshRateHz => video.RefreshRateHz;
        public double RefreshScale => video.RefreshScale;
        // A frame is counted only when the GS publishes new visible output.
        // Swapchain presents are tracked separately by the Vulkan device and may repeat
        // the previous image to satisfy the host refresh rate.
        public ulong FrameCounter => vkEnabled
            ? vkRenderer?.PresentedOutputFrameCount ?? 0UL
            : unchecked((ulong)System.Threading.Interlocked.Read(ref generatedFrameCount));
        public ulong RenderedFrameCounter => FrameCounter;
        public ulong PresentedFrameCounter => vkRenderer?.PresentedFrameCount ?? FrameCounter;
        public int GpuJobQueueDepth => vkRenderer?.GpuJobQueueDepth ?? -1;
        public bool GpuWorkerParked => vkRenderer?.GpuWorkerParked ?? false;
        public bool GpuWorkerAlive => vkRenderer?.GpuWorkerAlive ?? false;
        internal bool DedicatedGifWorkerEnabled => false;
        public ulong CSR => ReadCsrSnapshot();
        public ulong IMR => System.Threading.Volatile.Read(ref state.IMR);
        public bool FinishPending => (System.Threading.Volatile.Read(ref state.CSR) & CSR_FINISH) != 0;
        public bool SignalQueued => System.Threading.Volatile.Read(ref signalPending);
        public uint DisplayWidth1 => unchecked((uint)System.Threading.Volatile.Read(ref state.Display[0].Width));
        public uint DisplayHeight1 => unchecked((uint)System.Threading.Volatile.Read(ref state.Display[0].Height));
        public uint DisplayWidth2 => unchecked((uint)System.Threading.Volatile.Read(ref state.Display[1].Width));
        public uint DisplayHeight2 => unchecked((uint)System.Threading.Volatile.Read(ref state.Display[1].Height));

        internal void FitPicture(int width, int height) => host.FitPicture(width, height, width, height);

        public PS2Vulkan(GraphicsSystem host)
        {
            this.host = host;
            InitializeFrontState();
            renderMode = GsRenderMode.Vulkan;
            InitializeVkPrimitiveBatchPool();

            host.LinkResize(() => vkRenderer?.NoteSurfaceResized());

            instance = this;
            BindFrontToGif(true);
            video = new Video(OnVBlankStart, OnVBlankEnd, OnHBlankStart, OnHBlankEnd, OnGsVSync);
            Reset();
        }

        // The console shut down: the Vulkan renderer goes, with the device, its buffers and its
        // pipelines. The GS front end stays, as emitted code holds its addresses; Init attaches
        // a new renderer to it.
        public void ReleaseRenderer()
        {
            Vulkan.VkHardwareRenderer renderer = vkRenderer;
            if (renderer == null)
                return;
            FinishDownloads();
            SyncFront();
            downloadCounted = false;
            renderer.DeferredUploadsPending = false;
            vkPendCount = 0;
            vkFrameActive = false;
            renderer.EnqueueDiscardPendingWork();
            // Nothing may be drawn here: the window already belongs to the menu.
            renderer.WaitForGpuJobsIdle();
            frontQueueActive = false;
            *FrontQueueLive = 0;
            // First, as the front state points into what goes with it.
            vkRenderer = null;
            renderer.Dispose();
        }

        // Stops only PS2 rendering. The host-owned window/UI stay alive.
        public void Dispose()
        {
            if (vkDisposed)
                return;
            vkDisposed = true;
            BindFrontToGif(false);
            try
            {
                ReleaseRenderer();

                // The upload queue this instance held goes back to the shared pool.
                vkImageTransferQueue?.Return();
                vkImageTransferQueue = null;
                PX86.PS2Emulator.GS.Vulkan.VkImageTransferQueue.ReleasePoolPages();
                host.LinkResize(null);
                // Native front-end buffers do not belong to Vulkan. All GPU work
                // has been drained above, so they can be released at TearDown.
                unsafe
                {
                    System.Runtime.InteropServices.NativeMemory.Free(packedRun);
                    packedRun = null;
                    System.Runtime.InteropServices.NativeMemory.Free(drawFlags);
                    drawFlags = null;
                    System.Runtime.InteropServices.NativeMemory.Free(primitiveStreamPtr);
                    primitiveStreamPtr = null;
                }
                state.Dispose();
                vkPrimBatchPool = null;
                vkPrimBatchReturned.Dispose();
            }
            finally
            {
                if (ReferenceEquals(instance, this))
                    instance = null;
            }
        }

        public void NoRender()
        {
            // NoRender is a GS sink, not a window shutdown. Keep the renderer/window
            // alive and simply stop accepting or presenting GS work.
            // The front queue can still contain a present that submits GPU jobs.
            // Finish those records before touching worker-owned state or releasing
            // the swapchain; a GPU-job fence alone does not drain the front queue.
            // Before the flag: a run the worker is in the middle of would wait forever for
            // MarkFrameDirty to record its frame.
            SyncFront();
            noRender = true;

            frameDirty = false;
            displaySelectionDirty = false;
            primitiveStream.Reset(state.CurrentPrimType);

            // Drop any transfer already being accumulated. Future GIF/GS payload is
            // rejected by the existing noRender guards and GIF SetNoRender path.
            EndVramTransferWriteBatch();
            trxRemainingPixels = 0;
            trxWidth = trxHeight = 0;
            trxWriteX = trxWriteY = 0;
            image24Pending = 0;
            image24PendingBytes = 0;
            vkImageTransferQueue.Clear();

            // Discard CPU-side Vulkan geometry/config queues without Flush(): NoRender
            // must never turn queued GS work into a final GPU draw on the way out.
            // Drop our own not-yet-enqueued primitive buffer outright (same intent as
            // DiscardPendingWork below) rather than flushing it as a job -- that job is
            // enqueued so it lands in-order relative to already-queued draw jobs rather
            // than racing the GPU thread's own mutation of the same batch-tracking
            // fields -- it can only stop FUTURE work from combining with stale state,
            // not retroactively cancel anything already handed to the GPU thread.
            vkPendCount = 0;
            // DiscardPendingWork() resets the GPU-thread's own hasCfg -- invalidate the
            // matching EE-side "last applied" caches so a later VkApplyState() can't see
            // its own stale pre-discard cache match and wrongly skip re-applying state
            // the GPU thread no longer actually has.
            vkHasLastTexturedCfg = false;
            vkHasLastUntexturedCfg = false;
            if (vkRenderer != null) vkRenderer.EnqueueDiscardPendingWork();

            PX86.PS2Emulator.HWController.Gif.instance?.SetNoRender(true);

            // Relinquish the shared HWND swapchain after the GPU worker drains.
            // Keep all device, shader and GS VRAM resources alive for the next boot.
            vkRenderer?.YieldSharedPresentation();
            ReleaseSessionPages();
        }

        // The queues between the front end and the GPU worker are fixed blocks sized for the
        // heaviest scene. Nothing is queued now, so what this session filled of them goes back.
        private void ReleaseSessionPages()
        {
            Vulkan.VkImageTransferQueue.ReleasePoolPages();
            PageRelease.Clear(FrontQueueData, (nuint)FrontQueueBytes);
            if (vkPrimBatchPool != null)
                foreach (VkPrimitiveBatch batch in vkPrimBatchPool)
                    PageRelease.Clear(front->BatchItems[batch.Index], (nuint)batch.Items.Length * (nuint)sizeof(VkPendingPrim));
            vkRenderer?.ReleaseStreamPages();
        }

        public void DisableGIF(int path)
        {
            PX86.PS2Emulator.HWController.Gif.instance?.DisablePath(path);
        }

        public void SetRendererEnabled(bool enabled)
        {
            rendererEnabled = enabled;
        }

        public void SetDebugGraphicsLightMode(bool enabled, int presentFrameInterval, bool skipPrimitiveRasterization)
        {
            debugGraphicsLightMode = enabled;
            debugSkipPrimitiveRasterization = enabled && skipPrimitiveRasterization;
            debugPresentFrameInterval = presentFrameInterval <= 0 ? 0 : presentFrameInterval;
            debugCompletedFrameCount = 0;
            debugRenderCurrentFrame = !enabled || debugPresentFrameInterval != 0;

            if (enabled)
                frameDirty = false;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool CurrentScissorRejectsAllPixels()
        {
            ref GSState.FrameContext c = ref state.Context[state.CurrentContext];
            return c.SCAX1 < c.SCAX0 || c.SCAY1 < c.SCAY0;
        }

        private bool SkipPrimitiveRasterization =>
            noRender ||
            !rasterizeCurrentFrame ||
            CurrentScissorRejectsAllPixels() ||
            (debugGraphicsLightMode && debugSkipPrimitiveRasterization && !debugRenderCurrentFrame);

        public void Reset() => Reset(coldBoot: true);

        private unsafe void Reset(bool coldBoot)
        {
            if (coldBoot && vkRenderer != null)
            {
                // The producer still owns unsubmitted primitives/IMAGE words.
                // Do not publish them merely because the reset enqueues a job.
                vkRenderer.DeferredUploadsPending = false;
                vkPendCount = 0;

                // The GPU worker executes this AFTER all old jobs and BEFORE
                // the next game's jobs. No blocking fence or worker shutdown.
                vkRenderer.EnqueueDiscardPendingWork();
                vkRenderer.EnqueueGpuJob(vkRenderer.ColdResetGsState);
            }

            state.Reset();
            SyncPcrtcShadow();
            vkScaleModeDirty = true;
            vkQueuedRenderLines = -1;
            vkQueuedRenderScale = -1f;
            vkQueuedPictureLines = -1;
            vkPictureGeometryDirty = true;
            vkDrawTargetDirty = true;
            vkTexturedConfigDirty = true;
            vkUntexturedConfigDirty = true;
            vkHasAppliedConfig = false;
            vkLastConfigWasUntextured = false;
            vkHasLastTexturedCfg = false;
            vkHasLastUntexturedCfg = false;
            vkLastBoundTargetKey = uint.MaxValue;
            vkLastBoundTargetW = -1;
            vkLastBoundTargetH = -1;
            vkSeenRenderTargetEpoch = ulong.MaxValue;
            vkPendCount = 0;
            video.Reset(coldBoot);
            primitiveStream.Reset(state.CurrentPrimType);

            // Same desync as WriteIMR's signal-unmask branch: clearing GS's own
            // signalPending here without telling Gif.cs would leave its
            // signalStalled/stopped permanently true after a GS reset.
            signalPending = false;
            PX86.PS2Emulator.HWController.Gif.instance?.ReleaseSignalStall();
            stallSigId = 0;
            stallSigMask = 0;
            gsFinishPending = false;
            gsFinishFired = false;
            bitbltbuf = trxpos = trxreg = trxdir = 0;
            downloadCounted = false;
            trxRemainingPixels = trxDstBaseBytes = trxDstWidthPixels = trxDstX = trxDstY = trxWidth = trxHeight = trxWriteX = trxWriteY = trxDstPsm = 0;
            trxSrcBaseBytes = trxSrcWidthPixels = trxSrcX = trxSrcY = trxSrcPsm = 0;
            trxDstBlockBase = trxDstGsWidth = 0;
            trxReadX = trxReadY = 0;
            trxReadBitBuf = 0;
            trxReadBitCount = 0;
            trxReadActive = false;
            trxDirXReverse = trxDirYReverse = false;
            trxDownloadStream = null;
            trxDownloadImage = null;
            trxDownloadWords = trxDownloadPos = trxDownloadImageWidth = 0;
            image24Pending = 0;
            image24PendingBytes = 0;
            gsRegLogCount = 0;
            gsPackedTraceCount = 0;
            gsAdcCullTraceCount = 0;
            gsAdFbp70TraceCount = 0;
            gsVertexTraceCount = 0;
            gsDisplayVertexTraceCount = 0;
            gsTransferTraceCount = 0;
            currentTransferIndex = 0;
            currentTransferNonZeroPixels = 0;
            currentTransferNonZeroQwords = 0;
            currentTransferFirstNonZero = 0;
            currentTransferFirstQword = 0;
            presentedPixelWriteCount = 0;
            frameDirty = false;
            displaySelectionDirty = false;
            pendingVulkanVblankPresent = false;
            pendingVulkanDisplay = default;
            PX86.PS2Emulator.HWController.Gif.instance?.ClearPresentPoint();
            populatedFrameBases.Clear();
            lastPopulatedFrameBase = uint.MaxValue;
            gsFrameSerial = 0;
            displayRegistersWritten = false;
            internalFrameCount = 0;
            fpsWindowStartInternalFrames = 0;
            rasterizeCurrentFrame = ShouldRasterizeFrame(gsFrameSerial);
            usesDisplayFlipBoundaries = false;
            previousInterlacedFieldArgb = Array.Empty<uint>();
            currentInterlacedFieldArgb = Array.Empty<uint>();
            previousInterlacedFieldWidth = 0;
            previousInterlacedFieldHeight = 0;
            fpsWindowStartMilliseconds = 0;
            fpsWindowStartGeneratedFrames = 0;
            fpsWindowStartVblanks = 0;
            generatedFrameCount = 0;
            currentGeneratedFps = 0.0;
            currentVblankRate = 0.0;
            currentEeMips = 0.0;
            currentIopMips = 0.0;
            currentVu0mVips = 0.0;
            currentVu1mVips = 0.0;
            csrFieldBit = 0;

            pendingComposites.Clear();
            pendingCompositeRectCount = 0;

            if (coldBoot)
            {
                // NoRender is a host mode, not a GS register. Never preserve
                // it (or pending savestate uploads) across two separate games.
                noRender = false;
                nextHostPresentTicks = 0;
                vkPendingRestoreState = null;
                vkPendingRestoreVramOffset = 0;
            }

            vkImageTransferQueue.Clear();
            host.SetCaptionRates(string.Empty);
        }

        public void Tick() => Advance(1);

        // Advance the GS by the number of cycles the EE just executed, in one
        // call, instead of looping Tick() per cycle.  Video.Advance jumps over
        // whole scanlines internally.  PresentDirtyAtHostRate is wall-clock
        // throttled, so running it once per batch is strictly cheaper.
        public void Advance(int cycles)
        {
            // GS video timing still advances in NoRender mode, but there is no reason
            // to touch dirty-present pacing or renderer work.
            if (noRender)
            {
                video.Advance(cycles);
                return;
            }

            if (ShowDirty)
                PresentDirtyAtHostRate();

            PresentPendingVulkanVblankFrame();
            video.Advance(cycles);
            // A vblank raised just now is shown now: the frame is what the GS holds at
            // the vblank, before the EE services the edge. Left to the next advance, the
            // EE's handler has already flipped and sent the next frame's first draws --
            // PATH1 publishes go straight to the GS, past the GIF's present point -- so
            // the snapshot's buffer was shown with those draws (a clear) already in it.
            PresentPendingVulkanVblankFrame();
        }

        public void MarkFrameDirty()
        {
            if (noRender)
                return;

            frameDirty = true;
            ref GSState.FrameContext c = ref state.Context[state.CurrentContext];
            if (c.FBW != 0)
            {
                // Called once per primitive run; the base is almost always the one
                // already recorded, so the set is only touched when it changes.
                uint frameBase = GSVram.FrameBaseBytes(c.FBP);
                if (frameBase != lastPopulatedFrameBase)
                {
                    populatedFrameBases.Add(frameBase);
                    lastPopulatedFrameBase = frameBase;
                }
            }
        }

        private ref uint lastPopulatedFrameBase => ref front->LastPopulatedFrameBase;

        private void MarkDisplaySelectionDirty() => displaySelectionDirty = true;

        private bool SelectedDisplayHasRenderedContent()
        {
            int circuit = PickDisplayCircuit();
            return circuit >= 0 && populatedFrameBases.Contains(GSVram.FrameBaseBytes(state.Display[circuit].DBP));
        }

        private bool IsDisplayOrDrawTarget(uint baseBytes, uint fbwPixels, uint psm)
        {
            if (fbwPixels == 0)
                return false;

            for (int i = 0; i < 2; i++)
            {
                var d = state.Display[i];
                if (d.DBW != 0 && GSVram.FrameBaseBytes(d.DBP) == baseBytes && (d.DBW * 64u) == fbwPixels && PsmStorageCompatible(d.PSM, psm))
                    return true;
            }

            for (int i = 0; i < 2; i++)
            {
                var c = state.Context[i];
                if (c.FBW != 0 && GSVram.FrameBaseBytes(c.FBP) == baseBytes && c.FBW == fbwPixels && PsmStorageCompatible(c.PSM, psm))
                    return true;
            }

            return false;
        }

        // A frame buffer and an image transfer that touch the SAME VRAM page can use
        // different but storage-compatible pixel formats (e.g. a PSMCT32 upload into a
        // PSMCT24 display buffer — both 32-bit storage). Requiring an exact PSM match
        // made such transfers fail the visible-target test, so the screen they wrote
        // (a load screen uploaded this way) was never marked dirty and only appeared at the next
        // DISPFB flip. Match on storage class instead of the exact format.
        private static bool PsmStorageCompatible(uint a, uint b)
            => a == b || (GSPsm.Is32(a) && GSPsm.Is32(b)) || (GSPsm.Is16(a) && GSPsm.Is16(b));

        private void MarkTransferDirtyIfVisible()
        {
            if (IsDisplayOrDrawTarget(trxDstBaseBytes, trxDstWidthPixels, trxDstPsm))
            {
                populatedFrameBases.Add(trxDstBaseBytes);
                frameDirty = true;
            }
        }

        // Queue the EXACT rectangle written by the current transfer for its framebuffer base.
        // No decode and no GL here — that work is deferred to FlushPendingComposites() at
        // present time (once per frame). WriteHwreg calls this once per qword, so the same
        // rect repeats during one transfer; we collapse the trailing duplicate to avoid
        // re-decoding/re-uploading the identical region thousands of times.

        // Decode each pending transfer rect from VRAM and upload it into its FBO so the render
        // target holds primitives AND image transfers coherently. Called once per frame from
        // Present() (GL branch) before HasPresentTarget is queried, so the composite bumps the
        // target's draw serial and the freshly-composited page presents from the FBO.

        // Decode a rectangular VRAM region [x,y,w,h] in framebuffer-pixel coordinates into a
        // row-major ARGB array. Mirrors DecodeDisplayArgbDirect but for an arbitrary region
        // with no field-line expansion (used by the per-frame FBO composite path).

        public void PresentDirtyAtHostRate()
        {
            if (!ShowDirty || !rasterizeCurrentFrame || !frameDirty || Headless)
                return;

            long now = DateTime.UtcNow.Ticks;
            if (now < nextHostPresentTicks)
                return;

            Present();
            frameDirty = false;
            nextHostPresentTicks = now + HostPresentIntervalTicks;
        }

        // A tag resets the GIF's temporary Q. Only a subsequent RGBAQ write
        // copies that temporary value into the GS vertex register.
        public void BeginGifTag()
        {
            if (QueueFront)
            {
                QueueSimple(FrontRecord.BeginTag);
                return;
            }
            state.PackedQBits = 0x3F800000u;
        }
        public void Present()
        {
            
            if (noRender)
                return;

            if (DedicatedGifWorkerEnabled && PX86.PS2Emulator.HWController.Gif.instance != null)
            {
                PX86.PS2Emulator.HWController.Gif.instance.QueueGsPresent();
                return;
            }

            PresentFromGifWorker();
        }

        // Presenting a vblank's frame. With the front end on the worker, the present is queued as
        // a Present record in stream order -- the display snapshot and the PCRTC mode taken here,
        // where the EE wrote them -- and the emulation thread goes on with the next frame, waiting
        // only for the previous frame's present (one frame in flight). Nothing the EE sees depends
        // on it. clearDirty: the caller's frame-dirtiness reset goes in the queue with it. True
        // when that reset was queued.
        internal bool PresentFromGifWorker(bool clearDirty = false)
        {
            if (QueueFront && vkEnabled && !noRender && !Headless && vkRenderer != null && vkPendingRestoreState == null)
                return QueuePresent(clearDirty);
            PresentFromGifWorkerInline();
            return false;
        }

        private bool QueuePresent(bool clearDirty)
        {
            if (!pendingVulkanVblankPresent)
            {
                GSState pv = PcrtcView;
                pendingVulkanDisplay.Circuit1 = pv.Display[0];
                pendingVulkanDisplay.Circuit2 = pv.Display[1];
                pendingVulkanDisplay.Pmode = pv.PMODE;
                pendingVulkanDisplay.Smode2 = state.SMODE2;
                pendingVulkanDisplay.Background = pv.BGCOLOR;
                pendingVulkanDisplay.Extbuf = pv.EXTBUF;
                pendingVulkanDisplay.Extwrite = pv.EXTWRITE;
                pendingVulkanVblankPresent = true;
            }
            // The GIF presents this frame itself when its drain reaches the vsync point; until
            // then only move it toward the point.
            PX86.PS2Emulator.HWController.Gif gifAtPresent = PX86.PS2Emulator.HWController.Gif.instance;
            if (gifAtPresent != null && gifAtPresent.PresentPointPending)
            {
                // The budget is the pools' room with nothing in flight: the emulation thread never
                // rents from them here (the front end is the worker's), and the worker's progress
                // must not decide how far the GIF gets.
                if (clearDirty)
                    QueueSimple(FrontRecord.ClearFrameDirty);
                gifAtPresent.DrainTowardPresentPoint(VulkanPresentDrainBudgetIdle);
                return clearDirty;
            }
            byte* p = FrontReserve(FrontRecord.Present, sizeof(QueuedPresent), out FrontRecordHeader* h);
            QueuedPresent* q = (QueuedPresent*)p;
            q->Display = pendingVulkanDisplay;
            q->Smode1 = state.SMODE1;
            q->PalMode = video.IsPalMode ? 1 : 0;
            q->RequestedLines = Vulkan.VkSurfaceCache.RequestedRenderLines;
            q->RequestedScale = Vulkan.VkSurfaceCache.RequestedRenderScale;
            q->DumpLabel = Diagnostics.Headless.ClaimDump();
            q->ClearDirty = clearDirty ? 1 : 0;
            q->Producer = Environment.CurrentManagedThreadId;
            q->Mxcsr = ReadMxcsr();
            FrontCommit();
            pendingVulkanVblankPresent = false;
            WaitForPreviousPresent();
            return clearDirty;
        }

        // The SSE control word: the present's float math (the display rectangles) rounds as it did
        // on the emulation thread, whose word the EE's chain leaves in place there.
        private static readonly delegate* unmanaged<uint> ReadMxcsr = (delegate* unmanaged<uint>)BuildMxcsrAccess(false);
        private static readonly delegate* unmanaged<uint, void> WriteMxcsr = (delegate* unmanaged<uint, void>)BuildMxcsrAccess(true);
        private static void* BuildMxcsrAccess(bool write)
        {
            var x = new PX86.PS2Emulator.EE.JITx86.X64Emitter();
            x.SubRspImm32(8);
            if (write)
            {
                x.MovMem32(PX86.PS2Emulator.EE.JITx86.X64Reg.RSP, 0, PX86.PS2Emulator.EE.JITx86.X64Reg.RCX);
                x.Ldmxcsr(PX86.PS2Emulator.EE.JITx86.X64Reg.RSP, 0);
            }
            else
            {
                x.Stmxcsr(PX86.PS2Emulator.EE.JITx86.X64Reg.RSP, 0);
                x.Mov32(PX86.PS2Emulator.EE.JITx86.X64Reg.RAX, PX86.PS2Emulator.EE.JITx86.X64Reg.RSP, 0);
            }
            x.AddRspImm32(8);
            x.Ret();
            return (void*)PX86.PS2Emulator.EE.JITx86.JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
        }

        // The worker: a queued present.
        // Its enqueues publish deferred uploads as the emulation thread's did (UploadPublisherId).
        private void RunQueuedPresent(QueuedPresent* q)
        {
            // The jobs ahead of it run first, as the worker runs them back to back once the
            // queue the inline present waited for is drained: its present slot is then free.
            while (vkRenderer.RunOneGpuJobInline()) { }
            bool presented;
            Vulkan.VkHardwareRenderer.PublishAsThread = q->Producer;
            uint workerMxcsr = ReadMxcsr();
            WriteMxcsr(q->Mxcsr);
            InFrontPresent = true;
            try
            {
                presented = PresentVulkanFrame(in q->Display, q->Smode1, q->PalMode != 0, q->RequestedLines,
                    q->RequestedScale, q->DumpLabel, imageRowsAfter: true);
            }
            finally
            {
                InFrontPresent = false;
                WriteMxcsr(workerMxcsr);
                Vulkan.VkHardwareRenderer.PublishAsThread = 0;
            }
            if (presented)
                FlushVulkanImageTransferRowsForGifInterleave();
            else
                Diagnostics.Headless.RepostDump(q->DumpLabel);
            if (q->ClearDirty != 0)
            {
                frameDirty = false;
                displaySelectionDirty = false;
            }
        }

        private struct QueuedPresent
        {
            public VulkanDisplaySnapshot Display;
            public ulong Smode1;
            public int PalMode, RequestedLines;
            public float RequestedScale;
            public int DumpLabel, ClearDirty, Producer;
            public uint Mxcsr;
        }

        private void PresentFromGifWorkerInline()
        {
            SyncFront();
            if (noRender || Headless)
                return;

            // GIF's own qword-level draining (path1Queue/path2Queue/path3Queue ->
            // GS register writes) is driven reactively, on the same call stack as
            // whatever enqueues new data (VU1's XGKICK, VIF1's DMA writes -- see
            // Gif.cs's many DrainInline() call sites). There is no independent
            // per-frame tick that keeps chipping away at an already-queued backlog
            // once the producer stops producing. This DrainBeforePresent() call
            // used to run here for a DIFFERENT reason (forcing a synchronous drain
            // so Present() never showed a partially-applied frame) and was removed
            // when the GPU worker thread's strict FIFO job ordering made that
            // specific guarantee redundant -- but removing it also silently deleted
            // the only periodic nudge that let GIF's own parser keep making forward
            // progress independent of new production. Without it, once VU1 enters
            // a legitimate idle-loop (or any other reason it stops issuing new
            // XGKICKs) while path1Queue still holds real, undrained data, that
            // backlog sits frozen forever -- proven live: 46,010 qwords static
            // across multiple checks, GS CSR=0 the whole time (not the unrelated
            // SIGNAL-collision stall), VU1 spinning in a closed self-loop waiting
            // to be redirected by a VIF1 command that itself can't proceed because
            // GIF never finishes signaling completion of the already-queued work.
            if (vkEnabled)
            {
                if (!pendingVulkanVblankPresent)
                {
                    GSState pv = PcrtcView;
                    pendingVulkanDisplay.Circuit1 = pv.Display[0];
                    pendingVulkanDisplay.Circuit2 = pv.Display[1];
                    pendingVulkanDisplay.Pmode = pv.PMODE;
                    pendingVulkanDisplay.Smode2 = state.SMODE2;
                    pendingVulkanDisplay.Background = pv.BGCOLOR;
                    pendingVulkanDisplay.Extbuf = pv.EXTBUF;
                    pendingVulkanDisplay.Extwrite = pv.EXTWRITE;
                    pendingVulkanVblankPresent = true;
                }
                if (vkRenderer == null)
                {
                    VulkanBeginIfNeeded();
                    if (vkRenderer == null)
                    {
                        PX86.PS2Emulator.HWController.Gif.instance?.ClearPresentPoint();
                        return;
                    }
                }
                // The GIF presents this frame itself when its drain reaches the vsync
                // point; until then only move it toward the point.
                PX86.PS2Emulator.HWController.Gif gifAtPresent = PX86.PS2Emulator.HWController.Gif.instance;
                if (gifAtPresent != null && gifAtPresent.PresentPointPending)
                {
                    gifAtPresent.DrainTowardPresentPoint(VulkanPresentDrainBudget());
                    return;
                }
            }
            else
                PX86.PS2Emulator.HWController.Gif.instance?.DrainBeforePresent();

            if (vkEnabled)
            {
                int dumpLabel = Diagnostics.Headless.ClaimDump();
                if (PresentVulkanFrame(in pendingVulkanDisplay, state.SMODE1, video.IsPalMode,
                        Vulkan.VkSurfaceCache.RequestedRenderLines, Vulkan.VkSurfaceCache.RequestedRenderScale, dumpLabel))
                    pendingVulkanVblankPresent = false;
                else
                    Diagnostics.Headless.RepostDump(dumpLabel);
            }
        }

        // The Vulkan half of a present: the display circuits from the snapshot and the PCRTC mode
        // (SMODE1, PAL) as they stood when it was decided, the pending primitives and image rows
        // flushed, a render-scale change ordered before it, and the present job. Runs where the
        // front end runs -- inline after a drain, or as a queued Present record on the worker.
        // False when the renderer could not begin a frame (nothing done).
        // imageRowsAfter: the received IMAGE rows are not published here; the caller publishes them
        // after the present -- where the inline present's FlushVulkanImageTransferRowsForGifInterleave
        // lands: queued as a record from the emulation thread, it runs on the worker after the
        // present's jobs, with the frame already ended.
        private bool PresentVulkanFrame(in VulkanDisplaySnapshot display, ulong smode1, bool palMode,
            int requestedLines, float requestedScale, int dumpLabel, bool imageRowsAfter = false)
        {
            if (!VulkanBeginIfNeeded())
                return false;

            bool fieldMode = (display.Smode2 & 3UL) == 3UL;
            // DISPFB can be programmed before DISPLAY. An unset DISPLAY has
            // an encoded one-pixel raster, not the actual picture geometry.
            // The producer and the pre-draw scale check must agree on this:
            // otherwise a premature present changes a fixed-height setting
            // to the maximum scale and later discards those enhanced images.
            bool vkEn1 = (display.Pmode & 0x1UL) != 0 && display.Circuit1.DBW != 0 &&
                display.Circuit1.DISPLAY != 0;
            bool vkEn2 = (display.Pmode & 0x2UL) != 0 && display.Circuit2.DBW != 0 &&
                display.Circuit2.DISPLAY != 0;
            bool vkSlbg = ((display.Pmode >> 7) & 1UL) != 0;
            bool vkMmod = ((display.Pmode >> 5) & 1UL) != 0;
            bool vkAmod = ((display.Pmode >> 6) & 1UL) != 0;
            byte vkAlp = (byte)((display.Pmode >> 8) & 0xFFUL);

            var vd1 = display.Circuit1;
            var vd2 = display.Circuit2;
            int vw1 = Math.Max(1, vd1.Width);
            int vh1 = Math.Max(1, vd1.Height);
            int vw2 = Math.Max(1, vd2.Width);
            int vh2 = Math.Max(1, vd2.Height);
            // Interlaced DISPLAY extents describe a full pair of scanlines.
            // An odd/even field-height difference must not change the host
            // sampling rectangle when the source frame is otherwise identical.
            bool interlaced = (display.Smode2 & 1UL) != 0;
            if (interlaced)
            {
                vh1 += vh1 & 1;
                vh2 += vh2 & 1;
            }
            if (fieldMode)
            {
                vh1 = (vh1 + 1) >> 1;
                vh2 = (vh2 + 1) >> 1;
            }
            // DISPLAY positions and extents share raster-clock units. Normalize
            // the enabled circuits together; magnification only changes source reads.
            int dx1 = (int)(vd1.DISPLAY & 0xFFFUL), dy1 = (int)((vd1.DISPLAY >> 12) & 0x7FFUL);
            int dx2 = (int)(vd2.DISPLAY & 0xFFFUL), dy2 = (int)((vd2.DISPLAY >> 12) & 0x7FFUL);
            int dw1 = (int)((vd1.DISPLAY >> 32) & 0xFFFUL) + 1, dh1 = (int)((vd1.DISPLAY >> 44) & 0x7FFUL) + 1;
            int dw2 = (int)((vd2.DISPLAY >> 32) & 0xFFFUL) + 1, dh2 = (int)((vd2.DISPLAY >> 44) & 0x7FFUL) + 1;
            if (interlaced)
            {
                dh1 += dh1 & 1;
                dh2 += dh2 & 1;
            }
            int originX = vkEn1 ? (vkEn2 ? Math.Min(dx1, dx2) : dx1) : dx2;
            int originY = vkEn1 ? (vkEn2 ? Math.Min(dy1, dy2) : dy1) : dy2;
            int endX = vkEn1 ? (vkEn2 ? Math.Max(dx1 + dw1, dx2 + dw2) : dx1 + dw1) : dx2 + dw2;
            int endY = vkEn1 ? (vkEn2 ? Math.Max(dy1 + dh1, dy2 + dh2) : dy1 + dh1) : dy2 + dh2;
            // The shown raster: at most 2560 VCK across and 224 (NTSC) / 256 (PAL) lines
            // per field, both fields when interlaced. Display area past it is overscan a
            // set never shows (a 512-line display over a 448-line frame). The picture
            // takes the shape of the output it shows: its VCK width by the shown lines,
            // a progressive field's lines doubled; a progressive display taller than
            // both fields (a high-line mode) is shown whole, its lines as they are.
            // An NTSC/PAL set (SMODE1.CMOD 2/3) scans 2560 VCK across the screen at any
            // magnification: MAGH only says how many framebuffer pixels fill that width.
            // The picture is measured in 640-pixel units (4 VCK each), so a 256- or
            // 512-pixel mode (MAGH 9 / 4) fills the same screen a 640-pixel one does;
            // dividing by the game's own MAGH squeezed a 256-wide mode to 256:448.
            // Other video modes keep their magnification as the pixel unit.
            int fieldLines = palMode ? 256 : 224;
            int lineScale = 1;
            if ((display.Smode2 & 1UL) != 0)
                endY = Math.Min(endY, originY + fieldLines * 2);
            else if (endY - originY <= fieldLines * 2)
            {
                endY = Math.Min(endY, originY + fieldLines);
                lineScale = 2;
            }
            endX = Math.Min(endX, originX + 2560);
            ulong shownDisplay = vkEn1 ? vd1.DISPLAY : vd2.DISPLAY;
            int magh = (int)((shownDisplay >> 23) & 0xFUL) + 1;
            int magv = (int)((shownDisplay >> 27) & 0x3UL) + 1;
            bool sdtv = ((smode1 >> 13) & 3UL) >= 2UL;
            int pictureAspectW = Math.Max(1, (endX - originX) / (sdtv ? 4 : magh));
            int pictureAspectH = Math.Max(1, (endY - originY) * lineScale);
            // Standard internal resolutions scale the actual framebuffer rows,
            // not the CRT's full vertical span. In the field-sampled path above
            // vh1/vh2 were halved: using the unhalved display height would make
            // e.g. a requested 720p target only 360 physical rows high.
            int pictureLines = Math.Max(1, (endY - originY) / magv);
            if (fieldMode)
                pictureLines = Math.Max(1, (pictureLines + 1) >> 1);
            float invWidth = 1.0f / Math.Max(1, endX - originX);
            float invHeight = 1.0f / Math.Max(1, endY - originY);

            bool feedbackMerge = (display.Extwrite & 1UL) != 0;
            // EXTBUF field widths match the buffer-pointer-register family used
            // everywhere else in this codebase (FRAME.FBP/ZBUF.ZBP/DISPFB.DBP are
            // all 9-bit @ 8192-byte units, TBW/DBW are all 6-bit @ 64px units) --
            // EXBP occupies bits 0-8 and EXBW bits 9-14, so FBIN (which PCRTC
            // circuit feeds the capture) starts at bit 15, not bit 0. The previous
            // "EXTBUF & 0x3" read the low 2 bits of EXBP's address instead of FBIN;
            // harmless in practice since feedbackMerge (EXTWRITE.WRITE) is 0 for
            // effectively every game, but wrong if a game ever sets it.
            uint feedbackInput = (uint)((display.Extbuf >> 15) & 0x3UL);
            bool useRc1 = vkEn1 &&
                ((!vkMmod || vkAlp != 0) || !vkAmod || (feedbackMerge && feedbackInput == 0));
            bool rc1ContainsRc2 = vkEn1 && vkEn2 && dx1 <= dx2 && dy1 <= dy2 &&
                dx1 + dw1 >= dx2 + dw2 && dy1 + dh1 >= dy2 + dh2;
            bool rc1OverwritesRc2 = useRc1 && rc1ContainsRc2 && vkMmod && vkAlp == 255;
            bool useRc2 = vkEn2 &&
                ((!vkSlbg && !rc1OverwritesRc2) || vkAmod || (feedbackMerge && feedbackInput == 1));
            vkEn1 = useRc1;
            vkEn2 = useRc2;

            var vkC1 = new Vulkan.VkHardwareRenderer.PresentCircuit
            {
                Enabled = vkEn1,
                OutputX = (dx1 - originX) * invWidth, OutputY = (dy1 - originY) * invHeight,
                OutputWidth = dw1 * invWidth, OutputHeight = dh1 * invHeight,
                TargetKey = GSVram.FrameBaseBytes(vd1.DBP),
                Width = vw1,
                Height = vh1,
                DispFbBase = GSVram.FrameBaseBytes(vd1.DBP),
                WidthPixels = vd1.DBW * 64u,
                Psm = vd1.PSM,
                Dbx = vd1.DBX,
                Dby = vd1.DBY,
                VramWidth = vw1,
                VramHeight = vh1,
                FieldMode = fieldMode,
                PictureAspectW = pictureAspectW,
                PictureAspectH = pictureAspectH,
                PictureLines = pictureLines,
            };
            var vkC2 = new Vulkan.VkHardwareRenderer.PresentCircuit
            {
                Enabled = vkEn2,
                OutputX = (dx2 - originX) * invWidth, OutputY = (dy2 - originY) * invHeight,
                OutputWidth = dw2 * invWidth, OutputHeight = dh2 * invHeight,
                TargetKey = GSVram.FrameBaseBytes(vd2.DBP),
                Width = vw2,
                Height = vh2,
                DispFbBase = GSVram.FrameBaseBytes(vd2.DBP),
                WidthPixels = vd2.DBW * 64u,
                Psm = vd2.PSM,
                Dbx = vd2.DBX,
                Dby = vd2.DBY,
                VramWidth = vw2,
                VramHeight = vh2,
                FieldMode = fieldMode,
                PictureAspectW = pictureAspectW,
                PictureAspectH = pictureAspectH,
                PictureLines = pictureLines,
            };
            
            // The present job is enqueued last, after every draw/upload job decided
            // for this frame -- strict FIFO ordering on the GPU worker means it can
            // only ever show a fully-applied frame, the same guarantee
            // DrainBeforePresent used to provide by forcing a synchronous drain.
            // Flush any buffered-but-not-yet-enqueued primitives first so they don't
            // land after the present job that's about to be enqueued.
            // EXTWRITE: real GS hardware materializes the feedback-read circuit's
            // output into local VRAM at EXBP/EXBW once per output when WRITE=1.
            // This was previously stored/read back for the CPU but never actually
            // written to VRAM -- the only consumer was feedbackMerge above, a
            // display-circuit-selection heuristic, not the real memory side effect.
            // Games relying on that VRAM region afterward (mirror/feedback effects)
            // would read stale data. EXTDATA's WW/WH/DX/DY sub-window bit layout
            // isn't cross-checked against anything else in this codebase, so rather
            // than guess it, capture the full active rect of the selected circuit
            // (vw1/vh1 or vw2/vh2), which is already verified correct.
            if (feedbackMerge)
            {
                var srcDisp = feedbackInput == 1 ? vd2 : vd1;
                bool srcEnabled = feedbackInput == 1 ? vkEn2 : vkEn1;
                int srcW = feedbackInput == 1 ? vw2 : vw1;
                int srcH = feedbackInput == 1 ? vh2 : vh1;
                uint exbp = (uint)(display.Extbuf & 0x1FFUL);
                uint exbw = (uint)((display.Extbuf >> 9) & 0x3FUL);
                if (srcEnabled && srcDisp.DBW != 0 && exbw != 0 && srcW > 0 && srcH > 0)
                {
                    VkFlushPendingPrims();
                    vkRenderer.EnqueueLocalToLocalCopy(
                        GSVram.FrameBaseBytes(srcDisp.DBP), srcDisp.DBW * 64u, srcDisp.PSM,
                        srcDisp.DBX, srcDisp.DBY,
                        GSVram.FrameBaseBytes(exbp), exbw * 64u, srcDisp.PSM,
                        0, 0, srcW, srcH, false, false);
                }
            }

            if (!imageRowsAfter)
                FlushVulkanImageTransferRowsForGifInterleave();
            VkFlushPendingPrims();
            // PCRTC mode writes do not always have a subsequent GS primitive.
            // Ensure their cache rebuild is ordered before a presentation too;
            // otherwise a static Browser frame can retain the previous mode.
            int rebuildRequests = Interlocked.Exchange(ref vkSameScaleRebuildRequested, 0);
            bool forceSameScale = rebuildRequests != 0;
            bool forceRebuild = (rebuildRequests & 2) != 0;
            int modeLines = vkC1.Enabled ? vkC1.PictureLines :
                vkC2.Enabled ? vkC2.PictureLines : 0;
            bool modeChanged = vkScaleModeDirty ||
                vkQueuedRenderLines != requestedLines ||
                vkQueuedRenderScale != requestedScale ||
                VulkanPictureScaleChanged(modeLines, requestedLines);
            if (modeChanged || forceSameScale)
            {
                // A real display/scale change takes precedence over a coincident GIF reset.
                vkRenderer.EnqueueRenderScaleBeforeDraw(modeLines, true,
                    forceSameScale && !modeChanged, forceRebuild);
                vkScaleModeDirty = false;
                vkQueuedRenderLines = requestedLines;
                vkQueuedRenderScale = requestedScale;
                vkQueuedPictureLines = modeLines;
                vkLastBoundTargetKey = uint.MaxValue;
                vkDrawTargetDirty = true;
            }
            Vulkan.VkHardwareRenderer.PresentCircuit vkC1Copy = vkC1, vkC2Copy = vkC2;
            bool vkSlbgCopy = vkSlbg, vkMmodCopy = vkMmod;
            byte vkAlpCopy = vkAlp;
            uint bgArgbCopy = ToArgbBackground(display.Background);

            vkRenderer.EnqueuePresentDisplay(in vkC1Copy, in vkC2Copy, vkSlbgCopy, vkMmodCopy, vkAlpCopy, bgArgbCopy, dumpLabel);

            vkFrameActive = false;
            return true;
        }

        // different page than what was written.

        private static uint ToArgbBackground(ulong bgcolor)
        {
            uint rgb = (uint)bgcolor & 0x00FFFFFFu;
            return 0xFF000000u | ((rgb & 0x000000FFu) << 16) |
                (rgb & 0x0000FF00u) | ((rgb & 0x00FF0000u) >> 16);
        }

        private int PickDisplayCircuit()
        {
            bool en1 = (state.PMODE & 0x1UL) != 0;
            bool en2 = (state.PMODE & 0x2UL) != 0;
            bool valid1 = state.Display[0].DBW != 0;
            bool valid2 = state.Display[1].DBW != 0;
            if (en1 && valid1) return 0;
            if (en2 && valid2) return 1;
            return -1;
        }

        public bool ConsumeFrameReady() => video.ConsumeFrameReady();

        public static ulong Read64Static(uint addr) => instance == null ? 0 : instance.Read64(addr);
        public static uint Read32Static(uint addr) => instance == null ? 0 : instance.Read32(addr);
        public static uint Read16Static(uint addr, bool signed = false) => instance == null ? 0 : instance.Read16(addr, signed);
        public static uint Read8Static(uint addr, bool signed = false) => instance == null ? 0 : instance.Read8(addr, signed);
        public static void Write64Static(uint addr, ulong value) => instance?.Write64(addr, value);
        public static void Write32Static(uint addr, uint value) => instance?.Write32(addr, value);
        public static void Write16Static(uint addr, ushort value) => instance?.Write16(addr, value);
        public static void Write8Static(uint addr, byte value) => instance?.Write8(addr, value);
        public static void Write128Static(uint addr, ulong lo, ulong hi) => instance?.Write128(addr, lo, hi);

        private static uint GsRegOffset(uint addr)
        {
            // TLB may pass either full physical 0x1200xxxx or an offset into RAM.GS_REGS.
            // The GS privileged register block mirrors as 64-bit registers every 0x10 bytes.
            return addr & 0x1FFFu;
        }

        private static uint GsRegAlignedOffset(uint addr)
        {
            uint off = GsRegOffset(addr);
            return off & ~0x7u;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private ulong ReadPrivilegedCsrSnapshot()
        {
            return ReadCsrSnapshot();
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private ulong ReadSigLblIdSnapshot()
        {
            // SIGNAL/LABEL updates are ordered through the GIF worker. Only SIGLBLID
            // needs the worker barrier; CSR/status reads use the normal snapshot path.
            PX86.PS2Emulator.HWController.Gif.instance?.WaitForWorkerIdle();
            return state.SIGLBLID;
        }

        public ulong Read64(uint addr)
        {
            uint off = GsRegOffset(addr);
            uint block = off & ~0xFu;
            uint lane = off & 0x8u;

            // Only SIGLBLID and CSR are readable. Every other privileged GS register
            // mirrors CSR. The 16-byte privileged slot is wider than the 64-bit CSR,
            // so accesses to the upper qword of the mirrored slot read zero.
            if (block == 0x1080u)
                return lane == 0 ? ReadSigLblIdSnapshot() : 0UL;

            return lane == 0 ? ReadPrivilegedCsrSnapshot() : 0UL;
        }

        public uint Read32(uint addr)
        {
            uint off = GsRegOffset(addr);
            uint block = off & ~0xFu;
            uint lane = off & 0xCu;
            ulong value = block == 0x1080u ? ReadSigLblIdSnapshot() : ReadPrivilegedCsrSnapshot();

            if (lane >= 8u)
                return 0u;

            return (uint)(value >> (int)(lane * 8u));
        }

        public uint Read16(uint addr, bool signed = false)
        {
            uint off = GsRegOffset(addr);
            uint block = off & ~0xFu;
            uint lane = off & 0x7u;
            ulong value = block == 0x1080u ? ReadSigLblIdSnapshot() : ReadPrivilegedCsrSnapshot();

            // Hardware mirrors a 16-bit read to base + (addr & 7). At lane 7 the
            // high byte crosses into the unused upper half of the 16-byte slot.
            ushort result = lane == 7u
                ? (ushort)((value >> 56) & 0xFFUL)
                : (ushort)((value >> (int)(lane * 8u)) & 0xFFFFUL);

            return signed ? unchecked((uint)(int)(short)result) : result;
        }

        public uint Read8(uint addr, bool signed = false)
        {
            uint off = GsRegOffset(addr);
            uint block = off & ~0xFu;
            uint lane = off & 0xFu;
            byte result;

            if (lane >= 8u)
            {
                result = 0;
            }
            else
            {
                ulong value = block == 0x1080u ? ReadSigLblIdSnapshot() : ReadPrivilegedCsrSnapshot();
                result = (byte)((value >> (int)(lane * 8u)) & 0xFFUL);
            }

            return signed ? unchecked((uint)(int)(sbyte)result) : result;
        }

        public void Write64(uint addr, ulong value)
        {
            if (DedicatedGifWorkerEnabled && PX86.PS2Emulator.HWController.Gif.instance != null)
            {
                PX86.PS2Emulator.HWController.Gif.instance.QueueGsWrite64(addr, value);
                return;
            }

            Write64FromGifWorker(addr, value);
        }

        // Video-timing changes can require a full scaled-target rebuild. Scanout
        // buffer, format, position and composition changes instead update the
        // associated target binding without discarding other enhanced surfaces.
        private void MarkVulkanDisplayModeChanged()
        {
            vkScaleModeDirty = true;
            vkPictureGeometryDirty = true;
            vkDrawTargetDirty = true;
        }

        // Video timing changes alter how scan lines map to physical pixels.
        // Repeated writes of an unchanged value do not invalidate GPU targets.
        private void NoteVulkanTimingProgramming(ulong oldValue, ulong newValue)
        {
            if (oldValue != newValue)
                MarkVulkanDisplayModeChanged();
        }

        internal void Write64FromGifWorker(uint addr, ulong value)
        {
            // Privileged registers: the emulation thread reads them (vblank, video timing)
            // and the front end reads some (SMODE2): written here, in stream order. IMR and
            // CSR (short of a reset) are the emulation thread's alone: its IRQ tests and CSR
            // events (SIGNAL/LABEL/FINISH, which run inline after a drain, VSync, these
            // writes), the FINISH state and the GIF's SIGNAL stall. No queued record reads or
            // sets any of it, so their writes do not wait for the queue.
            uint off = GsRegAlignedOffset(addr);
            // A display buffer/mode write counts the guest frame at the next vblank (FPS).
            if (off == 0x0000 || off == 0x0070 || off == 0x0090)
                displayRegistersWritten = true;
            // The PCRTC display registers (PMODE, DISPFBn, DISPLAYn, EXT*, BGCOLOR) are read
            // only by the front end, in stream order, and by the vblank snapshot, which takes
            // them from the emulation thread's copy (pcrtc). Their writes go in the queue: a
            // flip used to wait here for the worker to finish the whole queued frame.
            if (IsPcrtcDisplayRegister(off) && QueueFront)
            {
                WritePcrtcShadow(off, value);
                QueueSimple(FrontRecord.PcrtcWrite, (int)off, value);
                return;
            }
            // A video-timing register rewritten with the value it holds (SMODE2 every frame)
            // changes nothing a queued record reads; the timing update itself is this thread's.
            // BUSDIR and SIGLBLID are this thread's alone, like IMR.
            if (off != GS_IMR && off != GS_BUSDIR && off != GS_SIGLBLID && (off != GS_CSR || (value & CSR_RESET) != 0) &&
                !(off >= 0x0010 && off <= 0x0060 && TimingRegister(off) == value))
                SyncFront();
            ApplyPrivilegedWrite(off, value);
            if (IsPcrtcDisplayRegister(off))
                WritePcrtcShadow(off, value);
        }

        private ulong TimingRegister(uint off) => off switch
        {
            0x0010 => state.SMODE1,
            0x0020 => state.SMODE2,
            0x0030 => state.SRFSH,
            0x0040 => state.SYNCH1,
            0x0050 => state.SYNCH2,
            0x0060 => state.SYNCV,
            _ => ~0UL,
        };

        private static bool IsPcrtcDisplayRegister(uint off) =>
            off == 0x0000 || (off >= 0x0070 && off <= 0x00E0);

        // The emulation thread's copy of the PCRTC display registers (see Write64FromGifWorker).
        private readonly GSState pcrtc = new GSState();

        private void WritePcrtcShadow(uint off, ulong value)
        {
            switch (off)
            {
                case 0x0000: pcrtc.PMODE = value; break;
                case 0x0070: pcrtc.SetDispFb(0, value); break;
                case 0x0080: pcrtc.SetDisplay(0, value); break;
                case 0x0090: pcrtc.SetDispFb(1, value); break;
                case 0x00A0: pcrtc.SetDisplay(1, value); break;
                case 0x00B0: pcrtc.EXTBUF = value; break;
                case 0x00C0: pcrtc.EXTDATA = value; break;
                case 0x00D0: pcrtc.EXTWRITE = value & 1UL; break;
                case 0x00E0: pcrtc.BGCOLOR = value; break;
            }
        }

        // After `state` changed under the emulation thread with the queue drained (reset, load).
        private void SyncPcrtcShadow()
        {
            pcrtc.PMODE = state.PMODE;
            pcrtc.Display[0] = state.Display[0];
            pcrtc.Display[1] = state.Display[1];
            pcrtc.EXTBUF = state.EXTBUF;
            pcrtc.EXTDATA = state.EXTDATA;
            pcrtc.EXTWRITE = state.EXTWRITE;
            pcrtc.BGCOLOR = state.BGCOLOR;
        }

        // The display registers a vblank presents: the EE's latest writes. On the worker
        // (a record, or the queue off) `state` is the stream-order copy.
        internal GSState PcrtcView => QueueFront ? pcrtc : state;

        private void ApplyPrivilegedWrite(uint off, ulong value)
        {
            switch (off)
            {
                case 0x0000:
                    if (((state.PMODE ^ value) & 3UL) != 0)
                    {
                        vkDrawTargetDirty = true;
                        vkPictureGeometryDirty = true;
                    }
                    state.PMODE = value; MarkDisplaySelectionDirty(); return;
                case 0x0010:
                    NoteVulkanTimingProgramming(state.SMODE1, value);
                    state.SMODE1 = value; UpdateVideoMode(); return;
                case 0x0020:
                    NoteVulkanTimingProgramming(state.SMODE2, value);
                    state.SMODE2 = value; UpdateVideoMode(); return;
                case 0x0030:
                    NoteVulkanTimingProgramming(state.SRFSH, value);
                    state.SRFSH = value; return;
                case 0x0040:
                    NoteVulkanTimingProgramming(state.SYNCH1, value);
                    state.SYNCH1 = value; UpdateVideoMode(); return;
                case 0x0050:
                    NoteVulkanTimingProgramming(state.SYNCH2, value);
                    state.SYNCH2 = value; UpdateVideoMode(); return;
                case 0x0060:
                    NoteVulkanTimingProgramming(state.SYNCV, value);
                    state.SYNCV = value; UpdateVideoMode(); return;
                case 0x0070: WriteDisplayFramebuffer(0, value); vkDrawTargetDirty = true; return;
                case 0x0080:
                    if (state.Display[0].DISPLAY != value)
                        vkPictureGeometryDirty = true;
                    state.SetDisplay(0, value); vkDrawTargetDirty = true; MarkDisplaySelectionDirty(); return;
                case 0x0090: WriteDisplayFramebuffer(1, value); vkDrawTargetDirty = true; return;
                case 0x00A0:
                    if (state.Display[1].DISPLAY != value)
                        vkPictureGeometryDirty = true;
                    state.SetDisplay(1, value); vkDrawTargetDirty = true; MarkDisplaySelectionDirty(); return;
                case 0x00B0: state.EXTBUF = value; return;
                case 0x00C0: state.EXTDATA = value; return;
                case 0x00D0: state.EXTWRITE = value & 1UL; return;
                case 0x00E0: state.BGCOLOR = value; MarkDisplaySelectionDirty(); return;
                case 0x1000: WriteCSR(value); return;
                case 0x1010: WriteIMR(value); return;
                case 0x1040: state.BUSDIR = value; return;
                case 0x1080: state.SIGLBLID = value; return;
                default: return;
            }
        }

        private void WriteDisplayFramebuffer(int circuit, ulong value)
        {
            var old = state.Display[circuit];
            uint oldBase = GSVram.FrameBaseBytes(old.DBP);
            // DISPFB changes which buffer is scanned out. DBP, DBW, PSM and
            // offsets must reselect the appropriate cached target, not retire
            // every unrelated enhanced framebuffer.
            state.SetDispFb(circuit, value);
            if (old.DBW != state.Display[circuit].DBW)
                vkPictureGeometryDirty = true;
            uint newBase = GSVram.FrameBaseBytes(state.Display[circuit].DBP);
            MarkDisplaySelectionDirty();

            if (old.DBW == 0 || oldBase == newBase)
                return;

            // A display page flip publishes the buffer completed by the preceding
            // GS command stream. Use that real content boundary for frame skipping;
            // timer vblank can occur in the middle of a software-rendered frame.
            //
            // Vulkan is excluded: real PCRTC scans out whatever DISPFB currently holds
            // once per vblank, and games rely on that — they write DISPFB for the buffer
            // they just finished, confident the NEXT vblank (not this register write) is
            // when it actually gets shown. Presenting synchronously on the write instead
            // races the EE's own GIF submission order: if a game writes DISPFB before
            // every primitive bound for that buffer has reached the GS (perfectly valid
            // on hardware, since only vblank scanout time matters), Vulkan's Flush()
            // here captures a partially-drawn buffer. Vulkan draws are already submitted
            // synchronously with GIF decode, so plain vblank pacing (OnVBlankStart's own
            // trigger below) is both sufficient and a closer match to hardware for this
            // backend — and it removes a double-present-per-flip source that made two
            // independently-timed triggers race each other on the SAME buffer.
            if (vkEnabled)
            {
                // DISPFB writes select scanout memory; they do not prove that a new
                // rendered image was produced. Vulkan FPS is counted on the worker
                // after successfully presenting new GS work or display configuration.
                frameDirty = false;
                displaySelectionDirty = false;
                return;
            }

            usesDisplayFlipBoundaries = true;
            CompleteRenderBoundary();
        }

        private void CountRenderedFrameIfNewOutput()
        {
            // A rendered frame is new GS output, not a host present and not a VBlank.
            // Re-presenting an unchanged image therefore does not increase FPS.
            if (frameDirty || displaySelectionDirty)
                System.Threading.Interlocked.Increment(ref generatedFrameCount);
        }

        private void CompleteRenderBoundary()
        {
            CountRenderedFrameIfNewOutput();
            PresentCompletedFrame();
            // Dirtiness belongs to exactly one logical frame. In particular, do not
            // carry a skipped frame's display flip into a later rendered frame.
            frameDirty = false;
            displaySelectionDirty = false;
            gsFrameSerial++;
            rasterizeCurrentFrame = ShouldRasterizeFrame(gsFrameSerial);
        }

        private void RequestVulkanVblankPresent()
        {
            if (!Headless)
            {
                // MTGS::PostVsyncStart snapshots PCRTC registers into its VSync packet.
                // Deferring host work must not let the next EE slice select its buffer.
                GSState pv = PcrtcView;
                pendingVulkanDisplay.Circuit1 = pv.Display[0];
                pendingVulkanDisplay.Circuit2 = pv.Display[1];
                pendingVulkanDisplay.Pmode = pv.PMODE;
                pendingVulkanDisplay.Smode2 = state.SMODE2;
                pendingVulkanDisplay.Background = pv.BGCOLOR;
                pendingVulkanDisplay.Extbuf = pv.EXTBUF;
                pendingVulkanDisplay.Extwrite = pv.EXTWRITE;
                pendingVulkanVblankPresent = true;
                // The frame is shown when the GIF reaches this point in its stream.
                if (vkEnabled && !noRender)
                    PX86.PS2Emulator.HWController.Gif.instance?.MarkPresentPoint();
            }
        }

        internal void PresentPendingVulkanVblankFrame()
        {
            if (!pendingVulkanVblankPresent || !vkEnabled || noRender || Headless)
                return;

            if (!PresentFromGifWorker(clearDirty: true))
            {
                frameDirty = false;
                displaySelectionDirty = false;
            }
        }

        public void Write32(uint addr, uint value)
        {
            uint off = GsRegOffset(addr);
            uint aligned = off & ~0x7u;

            // GS CSR is a command/W1C register, not normal storage. A partial write
            // presents only the written lane to CSR; preserving currently asserted
            // CSR bits would turn them into unintended acknowledgements.
            if (aligned == 0x1000u)
            {
                Write64(0x1000u, (ulong)value << (int)((off & 7u) * 8u));
                return;
            }

            ulong old = Read64(aligned);
            ulong next = ((off & 4u) != 0)
                ? ((old & 0x00000000FFFFFFFFUL) | ((ulong)value << 32))
                : ((old & 0xFFFFFFFF00000000UL) | value);

            Write64(aligned, next);
        }

        public void Write16(uint addr, ushort value)
        {
            uint off = GsRegOffset(addr);
            uint aligned = off & ~0x7u;
            int shift = (int)((off & 7u) * 8u);

            // Same CSR W1C rule as Write32: do not read/merge the live CSR value.
            if (aligned == 0x1000u && (off & 7u) != 7u)
            {
                Write64(0x1000u, (ulong)value << shift);
                return;
            }

            if ((off & 7u) == 7u)
            {
                // A crossing write can touch CSR byte 7 and the following unused slot.
                // Feed only the CSR byte into CSR command handling; the upper byte is
                // still written to its own 64-bit slot as before.
                if (aligned == 0x1000u)
                {
                    Write64(0x1000u, (ulong)(value & 0x00FFu) << 56);
                    Write8(off + 1u, (byte)(value >> 8));
                    return;
                }

                ulong lo = Read64(aligned);
                ulong hi = Read64(aligned + 8u);
                lo = (lo & 0x00FFFFFFFFFFFFFFUL) | ((ulong)(value & 0x00FFu) << 56);
                hi = (hi & 0xFFFFFFFFFFFFFF00UL) | ((ulong)value >> 8);
                Write64(aligned, lo);
                Write64(aligned + 8u, hi);
                return;
            }

            ulong old = Read64(aligned);
            ulong mask = 0xFFFFUL << shift;
            ulong next = (old & ~mask) | ((ulong)value << shift);
            Write64(aligned, next);
        }

        public void Write8(uint addr, byte value)
        {
            uint off = GsRegOffset(addr);
            uint aligned = off & ~0x7u;
            int shift = (int)((off & 7u) * 8u);

            // CSR byte writes are command writes. Never RMW against live CSR bits.
            if (aligned == 0x1000u)
            {
                Write64(0x1000u, (ulong)value << shift);
                return;
            }

            ulong old = Read64(aligned);
            ulong mask = 0xFFUL << shift;
            ulong next = (old & ~mask) | ((ulong)value << shift);
            Write64(aligned, next);
        }

        public void Write128(uint addr, ulong lo, ulong hi)
        {
            // GS privileged registers are 64-bit values spaced on 16-byte boundaries.
            // A 128-bit SQ writes the register in the low qword; the upper qword lands
            // in the unused +8 slot and must not alias back onto the same register.
            Write64(addr, lo);
            Write64(addr + 8u, hi);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        public void WriteGifImageQword(ulong lo, ulong hi)
        {
            if (QueueFront)
            {
                QueueSimple(FrontRecord.ImageQword, 0, lo, hi);
                return;
            }
            // Preserve full register-level diagnostics when tracing is enabled. Normal
            // execution bypasses two generic WriteGifRegister() switches per IMAGE qword.

            WriteHwreg(lo);
            WriteHwreg(hi);
        }

        // The GIF hands every run over as a pointer into memory it has pinned -- a path
        // ring, VU1's staging buffer or VU1 data memory -- so a run is read without a
        // bounds check per qword and without being copied into an array first.
        public unsafe void WriteGifImageQwords(ulong* words, int payloadIndex, int qwordCount)
        {
            if (noRender || words == null || qwordCount <= 0)
                return;
            if (QueueFront)
            {
                QueueWords(FrontRecord.Image, words + payloadIndex, qwordCount);
                return;
            }

            int end = payloadIndex + (qwordCount << 1);

            // Trace builds intentionally retain the old register-by-register path so
            // diagnostics remain byte-for-byte comparable. The normal path performs one
            // managed GIF->GS call for the whole contiguous IMAGE run and dispatches HWREG
            // directly in strict source order.

            // Bulk-append the whole run to the image-transfer queue(s) up front instead
            // of one managed call (+ List<ulong>.Add + hash mix) per 64-bit HWREG half
            // inside the loop below -- see VkImageTransferQueue.AppendRange's comment.
            // PS2_GIF_PERF measured the old per-qword path at ~50% of a full host CPU
            // core, continuously, during a large IMAGE burst (texture/backdrop uploads
            // routinely run hundreds of thousands of qwords in one DMA transfer).
            if (vkEnabled)
            {
                AppendVulkanImageWords(words, payloadIndex, end - payloadIndex);
                return;
            }

            for (int i = payloadIndex; i < end; i++)
                WriteHwregCore(words[i]);
        }

        // Batch ordinary A+D writes that have already been barrier-checked by the GIF.
        // The source layout is repeated 128-bit A+D qwords: DATA in lo, ADDR in hi.
        // SIGNAL/FINISH/LABEL must never be included in this batch; the GIF keeps those
        // on the existing immediate path so ordering/stall semantics remain exact.
        public unsafe void WriteGifAdQwords(ulong* words, int payloadIndex, int qwordCount)
        {
            if (noRender || words == null || qwordCount <= 0)
                return;
            if (QueueFront)
            {
                if (!FrontAdPairsGuestVisible(words + payloadIndex, qwordCount))
                {
                    QueueWords(FrontRecord.Ad, words + payloadIndex, qwordCount);
                    return;
                }
                if (TryCountDownload(words + payloadIndex, qwordCount))
                {
                    QueueWords(FrontRecord.Ad, words + payloadIndex, qwordCount);
                    downloadCountedTail = frontQueueIndex[0];
                    return;
                }
                SyncFront();
            }

            int end = payloadIndex + (qwordCount << 1);

            // Trace mode intentionally keeps the original path so diagnostics remain
            // directly comparable with non-batched execution.

            // A+D native front-end; preserve normal per-register semantics.
            if (vkEnabled && vkRenderer != null && !SkipPrimitiveRasterization)
            {
                WriteAdFront(words, payloadIndex, qwordCount);
                return;
            }

            // The GIF has already removed SIGNAL/FINISH/LABEL barriers from this batch.
            // Count the whole run once and dispatch ordinary A+D state writes directly,
            // avoiding a managed method call, mask, trace branch, and counter update per qword.
            for (int i = payloadIndex; i < end; i += 2)
                WriteGifAdRegisterNoTrace((uint)(words[i + 1] & 0x7FUL), words[i]);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        // True when a write of value to r leaves the stored register exactly as it is.
        // Only registers stored raw (as written) by side-effect-free setters qualify;
        // anything else reports false and is invalidated as before.
        private bool GifRegisterRewritesHeldValue(uint r, ulong value)
        {
            switch (r)
            {
                case GIF_TEST_1: return state.Context[0].TEST == value;
                case GIF_TEST_2: return state.Context[1].TEST == value;
                case GIF_ALPHA_1: return state.Context[0].ALPHA == value;
                case GIF_ALPHA_2: return state.Context[1].ALPHA == value;
                case GIF_CLAMP_1: return state.Context[0].CLAMP == value;
                case GIF_CLAMP_2: return state.Context[1].CLAMP == value;
                case GIF_TEX1_1: return state.Context[0].TEX1 == value;
                case GIF_TEX1_2: return state.Context[1].TEX1 == value;
                case GIF_FBA_1: return state.Context[0].FBA == value;
                case GIF_FBA_2: return state.Context[1].FBA == value;
                case GIF_MIPTBP1_1: return state.Context[0].MIPTBP1 == value;
                case GIF_MIPTBP1_2: return state.Context[1].MIPTBP1 == value;
                case GIF_MIPTBP2_1: return state.Context[0].MIPTBP2 == value;
                case GIF_MIPTBP2_2: return state.Context[1].MIPTBP2 == value;
                case GIF_ZBUF_1: return state.Context[0].ZBUF == value;
                case GIF_ZBUF_2: return state.Context[1].ZBUF == value;
                case GIF_SCISSOR_1: return state.Context[0].SCISSOR == value;
                case GIF_SCISSOR_2: return state.Context[1].SCISSOR == value;
                case GIF_FRAME_1: return state.Context[0].FRAME == value;
                case GIF_FRAME_2: return state.Context[1].FRAME == value;
                case GIF_TEXA: return state.TEXA == value;
                case GIF_SCANMSK: return state.SCANMSK == value;
                case GIF_DIMX: return state.DIMX == value;
                case GIF_DTHE: return state.DTHE == value;
                case GIF_COLCLAMP: return state.COLCLAMP == value;
                case GIF_PABE: return state.PABE == value;
                case GIF_FOGCOL: return state.FOGCOL == (value & 0x00FFFFFFUL);
                default: return false;
            }
        }

        private void MarkVulkanStateDirtyForRegister(uint r)
        {
            if (!vkEnabled)
                return;

            switch (r)
            {
                // PRIM is handled at its write sites (ApplyPrimTrackingVulkanState): a PRIM
                // write usually re-sends the attributes already in effect, and only a real
                // change of attributes, class or context invalidates anything.
                case GIF_PRIM:
                    return;

                // PRMODE* select which attribute bits PRIM's effective value carries.
                case GIF_PRMODECONT:
                case GIF_PRMODE:
                    vkDrawTargetDirty = true;
                    vkTexturedConfigDirty = true;
                    vkUntexturedConfigDirty = true;
                    return;

                // Target identity/extent and config both consume these registers.
                case GIF_FRAME_1:
                case GIF_FRAME_2:
                case GIF_ZBUF_1:
                case GIF_ZBUF_2:
                case GIF_SCISSOR_1:
                case GIF_SCISSOR_2:
                    vkDrawTargetDirty = true;
                    vkTexturedConfigDirty = true;
                    vkUntexturedConfigDirty = true;
                    return;

                // Texture-only draw configuration. Point/line submission deliberately forces
                // untextured state, so these do not invalidate that cached variant.
                case GIF_TEX0_1:
                case GIF_TEX0_2:
                case GIF_TEX1_1:
                case GIF_TEX1_2:
                case GIF_MIPTBP1_1:
                case GIF_MIPTBP1_2:
                case GIF_MIPTBP2_1:
                case GIF_MIPTBP2_2:
                case GIF_TEX2_1:
                case GIF_TEX2_2:
                case GIF_CLAMP_1:
                case GIF_CLAMP_2:
                case GIF_TEXA:
                    vkTexturedConfigDirty = true;
                    return;

                case GIF_TEXCLUT:
                    vkTexturedConfigDirty = true;
                    return;

                // Shared draw configuration.
                case GIF_SCANMSK:
                case GIF_DIMX:
                case GIF_DTHE:
                case GIF_COLCLAMP:
                case GIF_PABE:
                case GIF_FBA_1:
                case GIF_FBA_2:
                case GIF_TEST_1:
                case GIF_TEST_2:
                    // Whether draws touch depth is part of the target request (a depth-free
                    // draw may land inside another target).
                    vkDrawTargetDirty = true;
                    vkTexturedConfigDirty = true;
                    vkUntexturedConfigDirty = true;
                    return;

                case GIF_ALPHA_1:
                case GIF_ALPHA_2:
                case GIF_FOGCOL:
                    vkTexturedConfigDirty = true;
                    vkUntexturedConfigDirty = true;
                    return;
            }
        }

        // PRIM write. The draw configuration reads the effective attribute bits 3-10 and
        // the primitive's class (point / line / triangle / sprite); the draw target reads
        // only the context bit. Anything else -- including the same value re-sent, which
        // a VU1 GIFtag does on every packet -- leaves both exactly as they were.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void ApplyPrimTrackingVulkanState(ulong value)
        {
            ulong before = state.EffectivePrim;
            state.ApplyPrim(value);
            if (!vkEnabled)
                return;
            ulong after = state.EffectivePrim;
            uint typeBefore = (uint)(before & 7UL);
            uint typeAfter = (uint)(after & 7UL);
            uint classBefore = typeBefore == 0 ? 0u : typeBefore <= 2 ? 1u : typeBefore <= 5 ? 2u : typeBefore == 6 ? 3u : 0u;
            uint classAfter = typeAfter == 0 ? 0u : typeAfter <= 2 ? 1u : typeAfter <= 5 ? 2u : typeAfter == 6 ? 3u : 0u;
            if (((before ^ after) & 0x7F8UL) != 0 || classBefore != classAfter)
            {
                vkTexturedConfigDirty = true;
                vkUntexturedConfigDirty = true;
            }
            if (((before ^ after) & 0x200UL) != 0)
                vkDrawTargetDirty = true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void WriteGifAdRegisterNoTrace(uint r, ulong value)
        {
            if (!GifRegisterRewritesHeldValue(r, value))
                MarkVulkanStateDirtyForRegister(r);
            switch (r)
            {
                case GIF_PRIM:
                    {
                        uint oldPrimType = state.CurrentPrimType;
                        ApplyPrimTrackingVulkanState(value);
                        TrimVertexAccumulatorAfterPrimWrite(oldPrimType, state.CurrentPrimType);
                        return;
                    }
                case GIF_RGBAQ:
                    {
                        uint q = (uint)(value >> 32);
                        if (q == 0)
                            value = (value & 0x00000000FFFFFFFFUL) | (0x3F800000UL << 32);
                        else if (float.IsNaN(BitConverter.UInt32BitsToSingle(q)))
                            value = (value & 0x00000000FFFFFFFFUL) | (0x7F7FFFFFUL << 32);
                        state.RGBAQ = value;
                        return;
                    }
                case GIF_ST: state.ST = value; return;
                case GIF_UV: state.UV = value; return;
                case GIF_FOG: state.FOG = (value >> 56) & 0xFFUL; return;
                case GIF_TEX0_1:
                    state.SetTex0(0, value);
                    VkQueueClutLoadIfNeeded(state.Context[0].TEX0, state.TEXCLUT);
                    LoadContextClut(0);
                    return;
                case GIF_TEX0_2:
                    state.SetTex0(1, value);
                    VkQueueClutLoadIfNeeded(state.Context[1].TEX0, state.TEXCLUT);
                    LoadContextClut(1);
                    return;
                case GIF_TEX1_1: state.SetTex1(0, value); return;
                case GIF_TEX1_2: state.SetTex1(1, value); return;
                case GIF_TEX2_1:
                    state.SetTex0(0, MergeTex2(state.Context[0].TEX0, value), applyMtba: false);
                    VkQueueClutLoadIfNeeded(state.Context[0].TEX0, state.TEXCLUT);
                    LoadContextClut(0);
                    return;
                case GIF_TEX2_2:
                    state.SetTex0(1, MergeTex2(state.Context[1].TEX0, value), applyMtba: false);
                    VkQueueClutLoadIfNeeded(state.Context[1].TEX0, state.TEXCLUT);
                    LoadContextClut(1);
                    return;
                case GIF_CLAMP_1: state.SetClamp(0, value); return;
                case GIF_CLAMP_2: state.SetClamp(1, value); return;
                case GIF_XYOFFSET_1: state.SetXYOffset(0, value); return;
                case GIF_XYOFFSET_2: state.SetXYOffset(1, value); return;
                case GIF_PRMODECONT: state.PRMODECONT = value; return;
                case GIF_PRMODE: state.SetPrimMode(value); return;
                case GIF_TEXCLUT:
                    state.TEXCLUT = value;
                    LoadContextClut(0);
                    LoadContextClut(1);
                    return;
                case GIF_SCANMSK: state.SCANMSK = value; return;
                case GIF_MIPTBP1_1: state.SetMiptbp1(0, value); return;
                case GIF_MIPTBP1_2: state.SetMiptbp1(1, value); return;
                case GIF_MIPTBP2_1: state.SetMiptbp2(0, value); return;
                case GIF_MIPTBP2_2: state.SetMiptbp2(1, value); return;
                case GIF_TEXA: state.TEXA = value; return;
                case GIF_DIMX: state.DIMX = value; return;
                case GIF_DTHE: state.DTHE = value; return;
                case GIF_COLCLAMP: state.COLCLAMP = value; return;
                case GIF_PABE: state.PABE = value; return;
                case GIF_FBA_1: state.SetFba(0, value); return;
                case GIF_FBA_2: state.SetFba(1, value); return;
                case GIF_SCISSOR_1: state.SetScissor(0, value); return;
                case GIF_SCISSOR_2: state.SetScissor(1, value); return;
                case GIF_ALPHA_1: state.SetAlpha(0, value); return;
                case GIF_ALPHA_2: state.SetAlpha(1, value); return;
                case GIF_TEST_1: state.SetTest(0, value); return;
                case GIF_TEST_2: state.SetTest(1, value); return;
                case GIF_FRAME_1: state.SetFrame(0, value); return;
                case GIF_FRAME_2: state.SetFrame(1, value); return;
                case GIF_ZBUF_1: state.SetZbuf(0, value); return;
                case GIF_ZBUF_2: state.SetZbuf(1, value); return;
                case GIF_XYZ2: AcceptVertex(state.DecodeXYZWithRaw(value), true); return;
                case GIF_XYZF2: AcceptVertex(state.DecodeXYZFWithRaw(value), true); return;
                case GIF_XYZ3: AcceptVertex(state.DecodeXYZWithRaw(value), false, explicitSkip: true); return;
                case GIF_XYZF3: AcceptVertex(state.DecodeXYZFWithRaw(value), false, explicitSkip: true); return;
                case GIF_BITBLTBUF: SetBitbltbuf(value); return;
                case GIF_TRXPOS: SetTrxpos(value); return;
                case GIF_TRXREG: SetTrxreg(value); return;
                case GIF_TRXDIR: SetTrxdir(value); return;
                case GIF_HWREG: WriteHwreg(value); return;
                case GIF_FOGCOL: state.FOGCOL = value & 0x00FFFFFFUL; return;
                case GIF_TEXFLUSH:
                    if (vkEnabled)
                        if (vkRenderer != null) { VkFlushPendingPrims(); vkRenderer.EnqueueTextureFlush(); }

                    return;
                case GIF_SIGNAL: GifSignalReturnStall(value); return;
                case GIF_FINISH: GifFinish(); return;
                case GIF_LABEL: GifLabel(value & 0xFFFFFFFFUL, value >> 32); return;
                case GIF_AD_NOP:
                default:
                    return;
            }
        }

        public void WriteGifRegister(uint reg, ulong value)
        {
            if (QueueFront)
            {
                if (!FrontRegisterIsGuestVisible(reg, value))
                {
                    QueueSimple(FrontRecord.Register, (int)reg, value);
                    return;
                }
                SyncFront();
            }
            if (noRender)
                return;

            uint r = reg & 0x7F;
            // Games re-send their state registers in every packet. A rewrite of the value
            // already held changes nothing a draw can observe, so it does not invalidate
            // the cached target/config (which would otherwise be rebuilt and compared).
            if (!GifRegisterRewritesHeldValue(r, value))
                MarkVulkanStateDirtyForRegister(r);

            switch (r)
            {
                case GIF_PRIM:
                    uint oldPrimType = state.CurrentPrimType;
                    ApplyPrimTrackingVulkanState(value);
                    TrimVertexAccumulatorAfterPrimWrite(oldPrimType, state.CurrentPrimType);
                    return;
                case GIF_RGBAQ:
                    {
                        uint q = (uint)(value >> 32);
                        if (q == 0)
                            value = (value & 0x00000000FFFFFFFFUL) | (0x3F800000UL << 32);
                        else if (float.IsNaN(BitConverter.UInt32BitsToSingle(q)))
                            value = (value & 0x00000000FFFFFFFFUL) | (0x7F7FFFFFUL << 32);
                        state.RGBAQ = value;
                        return;
                    }
                case GIF_ST: state.ST = value; return;
                case GIF_UV: state.UV = value; return;
                case GIF_FOG: state.FOG = (value >> 56) & 0xFFUL; return;
                case GIF_TEX0_1:
                    state.SetTex0(0, value);
                    VkQueueClutLoadIfNeeded(state.Context[0].TEX0, state.TEXCLUT);
                    LoadContextClut(0);
                    return;
                case GIF_TEX0_2:
                    state.SetTex0(1, value);
                    VkQueueClutLoadIfNeeded(state.Context[1].TEX0, state.TEXCLUT);
                    LoadContextClut(1);
                    return;
                case GIF_TEX1_1: state.SetTex1(0, value); return;
                case GIF_TEX1_2: state.SetTex1(1, value); return;
                case GIF_TEX2_1:
                    state.SetTex0(0, MergeTex2(state.Context[0].TEX0, value), applyMtba: false);
                    VkQueueClutLoadIfNeeded(state.Context[0].TEX0, state.TEXCLUT);
                    LoadContextClut(0);
                    return;
                case GIF_TEX2_2:
                    state.SetTex0(1, MergeTex2(state.Context[1].TEX0, value), applyMtba: false);
                    VkQueueClutLoadIfNeeded(state.Context[1].TEX0, state.TEXCLUT);
                    LoadContextClut(1);
                    return;
                case GIF_CLAMP_1: state.SetClamp(0, value); return;
                case GIF_CLAMP_2: state.SetClamp(1, value); return;
                case GIF_XYOFFSET_1: state.SetXYOffset(0, value); return;
                case GIF_XYOFFSET_2: state.SetXYOffset(1, value); return;
                case GIF_PRMODECONT: state.PRMODECONT = value; return;
                case GIF_PRMODE: state.SetPrimMode(value); return;
                case GIF_TEXCLUT:
                    state.TEXCLUT = value;
                    LoadContextClut(0);
                    LoadContextClut(1);
                    return;
                case GIF_SCANMSK: state.SCANMSK = value; return;
                case GIF_MIPTBP1_1: state.SetMiptbp1(0, value); return;
                case GIF_MIPTBP1_2: state.SetMiptbp1(1, value); return;
                case GIF_MIPTBP2_1: state.SetMiptbp2(0, value); return;
                case GIF_MIPTBP2_2: state.SetMiptbp2(1, value); return;
                case GIF_TEXA: state.TEXA = value; return;
                case GIF_DIMX: state.DIMX = value; return;
                case GIF_DTHE: state.DTHE = value; return;
                case GIF_COLCLAMP: state.COLCLAMP = value; return;
                case GIF_PABE: state.PABE = value; return;
                case GIF_FBA_1: state.SetFba(0, value); return;
                case GIF_FBA_2: state.SetFba(1, value); return;
                case GIF_SCISSOR_1: state.SetScissor(0, value); return;
                case GIF_SCISSOR_2: state.SetScissor(1, value); return;
                case GIF_ALPHA_1: state.SetAlpha(0, value); return;
                case GIF_ALPHA_2: state.SetAlpha(1, value); return;
                case GIF_TEST_1: state.SetTest(0, value); return;
                case GIF_TEST_2: state.SetTest(1, value); return;
                case GIF_FRAME_1: state.SetFrame(0, value); return;
                case GIF_FRAME_2: state.SetFrame(1, value); return;
                case GIF_ZBUF_1: state.SetZbuf(0, value); return;
                case GIF_ZBUF_2: state.SetZbuf(1, value); return;
                case GIF_XYZ2:
                    // A+D XYZ2 is the 64-bit GIFRegXYZ register (X,Y,Z) and has
                    // no ADC bit.  The packed 128-bit XYZ2 format carries ADC at
                    // bit 47 of the upper qword; do not apply that packed layout
                    // here or ordinary Z values suppress vertex kicks.
                    AcceptVertex(state.DecodeXYZWithRaw(value), true);
                    return;
                case GIF_XYZF2:
                    AcceptVertex(state.DecodeXYZFWithRaw(value), true);
                    return;
                case GIF_XYZ3:
                    // XYZ3 is still a vertex kick/queue advance, but without a drawing kick.
                    // The GS vertex FIFO must see it for strip/fan continuity; only the
                    // primitive draw is suppressed. Dropping it leaves later BIOS/icon
                    // strip/fan windows missing wedges.
                    AcceptVertex(state.DecodeXYZWithRaw(value), false, explicitSkip: true);
                    return;
                case GIF_XYZF3:
                    // Same rule for XYZF3: latch XYZF and advance the primitive FIFO,
                    // but do not draw on this kick.
                    AcceptVertex(state.DecodeXYZFWithRaw(value), false, explicitSkip: true);
                    return;
                case GIF_BITBLTBUF: SetBitbltbuf(value); return;
                case GIF_TRXPOS: SetTrxpos(value); return;
                case GIF_TRXREG: SetTrxreg(value); return;
                case GIF_TRXDIR: SetTrxdir(value); return;
                case GIF_HWREG: WriteHwreg(value); return;
                case GIF_SIGNAL: GifSignalReturnStall(value); return;
                case GIF_FINISH: GifFinish(); return;
                case GIF_LABEL: GifLabel(value & 0xFFFFFFFFUL, value >> 32); return;
                case GIF_FOGCOL:
                    state.FOGCOL = value & 0x00FFFFFFUL;
                    return;
                case GIF_TEXFLUSH:
                    // TEXFLUSH is a GS texture visibility boundary. Vulkan owns decoded
                    // textures and resident target-source decisions, so it must observe the
                    // register directly rather than only flushing the software GSVram cache.
                    if (vkEnabled)
                        if (vkRenderer != null) { VkFlushPendingPrims(); vkRenderer.EnqueueTextureFlush(); }

                    return;
                case GIF_AD_NOP:
                default:
                    return;
            }
        }

        // Trigger a CLUT (re)load for the given context's texture per TEX0.CLD. Called
        // whenever TEX0/TEX2 is written, matching the hardware load timing.
        private void LoadContextClut(int ctx)
        {
            // Vulkan CLUT loads are queued from TEX0/TEX2 at their real GS register boundary.
            // The CPU GS VRAM copy is not used for palette data.
        }

        private void AcceptVertex(in GSVertex v, bool kick)
        {
            AcceptVertex(new GSState.DecodedVertex { Vertex = v }, kick);
        }

        // Lazily create the GL context (on this, the emulation thread) and start a
        // frame. Returns false if hardware mode is unavailable, so callers fall back
        // to the software path.

        internal bool VulkanBeginIfNeeded()
        {
            if (!vkEnabled || vkDisposed)
                return false;

            if (vkRenderer == null)
                return false;

            if (vkPendingRestoreState != null)
            {
                byte[] snapshot = vkPendingRestoreState;
                int offset = vkPendingRestoreVramOffset;
                Vulkan.VkHardwareRenderer renderer = vkRenderer;
                renderer.EnqueueGpuJob(() => renderer.RestoreLocalMemory(snapshot, offset));
                vkPendingRestoreState = null;
            }
            if (!vkFrameActive)
            {
                VkFlushPendingPrims();
                uint bgArgb = ToArgbBackground(state.BGCOLOR);
                vkRenderer.EnqueueBeginFrame(640, 448, bgArgb);
                vkFrameActive = true;
            }
            return true;
        }

        // Console.Init() owns expensive Vulkan creation; never start it in an
        // emulated frame, an EE/IOP hot path, or an implicit retry thread.
        public int Init()
        {
            if (vkDisposed)
                return -2;
            if (vkRenderer != null)
                return 0;
            if (host.WindowHandle == IntPtr.Zero)
            {
                vkInitFailureReason = "The PX86 rendering window is not initialized.";
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[VULKAN] " + vkInitFailureReason);
                return -2;
            }

            var renderer = new Vulkan.VkHardwareRenderer();
            if (!renderer.Initialize(host.WindowHandle, 640, 448))
            {
                vkInitFailureReason = renderer.FailureReason ?? "Vulkan initialization failed.";
                renderer.Dispose();
                PX86.ConsoleOutput.PrintLine(ConsoleColor.Red, "[VULKAN] " + vkInitFailureReason);
                return -2;
            }

            renderer.SetMetricsOverlayEnabled(false);
            renderer.PublishDeferredUploads = PublishDeferredImageUploads;
            renderer.StartGpuWorker();
            vkRenderer = renderer;
            StartFrontQueue();
            return 0;
        }

        private Vulkan.VkHwVertex VkMakeVertex(in GSVertex v)
        {
            return Vulkan.VkHwVertex.From(in v);
        }

        private int CurrentVulkanPictureLines()
        {
            GSState.DisplayCircuit d1 = state.Display[0];
            GSState.DisplayCircuit d2 = state.Display[1];
            // DISPFB may be programmed before DISPLAY. A zero DISPLAY value at
            // startup describes only the reset default, not the final raster.
            // Never lock a fixed-height scale to that provisional 1-pixel view.
            bool prepared1 = d1.DBW != 0 && d1.DISPLAY != 0;
            bool prepared2 = d2.DBW != 0 && d2.DISPLAY != 0;
            bool en1 = (state.PMODE & 1UL) != 0 && prepared1;
            bool en2 = (state.PMODE & 2UL) != 0 && prepared2;
            if (!en1 && !en2)
            {
                // The guest may render before the final scanout circuit is active.
                // Prefer a fully programmed circuit to rendering those draws at 1x,
                // and only estimate from the video raster when neither circuit has
                // geometry. Once output is enabled its actual geometry wins.
                if (vkQueuedPictureLines <= 0 && prepared1 != prepared2)
                {
                    en1 = prepared1;
                    en2 = prepared2;
                }
                else if (vkQueuedPictureLines <= 0 && (state.PMODE & 3UL) == 0 &&
                    prepared1 && prepared2 && d1.DISPLAY == d2.DISPLAY)
                {
                    // Both circuits describe the same raster but have not yet
                    // been enabled. Its geometry is already authoritative.
                    en1 = true;
                }
                else if (vkQueuedPictureLines <= 0 && !prepared1 && !prepared2 &&
                    Vulkan.VkSurfaceCache.RequestedRenderLines > 0)
                {
                    // Fixed-height modes request a target picture size, not a scale.
                    // On a cold start the first GS draws can arrive before the BIOS
                    // or game programs either DISPLAY circuit. Until a real circuit
                    // exists, use the GS video mode's visible field size. Otherwise
                    // those first draws happen at 1x and are permanently reduced to
                    // native VRAM during the first present-time scale transition.
                    // This is a provisional raster estimate: the programmed DISPLAY
                    // geometry, when available, remains authoritative below.
                    int provisionalFieldLines = video.IsPalMode ? 256 : 224;
                    return (state.SMODE2 & 3UL) == 3UL ? provisionalFieldLines : provisionalFieldLines * 2;
                }
                else
                    return 0;
            }

            int dy1 = (int)((d1.DISPLAY >> 12) & 0x7FFUL);
            int dy2 = (int)((d2.DISPLAY >> 12) & 0x7FFUL);
            int dh1 = (int)((d1.DISPLAY >> 44) & 0x7FFUL) + 1;
            int dh2 = (int)((d2.DISPLAY >> 44) & 0x7FFUL) + 1;
            bool interlaced = (state.SMODE2 & 1UL) != 0;
            if (interlaced)
            {
                dh1 += dh1 & 1;
                dh2 += dh2 & 1;
            }
            int originY = en1 ? (en2 ? Math.Min(dy1, dy2) : dy1) : dy2;
            int endY = en1 ? (en2 ? Math.Max(dy1 + dh1, dy2 + dh2) : dy1 + dh1) : dy2 + dh2;
            int fieldLines = video.IsPalMode ? 256 : 224;
            if (interlaced)
                endY = Math.Min(endY, originY + fieldLines * 2);
            else if (endY - originY <= fieldLines * 2)
                endY = Math.Min(endY, originY + fieldLines);
            ulong shownDisplay = en1 ? d1.DISPLAY : d2.DISPLAY;
            int magv = (int)((shownDisplay >> 27) & 3UL) + 1;
            int pictureLines = Math.Max(1, (endY - originY) / magv);
            if ((state.SMODE2 & 3UL) == 3UL)
                pictureLines = Math.Max(1, (pictureLines + 1) >> 1);
            return pictureLines;
        }

        private void VkBindDrawTarget()
        {
            // Enqueue a scale change BEFORE the first GS primitive drawn under
            // a new DISPLAY/SMODE2/PMODE layout. A present-time change is too late:
            // the first Browser image may never be drawn again after its target is
            // retired to native VRAM. This job precedes the target and primitive
            // jobs in the existing FIFO GPU queue.
            int renderLines = Vulkan.VkSurfaceCache.RequestedRenderLines;
            float renderScale = Vulkan.VkSurfaceCache.RequestedRenderScale;
            bool forceSameScale = Volatile.Read(ref vkSameScaleRebuildRequested) != 0;
            bool modeChanged = vkScaleModeDirty || vkQueuedRenderLines != renderLines ||
                vkQueuedRenderScale != renderScale;
            if (forceSameScale || modeChanged || vkPictureGeometryDirty)
            {
                int pictureLines = CurrentVulkanPictureLines();
                if (pictureLines > 0)
                {
                    modeChanged |= VulkanPictureScaleChanged(pictureLines, renderLines);
                    vkPictureGeometryDirty = false;
                    if (modeChanged || forceSameScale)
                    {
                        int rebuildRequests = Interlocked.Exchange(ref vkSameScaleRebuildRequested, 0);
                        forceSameScale = rebuildRequests != 0;
                        bool forceRebuild = (rebuildRequests & 2) != 0;
                        VkFlushPendingPrims();
                        // A GIF reset cannot suppress a simultaneous display/scale change.
                        vkRenderer.EnqueueRenderScaleBeforeDraw(pictureLines, modeChanged || forceSameScale,
                            forceSameScale && !modeChanged, forceRebuild);
                        vkScaleModeDirty = false;
                        vkQueuedRenderLines = renderLines;
                        vkQueuedRenderScale = renderScale;
                        vkQueuedPictureLines = pictureLines;
                        // A queued GPU scale update can invalidate a bound target
                        // before the front end sees the worker's epoch increment.
                        vkLastBoundTargetKey = uint.MaxValue;
                        vkDrawTargetDirty = true;
                    }
                }
            }
            // Every input to the target -- FRAME/ZBUF/SCISSOR, the context bit of PRIM,
            // PRMODE*, DISPFB/DISPLAY -- sets vkDrawTargetDirty when written, and the
            // renderer's own invalidations move RenderTargetEpoch. With neither, the
            // value comparison below can only conclude "same", so it is not repeated
            // for every primitive run.
            if (!vkDrawTargetDirty && vkSeenRenderTargetEpoch == vkRenderer.RenderTargetEpoch)
                return;

            int ctx = state.CurrentContext;
            ref GSState.FrameContext c = ref state.Context[ctx];
            uint key = GSVram.FrameBaseBytes(c.FBP);

            // A cached framebuffer must own only GS pages actually written or scanned.
            // A scissor is a clipping limit, NOT a declaration of resident memory.
            // In particular a 192x128 offscreen pass immediately followed by another
            // GS buffer must not be cached as 640x224: that falsely overlaps the next
            // buffer and makes framebuffer feedback fall back to native GS memory.
            // Start offscreen surfaces at one native GS page and grow them from actual
            // queued primitive bounds before rasterization (PreparePrimitiveBatchExtent).
            // Active scanout surfaces instead reserve the complete programmed display.
            int w = Math.Max(64, (int)c.FBW);
            int h = c.PSM is GSPsm.PSMCT16 or GSPsm.PSMCT16S ? 64 : 32;
            ulong test = c.TEST;
            bool zte = ((test >> 16) & 1UL) != 0;
            bool zAlways = ((test >> 17) & 3UL) == 1UL;
            bool alphaNeverWritesZ = (test & 1UL) != 0 && ((test >> 1) & 7UL) == 0UL && ((test >> 12) & 3UL) != 2UL;
            bool depthFree = !zte || (zAlways && (c.ZMSK || alphaNeverWritesZ));

            bool activeScanout = false;
            for (int i = 0; i < 2; i++)
            {
                GSState.DisplayCircuit d = state.Display[i];
                if ((state.PMODE & (1UL << i)) == 0 ||
                    GSVram.FrameBaseBytes(d.DBP) != key || d.DBW == 0 || d.DISPLAY == 0)
                    continue;
                activeScanout = true;
                int displayW = Math.Max(1, d.Width);
                int displayH = Math.Max(1, d.Height);
                if ((state.SMODE2 & 3UL) == 3UL)
                    displayH = (displayH + 1) >> 1;
                w = Math.Max(w, d.DBX + displayW);
                h = Math.Max(h, d.DBY + displayH);
            }

            // The scissor only limits where a primitive may draw; it does not own
            // the clipped pixels. Offscreen GS framebuffers often share that scissor
            // while stepping FBP by exactly one 8192-byte page. Reserving the entire
            // scissor for each would make adjacent independent pages overlap.
            // PreparePrimitiveBatchExtent grows each image to the real primitive
            // bounds before rasterization; SetRenderTarget rounds those bounds to
            // complete GS page rows, including 112 -> 128 for the 192-pixel pitch.
            // Scanout targets above still start with the complete display extent.

            w = Math.Clamp(w, 1, 2048);
            h = Math.Clamp(h, 1, 2048);
            uint zKey = GSVram.FrameBaseBytes(c.ZBP);

            // The draw extent (the scissor) and whether draws touch depth: ZTE off, or
            // ZTST ALWAYS with no Z write -- ZMSK, or an alpha test that always fails
            // into FB_ONLY/RGB_ONLY/KEEP.
            int drawW = Math.Clamp(c.SCAX1 + 1, 1, 2048);
            int drawH = Math.Clamp(c.SCAY1 + 1, 1, 2048);

            // Two independent invalidation sources, both required to safely skip a
            // rebind:
            //  1. Value comparison (key/w/h/etc unchanged) -- deliberately NOT gated on
            //     vkDrawTargetDirty, since MarkVulkanStateDirtyForRegister sets that flag
            //     unconditionally on any write to FRAME/ZBUF/SCISSOR/PRIM, whether or not
            //     the write actually changed anything (a real, common GS pattern is a
            //     game defensively re-issuing the same register value before every draw).
            //     Gating on the dirty flag made this dead code on every such redundant
            //     write, fragmenting the EE-side primitive batch and forcing a GPU job
            //     per write -- measured directly: 150-200K+ GPU jobs/sec against a GPU
            //     worker thread that was only 4-10% busy.
            //  2. RenderTargetEpoch -- the renderer can invalidate the CURRENTLY bound
            //     target on the GPU thread for reasons GS.cs's register-write-driven
            //     tracking has no visibility into (InvalidateVideoMem deleting boundColor
            //     when a VRAM write aliases it; see SetRenderTarget's own comment about a
            //     prior freeze from exactly this). Dropping this check when the threading
            //     conversion first landed is a real, confirmed bug: value comparison alone
            //     cannot detect a GPU-thread-side invalidation that didn't come through a
            //     GS register write, so a stale target could stay "bound" from GS.cs's
            //     point of view after the GPU thread already tore it down underneath it.
            if (vkLastBoundTargetKey == key && vkLastBoundTargetW == w &&
                vkLastBoundTargetH == h && vkLastBoundTargetZKey == zKey && vkLastBoundTargetFbw == c.FBW &&
                vkLastBoundTargetPsm == c.PSM && vkLastBoundTargetZPsm == c.ZPSM &&
                vkLastBoundDrawW == drawW && vkLastBoundDrawH == drawH && vkLastBoundDepthFree == depthFree &&
                vkSeenRenderTargetEpoch == vkRenderer.RenderTargetEpoch)
            {
                vkDrawTargetDirty = false;
                return;
            }

            VkFlushPendingPrims();
            vkRenderer.EnqueueSetRenderTarget(key, w, h, zKey, c.FBW, c.PSM, c.ZPSM, drawW, drawH, depthFree);
            vkDrawTargetDirty = false;
            vkSeenRenderTargetEpoch = vkRenderer.RenderTargetEpoch;
            vkLastBoundTargetKey = key;
            vkLastBoundTargetW = w;
            vkLastBoundTargetH = h;
            vkLastBoundTargetZKey = zKey;
            vkLastBoundTargetFbw = c.FBW;
            vkLastBoundTargetPsm = c.PSM;
            vkLastBoundTargetZPsm = c.ZPSM;
            vkLastBoundDrawW = drawW;
            vkLastBoundDrawH = drawH;
            vkLastBoundDepthFree = depthFree;
        }

        private void VkApplyState(bool forceUntextured = false)
        {
            if (vkHasAppliedConfig && vkLastConfigWasUntextured == forceUntextured)
            {
                if (forceUntextured ? !vkUntexturedConfigDirty : !vkTexturedConfigDirty)
                    return;
            }

            int ctx = state.CurrentContext;
            ref GSState.FrameContext c = ref state.Context[ctx];
            ref GSState.TextureState tex = ref c.Texture;
            bool texEn = !forceUntextured && state.Textured && tex.Enabled;

            int scX0 = c.SCAX0, scX1 = c.SCAX1, scY0 = c.SCAY0, scY1 = c.SCAY1;

            var cfg = new Vulkan.VkDrawConfig
            {
                FrameKey = GSVram.FrameBaseBytes(c.FBP),
                Fbw = c.FBW,
                FramePsm = c.PSM,
                FbMask = c.FBMSK,
                ZKey = GSVram.FrameBaseBytes(c.ZBP),
                ZPsm = c.ZPSM,
                DepthTestEnabled = ((c.TEST >> 16) & 1UL) != 0,
                DepthCompare = (uint)((c.TEST >> 17) & 0x3UL),
                DepthWrite = !c.ZMSK,
                AlphaTestEnabled = (c.TEST & 1UL) != 0,
                AlphaTest = (uint)((c.TEST >> 1) & 0x7UL),
                AlphaRef = (uint)((c.TEST >> 4) & 0xFFUL),
                AlphaFail = (uint)((c.TEST >> 12) & 0x3UL),
                DateEnabled = ((c.TEST >> 14) & 1UL) != 0,
                DateMode = (uint)((c.TEST >> 15) & 1UL),
                AlphaBlend = state.AlphaBlend,
                Alpha = c.ALPHA,
                PabeEnabled = (state.PABE & 1UL) != 0,
                FbaEnabled = (c.FBA & 1UL) != 0,
                ColorClamp = state.COLCLAMP != 0,
                Gouraud = state.Gouraud,
                FogEnabled = ((state.EffectivePrim >> 5) & 1UL) != 0,
                FogColor = (uint)(state.FOGCOL & 0x00FFFFFFUL),
                ScissorX0 = scX0,
                ScissorY0 = scY0,
                ScissorX1 = scX1,
                ScissorY1 = scY1,
                ScanMask = (uint)(state.SCANMSK & 0x3UL),
                InterlacedFieldMode = (state.SMODE2 & 3UL) == 3UL,
                DitherEnabled = (state.DTHE & 1UL) != 0,
                Dimx = state.DIMX,
                Aa1Enabled = ((state.EffectivePrim >> 7) & 1UL) != 0,
                PrimClass = state.CurrentPrimType switch
                {
                    0 => 0u,
                    1 or 2 => 1u,
                    3 or 4 or 5 => 2u,
                    6 => 3u,
                    _ => 0u,
                },
                TextureEnabled = texEn,
                UseUV = state.UseUV,
                Tex0 = c.TEX0,
                Tex1 = c.TEX1,
                MipTbp1 = c.MIPTBP1,
                MipTbp2 = c.MIPTBP2,
                Clamp = c.CLAMP,
                TexA = state.TEXA,
                TexClut = state.TEXCLUT,
                TexBaseBytes = texEn ? GSVram.TextureBaseBytes(tex.TBP0) : 0u,
            };

            // See the comment on VkBindDrawTarget's equivalent check: the dirty flags
            // above fire unconditionally on any write to a state-affecting register,
            // including a redundant rewrite of an already-current value (a common GS
            // programming pattern). SameAs() ignores dormant fields the same way the
            // renderer's own SetState() already does, so this catches exactly the same
            // "nothing a draw would observe actually changed" cases, just before paying
            // for a flush + closure + enqueue instead of after.
            // A historical variant is not necessarily the state currently queued.
            bool same = vkHasAppliedConfig && vkLastConfigWasUntextured == forceUntextured && (forceUntextured
                ? (vkHasLastUntexturedCfg && cfg.SameAs(in vkLastUntexturedCfg))
                : (vkHasLastTexturedCfg && cfg.SameAs(in vkLastTexturedCfg)));
            if (same)
            {
                if (forceUntextured) vkUntexturedConfigDirty = false;
                else vkTexturedConfigDirty = false;
                vkHasAppliedConfig = true;
                vkLastConfigWasUntextured = forceUntextured;
                return;
            }

            VkFlushPendingPrims();
            vkRenderer.EnqueueSetState(in cfg);
            if (forceUntextured)
            {
                vkUntexturedConfigDirty = false;
                vkLastUntexturedCfg = cfg;
                vkHasLastUntexturedCfg = true;
            }
            else
            {
                vkTexturedConfigDirty = false;
                vkLastTexturedCfg = cfg;
                vkHasLastTexturedCfg = true;
            }
            vkHasAppliedConfig = true;
            vkLastConfigWasUntextured = forceUntextured;
        }

        private void VkSubmitPoint(in GSVertex v)
        {
            if (!VulkanBeginIfNeeded()) return;
            VkBindDrawTarget();
            VkApplyState();
            VkQueuePrim(0, in v, in v, in v);
        }

        private void VkSubmitLine(in GSVertex a, in GSVertex b)
        {
            if (!VulkanBeginIfNeeded()) return;
            VkBindDrawTarget();
            VkApplyState();
            VkQueuePrim(1, in a, in b, in b);
        }

        private void VkSubmitTriangle(in GSVertex a, in GSVertex b, in GSVertex c)
        {
            if (!VulkanBeginIfNeeded()) return;
            VkBindDrawTarget();
            VkApplyState();
            VkQueuePrim(2, in a, in b, in c);
        }

        private void VkSubmitSprite(in GSVertex a, in GSVertex b)
        {
            if (!VulkanBeginIfNeeded()) return;
            VkBindDrawTarget();
            VkApplyState();
            VkQueuePrim(3, in a, in b, in b);
        }

        // Real GS AA1 supplies per-pixel coverage for thin/sub-pixel triangles so a dense
        // mesh built from many small triangles (like a VU-transformed 3D BIOS icon model)
        // doesn't lose whole slivers to plain point-sampling. Neither the software
        // rasterizer nor the DX11/GL hardware paths implement sub-pixel coverage -- a
        // triangle whose GS-fixed-point area doesn't reach roughly one pixel contributes
        // nothing at all. A single such triangle is invisible either way, but a model
        // triangulated with MANY of them (confirmed live: ~40% of this icon's mesh is
        // sub-pixel-area triangles) can lose a visibly large region even though every
        // triangle was submitted correctly -- exactly the reported "missing triangles"
        // symptom. When AA1 is set and a triangle is sub-pixel but not truly degenerate
        // (area != 0), nudge its vertices out from the centroid so it's guaranteed to
        // cover the pixel nearest its footprint, the same guarantee real hardware's AA1
        // coverage gives it.
        private void SubmitTriangleWithAa1Coverage(in GSVertex a, in GSVertex b, in GSVertex c)
        {
            VkSubmitTriangle(a, b, c);
        }

        private void SubmitTriangleWithAa1CoverageVulkan(in GSVertex a, in GSVertex b, in GSVertex c)
        {
            VkSubmitTriangle(a, b, c);
        }

        // Pre-reservation (PreparePrimitiveRun) required a synchronous return telling the
        // caller whether the reservation succeeded, which no longer exists now that
        // draw/state calls are queued to the GPU thread instead of running inline. Every
        // Add*Gs call already has a "not pre-reserved" fallback (reserved=false, used
        // whenever PreparePrimitiveRun used to fail) that reserves its own space
        // per-call, so this just always takes that already-correct path -- losing the
        // batch pre-reservation performance optimization, not any correctness.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool PreparePackedVulkanBatch(ref bool prepared, bool forceUntextured)
        {
            if (prepared)
                return true;
            if (vkImageTransferQueue.HasUnpublishedData)
                FlushVulkanImageTransferRowsForGifInterleave();
            if (!VulkanBeginIfNeeded())
                return false;
            VkBindDrawTarget();
            VkApplyState(forceUntextured);
            prepared = true;
            return true;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void VkSubmitPointPrepared(in GSVertex v)
        {
            VkQueuePrim(0, in v, in v, in v);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void VkSubmitLinePrepared(in GSVertex a, in GSVertex b)
        {
            VkQueuePrim(1, in a, in b, in b);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void VkSubmitTrianglePrepared(in GSVertex a, in GSVertex b, in GSVertex c)
        {
            VkQueuePrim(2, in a, in b, in c);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void VkSubmitSpritePrepared(in GSVertex a, in GSVertex b)
        {
            VkQueuePrim(3, in a, in b, in b);
        }

        private void SubmitTriangleWithAa1CoverageVulkanPrepared(in GSVertex a, in GSVertex b, in GSVertex c)
        {
            VkSubmitTrianglePrepared(a, b, c);
        }

        // Vulkan-only hot path for specialized PACKED vertex batches. The caller has
        // already established normal non-trace rendering, so avoid the generic per-vertex
        // backend/debug dispatcher while preserving the exact same GS vertex FIFO semantics.
        private bool AcceptPackedVertexVulkan(in GSVertex v, bool kick, ref bool vulkanBatchPrepared, ref bool vulkanBatchReserved, int reserveVertices, bool explicitSkip = false)
        {
            uint type = state.CurrentPrimType;
            // The same head/tail progression as PrimitiveStream.Push, done in place: a
            // completed primitive's vertices go from the stream straight into the Vulkan
            // batch, with no PrimitivePacket (three vertices, ~160 bytes) zeroed, filled
            // and copied out again for every vertex. The stream advances exactly as Push
            // advances it, whether or not the primitive is drawn.
            ref PrimitiveStream ps = ref primitiveStream;
            if (ps.type != type)
                ps.Reset(type);
            bool emit = kick && !explicitSkip;

            switch (type)
            {
                case 0: // point
                    ps.count = 0;
                    if (!emit || !PreparePackedVulkanBatch(ref vulkanBatchPrepared, false))
                        return false;
                    VkQueuePrim(0, in v, in v, in v);
                    return true;

                case 1: // line list
                    if (ps.count == 0) { ps.head = v; ps.count = 1; return false; }
                    ps.count = 0;
                    if (!emit || !PreparePackedVulkanBatch(ref vulkanBatchPrepared, false))
                        return false;
                    VkQueuePrim(1, in ps.head, in v, in v);
                    return true;

                case 2: // line strip
                    {
                        if (ps.count == 0) { ps.head = v; ps.count = 1; return false; }
                        bool drawn = emit && PreparePackedVulkanBatch(ref vulkanBatchPrepared, false);
                        if (drawn)
                            VkQueuePrim(1, in ps.head, in v, in v);
                        ps.head = v;
                        ps.count = 1;
                        return drawn;
                    }

                case 3: // triangle list
                    if (ps.count == 0) { ps.head = v; ps.count = 1; return false; }
                    if (ps.count == 1) { ps.tail = v; ps.count = 2; return false; }
                    ps.count = 0;
                    if (!emit)
                        return true;
                    if (!PreparePackedVulkanBatch(ref vulkanBatchPrepared, false))
                        return false;

                    VkQueuePrim(2, in ps.head, in ps.tail, in v);
                    return true;

                case 4: // triangle strip
                    {
                        if (ps.count == 0) { ps.head = v; ps.count = 1; return false; }
                        if (ps.count == 1) { ps.tail = v; ps.count = 2; return false; }
                        bool odd = (ps.stripParity & 1u) != 0u;
                        bool first = ps.stripParity == 0u || ps.restartHostIndexedCarry;
                        ps.stripParity++;
                        bool drawn = emit && PreparePackedVulkanBatch(ref vulkanBatchPrepared, false);
                        if (drawn)
                        {

                            if (first)
                                VkQueuePrim(4, in ps.head, in ps.tail, in v, odd: odd, first: true);
                            else
                            {
                                // The renderer already holds A and B (see restartHostIndexedCarry).
                                if (vkPendCount == vkPendBatch.Items.Length)
                                    VkFlushPendingPrims();
                                ref VkPendingPrim slot = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(vkPendBatch.Items), vkPendCount++);
                                slot.Kind = 4;
                                slot.C = v;
                                slot.Odd = odd;
                                slot.First = false;
                            }
                        }
                        ps.head = ps.tail;
                        ps.tail = v;
                        ps.count = 2;
                        ps.restartHostIndexedCarry = !drawn;
                        return drawn;
                    }

                case 5: // triangle fan
                    {
                        if (ps.count == 0) { ps.head = v; ps.count = 1; return false; }
                        if (ps.count == 1) { ps.tail = v; ps.count = 2; return false; }
                        bool first = ps.fanPrimitiveCount == 0u || ps.restartHostIndexedCarry;
                        ps.fanPrimitiveCount++;
                        bool drawn = emit && PreparePackedVulkanBatch(ref vulkanBatchPrepared, false);
                        if (drawn)
                        {

                            if (first)
                                VkQueuePrim(5, in ps.head, in ps.tail, in v, first: true);
                            else
                            {
                                // The renderer already holds the center and tail.
                                if (vkPendCount == vkPendBatch.Items.Length)
                                    VkFlushPendingPrims();
                                ref VkPendingPrim slot = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(vkPendBatch.Items), vkPendCount++);
                                slot.Kind = 5;
                                slot.C = v;
                                slot.First = false;
                            }
                        }
                        ps.tail = v;
                        ps.count = 2;
                        ps.restartHostIndexedCarry = !drawn;
                        return drawn;
                    }

                case 6: // sprite
                    {
                        if (ps.count == 0) { ps.head = v; ps.count = 1; return false; }
                        ps.count = 0;
                        if (!emit || !PreparePackedVulkanBatch(ref vulkanBatchPrepared, false))
                            return false;
                        GSVertex spriteA = ps.head;
                        if (!state.UseUV)
                            spriteA.Q = v.Q;
                        VkQueuePrim(3, in spriteA, in v, in v);
                        return true;
                    }

                default:
                    ps.count = 0;
                    return false;
            }
        }

        private void AcceptVertex(GSState.DecodedVertex decoded, bool kick, bool explicitSkip = false)
        {
            GSVertex v = decoded.Vertex;
            uint type = state.CurrentPrimType;

            primitiveStream.SetType(type);

            PrimitivePacket packet = primitiveStream.Push(in v, kick, explicitSkip);
            if (!packet.Complete || !packet.Emit || SkipPrimitiveRasterization)
                return;

            if (vkEnabled && vkImageTransferQueue.HasUnpublishedData)
                FlushVulkanImageTransferRowsForGifInterleave();

            switch (type)
            {
                case 0:
                    VkSubmitPoint(packet.A);
                    break;
                case 1:
                case 2:
                    VkSubmitLine(packet.A, packet.B);
                    break;
                case 3:

                    SubmitTriangleWithAa1Coverage(packet.A, packet.B, packet.C);
                    break;
                case 4:
                    GSVertex a = packet.A;
                    GSVertex b = packet.B;
                    if (packet.StripOdd)
                        (a, b) = (b, a);

                    SubmitTriangleWithAa1Coverage(a, b, packet.C);
                    break;
                case 5:

                    SubmitTriangleWithAa1Coverage(packet.A, packet.B, packet.C);
                    break;
                case 6:
                    GSVertex spriteA = packet.A;
                    if (!state.UseUV)
                        spriteA.Q = packet.B.Q;
                    VkSubmitSprite(spriteA, packet.B);
                    break;
                default:
                    return;
            }
            MarkFrameDirty();
        }

        private void TrimVertexAccumulatorAfterPrimWrite(uint oldPrimType, uint newPrimType)
        {
            primitiveStream.Reset(newPrimType);

        }

        private static ulong MergeTex2(ulong oldTex0, ulong tex2)
        {
            const ulong tex2Mask = 0xFFFFFFE003F00000UL;
            return (oldTex0 & ~tex2Mask) | (tex2 & tex2Mask);
        }

        // A new transfer parameter publishes only the rows of a transfer still arriving.
        // Completed transfers stay deferred: the renderer's enqueue funnels publish them
        // ahead of every GPU job, CLUT load and readback, so consecutive uploads merge into
        // one upload job. The front end applies the same rule (RunPackedManaged, A+D kernel).
        private void SetBitbltbuf(ulong value)
        {
            if (bitbltbuf != value && vkImageTransferQueue.HasUnpublishedData)
                FlushVulkanImageTransferRowsForGifInterleave();
            bitbltbuf = value;
        }

        private void SetTrxpos(ulong value)
        {
            if (trxpos != value && vkImageTransferQueue.HasUnpublishedData)
                FlushVulkanImageTransferRowsForGifInterleave();
            trxpos = value;
        }

        private void SetTrxreg(ulong value)
        {
            if (trxreg != value && vkImageTransferQueue.HasUnpublishedData)
                FlushVulkanImageTransferRowsForGifInterleave();
            trxreg = value;
        }

        private void BeginVramTransferWriteBatch()
        {
            // GPU image uploads are published to the Vulkan queue, not CPU VRAM.
        }

        private void EndVramTransferWriteBatch()
        {
            // No software VRAM cache exists in the active renderer.
        }

        private unsafe void SetTrxdir(ulong value)
        {
            if (QueueFront)
                downloadCounted = false;         // run here, after a drain: the real state counts
            if (noRender)
            {
                trxdir = value;
                trxRemainingPixels = 0;
                image24Pending = 0;
                image24PendingBytes = 0;
                vkImageTransferQueue.Clear();
                    if (vkRenderer != null) vkRenderer.DeferredUploadsPending = false;
                return;
            }

            CompleteVkImageTransferQueue();
            trxSrcBaseBytes = GSVram.TransferBaseBytes((uint)(bitbltbuf & 0x3FFFUL));
            trxSrcWidthPixels = (uint)((bitbltbuf >> 16) & 0x3FUL) * 64u;
            trxSrcPsm = (uint)((bitbltbuf >> 24) & 0x3FUL);
            trxDstBaseBytes = GSVram.TransferBaseBytes((uint)((bitbltbuf >> 32) & 0x3FFFUL));
            trxDstWidthPixels = (uint)((bitbltbuf >> 48) & 0x3FUL) * 64u;
            trxDstPsm = (uint)((bitbltbuf >> 56) & 0x3FUL);
            trxDstBlockBase = GSVram.TransferBlockBase(trxDstBaseBytes);
            trxDstGsWidth = GSVram.TransferGsWidth(trxDstWidthPixels);
            trxSrcX = (uint)(trxpos & 0x7FFUL);
            trxSrcY = (uint)((trxpos >> 16) & 0x7FFUL);
            trxDstX = (uint)((trxpos >> 32) & 0x7FFUL);
            trxDstY = (uint)((trxpos >> 48) & 0x7FFUL);
            trxDirYReverse = ((trxpos >> 59) & 1UL) != 0;
            trxDirXReverse = ((trxpos >> 60) & 1UL) != 0;
            trxWidth = (uint)(trxreg & 0xFFFUL);
            trxHeight = (uint)((trxreg >> 32) & 0xFFFUL);
            trxRemainingPixels = trxWidth * trxHeight;
            trxdir = value;
            trxWriteX = trxDstX;
            trxWriteY = trxDstY;
            currentTransferIndex++;
            currentTransferNonZeroPixels = 0;
            currentTransferNonZeroQwords = 0;
            currentTransferFirstNonZero = 0;
            currentTransferFirstQword = 0;
            image24Pending = 0;
            image24PendingBytes = 0;
            EndVramTransferWriteBatch();

            uint dir = (uint)(trxdir & 0x3UL);
            // DBW is the page-row stride, not the transfer extent. Palette uploads
            // can use DBW=0 with a nonempty TRXREG rectangle.
            if (dir == 0 && trxWidth != 0 && trxHeight != 0)
            {
                BeginVramTransferWriteBatch();
                BeginVkImageTransferQueue();
                // Its rows reach VRAM only when published; a CLUT request repeated before
                // then must still see that this transfer may rewrite the palette.
                vkRenderer?.NoteVramWriteForClutElide(trxDstBaseBytes, trxDstWidthPixels, trxDstPsm,
                    trxDstX, trxDstY, trxWidth, trxHeight);
            }
            else if (dir == 1 && trxSrcWidthPixels != 0 && trxWidth != 0 && trxHeight != 0)
            {
                // Local->host: arm the download cursor. Data leaves via the VIF1
                // reverse FIFO (DMA ch1 CHCR.DIR=0) through ReadImageDownloadQwords,
                // In Vulkan mode the GPU is authoritative on GS memory: it serializes the
                // rectangle into the transfer stream and the DMA drains that stream as-is.
                trxDownloadStream = null;
                trxDownloadImage = null;
                trxDownloadWords = 0;
                trxDownloadPos = 0;
                if (vkEnabled)
                {
                    if (!VulkanBeginIfNeeded())
                        throw new InvalidOperationException("Vulkan GS local-to-host transfer cannot start without GPU VRAM.");
                    VkFlushPendingPrims();
                    uint* stream = vkRenderer.DownloadRect(trxSrcBaseBytes, trxSrcWidthPixels, trxSrcPsm,
                        trxSrcX, trxSrcY, trxWidth, trxHeight, TransferBitsPerPixel(trxSrcPsm),
                        out trxDownloadWords, out trxDownloadImageWidth);
                    if (stream == null || trxDownloadWords == 0)
                        throw new InvalidOperationException("Vulkan GS local-to-host transfer produced no GPU download.");
                    if (trxDownloadImageWidth != 0)
                        trxDownloadImage = stream;     // linear GPU readback, indexed by the cursor
                    else
                        trxDownloadStream = stream;    // exact packed GPU readback
                }
                trxReadX = trxSrcX;
                trxReadY = trxSrcY;
                trxReadBitBuf = 0;
                trxReadBitCount = 0;
                trxReadActive = true;
            }
            else if (dir == 2 && trxSrcWidthPixels != 0 && trxDstWidthPixels != 0 && trxWidth != 0 && trxHeight != 0)
            {
                MoveLocalToLocal();
                trxdir = 3;
            }
        }

        // Drains the armed TRXDIR=1 (local->host) rectangle into dest as packed
        // qwords: pixels at native PSM bit width (32/24/16/8/4), LSB-first within
        // each 32-bit word, row-major across TRXREG RRW then down RRH rows — the
        // exact mirror of the host->local IMAGE stream. Once the rectangle is
        // exhausted the transfer completes (TRXDIR reads back as done) and any
        // further requested qwords are zero-filled, matching hardware's drained
        // FIFO. Caller (DMAC VIF1 CHCR.DIR=0 path) must flush the GIF worker
        // first so queued register/IMAGE traffic lands before we sample VRAM.
        public unsafe void ReadImageDownloadQwords(uint* dest, int destWordIndex, int qwords)
        {
            if (QueueFront)
            {
                SyncFront();
                downloadCounted = false;
            }
            vkRenderer?.WaitForDownload();
            int wordsWanted = qwords << 2;
            if (trxDownloadStream != null)
            {
                // GPU-serialized stream: copy it out as the FIFO would deliver it; once
                // drained the transfer completes and further qwords read as zero.
                uint available = trxDownloadWords - trxDownloadPos;
                uint take = (uint)wordsWanted < available ? (uint)wordsWanted : available;
                Buffer.MemoryCopy(trxDownloadStream + trxDownloadPos, dest + destWordIndex, (long)wordsWanted * 4, (long)take * 4);
                for (int z = (int)take; z < wordsWanted; z++)
                    dest[destWordIndex + z] = 0;
                trxDownloadPos += take;
                if (trxDownloadPos >= trxDownloadWords)
                {
                    trxDownloadStream = null;
                    trxReadActive = false;
                    trxReadBitCount = 0;
                    trxdir = 3;
                }
                return;
            }
            // Vulkan GS VRAM is GPU-only. A missing readback is a failed transfer,
            // never permission to sample the deprecated CPU GS_LOCAL backing.
            if (vkEnabled && trxReadActive && trxDownloadImage == null)
                throw new InvalidOperationException("Vulkan GS download lost its GPU readback stream.");

            int bitsPerPixel = trxSrcPsm switch
            {
                GSPsm.PSMCT32 or GSPsm.PSMZ32 => 32,
                GSPsm.PSMCT24 or GSPsm.PSMZ24 => 24,
                GSPsm.PSMCT16 or GSPsm.PSMCT16S or GSPsm.PSMZ16 or GSPsm.PSMZ16S => 16,
                GSPsm.PSMT8 or GSPsm.PSMT8H => 8,
                GSPsm.PSMT4 or GSPsm.PSMT4HL or GSPsm.PSMT4HH => 4,
                _ => 32
            };
            uint xEnd = trxSrcX + trxWidth;
            uint yEnd = trxSrcY + trxHeight;

            for (int w = 0; w < wordsWanted; w++)
            {
                // Word-aligned run of a row at 32/16/8/4 bits: the image already holds these
                // words packed exactly as the FIFO delivers them; copy them whole.
                if (trxReadBitCount == 0 && trxReadActive && trxDownloadImage != null && bitsPerPixel != 24)
                {
                    uint rx = trxReadX & 0x7FFu, ry = trxReadY & 0x7FFu;
                    ulong bit = ((ulong)ry * trxDownloadImageWidth + rx) * (uint)bitsPerPixel;
                    uint rowPixels = Math.Min(xEnd - trxReadX, 2048u - rx);
                    uint pixelsPerWord = 32u / (uint)bitsPerPixel;
                    uint runWords = Math.Min((uint)(wordsWanted - w), rowPixels / pixelsPerWord);
                    uint wi0 = (uint)(bit >> 5);
                    if ((bit & 31ul) == 0 && runWords != 0 && wi0 + runWords <= trxDownloadWords)
                    {
                        Buffer.MemoryCopy(trxDownloadImage + wi0, dest + destWordIndex + w, (long)runWords * 4, (long)runWords * 4);
                        w += (int)runWords - 1;
                        trxReadX += runWords * pixelsPerWord;
                        if (trxReadX >= xEnd)
                        {
                            trxReadX = trxSrcX;
                            if (++trxReadY >= yEnd)
                            {
                                trxReadActive = false;
                                trxDownloadImage = null;
                                trxdir = 3;
                            }
                        }
                        continue;
                    }
                }
                while (trxReadActive && trxReadBitCount < 32)
                {
                    uint pixel;
                    if (trxDownloadImage != null)
                    {
                        // Linear image of the source buffer at the PSM bit width.
                        ulong bit = ((ulong)(trxReadY & 0x7FFu) * trxDownloadImageWidth + (trxReadX & 0x7FFu)) * (uint)bitsPerPixel;
                        uint wi = (uint)(bit >> 5);
                        int sh = (int)(bit & 31ul);
                        pixel = trxDownloadImage[wi] >> sh;
                        if (sh + bitsPerPixel > 32 && wi + 1u < trxDownloadWords)
                            pixel |= trxDownloadImage[wi + 1u] << (32 - sh);
                        if (bitsPerPixel < 32)
                            pixel &= (1u << bitsPerPixel) - 1u;
                    }
                    else
                    {
                        throw new InvalidOperationException("Vulkan GS local-to-host transfer has no GPU readback.");
                    }
                    trxReadBitBuf |= (ulong)pixel << trxReadBitCount;
                    trxReadBitCount += bitsPerPixel;

                    if (++trxReadX >= xEnd)
                    {
                        trxReadX = trxSrcX;
                        if (++trxReadY >= yEnd)
                        {
                            trxReadActive = false;
                            trxDownloadImage = null;
                            trxdir = 3; // rectangle drained -> transfer complete
                        }
                    }
                }

                dest[destWordIndex + w] = (uint)trxReadBitBuf;
                trxReadBitBuf >>= 32;
                trxReadBitCount = trxReadBitCount > 32 ? trxReadBitCount - 32 : 0;
            }
        }

        public unsafe uint PendingImageDownloadQwords()
        {
            if (DownloadQwordsKnown(out uint known))
                return known;
            SyncFront();
            if (trxDownloadStream != null)
                return (trxDownloadWords - trxDownloadPos + 3u) >> 2;
            if (!trxReadActive && trxReadBitCount == 0)
                return 0;

            uint bitsPerPixel = TransferBitsPerPixel(trxSrcPsm);
            ulong remainingPixels = 0;

            if (trxReadActive && trxWidth != 0 && trxHeight != 0)
            {
                uint xEnd = trxSrcX + trxWidth;
                uint yEnd = trxSrcY + trxHeight;

                if (trxReadY < yEnd)
                {
                    uint pixelsThisRow = trxReadX < xEnd ? xEnd - trxReadX : 0u;
                    uint rowsAfterThis = trxReadY + 1u < yEnd ? yEnd - (trxReadY + 1u) : 0u;
                    remainingPixels = pixelsThisRow + (ulong)rowsAfterThis * trxWidth;
                }
            }

            ulong remainingBits = remainingPixels * (ulong)bitsPerPixel + (uint)trxReadBitCount;
            return remainingBits == 0 ? 0u : (uint)((remainingBits + 127ul) >> 7);
        }

        private void MoveLocalToLocal()
        {
            if (vkEnabled)
            {
                // RAM.GS_LOCAL is not maintained in Vulkan
                // mode, so the compute copy on the VRAM SSBO is the only path.
                if (VulkanBeginIfNeeded() && trxWidth != 0 && trxHeight != 0 &&
                    trxSrcWidthPixels != 0 && trxDstWidthPixels != 0)
                {
                    int vw = (int)Math.Min(trxWidth, 2048u);
                    int vh = (int)Math.Min(trxHeight, 2048u);
                    uint srcBase = trxSrcBaseBytes, srcW = trxSrcWidthPixels, srcPsm = trxSrcPsm;
                    int srcX = (int)trxSrcX, srcY = (int)trxSrcY;
                    uint dstBase = trxDstBaseBytes, dstW = trxDstWidthPixels, dstPsm = trxDstPsm;
                    int dstX = (int)trxDstX, dstY = (int)trxDstY;
                    VkFlushPendingPrims();
                    vkRenderer.EnqueueLocalToLocalCopy(srcBase, srcW, srcPsm, srcX, srcY,
                        dstBase, dstW, dstPsm, dstX, dstY, vw, vh, trxDirXReverse, trxDirYReverse);
                }
                return;
            }
        }

        private void AdvanceImageWrite(int pixels)
        {
            while (pixels > 0 && trxRemainingPixels != 0)
            {
                trxRemainingPixels--;
                presentedPixelWriteCount++;
                trxWriteX++;
                if (trxWriteX >= trxDstX + trxWidth)
                {
                    trxWriteX = trxDstX;
                    trxWriteY++;
                }
                pixels--;
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void AdvanceImageWriteContiguous(int pixels)
        {
            if (pixels <= 0 || trxRemainingPixels == 0)
                return;

            uint count = (uint)pixels;
            if (count > trxRemainingPixels)
                count = trxRemainingPixels;

            trxRemainingPixels -= count;
            presentedPixelWriteCount += count;
            trxWriteX += count;

            if (trxWriteX >= trxDstX + trxWidth)
            {
                trxWriteX = trxDstX;
                trxWriteY++;
            }
        }

        private void TrackImagePixel(uint pixel)
        {
            if (pixel == 0)
                return;
            currentTransferNonZeroPixels++;
            if (currentTransferFirstNonZero == 0)
                currentTransferFirstNonZero = pixel;
        }

        private bool WriteHwregFastColor(ulong value)
        {
            if (trxWriteX + 1 >= trxDstX + trxWidth && trxRemainingPixels > 1)
                return false;

            if (trxDstPsm == GSPsm.PSMCT24 || trxDstPsm == GSPsm.PSMZ24)
                return WriteHwregFast24(value);

            if (trxDstPsm == GSPsm.PSMCT32 || trxDstPsm == GSPsm.PSMZ32)
            {
                uint p0 = (uint)(value & 0xFFFFFFFFUL);
                bool has1 = trxRemainingPixels > 1;
                uint p1 = (uint)(value >> 32);
                TrackImagePixel(p0);
                if (has1) TrackImagePixel(p1);

                AdvanceImageWriteContiguous(has1 ? 2 : 1);
                return true;
            }

            if (trxDstPsm == GSPsm.PSMCT16 || trxDstPsm == GSPsm.PSMCT16S ||
                trxDstPsm == GSPsm.PSMZ16 || trxDstPsm == GSPsm.PSMZ16S)
            {
                if (trxWriteX + Math.Min(4u, trxRemainingPixels) - 1 >= trxDstX + trxWidth && trxRemainingPixels > 1)
                    return false;

                uint p0 = (uint)(value & 0xFFFFUL);
                bool h1 = trxRemainingPixels > 1;
                uint p1 = (uint)((value >> 16) & 0xFFFFUL);
                bool h2 = trxRemainingPixels > 2;
                uint p2 = (uint)((value >> 32) & 0xFFFFUL);
                bool h3 = trxRemainingPixels > 3;
                uint p3 = (uint)((value >> 48) & 0xFFFFUL);
                TrackImagePixel(p0);
                if (h1) TrackImagePixel(p1);
                if (h2) TrackImagePixel(p2);
                if (h3) TrackImagePixel(p3);

                AdvanceImageWriteContiguous(h3 ? 4 : h2 ? 3 : h1 ? 2 : 1);
                return true;
            }

            if (trxDstPsm == GSPsm.PSMT8 || trxDstPsm == GSPsm.PSMT8H)
            {
                int count = (int)Math.Min(8u, trxRemainingPixels);
                if (trxWriteX + (uint)count - 1 >= trxDstX + trxWidth && trxRemainingPixels > 1)
                    return false;

                for (int i = 0; i < count; i++)
                    TrackImagePixel((uint)((value >> (i * 8)) & 0xFFUL));

                AdvanceImageWriteContiguous(count);
                return true;
            }

            if (trxDstPsm == GSPsm.PSMT4 || trxDstPsm == GSPsm.PSMT4HL || trxDstPsm == GSPsm.PSMT4HH)
            {
                int count = (int)Math.Min(16u, trxRemainingPixels);
                if (trxWriteX + (uint)count - 1 >= trxDstX + trxWidth && trxRemainingPixels > 1)
                    return false;

                for (int i = 0; i < count; i++)
                    TrackImagePixel((uint)((value >> (i * 4)) & 0x0FUL));

                AdvanceImageWriteContiguous(count);
                return true;
            }

            return false;
        }

        private bool WriteHwregFast24(ulong value)
        {
            // 24-bit IMAGE data is byte-packed across HWREG qwords.  The old path
            // assembled every pixel through WriteImagePixel24Packed() and then called
            // WriteImagePixel()/WriteTransferPixel() per pixel.  This keeps the
            // required CPU stream unpacking, but removes most per-pixel dispatch by
            // writing aligned 24-bit pixel pairs directly into GS local memory.
            int byteIndex = 0;
            uint rowEnd = trxDstX + trxWidth;

            while (byteIndex < 8 && trxRemainingPixels != 0)
            {
                // When byte-aligned and not crossing the transfer row, consume six
                // bytes as two 24-bit pixels and write both with one GSVram call.
                if (image24PendingBytes == 0 && byteIndex <= 2 && trxRemainingPixels >= 2 && trxWriteX + 1 < rowEnd)
                {
                    ulong packed = value >> (byteIndex * 8);
                    uint p0 = (uint)(packed & 0x00FFFFFFUL);
                    uint p1 = (uint)((packed >> 24) & 0x00FFFFFFUL);
                    TrackImagePixel(p0);
                    TrackImagePixel(p1);

                    AdvanceImageWriteContiguous(2);
                    byteIndex += 6;
                    continue;
                }

                uint b = (uint)((value >> (byteIndex * 8)) & 0xFFUL);
                image24Pending |= b << (image24PendingBytes * 8);
                image24PendingBytes++;
                byteIndex++;

                if (image24PendingBytes == 3)
                {
                    uint pixel = image24Pending & 0x00FFFFFFu;
                    TrackImagePixel(pixel);

                    AdvanceImageWrite(1);
                    image24Pending = 0;
                    image24PendingBytes = 0;
                }
            }

            return true;
        }

        private void WriteHwreg(ulong value)
        {
            if ((trxdir & 0x3UL) != 0 || trxRemainingPixels == 0)
                return;

            AppendVkImageTransferQword(value);
            WriteHwregCore(value);
        }

        // Same as WriteHwreg, minus the per-call AppendVkImageTransferQword. For callers that already bulk-appended the
        // whole run up front (WriteGifImageQwords) instead of paying one managed
        // call + List.Add + hash mix per 64-bit HWREG half.
        private void WriteHwregCore(ulong value)
        {
            if ((trxdir & 0x3UL) != 0 || trxRemainingPixels == 0)
                return;

            if (vkEnabled)
            {
                AdvanceVulkanImageWords(1);
                TrackVulkanImageTail(value);
                return;
            }

            if (value != 0)
            {
                currentTransferNonZeroQwords++;
                if (currentTransferFirstQword == 0)
                    currentTransferFirstQword = value;
            }

            if (WriteHwregFastColor(value))
            {
                // Fast path writes common 32/16-bit IMAGE qwords directly into GS local
                // memory with one cached transfer call. It avoids per-pixel
                // WriteImagePixel()/WriteTransferPixel() dispatch while preserving the
                // authoritative VRAM backing required by later TEX0/CLUT reads.
            }
            else if (trxDstPsm == GSPsm.PSMCT32 || trxDstPsm == GSPsm.PSMZ32)
            {
                WriteImagePixel((uint)(value & 0xFFFFFFFFUL));
                if (trxRemainingPixels != 0) WriteImagePixel((uint)(value >> 32));
            }
            else if (trxDstPsm == GSPsm.PSMCT24 || trxDstPsm == GSPsm.PSMZ24)
            {
                WriteImagePixel24Packed(value);
            }
            else if (trxDstPsm == GSPsm.PSMCT16 || trxDstPsm == GSPsm.PSMCT16S ||
                     trxDstPsm == GSPsm.PSMZ16 || trxDstPsm == GSPsm.PSMZ16S)
            {
                WriteImagePixel((uint)(value & 0xFFFFUL));
                if (trxRemainingPixels != 0) WriteImagePixel((uint)((value >> 16) & 0xFFFFUL));
                if (trxRemainingPixels != 0) WriteImagePixel((uint)((value >> 32) & 0xFFFFUL));
                if (trxRemainingPixels != 0) WriteImagePixel((uint)((value >> 48) & 0xFFFFUL));
            }
            else if (trxDstPsm == GSPsm.PSMT8 || trxDstPsm == GSPsm.PSMT8H)
            {
                for (int i = 0; i < 8 && trxRemainingPixels != 0; i++)
                    WriteImagePixel((uint)((value >> (i * 8)) & 0xFFUL));
            }
            else if (trxDstPsm == GSPsm.PSMT4 || trxDstPsm == GSPsm.PSMT4HL || trxDstPsm == GSPsm.PSMT4HH)
            {
                // IMAGE mode delivers packed 4-bit texels for PSMT4-class targets.
                // Consume sixteen pixels from each 64-bit HWREG write, low nibble first.
                for (int i = 0; i < 16 && trxRemainingPixels != 0; i++)
                    WriteImagePixel((uint)((value >> (i * 4)) & 0x0FUL));
            }

            CompleteImageWriteIfFinished();
        }

        private void AdvanceVulkanImageWords(int words)
        {
            if (words <= 0 || (trxdir & 3UL) != 0 || trxRemainingPixels == 0 || trxWidth == 0)
                return;
            uint bits = TransferBitsPerPixel(trxDstPsm);
            if (bits == 0)
                return;
            ulong available = (ulong)words * 64u + (bits == 24 ? (uint)image24PendingBytes * 8u : 0u);
            uint pixels = (uint)Math.Min((ulong)trxRemainingPixels, available / bits);
            if (bits == 24)
                image24PendingBytes = pixels == trxRemainingPixels ? 0 : (int)((available % 24u) / 8u);
            ulong cursor = (ulong)(trxWriteX - trxDstX) + pixels;
            trxWriteY += (uint)(cursor / trxWidth);
            trxWriteX = trxDstX + (uint)(cursor % trxWidth);
            trxRemainingPixels -= pixels;
            presentedPixelWriteCount += pixels;
            CompleteImageWriteIfFinished();
        }

        private void CompleteImageWriteIfFinished()
        {
            if (trxRemainingPixels == 0)
            {
                EndVramTransferWriteBatch();
                CompleteVkImageTransferQueue();
                MarkTransferDirtyIfVisible();
                trxdir = 3;
            }
        }


        private void BeginVkImageTransferQueue()
        {
            if (!vkEnabled || trxWidth == 0 || trxHeight == 0)
            {
                return;
            }
            if (vkPendCount != 0)
                VkFlushPendingPrims();
            vkImageTransferQueue.Begin(trxDstBaseBytes, trxDstWidthPixels, trxDstPsm, trxDstX, trxDstY, trxWidth, trxHeight);
        }

        private void AppendVkImageTransferQword(ulong value)
        {
            if (!vkEnabled || VulkanImageWordsRemaining() == 0)
                return;
            EnsureVulkanImageCapacity();
            vkImageTransferQueue.Append(value);
        }

        private ulong VulkanImageWordsRemaining()
        {
            if ((trxdir & 3UL) != 0 || trxRemainingPixels == 0 || trxWidth == 0)
                return 0;
            uint bits = TransferBitsPerPixel(trxDstPsm);
            if (bits == 0) return 0;
            ulong pendingBits = bits == 24 ? (uint)image24PendingBytes * 8u : 0;
            return ((ulong)trxRemainingPixels * bits - pendingBits + 63) / 64;
        }

        private unsafe void AppendVulkanImageWords(ulong* words, int offset, int count)
        {
            while (count > 0 && VulkanImageWordsRemaining() != 0)
            {
                EnsureVulkanImageCapacity();
                int chunk = (int)Math.Min((ulong)Math.Min(count, vkImageTransferQueue.RemainingCapacity),
                    VulkanImageWordsRemaining());
                vkImageTransferQueue.AppendRange(words, offset, chunk);
                AdvanceVulkanImageWords(chunk);
                TrackVulkanImageTail(words[offset + chunk - 1]);
                offset += chunk;
                count -= chunk;
            }
        }

        private void EnsureVulkanImageCapacity()
        {
            if (vkImageTransferQueue.RemainingCapacity != 0 &&
                vkImageTransferQueue.Commands.Count < Vulkan.VkImageTransferQueue.QueueCommandCapacity - 1)
                return;
            // Capacity is a staging boundary, not a GS transfer boundary. Keep the
            // partial pixel and destination cursor while handing off complete pixels.
            while (!VulkanBeginIfNeeded())
            {
                if (host.WindowHandle == IntPtr.Zero)
                    throw new InvalidOperationException("Vulkan upload needs an available render window.");
                Thread.SpinWait(20);
            }
            FlushVulkanImageTransferRowsForGifInterleave();
        }

        private void TrackVulkanImageTail(ulong word)
        {
            if (TransferBitsPerPixel(trxDstPsm) == 24)
                image24Pending = image24PendingBytes == 0 ? 0u :
                    (uint)(word >> (64 - image24PendingBytes * 8));
        }

        private void RestoreVulkanTransferState()
        {
            vkImageTransferQueue.Clear();
            if (vkRenderer != null) vkRenderer.DeferredUploadsPending = false;
            if (VulkanImageWordsRemaining() != 0)
                vkImageTransferQueue.Resume(trxDstBaseBytes, trxDstWidthPixels, trxDstPsm,
                    trxDstX, trxDstY, trxWidth, trxHeight, trxRemainingPixels,
                    image24Pending, image24PendingBytes);
            vkPendCount = 0;
            vkScaleModeDirty = true;
            vkQueuedRenderLines = -1;
            vkQueuedRenderScale = -1f;
            vkQueuedPictureLines = -1;
            vkPictureGeometryDirty = true;
            vkDrawTargetDirty = true;
            vkFrameActive = false;
            vkLastBoundTargetKey = uint.MaxValue;
            vkLastBoundTargetW = vkLastBoundTargetH = -1;
            vkSeenRenderTargetEpoch = ulong.MaxValue;
            vkHasLastTexturedCfg = vkHasLastUntexturedCfg = false;
            primitiveStream.Reset(state.CurrentPrimType);

        }

        private void CompleteVkImageTransferQueue()
        {
            if (!vkEnabled)
                return;

            vkImageTransferQueue.Complete();
            bool pending = vkImageTransferQueue.HasPending;
            // Only a cheap EE-thread-side readiness check (vkRenderer assigned yet, frame
            // active) -- VulkanBeginIfNeeded's own BeginFrame call is itself enqueued, so
            // this doesn't touch any GPU-thread-owned Vulkan state directly.
            bool begun = pending && VulkanBeginIfNeeded();
            if (begun)
            {
                // Keep accumulating: the next transfer appends to this queue, and the renderer's
                // enqueue funnels publish it before any other GPU job (PublishDeferredImageUploads).
                vkRenderer.DeferredUploadsThread = Vulkan.VkHardwareRenderer.UploadPublisherId;
                vkRenderer.DeferredUploadsPending = true;
            }
        }

        // Hands every completed IMAGE command accumulated so far to the GPU worker as one
        // upload job; an in-progress transfer's unpublished data carries over to the next
        // queue. Called by the renderer's enqueue funnels (and before VRAM consumers), so
        // uploads always precede anything enqueued after them.
        private void PublishDeferredImageUploads()
        {
            vkRenderer.DeferredUploadsPending = false;
            if (!vkImageTransferQueue.HasPending)
                return;
            Vulkan.VkImageTransferQueue queueToUpload = vkImageTransferQueue;
            vkImageTransferQueue = queueToUpload.SplitActiveTransfer();
            vkRenderer.EnqueueUploadImageTransferQueue(queueToUpload);
        }

        // Publish received pixels before a different path or register state consumes
        // VRAM. Split retains any incomplete pixel without allocating a new buffer.
        public void FlushVulkanImageTransferRowsForGifInterleave()
        {
            if (QueueFront)
            {
                QueueSimple(FrontRecord.FlushImageRows);
                return;
            }
            if (!vkEnabled)
                return;
            if (vkRenderer != null && vkRenderer.DeferredUploadsPending)
                PublishDeferredImageUploads();
            vkImageTransferQueue.Publish();
            if (vkImageTransferQueue.HasPending && VulkanBeginIfNeeded())
            {
                Vulkan.VkImageTransferQueue queueToUpload = vkImageTransferQueue;
                vkImageTransferQueue = queueToUpload.SplitActiveTransfer();
                VkFlushPendingPrims();
                vkRenderer.EnqueueUploadImageTransferQueue(queueToUpload);
            }
        }

        private static uint TransferBitsPerPixel(uint psm) => psm switch
        {
            GSPsm.PSMCT32 or GSPsm.PSMZ32 => 32u,
            GSPsm.PSMCT24 or GSPsm.PSMZ24 => 24u,
            GSPsm.PSMCT16 or GSPsm.PSMCT16S or GSPsm.PSMZ16 or GSPsm.PSMZ16S => 16u,
            GSPsm.PSMT8 or GSPsm.PSMT8H => 8u,
            GSPsm.PSMT4 or GSPsm.PSMT4HL or GSPsm.PSMT4HH => 4u,
            _ => 0u,
        };

        private void WriteImagePixel(uint pixel)
        {
            if (pixel != 0)
            {
                currentTransferNonZeroPixels++;
                if (currentTransferFirstNonZero == 0)
                    currentTransferFirstNonZero = pixel;
            }

            presentedPixelWriteCount++;
            trxRemainingPixels--;
            trxWriteX++;
            if (trxWriteX >= trxDstX + trxWidth)
            {
                trxWriteX = trxDstX;
                trxWriteY++;
            }
        }

        private void WriteImagePixel24Packed(ulong value)
        {
            for (int i = 0; i < 8 && trxRemainingPixels != 0; i++)
            {
                uint b = (uint)((value >> (i * 8)) & 0xFFUL);
                image24Pending |= b << (image24PendingBytes * 8);
                image24PendingBytes++;

                if (image24PendingBytes == 3)
                {
                    uint pixel = image24Pending & 0x00FFFFFFu;
                    WriteImagePixel(pixel);
                    image24Pending = 0;
                    image24PendingBytes = 0;
                }
            }
        }

        // Batch contiguous PACKED payload qwords across the GIF->GS boundary.
        // The caller guarantees that the register pattern contains no A+D or NOP slots;
        // those remain on the GIF-side special path so SIGNAL/FINISH/LABEL stall semantics
        // and GIF-side accounting stay exact. Register order is applied exactly as supplied.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool PackedRegisterChangesDrawEnvironment(uint reg) => reg switch
        {
            GIF_PRIM or
            GIF_TEX0_1 or GIF_TEX0_2 or
            GIF_CLAMP_1 or GIF_CLAMP_2 => true,
            _ => false,
        };

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void BreakPreparedPackedVulkanRun(
            ref bool prepared, ref bool reserved, ref int reserveVertices)
        {
            if (reserved)
                vkRenderer?.FinishPrimitiveRunReservation();

            prepared = false;
            reserved = false;

            // A state boundary can change primitive topology or the target/source state.
            // Do not reuse an upper-bound reservation computed from the previous state.
            reserveVertices = 0;
        }

        public unsafe void WritePackedRegisterQwords(ulong* words, int payloadIndex, int qwordCount, byte* regs, int regCount, int startRegIndex)
        {
            if (noRender || words == null || regs == null || qwordCount <= 0 || regCount <= 0)
                return;
            if (QueueFront && (uint)regCount <= 16u && (uint)startRegIndex < (uint)regCount)
            {
                // An A+D lane writing SIGNAL/FINISH/LABEL/TRXDIR keeps the run inline.
                bool visible = false;
                for (int i = 0, lane = startRegIndex; i < qwordCount && !visible; i++)
                {
                    if ((regs[lane] & 0x0F) == 0x0E &&
                        FrontRegisterIsGuestVisible((uint)words[payloadIndex + i * 2 + 1], words[payloadIndex + i * 2]))
                        visible = true;
                    lane = lane + 1 == regCount ? 0 : lane + 1;
                }
                if (!visible)
                {
                    QueuePacked(words + payloadIndex, qwordCount, regs, regCount, startRegIndex);
                    return;
                }
                SyncFront();
            }

            int end = payloadIndex + (qwordCount << 1);
            if ((uint)regCount > 16u || (uint)startRegIndex >= (uint)regCount)
                throw new ArgumentOutOfRangeException(nameof(regCount));

            // The PACKED front end (PS2Vulkan.PackedFront.cs) wherever the direct Vulkan
            // path runs; the diagnostic captures keep the per-register paths below.
            if (vkEnabled && vkRenderer != null && !SkipPrimitiveRasterization)
            {
                WritePackedFront(words, payloadIndex, qwordCount, regs, regCount, startRegIndex);
                return;
            }

            // A segment that starts part-way through a vertex -- which is most of them, since
            // XGKICK hands the GIF 32 qwords at a time and a vertex is 2 or 3 -- finishes that
            // vertex on the per-register path and gives the rest to the pattern path below,
            // instead of running every vertex in it through the per-register switch.
            if (startRegIndex != 0 && (regCount == 2 || regCount == 3))
            {
                int lead = regCount - startRegIndex;
                bool pattern = regCount == 2
                    ? (regs[0] == GIF_ST || regs[0] == GIF_UV) && (regs[1] == GIF_XYZ2 || regs[1] == GIF_XYZF2)
                    : (regs[2] == GIF_XYZ2 || regs[2] == GIF_XYZF2) &&
                      ((regs[0] == GIF_RGBAQ && (regs[1] == GIF_ST || regs[1] == GIF_UV)) ||
                       ((regs[0] == GIF_ST || regs[0] == GIF_UV) && regs[1] == GIF_RGBAQ));
                if (pattern && lead < qwordCount)
                {
                    if (vkEnabled && !SkipPrimitiveRasterization)
                        WritePackedLeadVulkan(words, payloadIndex, regs, regCount, startRegIndex);
                    else
                        WritePackedRegisterQwords(words, payloadIndex, lead, regs, regCount, startRegIndex);
                    WritePackedRegisterQwords(words, payloadIndex + (lead << 1), qwordCount - lead, regs, regCount, 0);
                    return;
                }
            }

            // Trace mode intentionally preserves the old per-register path so diagnostic
            // output remains byte-for-byte comparable with non-batched execution.
            if (startRegIndex == 0)
            {
                // Dominant compact vertex streams.  Select the pattern once, then execute
                // the whole run without re-entering WritePackedRegister128's register switch.
                if (regCount == 2)
                {
                    byte r0 = regs[0];
                    byte r1 = regs[1];

                    if ((r0 == GIF_ST || r0 == GIF_UV) && (r1 == GIF_XYZ2 || r1 == GIF_XYZF2))
                    {
                        WritePackedVertexPairs(words, payloadIndex, qwordCount, r0, r1);
                        return;
                    }
                }
                else if (regCount == 3)
                {
                    byte r0 = regs[0];
                    byte r1 = regs[1];
                    byte r2 = regs[2];

                    if (r0 == GIF_RGBAQ &&
                        (r1 == GIF_ST || r1 == GIF_UV) &&
                        (r2 == GIF_XYZ2 || r2 == GIF_XYZF2))
                    {
                        WritePackedVertexTriples(words, payloadIndex, qwordCount, r1, r2);
                        return;
                    }

                    // The other common order: ST (or UV), then RGBAQ -- which takes its Q
                    // from that ST -- then the vertex.
                    if ((r0 == GIF_ST || r0 == GIF_UV) &&
                        r1 == GIF_RGBAQ &&
                        (r2 == GIF_XYZ2 || r2 == GIF_XYZF2))
                    {
                        WritePackedVertexTriplesAttributeFirst(words, payloadIndex, qwordCount, r0, r2);
                        return;
                    }
                }
            }

            // Generic PACKED bulk executor for arbitrary legal 1..16-register GIF
            // patterns. Decode the register-list position once and execute directly;
            // do not re-enter WritePackedRegister128() and its trace/switch frontend
            // for every qword.
            bool directVulkan = vkEnabled && !SkipPrimitiveRasterization;
            bool drewVulkanPrimitive = false;
            bool vulkanBatchPrepared = false;
            bool vulkanBatchReserved = false;

            int vertexSlots = 0;
            int scanReg = startRegIndex;
            for (int qi = 0; qi < qwordCount; qi++)
            {
                byte rr = regs[scanReg];
                if (rr == GIF_XYZ2 || rr == GIF_XYZF2 || rr == GIF_XYZ3 || rr == GIF_XYZF3)
                    vertexSlots++;
                scanReg++;
                if (scanReg == regCount)
                    scanReg = 0;
            }

            int reserveVertices = state.CurrentPrimType switch
            {
                0 => vertexSlots,
                1 => vertexSlots + 1,
                2 => vertexSlots * 2,
                3 => vertexSlots + 2,
                // Strip/fan submission carries exact topology indices and allocates
                // only the new vertices it needs. Reserving a non-indexed range here
                // creates dead ring space and forces the next compatible packet flush.
                4 or 5 => 0,
                // One GS sprite is two endpoints -> four unique host vertices.
                // A carried endpoint from the previous physical GIF segment can pair
                // with the first endpoint in this segment, hence ceil(n / 2).
                6 => ((vertexSlots + 1) >> 1) * 4,
                _ => 0
            };

            // The context offsets, read once and again only after a register that could
            // change them (PRIM, or anything taking the per-register default path).
            bool runOffsetsValid = false;
            int runOfx = 0, runOfy = 0;

            int regIndex = startRegIndex;
            for (int i = payloadIndex; i < end; i += 2)
            {
                uint r = regs[regIndex];
                ulong lo = words[i];
                ulong hi = words[i + 1];

                if (directVulkan && vulkanBatchPrepared && PackedRegisterChangesDrawEnvironment(r))
                    BreakPreparedPackedVulkanRun(ref vulkanBatchPrepared, ref vulkanBatchReserved, ref reserveVertices);

                switch (r)
                {
                    case GIF_PRIM:
                        WriteGifRegister(GIF_PRIM, lo & 0x7FFUL);
                        runOffsetsValid = false;
                        if (directVulkan)
                            BreakPreparedPackedVulkanRun(ref vulkanBatchPrepared, ref vulkanBatchReserved, ref reserveVertices);
                        break;

                    case GIF_RGBAQ:
                        {
                            ulong red = lo & 0xFFUL;
                            ulong green = (lo >> 32) & 0xFFUL;
                            ulong blue = hi & 0xFFUL;
                            ulong alpha = (hi >> 32) & 0xFFUL;
                            ulong q = (ulong)state.PackedQBits << 32;
                            state.RGBAQ = q | red | (green << 8) | (blue << 16) | (alpha << 24);
                            break;
                        }

                    case GIF_ST:
                        state.ST = lo;
                        state.PackedQBits = SanitizePackedQ((uint)hi);
                        break;

                    case GIF_UV:
                        state.UV = (lo & 0x3FFFUL) | (((lo >> 32) & 0x3FFFUL) << 16);
                        break;

                    case GIF_XYZ2:
                    case GIF_XYZF2:
                        if (directVulkan)
                        {
                            if (!runOffsetsValid)
                            {
                                ref GSState.FrameContext runContext = ref state.Context[state.CurrentContext];
                                runOfx = runContext.OFX;
                                runOfy = (state.SMODE2 & 0x3UL) == 0x3UL ? (int)(runContext.OFY & ~0xFu) : (int)runContext.OFY;
                                runOffsetsValid = true;
                            }
                            WritePackedVertexVulkanRun((byte)r, lo, hi, runOfx, runOfy,
                                ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                        }
                        else
                        {
                            WritePackedVertexNoTrace(
                                (byte)r, lo, hi, directVulkan,
                                ref drewVulkanPrimitive,
                                ref vulkanBatchPrepared,
                                ref vulkanBatchReserved,
                                reserveVertices);
                        }
                        break;

                    case GIF_XYZ3:
                        {
                            ulong x = lo & 0xFFFFUL;
                            ulong y = (lo >> 32) & 0xFFFFUL;
                            ulong z = hi & 0xFFFFFFFFUL;
                            ulong packed = x | (y << 16) | (z << 32);
                            if (directVulkan)
                            {
                                GSVertex vertex = state.DecodeXYZFast(packed);
                                AcceptPackedVertexVulkan(
                                    vertex, false,
                                    ref vulkanBatchPrepared,
                                    ref vulkanBatchReserved,
                                    reserveVertices,
                                    explicitSkip: true);
                            }
                            else
                            {
                                AcceptVertex(state.DecodeXYZWithRaw(packed), false, explicitSkip: true);
                            }
                            break;
                        }

                    case GIF_XYZF3:
                        {
                            ulong x = lo & 0xFFFFUL;
                            ulong y = (lo >> 32) & 0xFFFFUL;
                            ulong z = (hi >> 4) & 0xFFFFFFUL;
                            ulong fog = (hi >> 36) & 0xFFUL;
                            ulong packed = x | (y << 16) | (z << 32) | (fog << 56);
                            if (directVulkan)
                            {
                                GSVertex vertex = state.DecodeXYZFFast(packed);
                                AcceptPackedVertexVulkan(
                                    vertex, false,
                                    ref vulkanBatchPrepared,
                                    ref vulkanBatchReserved,
                                    reserveVertices,
                                    explicitSkip: true);
                            }
                            else
                            {
                                AcceptVertex(state.DecodeXYZFWithRaw(packed), false, explicitSkip: true);
                            }
                            break;
                        }

                    case GIF_FOG:
                        state.FOG = (hi >> 36) & 0xFFUL;
                        break;

                    case GIF_PACKED_NOP:
                        break;

                    default:
                        // State/control registers are generally infrequent in a vertex
                        // stream. Preserve the exact existing GS register semantics.
                        WriteGifRegister(r, lo);
                        runOffsetsValid = false;
                        if (directVulkan && PackedRegisterChangesDrawEnvironment(r))
                            BreakPreparedPackedVulkanRun(ref vulkanBatchPrepared, ref vulkanBatchReserved, ref reserveVertices);
                        break;
                }

                regIndex++;
                if (regIndex == regCount)
                    regIndex = 0;
            }

            if (vulkanBatchReserved)
                vkRenderer?.FinishPrimitiveRunReservation();

            if (drewVulkanPrimitive)
                MarkFrameDirty();
        }

        // The rest of a pattern vertex a segment starts part-way through (registers
        // startRegIndex..regCount-1 of a 2- or 3-register ST/UV/RGBAQ + XYZ2/XYZF2 pattern):
        // exactly what the pattern loops do for one vertex, without the generic executor's
        // register scan and per-qword dispatch.
        private unsafe void WritePackedLeadVulkan(ulong* words, int payloadIndex, byte* regs, int regCount, int startRegIndex)
        {
            bool drewVulkanPrimitive = false;
            bool vulkanBatchPrepared = false;
            bool vulkanBatchReserved = false;
            int i = payloadIndex;
            for (int k = startRegIndex; k < regCount; k++, i += 2)
            {
                byte r = regs[k];
                if (r == GIF_RGBAQ)
                    WritePackedRgbaqNoTrace(words[i], words[i + 1]);
                else if (r == GIF_ST || r == GIF_UV)
                    WritePackedAttributeNoTrace(r, words[i], words[i + 1]);
                else
                {
                    ref GSState.FrameContext runContext = ref state.Context[state.CurrentContext];
                    int ofx = runContext.OFX;
                    int ofy = (state.SMODE2 & 0x3UL) == 0x3UL ? (int)(runContext.OFY & ~0xFu) : (int)runContext.OFY;
                    WritePackedVertexVulkanRun(r, words[i], words[i + 1], ofx, ofy,
                        ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, 0);
                }
            }
            if (vulkanBatchReserved)
                vkRenderer?.FinishPrimitiveRunReservation();
            if (drewVulkanPrimitive)
                MarkFrameDirty();
        }

        private unsafe void WritePackedVertexPairs(ulong* words, int payloadIndex, int qwordCount, byte attrReg, byte xyzReg)
        {
            int end = payloadIndex + (qwordCount << 1);
            int i = payloadIndex;
            bool directVulkan = vkEnabled && !SkipPrimitiveRasterization;
            bool drewVulkanPrimitive = false;
            bool vulkanBatchPrepared = false;
            bool vulkanBatchReserved = false;
            int packedVertices = qwordCount / 2;
            int reserveVertices = state.CurrentPrimType switch
            {
                0 => packedVertices,
                1 => packedVertices + 1,
                2 => packedVertices * 2,
                3 => packedVertices + 2,
                4 or 5 => 0,
                6 => ((packedVertices + 1) >> 1) * 4,
                _ => 0
            };

            // Nothing a pattern run carries (ST/UV, RGBAQ, XYZ2/XYZF2) can change the drawing
            // context or its offsets, so they are read once for the whole run.
            ref GSState.FrameContext runContext = ref state.Context[state.CurrentContext];
            int runOfx = runContext.OFX;
            int runOfy = (state.SMODE2 & 0x3UL) == 0x3UL ? (int)(runContext.OFY & ~0xFu) : (int)runContext.OFY;

            if (directVulkan && state.CurrentPrimType is 3 or 4 or 5)
                i = WritePackedTriangleRunVulkan(words, i, end, 0, attrReg, xyzReg, runOfx, runOfy, ref drewVulkanPrimitive, ref vulkanBatchPrepared);
            while (i + 3 < end)
            {
                WritePackedAttributeNoTrace(attrReg, words[i], words[i + 1]);
                if (directVulkan)
                    WritePackedVertexVulkanRun(xyzReg, words[i + 2], words[i + 3], runOfx, runOfy, ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                else
                    WritePackedVertexNoTrace(xyzReg, words[i + 2], words[i + 3], directVulkan, ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                i += 4;
            }

            // A contiguous ring segment can end in the middle of the repeating pattern.
            if (i < end)
                WritePackedAttributeNoTrace(attrReg, words[i], words[i + 1]);

            if (vulkanBatchReserved)
                vkRenderer?.FinishPrimitiveRunReservation();

            if (drewVulkanPrimitive)
                MarkFrameDirty();
        }

        private unsafe void WritePackedVertexTriples(ulong* words, int payloadIndex, int qwordCount, byte attrReg, byte xyzReg)
        {
            int end = payloadIndex + (qwordCount << 1);
            int i = payloadIndex;
            bool directVulkan = vkEnabled && !SkipPrimitiveRasterization;
            bool drewVulkanPrimitive = false;
            bool vulkanBatchPrepared = false;
            bool vulkanBatchReserved = false;
            int packedVertices = qwordCount / 3;
            int reserveVertices = state.CurrentPrimType switch
            {
                0 => packedVertices,
                1 => packedVertices + 1,
                2 => packedVertices * 2,
                3 => packedVertices + 2,
                4 or 5 => 0,
                6 => ((packedVertices + 1) >> 1) * 4,
                _ => 0
            };

            // Nothing a pattern run carries (ST/UV, RGBAQ, XYZ2/XYZF2) can change the drawing
            // context or its offsets, so they are read once for the whole run.
            ref GSState.FrameContext runContext = ref state.Context[state.CurrentContext];
            int runOfx = runContext.OFX;
            int runOfy = (state.SMODE2 & 0x3UL) == 0x3UL ? (int)(runContext.OFY & ~0xFu) : (int)runContext.OFY;

            if (directVulkan && state.CurrentPrimType is 3 or 4 or 5)
                i = WritePackedTriangleRunVulkan(words, i, end, 1, attrReg, xyzReg, runOfx, runOfy, ref drewVulkanPrimitive, ref vulkanBatchPrepared);
            while (i + 5 < end)
            {
                WritePackedRgbaqNoTrace(words[i], words[i + 1]);
                WritePackedAttributeNoTrace(attrReg, words[i + 2], words[i + 3]);
                if (directVulkan)
                    WritePackedVertexVulkanRun(xyzReg, words[i + 4], words[i + 5], runOfx, runOfy, ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                else
                    WritePackedVertexNoTrace(xyzReg, words[i + 4], words[i + 5], directVulkan, ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                i += 6;
            }

            // Preserve partial-pattern progress at the end of a physical ring segment.
            if (i < end)
            {
                WritePackedRgbaqNoTrace(words[i], words[i + 1]);
                i += 2;
            }

            if (i < end)
                WritePackedAttributeNoTrace(attrReg, words[i], words[i + 1]);

            if (vulkanBatchReserved)
                vkRenderer?.FinishPrimitiveRunReservation();

            if (drewVulkanPrimitive)
                MarkFrameDirty();
        }

        private unsafe void WritePackedVertexTriplesAttributeFirst(ulong* words, int payloadIndex, int qwordCount, byte attrReg, byte xyzReg)
        {
            int end = payloadIndex + (qwordCount << 1);
            int i = payloadIndex;
            bool directVulkan = vkEnabled && !SkipPrimitiveRasterization;
            bool drewVulkanPrimitive = false;
            bool vulkanBatchPrepared = false;
            bool vulkanBatchReserved = false;
            int packedVertices = qwordCount / 3;
            int reserveVertices = state.CurrentPrimType switch
            {
                0 => packedVertices,
                1 => packedVertices + 1,
                2 => packedVertices * 2,
                3 => packedVertices + 2,
                4 or 5 => 0,
                6 => ((packedVertices + 1) >> 1) * 4,
                _ => 0
            };

            // Nothing a pattern run carries (ST/UV, RGBAQ, XYZ2/XYZF2) can change the drawing
            // context or its offsets, so they are read once for the whole run.
            ref GSState.FrameContext runContext = ref state.Context[state.CurrentContext];
            int runOfx = runContext.OFX;
            int runOfy = (state.SMODE2 & 0x3UL) == 0x3UL ? (int)(runContext.OFY & ~0xFu) : (int)runContext.OFY;

            if (directVulkan && state.CurrentPrimType is 3 or 4 or 5)
                i = WritePackedTriangleRunVulkan(words, i, end, 2, attrReg, xyzReg, runOfx, runOfy, ref drewVulkanPrimitive, ref vulkanBatchPrepared);
            while (i + 5 < end)
            {
                WritePackedAttributeNoTrace(attrReg, words[i], words[i + 1]);
                WritePackedRgbaqNoTrace(words[i + 2], words[i + 3]);
                if (directVulkan)
                    WritePackedVertexVulkanRun(xyzReg, words[i + 4], words[i + 5], runOfx, runOfy, ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                else
                    WritePackedVertexNoTrace(xyzReg, words[i + 4], words[i + 5], directVulkan, ref drewVulkanPrimitive, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                i += 6;
            }

            // Preserve partial-pattern progress at the end of a physical ring segment.
            if (i < end)
            {
                WritePackedAttributeNoTrace(attrReg, words[i], words[i + 1]);
                i += 2;
            }

            if (i < end)
                WritePackedRgbaqNoTrace(words[i], words[i + 1]);

            if (vulkanBatchReserved)
                vkRenderer?.FinishPrimitiveRunReservation();

            if (drewVulkanPrimitive)
                MarkFrameDirty();
        }

        // The triangle list / strip / fan body of the pattern runs (layout 0: attribute +
        // XYZ, 1: RGBAQ + attribute + XYZ, 2: attribute + RGBAQ + XYZ). Inside a run the
        // primitive type, context and offsets cannot change, so this is the per-vertex
        // work of WritePackedVertexVulkanRun + AcceptPackedVertexVulkan with everything
        // run-invariant taken out: no call per vertex, no PRIM re-read or type dispatch,
        // and each vertex is built straight into where it lives -- the stream's head or
        // tail, or the pending primitive's C -- instead of a temporary copied there. The
        // stream, the strip/fan carry and the queued primitives advance exactly as
        // AcceptPackedVertexVulkan advances them. Returns the index of the first word of
        // the partial pattern left at the end, if any.
        private unsafe int WritePackedTriangleRunVulkan(ulong* words, int i, int end, int layout, byte attrReg, byte xyzReg,
            int ofx, int ofy, ref bool drewVulkanPrimitive, ref bool vulkanBatchPrepared)
        {
            // One loop per layout and primitive type: the JIT compiles each instantiation
            // with both folded to constants, so the per-vertex body carries no dispatch.
            uint type = state.CurrentPrimType;
            return (layout * 8 + (int)type) switch
            {
                3 => WritePackedTriangleRunVulkan<GsRunConst0, GsRunConst3>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                4 => WritePackedTriangleRunVulkan<GsRunConst0, GsRunConst4>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                5 => WritePackedTriangleRunVulkan<GsRunConst0, GsRunConst5>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                11 => WritePackedTriangleRunVulkan<GsRunConst1, GsRunConst3>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                12 => WritePackedTriangleRunVulkan<GsRunConst1, GsRunConst4>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                13 => WritePackedTriangleRunVulkan<GsRunConst1, GsRunConst5>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                19 => WritePackedTriangleRunVulkan<GsRunConst2, GsRunConst3>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                20 => WritePackedTriangleRunVulkan<GsRunConst2, GsRunConst4>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                21 => WritePackedTriangleRunVulkan<GsRunConst2, GsRunConst5>(words, i, end, attrReg, xyzReg, ofx, ofy, ref drewVulkanPrimitive, ref vulkanBatchPrepared),
                _ => i,
            };
        }

        private interface IGsRunConst { int Value { get; } }
        private struct GsRunConst0 : IGsRunConst { public int Value => 0; }
        private struct GsRunConst1 : IGsRunConst { public int Value => 1; }
        private struct GsRunConst2 : IGsRunConst { public int Value => 2; }
        private struct GsRunConst3 : IGsRunConst { public int Value => 3; }
        private struct GsRunConst4 : IGsRunConst { public int Value => 4; }
        private struct GsRunConst5 : IGsRunConst { public int Value => 5; }

        private unsafe int WritePackedTriangleRunVulkan<TLayout, TType>(ulong* words, int i, int end, byte attrReg, byte xyzReg,
            int ofx, int ofy, ref bool drewVulkanPrimitive, ref bool vulkanBatchPrepared)
            where TLayout : struct, IGsRunConst
            where TType : struct, IGsRunConst
        {
            int layout = default(TLayout).Value;
            uint type = (uint)default(TType).Value;
            GSState st = state;
            ref PrimitiveStream ps = ref primitiveStream;
            int stride = layout == 0 ? 4 : 6;
            // The stream takes the type when a vertex arrives, as AcceptPackedVertexVulkan does.
            if (i + stride <= end && ps.type != type)
                ps.Reset(type);
            bool xyzf = xyzReg != GIF_XYZ2;
            bool useSt = attrReg == GIF_ST;
            // RGBAQ PACKED: R, G, B, A are the low bytes of the four 32-bit fields.
            System.Runtime.Intrinsics.Vector128<byte> rgbaGather = System.Runtime.Intrinsics.Vector128.Create(
                (byte)0, 4, 8, 12, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80);
            ulong rgbaq = st.RGBAQ;
            ulong stq = st.ST;
            ulong uv = st.UV;
            ulong* q = words + i;
            ulong* last = words + end - stride;

            while (q <= last)
            {
                // The pattern's qwords. Order matters: RGBAQ takes Q from the newest ST, so
                // RGBAQ-first (layout 1) uses the previous vertex's, attribute-first its own.
                ulong* attrP = layout == 1 ? q + 2 : q;
                ulong* colorP = layout == 1 ? q : q + 2;
                ulong* xyz = layout == 0 ? q + 2 : q + 4;
                if (layout == 1)
                {
                    uint color = System.Runtime.Intrinsics.X86.Sse2.ConvertToUInt32(System.Runtime.Intrinsics.Vector128.AsUInt32(
                        System.Runtime.Intrinsics.X86.Ssse3.Shuffle(System.Runtime.Intrinsics.Vector128.Load((byte*)colorP), rgbaGather)));
                    rgbaq = ((ulong)st.PackedQBits << 32) | color;
                    st.RGBAQ = rgbaq;
                }
                if (useSt)
                {
                    stq = attrP[0];
                    st.ST = stq;
                    st.PackedQBits = SanitizePackedQ((uint)attrP[1]);
                }
                else
                {
                    ulong a = attrP[0];
                    uv = (a & 0x3FFFUL) | (((a >> 32) & 0x3FFFUL) << 16);
                    st.UV = uv;
                }
                if (layout == 2)
                {
                    uint color = System.Runtime.Intrinsics.X86.Sse2.ConvertToUInt32(System.Runtime.Intrinsics.Vector128.AsUInt32(
                        System.Runtime.Intrinsics.X86.Ssse3.Shuffle(System.Runtime.Intrinsics.Vector128.Load((byte*)colorP), rgbaGather)));
                    rgbaq = ((ulong)st.PackedQBits << 32) | color;
                    st.RGBAQ = rgbaq;
                }
                ulong lo = xyz[0];
                ulong hi = xyz[1];
                q = xyz + 2;
                if (xyzf)
                    st.FOG = (hi >> 36) & 0xFFUL;
                byte fog = (byte)st.FOG;
                bool emit = ((hi >> 47) & 1UL) == 0;

                if (ps.count == 0)
                {
                    BuildPackedRunVertex(ref ps.head, lo, hi, xyzf, ofx, ofy, fog, rgbaq, stq, uv);
                    ps.count = 1;
                    continue;
                }
                if (ps.count == 1)
                {
                    BuildPackedRunVertex(ref ps.tail, lo, hi, xyzf, ofx, ofy, fog, rgbaq, stq, uv);
                    ps.count = 2;
                    continue;
                }

                if (type == 3)
                {
                    // Triangle list: the third vertex completes it and is kept nowhere else.
                    ps.count = 0;
                    if (!emit)
                    {
                        drewVulkanPrimitive = true;
                        continue;
                    }
                    if (!PreparePackedVulkanBatch(ref vulkanBatchPrepared, false))
                        continue;
                    if (vkPendCount == vkPendBatch.Items.Length)
                        VkFlushPendingPrims();
                    ref VkPendingPrim slot = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(vkPendBatch.Items), vkPendCount++);
                    slot.Kind = 2;
                    slot.A = ps.head;
                    slot.B = ps.tail;
                    BuildPackedRunVertex(ref slot.C, lo, hi, xyzf, ofx, ofy, fog, rgbaq, stq, uv);
                    slot.Odd = false;
                    slot.First = false;
                    drewVulkanPrimitive = true;
                    continue;
                }

                bool strip = type == 4;
                bool odd = strip && (ps.stripParity & 1u) != 0u;
                bool first = (strip ? ps.stripParity : ps.fanPrimitiveCount) == 0u || ps.restartHostIndexedCarry;
                if (strip) ps.stripParity++; else ps.fanPrimitiveCount++;
                bool drawn = emit && PreparePackedVulkanBatch(ref vulkanBatchPrepared, false);
                if (first)
                {
                    // A (re)start sends all three vertices: built in a local, since A and B
                    // are still the stream's own.
                    System.Runtime.CompilerServices.Unsafe.SkipInit(out GSVertex v);
                    BuildPackedRunVertex(ref v, lo, hi, xyzf, ofx, ofy, fog, rgbaq, stq, uv);
                    if (drawn)
                        VkQueuePrim(strip ? (byte)4 : (byte)5, in ps.head, in ps.tail, in v, odd: odd, first: true);
                    if (strip)
                        ps.head = ps.tail;
                    ps.tail = v;
                }
                else
                {
                    // The renderer holds A and B: only the new vertex is queued.
                    if (strip)
                        ps.head = ps.tail;
                    BuildPackedRunVertex(ref ps.tail, lo, hi, xyzf, ofx, ofy, fog, rgbaq, stq, uv);
                    if (drawn)
                    {
                        if (vkPendCount == vkPendBatch.Items.Length)
                            VkFlushPendingPrims();
                        ref VkPendingPrim slot = ref System.Runtime.CompilerServices.Unsafe.Add(ref System.Runtime.InteropServices.MemoryMarshal.GetArrayDataReference(vkPendBatch.Items), vkPendCount++);
                        slot.Kind = strip ? (byte)4 : (byte)5;
                        slot.C = ps.tail;
                        slot.Odd = odd;
                        slot.First = false;
                    }
                }
                ps.count = 2;
                ps.restartHostIndexedCarry = !drawn;
                drewVulkanPrimitive |= drawn;
            }
            return (int)(q - words);
        }

        // One run vertex, written in place: what WritePackedVertexVulkanRun builds, from the
        // register values the run carries.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static void BuildPackedRunVertex(ref GSVertex v, ulong lo, ulong hi, bool xyzf, int ofx, int ofy,
            byte fog, ulong rgbaq, ulong st, ulong uv)
        {
            int fixedX = (int)(lo & 0xFFFFUL) - ofx;
            int fixedY = (int)((lo >> 32) & 0xFFFFUL) - ofy;
            v.X = fixedX >> 4;
            v.Y = fixedY >> 4;
            v.FixedX = fixedX;
            v.FixedY = fixedY;
            v.Z = xyzf ? (uint)((hi >> 4) & 0xFFFFFFUL) : (uint)hi;
            v.Fog = fog;
            v.Color = (uint)rgbaq;
            v.S = BitConverter.UInt32BitsToSingle((uint)st);
            v.T = BitConverter.UInt32BitsToSingle((uint)(st >> 32));
            uint qBits = (uint)(rgbaq >> 32);
            v.Q = qBits == 0 ? 1.0f : BitConverter.UInt32BitsToSingle(qBits);
            v.U = (int)(uv & 0x3FFFUL);
            v.V = (int)((uv >> 16) & 0x3FFFUL);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void WritePackedRgbaqNoTrace(ulong lo, ulong hi)
        {
            ulong red = lo & 0xFFUL;
            ulong green = (lo >> 32) & 0xFFUL;
            ulong blue = hi & 0xFFUL;
            ulong alpha = (hi >> 32) & 0xFFUL;
            ulong q = (ulong)state.PackedQBits << 32;
            state.RGBAQ = q | red | (green << 8) | (blue << 16) | (alpha << 24);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void WritePackedAttributeNoTrace(byte reg, ulong lo, ulong hi)
        {
            if (reg == GIF_ST)
            {
                state.ST = lo;
                state.PackedQBits = SanitizePackedQ((uint)hi);
                return;
            }

            ulong u = lo & 0x3FFFUL;
            ulong v = (lo >> 32) & 0x3FFFUL;
            state.UV = u | (v << 16);
        }

        // The pattern loops' vertex: exactly what DecodeXYZFast / DecodeXYZFFast produce,
        // with the context offsets passed in (read once per run), X/Y/Z taken straight from
        // the register data instead of packed into one word and unpacked again, S/T/Q
        // converted in registers, and the colour taken as the low word of RGBAQ -- which
        // already is AABBGGRR, the layout CurrentColorNative rebuilds a byte at a time.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void WritePackedVertexVulkanRun(byte reg, ulong lo, ulong hi, int ofx, int ofy,
            ref bool drewVulkanPrimitive, ref bool vulkanBatchPrepared, ref bool vulkanBatchReserved, int reserveVertices)
        {
            int fixedX = (int)(lo & 0xFFFFUL) - ofx;
            int fixedY = (int)((lo >> 32) & 0xFFFFUL) - ofy;
            GSVertex v;
            v.X = fixedX >> 4;
            v.Y = fixedY >> 4;
            v.FixedX = fixedX;
            v.FixedY = fixedY;
            if (reg == GIF_XYZ2)
            {
                v.Z = (uint)hi;
                v.Fog = (byte)state.FOG;
            }
            else
            {
                v.Z = (uint)((hi >> 4) & 0xFFFFFFUL);
                ulong fog = (hi >> 36) & 0xFFUL;
                state.FOG = fog;
                v.Fog = (byte)fog;
            }
            ulong rgbaq = state.RGBAQ;
            v.Color = (uint)rgbaq;
            ulong st = state.ST;
            v.S = BitConverter.UInt32BitsToSingle((uint)st);
            v.T = BitConverter.UInt32BitsToSingle((uint)(st >> 32));
            uint qBits = (uint)(rgbaq >> 32);
            v.Q = qBits == 0 ? 1.0f : BitConverter.UInt32BitsToSingle(qBits);
            ulong uv = state.UV;
            v.U = (int)(uv & 0x3FFFUL);
            v.V = (int)((uv >> 16) & 0x3FFFUL);

            bool disable = ((hi >> 47) & 1UL) != 0;
            drewVulkanPrimitive |= AcceptPackedVertexVulkan(in v, !disable, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void WritePackedVertexNoTrace(byte reg, ulong lo, ulong hi, bool directVulkan, ref bool drewVulkanPrimitive, ref bool vulkanBatchPrepared, ref bool vulkanBatchReserved, int reserveVertices)
        {
            if (reg == GIF_XYZ2)
            {
                ulong x = lo & 0xFFFFUL;
                ulong y = (lo >> 32) & 0xFFFFUL;
                ulong z = hi & 0xFFFFFFFFUL;
                bool disable = ((hi >> 47) & 1UL) != 0;
                ulong direct = x | (y << 16) | (z << 32);
                if (directVulkan)
                {
                    GSVertex vertex = state.DecodeXYZFast(direct);
                    drewVulkanPrimitive |= AcceptPackedVertexVulkan(vertex, !disable, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
                }
                else
                {
                    AcceptVertex(state.DecodeXYZWithRaw(direct), !disable);
                }
                return;
            }

            ulong fx = lo & 0xFFFFUL;
            ulong fy = (lo >> 32) & 0xFFFFUL;
            ulong fz = (hi >> 4) & 0xFFFFFFUL;
            ulong fog = (hi >> 36) & 0xFFUL;
            bool fdisable = ((hi >> 47) & 1UL) != 0;
            ulong fdirect = fx | (fy << 16) | (fz << 32) | (fog << 56);
            if (directVulkan)
            {
                GSVertex vertex = state.DecodeXYZFFast(fdirect);
                drewVulkanPrimitive |= AcceptPackedVertexVulkan(vertex, !fdisable, ref vulkanBatchPrepared, ref vulkanBatchReserved, reserveVertices);
            }
            else
            {
                var decoded = state.DecodeXYZFWithRaw(fdirect);
                AcceptVertex(decoded, !fdisable);
            }
        }

        public void WritePackedRegister128(uint reg, ulong lo, ulong hi)
        {
            if (QueueFront)
            {
                uint target = (reg & 0x7F) == 0x0E ? (uint)hi : reg;
                if (!FrontRegisterIsGuestVisible(target, lo))
                {
                    QueueSimple(FrontRecord.Register128, (int)reg, lo, hi);
                    return;
                }
                SyncFront();
            }
            if (noRender)
                return;

            // IMAGE/HWREG traffic is not a packed-register opcode.  Some GIF frontends
            // route 128-bit IMAGE payload qwords here with the real GS register id
            // (HWREG=0x54).  Do not mask 0x54 down to packed register 0x04, or the
            // image payload is misdecoded as XYZF2 vertices and the uploaded raw
            // texture never reaches GS local memory.
            if ((reg & 0x7Fu) == GIF_HWREG)
            {
                WriteHwreg(lo);
                if (trxRemainingPixels != 0)
                    WriteHwreg(hi);
                return;
            }

            uint r = reg & 0x0Fu;

            switch (r)
            {
                case GIF_PRIM:
                    WriteGifRegister(GIF_PRIM, lo & 0x7FFUL);
                    return;

                case GIF_RGBAQ:
                    {
                        ulong red = lo & 0xFFUL;
                        ulong green = (lo >> 32) & 0xFFUL;
                        ulong blue = hi & 0xFFUL;
                        ulong alpha = (hi >> 32) & 0xFFUL;
                        ulong q = (ulong)state.PackedQBits << 32;
                        state.RGBAQ = q | red | (green << 8) | (blue << 16) | (alpha << 24);
                        return;
                    }

                case GIF_ST:
                    state.ST = lo;
                    state.PackedQBits = SanitizePackedQ((uint)(hi & 0xFFFFFFFFUL));
                    return;

                case GIF_UV:
                    {
                        ulong u = lo & 0x3FFFUL;
                        ulong v = (lo >> 32) & 0x3FFFUL;
                        state.UV = u | (v << 16);
                        return;
                    }

                case GIF_XYZF2:
                    {
                        ulong x = lo & 0xFFFFUL;
                        ulong y = (lo >> 32) & 0xFFFFUL;
                        ulong z = (hi >> 4) & 0xFFFFFFUL;
                        ulong fog = (hi >> 36) & 0xFFUL;
                        bool disable = ((hi >> 47) & 1UL) != 0;
                        ulong direct = x | (y << 16) | (z << 32) | (fog << 56);
                        var decoded = state.DecodeXYZFWithRaw(direct);
                        AcceptVertex(decoded, !disable);
                        return;
                    }

                case GIF_XYZ2:
                    {
                        ulong x = lo & 0xFFFFUL;
                        ulong y = (lo >> 32) & 0xFFFFUL;
                        ulong z = hi & 0xFFFFFFFFUL;
                        bool disable = ((hi >> 47) & 1UL) != 0;
                        ulong direct = x | (y << 16) | (z << 32);
                        AcceptVertex(state.DecodeXYZWithRaw(direct), !disable);
                        return;
                    }

                case GIF_XYZF3:
                    {
                        ulong x = lo & 0xFFFFUL;
                        ulong y = (lo >> 32) & 0xFFFFUL;
                        ulong z = (hi >> 4) & 0xFFFFFFUL;
                        ulong fog = (hi >> 36) & 0xFFUL;
                        ulong direct = x | (y << 16) | (z << 32) | (fog << 56);
                        AcceptVertex(state.DecodeXYZFWithRaw(direct), false, explicitSkip: true);
                        return;
                    }

                case GIF_XYZ3:
                    {
                        ulong x = lo & 0xFFFFUL;
                        ulong y = (lo >> 32) & 0xFFFFUL;
                        ulong z = hi & 0xFFFFFFFFUL;
                        ulong direct = x | (y << 16) | (z << 32);
                        AcceptVertex(state.DecodeXYZWithRaw(direct), false, explicitSkip: true);
                        return;
                    }

                case GIF_FOG:
                    state.FOG = (hi >> 36) & 0xFFUL;
                    return;

                case GIF_PACKED_NOP:
                    return;

                default:
                    WriteGifRegister(r, lo);
                    return;
            }
        }

        private static string GifRegName(uint reg) => reg switch
        {
            GIF_PRIM => "PRIM",
            GIF_RGBAQ => "RGBAQ",
            GIF_ST => "ST",
            GIF_UV => "UV",
            GIF_XYZF2 => "XYZF2",
            GIF_XYZ2 => "XYZ2",
            GIF_XYZF3 => "XYZF3",
            GIF_XYZ3 => "XYZ3",
            GIF_TEX0_1 => "TEX0_1",
            GIF_TEX0_2 => "TEX0_2",
            GIF_TEX1_1 => "TEX1_1",
            GIF_TEX1_2 => "TEX1_2",
            GIF_FRAME_1 => "FRAME_1",
            GIF_ZBUF_1 => "ZBUF_1",
            GIF_ALPHA_1 => "ALPHA_1",
            GIF_TEST_1 => "TEST_1",
            GIF_SCISSOR_1 => "SCISSOR_1",
            GIF_MIPTBP1_1 => "MIPTBP1_1",
            GIF_MIPTBP1_2 => "MIPTBP1_2",
            GIF_MIPTBP2_1 => "MIPTBP2_1",
            GIF_MIPTBP2_2 => "MIPTBP2_2",
            _ => $"REG_{reg:X}"
        };

        public void WritePackedRegister(uint reg, ulong value) => WriteGifRegister(reg, value);

        private void ResetHardwareRendererState()
        {
            primitiveStream.Reset(state.CurrentPrimType);

            frameDirty = false;
            displaySelectionDirty = false;
            populatedFrameBases.Clear();
            lastPopulatedFrameBase = uint.MaxValue;
            vkImageTransferQueue.Clear();

            if (vkEnabled)
            {
                vkScaleModeDirty = true;
                vkQueuedRenderLines = -1;
                vkQueuedRenderScale = -1f;
                vkQueuedPictureLines = -1;
                vkPictureGeometryDirty = true;
                vkDrawTargetDirty = true;
                vkPendCount = 0;
                // ResetGsState() resets the GPU-thread's own currentCfg/hasCfg and bound
                // target -- these EE-side "what did we last actually apply" caches must
                // be invalidated in lockstep, or VkBindDrawTarget/VkApplyState's value
                // comparison (which no longer looks at the dirty flags at all) would see
                // its own stale pre-reset cache match a freshly-computed cfg and wrongly
                // skip re-applying it, leaving the GPU thread on stale/default state.
                vkLastBoundTargetKey = uint.MaxValue;
                vkLastBoundTargetW = -1;
                vkLastBoundTargetH = -1;
                vkSeenRenderTargetEpoch = ulong.MaxValue;
                vkHasLastTexturedCfg = false;
                vkHasLastUntexturedCfg = false;
                if (vkRenderer != null)
                {
                    vkRenderer.EnqueueResetGsState();
                    vkRenderer.EnqueueRenderScaleBeforeDraw(0, true);
                }
            }
        }

        // A CSR RESET resets the GS drawing environment before the game has rebuilt it.
        // Do not let the hardware renderer manufacture a live render target from that
        // transient default state. In particular, FRAME is reset to CT32 while titles
        // can still have post-reset geometry queued which was authored for the pre-reset
        // CT24 environment. Real GS hardware does not preserve a normal drawable VRAM
        // state across this reset; hardware renderers must suppress this transient draw
        // state until the game programs a real SCISSOR again.
        private void CullHardwareDrawsAfterCsrReset()
        {
            for (int i = 0; i < 2; i++)
            {
                ref GSState.FrameContext c = ref state.Context[i];
                c.SCAX0 = 1;
                c.SCAX1 = 0;
                c.SCAY0 = 1;
                c.SCAY1 = 0;
            }
        }

        private void WriteCSR(ulong value)
        {
            if ((value & CSR_RESET) != 0)
            {
                Reset(coldBoot: false);
                CullHardwareDrawsAfterCsrReset();
                ResetHardwareRendererState();
                return;
            }

            // CSR event bits are SET by the GIF worker thread (FINISH/SIGNAL from
            // packet parsing) and CLEARED here on the EE thread. Plain RMW lost
            // whichever side raced — a FINISH set between the EE's read and write
            // vanished, and the BIOS then waited forever on a completion that had
            // already happened (icons freeze after N frames). All CSR mutations
            // must be interlocked.
            ulong oldCsr = System.Threading.Interlocked.And(ref state.CSR, ~(value & (0x1FUL & ~CSR_FINISH)));
            if ((value & CSR_FINISH) != 0)
            {
                lock (finishStateLock)
                {
                    System.Threading.Interlocked.And(ref state.CSR, ~CSR_FINISH);
                    gsFinishPending = false;
                    gsFinishFired = false;
                }
            }
            if ((value & CSR_SIGNAL) != 0 && (oldCsr & CSR_SIGNAL) != 0)
            {
                // CSR.SIGNAL is write-one-to-clear. Only an acknowledgement of an
                // actually asserted SIGNAL resumes a collision-stalled GIF. A write
                // while SIGNAL was already clear must not become a release token for a
                // future SIGNAL collision.
                if (signalPending)
                {
                    state.SIGLBLID = (state.SIGLBLID & ~(ulong)stallSigMask) | (stallSigId & stallSigMask);
                    signalPending = false;
                    System.Threading.Interlocked.Or(ref state.CSR, CSR_SIGNAL);
                    TestGsIrq();
                }
                PX86.PS2Emulator.HWController.Gif.instance?.ReleaseSignalStall();
            }
        }

        private ulong ReadCsr()
        {
            // CSR.FIELD is read-only and reports the currently displayed field.
            // It alternates at each video field boundary; software such as
            // sceGsSyncV uses it to distinguish successive interlaced fields.
            ulong field = csrFieldBit != 0 ? CSR_FIELD : 0;
            return (state.CSR & ~(CSR_FIELD | (3UL << 14))) |
                field | CSR_FIFO_EMPTY | CSR_READ_ID_REV;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private ulong ReadCsrSnapshot()
        {
            ulong csr = System.Threading.Volatile.Read(ref state.CSR);
            ulong field = csrFieldBit != 0 ? CSR_FIELD : 0;
            return (csr & ~(CSR_FIELD | (3UL << 14))) |
                field | CSR_FIFO_EMPTY | CSR_READ_ID_REV;
        }

        private void WriteIMR(ulong value)
        {
            ulong old = state.IMR;
            ulong next = (value & 0x1F00UL) | 0x6000UL;
            ulong pendingEvents = System.Threading.Volatile.Read(ref state.CSR) & 0x1FUL;
            ulong newlyUnmaskedEvents = pendingEvents & ((old & ~next) >> 8);
            state.IMR = next;
            if (newlyUnmaskedEvents != 0)
                RaiseGsIrq();

        }

        private void TestGsIrq()
        {
            uint mask = (uint)((state.IMR >> 8) & 0x1FUL);
            uint stat = (uint)(state.CSR & 0x1FUL);
            if ((stat & ~mask) != 0)
                RaiseGsIrq();
        }

        private void RaiseGsIrq()
        {
            Intc.SetInterrupt(Intc.IRQ.GS);
        }

        private void SetGsEvent(ulong bit)
        {
            System.Threading.Interlocked.Or(ref state.CSR, bit);
            TestGsIrq();
        }

        private void UpdateSigId(ulong data)
        {
            ulong mask = data >> 32;
            ulong value = data & mask;
            state.SIGLBLID = (state.SIGLBLID & ~mask) | value;
        }

        public int GifSignalReturnStall(ulong data)
        {
            ulong mask = data >> 32;
            ulong value = data & mask;
            if ((state.CSR & CSR_SIGNAL) != 0)
            {
                stallSigId = (uint)value;
                stallSigMask = (uint)mask;
                signalPending = true;
                return 1;
            }
            UpdateSigId(data);
            System.Threading.Interlocked.Or(ref state.CSR, CSR_SIGNAL);
            TestGsIrq();
            return 0;
        }

        public void GifSignal(ulong data, ulong mask) => GifSignalReturnStall((mask << 32) | (data & 0xFFFFFFFFUL));

        public void GifLabel(ulong data, ulong mask)
        {
            ulong sig = state.SIGLBLID & 0xFFFFFFFFUL;
            ulong oldLbl = state.SIGLBLID >> 32;
            ulong nextLbl = (oldLbl & ~mask) | (data & mask);
            state.SIGLBLID = sig | (nextLbl << 32);
        }

        private void PresentCompletedFrame()
        {
            if (Headless)
                return;

            Present();
            frameDirty = false;
            displaySelectionDirty = false;
        }

        public void QueueGifFinish()
        {
            lock (finishStateLock)
            {
                gsFinishPending = true;
                gsFinishFired = false;
            }
        }

        public void GifFinish()
        {
            QueueGifFinish();
            FinishIrq();
        }

        // Guest FINISH is retired by ordered GIF consumption, not by host presentation.
        public void FinishIrq()
        {
            if (gsFinishPending && vkEnabled && vkRenderer != null)
            {
                if (QueueFront)
                    QueueSimple(FrontRecord.FlushPending);
                else
                    VkFlushPendingPrims();
            }
            bool shouldFire;
            lock (finishStateLock)
            {
                if (gsFinishPending)
                {
                    System.Threading.Interlocked.Or(ref state.CSR, CSR_FINISH);
                    gsFinishPending = false;
                }

                shouldFire = (System.Threading.Volatile.Read(ref state.CSR) & CSR_FINISH) != 0 &&
                    (System.Threading.Volatile.Read(ref state.IMR) & (CSR_FINISH << 8)) == 0 && !gsFinishFired;
                if (shouldFire)
                    gsFinishFired = true;
            }

            if (shouldFire)
            {
                RaiseGsIrq();
            }

            // FINISH is a GS event/IRQ marker.  Host presentation is normally
            // tied to completed video frames; ShowDirty enables the old debug-style
            // mid-frame submit after the queued GIF work has been drained.
            if (ShowDirty)
                PresentCompletedFrame();
        }

        public void SetSignal(ulong siglblid) => GifSignalReturnStall((0xFFFFFFFFUL << 32) | (siglblid & 0xFFFFFFFFUL));
        public void SetFinish() => GifFinish();
        public void SetHsint() => SetGsEvent(CSR_HSINT);
        public void SetEdwint() => SetGsEvent(CSR_EDWINT);

        private void UpdateVideoMode()
        {
            video.UpdateMode(state.SMODE1, state.SMODE2, state.SYNCV, state.SYNCH1, state.SYNCH2);
        }

        private long lastVulkanOverlayMilliseconds;

        private void UpdateFrameFpsOverlay()
        {

            long nowMilliseconds = Environment.TickCount64;
            if (vkEnabled && nowMilliseconds - lastVulkanOverlayMilliseconds < 250)
                return;
            if (vkEnabled)
                lastVulkanOverlayMilliseconds = nowMilliseconds;
            ulong generatedFrames = FrameCounter;

            if (fpsWindowStartMilliseconds == 0)
            {
                fpsWindowStartMilliseconds = nowMilliseconds;
                fpsWindowStartGeneratedFrames = generatedFrames;
                fpsWindowStartVblanks = video.VBlankStartCount;
                fpsWindowStartInternalFrames = internalFrameCount;
            }

            long elapsedMilliseconds = nowMilliseconds - fpsWindowStartMilliseconds;
            double generatedIps = 0;

            bool resetLatency = false;
            if (elapsedMilliseconds >= 1000)
            {
                ulong generatedDelta = generatedFrames >= fpsWindowStartGeneratedFrames
                    ? generatedFrames - fpsWindowStartGeneratedFrames : 0;

                double seconds = elapsedMilliseconds * 0.001;
                // Prefer the display-register frame count; a game that never rewrites
                // PMODE/DISPFB (single buffered) falls back to distinct presented output.
                // A loaded state brings its own counters; a window that went backwards counts none.
                ulong internalDelta = internalFrameCount >= fpsWindowStartInternalFrames
                    ? internalFrameCount - fpsWindowStartInternalFrames : 0;
                fpsWindowStartInternalFrames = internalFrameCount;
                currentGeneratedFps = (internalDelta != 0 ? internalDelta : generatedDelta) / seconds;
                ulong currentVblanks = video.VBlankStartCount;
                currentVblankRate = (currentVblanks >= fpsWindowStartVblanks ? currentVblanks - fpsWindowStartVblanks : 0) / seconds;
                fpsWindowStartVblanks = currentVblanks;
                fpsWindowStartGeneratedFrames = generatedFrames;
                fpsWindowStartMilliseconds = nowMilliseconds;

                {
                    // Where the emulation thread waits on the GPU worker, and how busy the
                    // worker is, over the same window.
                    long primWait = PrimBatchWaitTicks;
                    long imageWait = Vulkan.VkImageTransferQueue.RentWaitTicks;
                    long gpuBusy = Vulkan.VkHardwareRenderer.GpuBusyTicks;
                    double tickMs = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                    double primMs = (primWait - titlePrimWaitTicks) * tickMs / seconds;
                    double imageMs = (imageWait - titleImageWaitTicks) * tickMs / seconds;
                    double busyPct = (gpuBusy - titleGpuBusyTicks) * 100.0 / FastClock.Frequency / seconds;
                    titlePrimWaitTicks = primWait;
                    titleImageWaitTicks = imageWait;
                    titleGpuBusyTicks = gpuBusy;
                    long fence = Vulkan.VkGsDevice.FenceWaitTicks;
                    long submits = Vulkan.VkGsDevice.SubmitCount;
                    long draws = Vulkan.VkHardwareRenderer.DrawCount;
                    double fenceMs = (fence - titleFenceTicks) * tickMs / seconds;
                    double submitsPerSec = (submits - titleSubmits) / seconds;
                    double drawsPerSec = (draws - titleDraws) / seconds;
                    titleFenceTicks = fence;
                    titleSubmits = submits;
                    titleDraws = draws;

                    long[] kinds = Vulkan.VkHardwareRenderer.GpuJobKindTicks;
                    double jobTickMs = 1000.0 / FastClock.Frequency;
                    double batchMs = (kinds[Vulkan.VkHardwareRenderer.JobKindPrimitiveBatch] - titleJobKindTicks[Vulkan.VkHardwareRenderer.JobKindPrimitiveBatch]) * jobTickMs / seconds;
                    double stateMs = (kinds[Vulkan.VkHardwareRenderer.JobKindSetState] - titleJobKindTicks[Vulkan.VkHardwareRenderer.JobKindSetState]) * jobTickMs / seconds;
                    double presentMs = (kinds[Vulkan.VkHardwareRenderer.JobKindPresent] - titleJobKindTicks[Vulkan.VkHardwareRenderer.JobKindPresent]) * jobTickMs / seconds;
                    double uploadMs = (kinds[Vulkan.VkHardwareRenderer.JobKindUpload] - titleJobKindTicks[Vulkan.VkHardwareRenderer.JobKindUpload]) * jobTickMs / seconds;
                    double clutMs = (kinds[Vulkan.VkHardwareRenderer.JobKindClut] - titleJobKindTicks[Vulkan.VkHardwareRenderer.JobKindClut]) * jobTickMs / seconds;
                    double targetMs = (kinds[Vulkan.VkHardwareRenderer.JobKindTarget] - titleJobKindTicks[Vulkan.VkHardwareRenderer.JobKindTarget]) * jobTickMs / seconds;
                    Array.Copy(kinds, titleJobKindTicks, kinds.Length);

                    long clutLoads = Vulkan.VkGsDevice.ClutLoadCount;
                    long clutSnaps = Vulkan.VkGsDevice.ClutSnapshotCount;
                    long decodes = Vulkan.VkGsDevice.DecodeCount;
                    long uploads = Vulkan.VkGsDevice.UploadCount;
                    long readbacks = Vulkan.VkGsDevice.ReadbackCount;
                    long readbackTicks = Vulkan.VkGsDevice.ReadbackWaitTicks;
                    long barriers = Vulkan.VkGsDevice.CmdBarrierCount;
                    long dispatches = Vulkan.VkGsDevice.CmdDispatchCount;
                    long passes = Vulkan.VkGsDevice.CmdRenderPassCount;
                    gpuDebugText = string.Join("\n",
                        $"GPU busy                 {busyPct:0}%",
                        $"Primitive wait           {primMs:0} ms/s",
                        $"Image wait               {imageMs:0} ms/s",
                        $"Fence wait               {fenceMs:0} ms/s",
                        $"Draws                    {drawsPerSec:0} /s",
                        $"Barriers                 {(barriers - titleBarriers) / seconds:0} /s",
                        $"Compute dispatches       {(dispatches - titleDispatches) / seconds:0} /s",
                        $"Render passes            {(passes - titlePasses) / seconds:0} /s",
                        $"Submits                  {submitsPerSec:0} /s",
                        $"CLUT loads               {(clutLoads - titleClutLoads) / seconds:0} /s",
                        $"CLUT snapshots           {(clutSnaps - titleClutSnaps) / seconds:0} /s",
                        $"Decodes                  {(decodes - titleDecodes) / seconds:0} /s",
                        $"Uploads                  {(uploads - titleUploads) / seconds:0} /s",
                        $"Readbacks                {(readbacks - titleReadbacks) / seconds:0} /s",
                        $"Readback wait            {(readbackTicks - titleReadbackTicks) * tickMs / seconds:0} ms/s");
                    titleReadbacks = readbacks; titleReadbackTicks = readbackTicks;
                    titleClutLoads = clutLoads; titleClutSnaps = clutSnaps; titleDecodes = decodes; titleUploads = uploads;
                    titleBarriers = barriers; titleDispatches = dispatches; titlePasses = passes;

                }

                SystemMetrics.MeasureSpeeds(seconds);
                if (MetricsOverlay.WantsProcessorSpeeds)
                    MetricsOverlay.SetProcessorSpeeds(("EE", SystemMetrics.EeSpeed, "MIPS"), ("IOP", SystemMetrics.IopSpeed, "MIPS"),
                        ("VU0", SystemMetrics.Vu0Speed, "mVPPS"), ("VU1", SystemMetrics.Vu1Speed, "mVPPS"));
                if (SystemMetrics.Enabled)
                    systemMetricsText = SystemMetrics.Build(seconds, currentVblankRate, currentGeneratedFps, FrameCounter);
                Diagnostics.Headless.LogSecond(currentVblankRate, currentGeneratedFps, systemMetricsText, gpuDebugText);
                resetLatency = true;
            }

            vkRenderer?.SetMetricsOverlay(resetLatency);

                host.SetCaptionRates($"{currentGeneratedFps:0.0} FPS | {currentVblankRate:0.0} VBS");
                host.SetMetrics(string.Join("\n",
                    systemMetricsText,
                    "",
                    gpuDebugText));
        }

        // Same status string the software renderer puts in its window title (PaintFrameNow),
        // so the GL window shows identical EE/VU/IOP/Recomp/Frame/Macros info.
        private unsafe void OnVBlankStart()
        {
            Diagnostics.Headless.OnVBlank();
            if (displayRegistersWritten)
            {
                displayRegistersWritten = false;
                internalFrameCount++;
            }

            if ((state.SMODE1 & (1u << 17)) == 0)
            {
                Intc.SetInterrupt(Intc.IRQ.VBLANK_START);
                IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.VBLANK);
                EETimers.VBlankStartStatic();
                IOPTimers.VBlankStartStatic();
            }

            UpdateFrameFpsOverlay();

            // Present only completed/visible frame boundaries unless ShowDirty
            // requested mid-frame dirty submits from Advance().
            if (!usesDisplayFlipBoundaries)
            {
                if (vkEnabled)
                {
                    // VBlank is a hardware event edge. Do not run host present/flush
                    // work from inside the callback which just raised the EE/IOP
                    // interrupts; Advance presents right after the video step returns,
                    // before the EE runs again.
                    RequestVulkanVblankPresent();
                }
                else
                {
                    CompleteRenderBoundary();
                }
            }
            else
            {
                // Some software changes PMODE/DISPLAY or draws to the current page
                // without changing DISPFB. Honor those changes at vblank without
                // treating the same page as another frame-skip boundary.
                CountRenderedFrameIfNewOutput();
                if (vkEnabled)
                {
                    RequestVulkanVblankPresent();
                }
                else
                {
                    PresentCompletedFrame();
                    frameDirty = false;
                    displaySelectionDirty = false;
                }
            }

            // Refresh the GL window every vblank regardless of whether a new frame was
            // composed above, so the FPS overlay keeps ticking on static/image-only
            // screens. This only blits the already-composed front buffer + overlay and
            // swaps; it does not touch game content (no mid-draw "wipe down").

        }

        private void OnVBlankEnd()
        {
            if ((state.SMODE1 & (1u << 17)) != 0) // SINT
                return;

            Intc.SetInterrupt(Intc.IRQ.VBLANK_END);
            IOP_Intc.SetInterrupt(IOP_Intc.IRQBit.VBLANK2);
            EETimers.VBlankEndStatic();
            IOPTimers.VBlankEndStatic();
        }

        private void OnGsVSync()
        {
            ulong oldCsr = System.Threading.Interlocked.Or(ref state.CSR, CSR_VSINT);
            bool shouldRaise = (oldCsr & CSR_VSINT) == 0 && ((state.IMR >> 8) & 0x8UL) == 0;
            if (shouldRaise)
                RaiseGsIrq();

            csrFieldBit ^= 1;
        }

        private void OnHBlankStart()
        {
            EETimers.HBlankStartStatic();
            IOPTimers.HBlankStartStatic();
        }

        private void OnHBlankEnd()
        {
            EETimers.HBlankEndStatic();
            IOPTimers.HBlankEndStatic();
        }

        // state (GSState) carries every GS register; this class's own remaining
        // real state is the BITBLTBUF/TRXPOS/TRXREG/TRXDIR host<->local transfer
        // cursor. RAM.GS_LOCAL (VRAM) is GS's own RAM, dumped here alongside its
        // registers -- gs.sbin is the complete GS: registers and RAM, nothing else.
        // currentTransfer* are diagnostic counters only, not saved. Vulkan renderer
        // resident-target/decoded-texture-cache state is not saved -- it's a
        // GPU-side cache rebuildable from GS_LOCAL content the same way it already
        // rebuilds on any cache miss during normal play, not primary state.
        public byte[] DumpState()
        {
            bool captureVulkan = vkEnabled && vkRenderer?.Initialized == true;
            if (captureVulkan)
            {
                FlushVulkanImageTransferRowsForGifInterleave();
                VkFlushPendingPrims();
            }
            byte[] s = state.DumpState();
            byte[] runtime = DumpRuntimeState();
            byte[] data = new byte[4 + s.Length + 98 + ((int)RAM.SIZE_GS_LOCAL) + 8 +
                (captureVulkan ? Vulkan.VkHardwareRenderer.SavedPaletteBytes : 0) + runtime.Length + 4];
            int offset = 0;

            data[offset++] = (byte)s.Length; data[offset++] = (byte)(s.Length >> 8); data[offset++] = (byte)(s.Length >> 16); data[offset++] = (byte)(s.Length >> 24);
            for (int i = 0; i < s.Length; i++)
                data[offset++] = s[i];

            ulong u64;
            u64 = bitbltbuf; data[offset++] = (byte)u64; data[offset++] = (byte)(u64 >> 8); data[offset++] = (byte)(u64 >> 16); data[offset++] = (byte)(u64 >> 24); data[offset++] = (byte)(u64 >> 32); data[offset++] = (byte)(u64 >> 40); data[offset++] = (byte)(u64 >> 48); data[offset++] = (byte)(u64 >> 56);
            u64 = trxpos; data[offset++] = (byte)u64; data[offset++] = (byte)(u64 >> 8); data[offset++] = (byte)(u64 >> 16); data[offset++] = (byte)(u64 >> 24); data[offset++] = (byte)(u64 >> 32); data[offset++] = (byte)(u64 >> 40); data[offset++] = (byte)(u64 >> 48); data[offset++] = (byte)(u64 >> 56);
            u64 = trxreg; data[offset++] = (byte)u64; data[offset++] = (byte)(u64 >> 8); data[offset++] = (byte)(u64 >> 16); data[offset++] = (byte)(u64 >> 24); data[offset++] = (byte)(u64 >> 32); data[offset++] = (byte)(u64 >> 40); data[offset++] = (byte)(u64 >> 48); data[offset++] = (byte)(u64 >> 56);
            u64 = trxdir; data[offset++] = (byte)u64; data[offset++] = (byte)(u64 >> 8); data[offset++] = (byte)(u64 >> 16); data[offset++] = (byte)(u64 >> 24); data[offset++] = (byte)(u64 >> 32); data[offset++] = (byte)(u64 >> 40); data[offset++] = (byte)(u64 >> 48); data[offset++] = (byte)(u64 >> 56);

            uint u32;
            u32 = trxRemainingPixels; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxSrcBaseBytes; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxSrcWidthPixels; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxSrcX; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxSrcY; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxSrcPsm; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);

            data[offset++] = (byte)(trxDirXReverse ? 1 : 0);
            data[offset++] = (byte)(trxDirYReverse ? 1 : 0);

            u32 = trxDstBaseBytes; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxDstWidthPixels; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxDstX; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxDstY; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxWidth; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxHeight; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxWriteX; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxWriteY; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);
            u32 = trxDstPsm; data[offset++] = (byte)u32; data[offset++] = (byte)(u32 >> 8); data[offset++] = (byte)(u32 >> 16); data[offset++] = (byte)(u32 >> 24);

            for (int i = 0; i < (int)(RAM.SIZE_GS_LOCAL / 4); i++)
            {
                uint v = RAM.GS_LOCAL[i];
                data[offset++] = (byte)v;
                data[offset++] = (byte)(v >> 8);
                data[offset++] = (byte)(v >> 16);
                data[offset++] = (byte)(v >> 24);
            }

            System.Buffers.Binary.BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(offset), image24Pending);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(offset + 4), image24PendingBytes);
            if (captureVulkan)
            {
                if (vkRenderer.DeferredUploadsPending)
                    PublishDeferredImageUploads();
                vkRenderer.CaptureLocalMemory(data, offset - (int)RAM.SIZE_GS_LOCAL);
            }
            runtime.CopyTo(data, data.Length - 4 - runtime.Length);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(data.AsSpan(data.Length - 4), runtime.Length);
            return data;
        }

        public void LoadState(byte[] stateData)
        {
            int offset = 0;

            int sLen = stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24);
            offset += 4;
            byte[] s = new byte[sLen];
            for (int i = 0; i < sLen; i++)
                s[i] = stateData[offset++];
            state.LoadState(s);

            bitbltbuf = (ulong)stateData[offset] | ((ulong)stateData[offset + 1] << 8) | ((ulong)stateData[offset + 2] << 16) | ((ulong)stateData[offset + 3] << 24) | ((ulong)stateData[offset + 4] << 32) | ((ulong)stateData[offset + 5] << 40) | ((ulong)stateData[offset + 6] << 48) | ((ulong)stateData[offset + 7] << 56); offset += 8;
            trxpos = (ulong)stateData[offset] | ((ulong)stateData[offset + 1] << 8) | ((ulong)stateData[offset + 2] << 16) | ((ulong)stateData[offset + 3] << 24) | ((ulong)stateData[offset + 4] << 32) | ((ulong)stateData[offset + 5] << 40) | ((ulong)stateData[offset + 6] << 48) | ((ulong)stateData[offset + 7] << 56); offset += 8;
            trxreg = (ulong)stateData[offset] | ((ulong)stateData[offset + 1] << 8) | ((ulong)stateData[offset + 2] << 16) | ((ulong)stateData[offset + 3] << 24) | ((ulong)stateData[offset + 4] << 32) | ((ulong)stateData[offset + 5] << 40) | ((ulong)stateData[offset + 6] << 48) | ((ulong)stateData[offset + 7] << 56); offset += 8;
            trxdir = (ulong)stateData[offset] | ((ulong)stateData[offset + 1] << 8) | ((ulong)stateData[offset + 2] << 16) | ((ulong)stateData[offset + 3] << 24) | ((ulong)stateData[offset + 4] << 32) | ((ulong)stateData[offset + 5] << 40) | ((ulong)stateData[offset + 6] << 48) | ((ulong)stateData[offset + 7] << 56); offset += 8;

            trxRemainingPixels = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxSrcBaseBytes = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxSrcWidthPixels = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxSrcX = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxSrcY = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxSrcPsm = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;

            trxDirXReverse = stateData[offset++] != 0;
            trxDirYReverse = stateData[offset++] != 0;

            trxDstBaseBytes = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxDstWidthPixels = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxDstX = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxDstY = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxWidth = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxHeight = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxWriteX = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxWriteY = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
            trxDstPsm = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;

            int vramOffset = offset;
            for (int i = 0; i < (int)(RAM.SIZE_GS_LOCAL / 4); i++)
            {
                RAM.GS_LOCAL[i] = (uint)(stateData[offset]
                    | (stateData[offset + 1] << 8)
                    | (stateData[offset + 2] << 16)
                    | (stateData[offset + 3] << 24));
                offset += 4;
            }
            image24Pending = 0;
            image24PendingBytes = 0;
            if (stateData.Length >= offset + 8)
            {
                image24Pending = System.Buffers.Binary.BinaryPrimitives.ReadUInt32LittleEndian(stateData.AsSpan(offset));
                image24PendingBytes = System.Buffers.Binary.BinaryPrimitives.ReadInt32LittleEndian(stateData.AsSpan(offset + 4));
                if ((uint)image24PendingBytes > 2u)
                    throw new InvalidDataException("Invalid saved GS partial pixel.");
            }
            trxDstBlockBase = GSVram.TransferBlockBase(trxDstBaseBytes);
            trxDstGsWidth = GSVram.TransferGsWidth(trxDstWidthPixels);
            if (vkEnabled)
            {
                RestoreVulkanTransferState();
                vkPendingRestoreState = stateData;
                vkPendingRestoreVramOffset = vramOffset;
                // Also works when loading before asynchronous renderer initialization.
                VulkanBeginIfNeeded();
            }
            LoadRuntimeState(stateData);
            SyncPcrtcShadow();
        }
    }
}
