using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using Vortice.Vulkan;
using PX86.PS1Emulator.GPU.Vulkan;
using Processor = PX86.PS1Emulator.CPU.CPU;

namespace PX86.PS1Emulator.GPU
{
    public sealed unsafe partial class PS1Vulkan : IDisposable
    {
        // The front end assembles primitives in GP0 order. Vulkan command recording,
        // queue submission and presentation belong exclusively to the GPU thread.
        [StructLayout(LayoutKind.Sequential)]
        internal struct Draw
        {
            public uint Kind, Flags, Mode, Window;
            public int Left, Top, Width, Height;
            public int X0, Y0, X1, Y1, X2, Y2;
            public uint C0, C1, C2, UV0, UV1, UV2, Clut, Page;
            public uint Source, Destination, TransferWidth, TransferHeight;
            public uint DisplayFlags, Count, Start, Unused;
        }

        private struct Job
        {
            public Draw Command;
            public long FrameSerial; // Host-only scanout marker; zero for guest work.
            public long Picture; // Which of the game's pictures a scanout shows.
            public uint[]? Data;
            public Rectangle TextureRead, PaletteRead;
        }

        private sealed class Batch
        {
            public readonly Job[] Jobs = new Job[512];
            public int Count;
            public int Control; // 0: ordinary, 1: explicit read, 2: reset, 3: stop, 4: save, 5: load
            public uint[]? Readback;
            public long ReadbackSerial;
            public long FrameSerial;
            public int Completed;
        }

        private readonly GraphicsSystem host;
        private readonly VkGpuDevice device = new();
        private readonly ConcurrentQueue<Batch> queue = new();
        private readonly ConcurrentQueue<Batch> free = new();
        private readonly AutoResetEvent signal = new(false);
        private readonly ManualResetEventSlim ready = new(false);
        private Thread worker = null!;
        private volatile bool running;
        private int error;
        private Batch pending;
        private bool framePending;
        private long latestFrameSerial, finishedFrameSerial;
        private const int FramesQueued = 2;
        private long issuedReadbackSerial, completedReadbackSerial;
        private long lastScanoutTicks, lastPresentationTicks; // Worker-owned.
        private static readonly long HostPresentInterval = Stopwatch.Frequency / 60;
        // Worker-owned: a partially captured image must keep its grid until present.
        private bool scanoutInProgress;
        private volatile string requestedRenderSize = "Native (No Scaling)";
        public void SetRenderSize(string? size) => requestedRenderSize = size ?? "Native (No Scaling)";
        private long draws, mergedDraws, dispatches, transfers, readbacks;
        private long workerTicks, queuedBatches, completedBatches;
        internal long MergedDraws => Interlocked.Read(ref mergedDraws);
        internal long Dispatches => Interlocked.Read(ref dispatches);
        internal long Transfers => Interlocked.Read(ref transfers);
        internal long Readbacks => Interlocked.Read(ref readbacks);
        // Ordinary submissions no longer wait for a recycled batch.
        internal long QueueWaitTicks => 0;
        internal long QueueWaits => 0;
        internal long WorkerTicks => Interlocked.Read(ref workerTicks);
        internal long QueuedBatches => Interlocked.Read(ref queuedBatches);
        internal long CompletedBatches => Interlocked.Read(ref completedBatches);
        internal long Submissions => Interlocked.Read(ref VkGpuDevice.SubmitCount);
        internal long Barriers => Interlocked.Read(ref VkGpuDevice.CmdBarrierCount);
        internal long FenceWaitTicks => Interlocked.Read(ref VkGpuDevice.FenceWaitTicks);
        internal long FenceWaits => Interlocked.Read(ref VkGpuDevice.FenceWaitCount);
        public string ErrorContext = string.Empty;
        public int Result => Volatile.Read(ref error);
        public ulong PresentedFrames => unchecked((ulong)Interlocked.Read(ref changedPresentedFrames));
        public ulong DrawCount => unchecked((ulong)Interlocked.Read(ref draws));

        public PS1Vulkan(GraphicsSystem graphics)
        {
            host = graphics;
            pending = new Batch();
            for (int i = 0; i < 8; i++)
                free.Enqueue(new Batch());
        }

        public int Init()
        {
            running = true;
            worker = new Thread(RenderLoop)
            {
                IsBackground = true,
                Name = "PlayStation Vulkan"
            };
            worker.Start();
            ready.Wait();
            return Result;
        }

        internal int Enqueue(Draw command, uint[]? data = null, long frameSerial = 0, long picture = 0)
        {
            if (Result < 0)
                return Result;

            pending.Jobs[pending.Count++] = new Job { Command = command, Data = data, FrameSerial = frameSerial, Picture = picture };
            if (frameSerial != 0) pending.FrameSerial = frameSerial;
            if (pending.Count == pending.Jobs.Length)
                return Flush();
            return 0;
        }

        internal int Flush()
        {
            if (pending.Count == 0)
                return Result;

            Batch batch = pending;
            // A depleted recycling pool must not block emulated CPU execution.
            // The worker returns each batch only after recording its commands.
            pending = free.TryDequeue(out Batch? replacement) ? replacement! : new Batch();
            Interlocked.Increment(ref queuedBatches);
            queue.Enqueue(batch);
            signal.Set();
            return Result;
        }

        private int Synchronize(int control, uint[]? readback = null)
        {
            int result = Flush();
            if (result < 0)
                return result;

            // These requests are architectural synchronization points, not draws.
            Batch batch = new() { Control = control, Readback = readback };
            queue.Enqueue(batch);
            signal.Set();
            while (Volatile.Read(ref batch.Completed) == 0)
            {
                if (Result < 0)
                    return Result;
                Thread.SpinWait(16);
            }
            return Result;
        }

        // Submit C0 and its result destination together, as the final job of
        // this batch. The emulation thread does not wait for a Vulkan fence.
        internal int EnqueueReadVRAM(Draw command, uint[] data, out long serial)
        {
            serial = 0;
            if (Result < 0)
                return Result;

            serial = Interlocked.Increment(ref issuedReadbackSerial);
            pending.Jobs[pending.Count++] = new Job { Command = command };
            pending.Readback = data;
            pending.ReadbackSerial = serial;
            return Flush();
        }

        internal bool ReadVRAMReady(long serial) => Volatile.Read(ref completedReadbackSerial) >= serial;

        internal int ReadVRAM(uint[] data, long serial)
        {
            // Legacy/restored transfers have their packed result in the saved
            // readback buffer, but no live host submission serial.
            if (serial == 0)
                return Synchronize(1, data);

            // Only a direct guest GPUREAD that needs the result immediately
            // can wait here. DMA admission tests ReadVRAMReady instead.
            while (!ReadVRAMReady(serial))
            {
                if (Result < 0)
                    return Result;
                Thread.SpinWait(16);
            }
            return Result;
        }

        internal int DumpState(uint[] data) => Synchronize(4, data);
        internal int LoadState(uint[] data)
        {
            framePending = false;
            return Synchronize(5, data);
        }

        internal int Frame(Draw display, long picture)
        {
            // A host GPU that falls behind holds the game back. Its pictures would get older and older.
            if (latestFrameSerial - Volatile.Read(ref finishedFrameSerial) >= FramesQueued)
            {
                Flush();
                while (latestFrameSerial - Volatile.Read(ref finishedFrameSerial) >= FramesQueued)
                {
                    if (Result < 0)
                        return Result;
                    Thread.SpinWait(16);
                }
            }
            // One complete scanout/present job, never split across host batches.
            long serial = Interlocked.Increment(ref latestFrameSerial);
            int result = Enqueue(display, frameSerial: serial, picture: picture);
            if (result < 0)
                return result;
            framePending = true;
            return 0;
        }

        public int Reset()
        {
            framePending = false;
            return Synchronize(2);
        }

        public void Resize() => device.NoteSurfaceResized();

        public void Stop()
        {
            if (running && Result == 0)
                Synchronize(3);
        }

        public int Advance(long cycles)
        {
            if (framePending)
            {
                framePending = false;
                return Flush();
            }
            return Result;
        }

        private void RenderLoop()
        {
            try
            {
                if (!device.Create(host.WindowHandle, 0, 0))
                {
                    ErrorContext = device.FailureReason;
                    Volatile.Write(ref error, Processor.CriticalError);
                    return;
                }

                int initResult = InitializeGPU();
                if (initResult < 0) { Volatile.Write(ref error, initResult); return; }
                ready.Set();

                while (running)
                {
                    signal.WaitOne();
                    while (queue.TryDequeue(out Batch? batch))
                    {
                        bool readbackBatch = batch.ReadbackSerial != 0 || batch.Control == 1;
                        if (batch.Control == 0)
                        {
                            long start = Stopwatch.GetTimestamp();
                            //------------------------------------------------------------------- Texture read bounds
                            for (int j = 0; j < batch.Count; j++)
                            {
                                ref Job job = ref batch.Jobs[j];
                                ref Draw draw = ref job.Command;
                                if (draw.Kind > 1 || (draw.Flags & 1) == 0)
                                    continue;

                                int u0 = (int)(draw.UV0 & 255);
                                int v0 = (int)((draw.UV0 >> 8) & 255);
                                int uMin, uMax, vMin, vMax;

                                switch (draw.Kind)
                                {
                                    case 0:
                                    {
                                        int u1 = (int)(draw.UV1 & 255), u2 = (int)(draw.UV2 & 255);
                                        int v1 = (int)((draw.UV1 >> 8) & 255), v2 = (int)((draw.UV2 >> 8) & 255);
                                        // Include a texel of margin for floating-point interpolation.
                                        uMin = Math.Max(0, Math.Min(u0, Math.Min(u1, u2)) - 1);
                                        uMax = Math.Min(255, Math.Max(u0, Math.Max(u1, u2)) + 1);
                                        vMin = Math.Max(0, Math.Min(v0, Math.Min(v1, v2)) - 1);
                                        vMax = Math.Min(255, Math.Max(v0, Math.Max(v1, v2)) + 1);
                                        break;
                                    }

                                    default:
                                    {
                                        int u1 = draw.Left - draw.X0;
                                        int u2 = u1 + draw.Width - 1;
                                        int v1 = draw.Top - draw.Y0;
                                        int v2 = v1 + draw.Height - 1;
                                        if ((draw.Flags & 32) != 0)
                                            (u1, u2) = (-u2, -u1);
                                        if ((draw.Flags & 64) != 0)
                                            (v1, v2) = (-v2, -v1);
                                        uMin = u0 + u1;
                                        uMax = u0 + u2;
                                        vMin = v0 + v1;
                                        vMax = v0 + v2;
                                        if ((uMin >> 8) != (uMax >> 8))
                                            (uMin, uMax) = (0, 255);
                                        else
                                            (uMin, uMax) = (uMin & 255, uMax & 255);
                                        if ((vMin >> 8) != (vMax >> 8))
                                            (vMin, vMax) = (0, 255);
                                        else
                                            (vMin, vMax) = (vMin & 255, vMax & 255);
                                        break;
                                    }
                                }

                                // A texture window remaps bits rather than clipping coordinates.
                                // A conservative window bound includes every possible remapped texel.
                                int maskX = (int)(draw.Window & 31) << 3;
                                int maskY = (int)((draw.Window >> 5) & 31) << 3;
                                if (maskX != 0)
                                {
                                    int offset = ((int)(draw.Window >> 10) << 3) & maskX;
                                    uMin = offset;
                                    uMax = offset | (255 & ~maskX);
                                }
                                if (maskY != 0)
                                {
                                    int offset = ((int)(draw.Window >> 15) << 3) & maskY;
                                    vMin = offset;
                                    vMax = offset | (255 & ~maskY);
                                }

                                int depth = (int)((draw.Page >> 7) & 3);
                                int shift = depth == 0 ? 2 : depth == 1 ? 1 : 0;
                                int tx = (int)(draw.Page & 15) * 64;
                                int ty = (int)((draw.Page >> 4) & 1) * 256;
                                int left = tx + (uMin >> shift);
                                int right = tx + (uMax >> shift);
                                if ((left >> 10) != (right >> 10))
                                    (left, right) = (0, 1023);
                                else
                                    (left, right) = (left & 1023, right & 1023);

                                job.TextureRead = Rectangle.FromLTRB(left, ty + vMin, right + 1, ty + vMax + 1);
                                if (depth < 2)
                                {
                                    int cx = (int)(draw.Clut & 63) * 16;
                                    int cy = (int)((draw.Clut >> 6) & 511);
                                    int cw = depth == 0 ? 16 : 256;
                                    job.PaletteRead = cx + cw > 1024
                                        ? new Rectangle(0, cy, 1024, 1)
                                        : new Rectangle(cx, cy, cw, 1);
                                }

                                Rectangle destination = new(draw.Left, draw.Top, draw.Width, draw.Height);
                                if (destination.IntersectsWith(job.TextureRead) ||
                                    (job.PaletteRead.Width != 0 && destination.IntersectsWith(job.PaletteRead)))
                                    draw.Flags |= 16;
                            }

                            //------------------------------------------------------------------- Ordered raster batches
                            int i = 0;
                            while (i < batch.Count)
                            {
                                ref Job job = ref batch.Jobs[i];
                                // Presentation is not guest VRAM work. Retire stale host-only
                                // scanouts when a newer field is waiting. Never starve output
                                // if the producer keeps running ahead: allow the worker's
                                // current completed field at the host presentation cadence.
                                if (job.FrameSerial != 0 &&
                                    job.FrameSerial < Volatile.Read(ref latestFrameSerial) &&
                                    lastScanoutTicks != 0 && Stopwatch.GetTimestamp() - lastScanoutTicks < HostPresentInterval)
                                {
                                    job = default;
                                    i++;
                                    continue;
                                }
                                // A copy's snapshot and write, and a quad's two triangles,
                                // must use the same grid even across host batch boundaries.
                                if (job.Command.Kind != 12 &&
                                    (!scanoutInProgress || (job.Command.Kind == 8 && (job.Command.Flags & 1024u) != 0)) &&
                                    job.Command.Kind != 6 && (job.Command.Kind != 0 || (job.Command.Flags & 256u) == 0))
                                {
                                    int scaleResult = ChangeRenderScale();
                                    if (scaleResult < 0) { Volatile.Write(ref error, scaleResult); return; }
                                }
                                int end = i;
                                Rectangle writes = default, textureReads = default, paletteReads = default;

                                while (end < batch.Count)
                                {
                                    ref Job next = ref batch.Jobs[end];
                                    ref Draw draw = ref next.Command;
                                    if (draw.Kind > 1 || (draw.Flags & 16) != 0)
                                        break;

                                    Rectangle destination = new(draw.Left, draw.Top, draw.Width, draw.Height);
                                    // Different tiles execute independently. Any read/write dependency
                                    // in either direction requires a separate dispatch.
                                    if (end != i &&
                                        ((next.TextureRead.Width != 0 && writes.IntersectsWith(next.TextureRead)) ||
                                         (next.PaletteRead.Width != 0 && writes.IntersectsWith(next.PaletteRead)) ||
                                         (textureReads.Width != 0 && destination.IntersectsWith(textureReads)) ||
                                         (paletteReads.Width != 0 && destination.IntersectsWith(paletteReads))))
                                        break;

                                    writes = writes.Width == 0 ? destination : Rectangle.Union(writes, destination);
                                    if (next.TextureRead.Width != 0)
                                        textureReads = textureReads.Width == 0 ? next.TextureRead : Rectangle.Union(textureReads, next.TextureRead);
                                    if (next.PaletteRead.Width != 0)
                                        paletteReads = paletteReads.Width == 0 ? next.PaletteRead : Rectangle.Union(paletteReads, next.PaletteRead);
                                    end++;
                                }

                                if (end - i > 1)
                                {
                                    RecordDrawBatch(batch.Jobs, i, end - i);
                                    i = end;
                                    continue;
                                }

                                if (job.Command.Kind == 8 && (job.Command.Flags & 512u) != 0)
                                    scanoutInProgress = true;
                                Record(ref job);
                                if (job.FrameSerial != 0)
                                {
                                    lastScanoutTicks = Stopwatch.GetTimestamp();
                                    pendingPicture = job.Picture;
                                }
                                if (job.Command.Kind == 12) scanoutInProgress = false;
                                job = default;
                                i++;
                            }
                            device.SubmitRecordedWork();
                            if (batch.ReadbackSerial != 0)
                            {
                                // This batch ends at C0. No later GP0 work is
                                // needed for the result, and no second queue job
                                // or CPU-side fence is necessary for DMA.
                                device.WaitForSubmittedWork();
                                fixed (uint* output = batch.Readback!)
                                {
                                    long bytes = (long)batch.Readback!.Length * sizeof(uint);
                                    Buffer.MemoryCopy(readMapped, output, bytes, bytes);
                                }
                                Volatile.Write(ref completedReadbackSerial, batch.ReadbackSerial);
                                batch.Readback = null;
                                batch.ReadbackSerial = 0;
                            }
                            CollectPresentedFrames();
                            Interlocked.Add(ref workerTicks, Stopwatch.GetTimestamp() - start);
                            Interlocked.Increment(ref completedBatches);
                            if (batch.FrameSerial != 0) Volatile.Write(ref finishedFrameSerial, batch.FrameSerial);
                            batch.FrameSerial = 0;
                            batch.Count = 0;
                            free.Enqueue(batch);
                        }
                        else
                        {
                            switch (batch.Control)
                            {
                                case 1:
                                    device.WaitForSubmittedWork();
                                    fixed (uint* output = batch.Readback!)
                                    {
                                        long bytes = (long)batch.Readback!.Length * sizeof(uint);
                                        Buffer.MemoryCopy(readMapped, output, bytes, bytes);
                                    }
                                    break;

                                case 2:
                                    pendingScanoutWidth = pendingScanoutHeight = 0;
                                    lastScanoutTicks = lastPresentationTicks = 0;
                                    scanoutInProgress = false;
                                    hasPresentedScanout = false;
                                    device.BeginRecording();
                                    device.Api.vkCmdFillBuffer(device.CurrentCommandBuffer, vram, 0, VramBytes, 0);
                                    if (Enhanced) device.Api.vkCmdFillBuffer(device.CurrentCommandBuffer, scaledVram, 0, ScaledBytes, 0);
                                    device.GlobalMemoryBarrier();
                                    device.SubmitRecordedWork();
                                    device.WaitForSubmittedWork();
                                    NativeMemory.Clear(readMapped, (nuint)(VramBytes / 2));
                                    int resetScaleResult = ChangeRenderScale();
                                    if (resetScaleResult < 0) { Volatile.Write(ref error, resetScaleResult); return; }
                                    break;

                                case 3:
                                    pendingScanoutWidth = pendingScanoutHeight = 0;
                                    lastScanoutTicks = lastPresentationTicks = 0;
                                    device.WaitIdle();
                                    CollectPresentedFrames();
                                    hasPresentedScanout = false;
                                    device.ReleasePresentation();
                                    break;

                                case 4:
                                {
                                    // Explicit state readback only: no host VRAM mirror.
                                    device.WaitForSubmittedWork();
                                    VkDeviceApi api = device.Api;
                                    var staging = device.CreateBuffer(VramBytes, VkBufferUsageFlags.TransferDst,
                                        VkMemoryPropertyFlags.HostVisible | VkMemoryPropertyFlags.HostCoherent,
                                        out var stagingMemory, out void* mapped);
                                    device.BeginRecording();
                                    device.GlobalMemoryBarrier();
                                    var copy = new VkBufferCopy { size = VramBytes };
                                    api.vkCmdCopyBuffer(device.CurrentCommandBuffer, vram, staging, 1, &copy);
                                    var barrier = new VkMemoryBarrier2
                                    {
                                        srcStageMask = VkPipelineStageFlags2.AllTransfer,
                                        srcAccessMask = VkAccessFlags2.TransferWrite,
                                        dstStageMask = VkPipelineStageFlags2.Host,
                                        dstAccessMask = VkAccessFlags2.HostRead
                                    };
                                    var dep = new VkDependencyInfo { memoryBarrierCount = 1, pMemoryBarriers = &barrier };
                                    api.vkCmdPipelineBarrier2(device.CurrentCommandBuffer, &dep);
                                    device.SubmitRecordedWork();
                                    device.WaitForSubmittedWork();
                                    fixed (uint* output = batch.Readback!)
                                    {
                                        Buffer.MemoryCopy(mapped, output, (long)VramBytes, (long)VramBytes);
                                        Buffer.MemoryCopy(readMapped, output + 1024 * 512, (long)VramBytes / 2, (long)VramBytes / 2);
                                    }
                                    api.vkUnmapMemory(stagingMemory);
                                    api.vkDestroyBuffer(staging);
                                    api.vkFreeMemory(stagingMemory);
                                    break;
                                }
                                case 5:
                                {
                                    pendingScanoutWidth = pendingScanoutHeight = 0;
                                    lastScanoutTicks = lastPresentationTicks = 0;
                                    scanoutInProgress = false;
                                    hasPresentedScanout = false;
                                    device.WaitForSubmittedWork();
                                    device.BeginRecording();
                                    device.GlobalMemoryBarrier();
                                    fixed (uint* input = batch.Readback!)
                                    {
                                        for (int offset = 0; offset < 1024 * 512; offset += 16384)
                                            device.Api.vkCmdUpdateBuffer(device.CurrentCommandBuffer, vram,
                                                (ulong)offset * 4, 65536, input + offset);
                                        Buffer.MemoryCopy(input + 1024 * 512, readMapped, (long)VramBytes / 2, (long)VramBytes / 2);
                                    }
                                    device.GlobalMemoryBarrier();
                                    SeedScaledVRAM();
                                    device.SubmitRecordedWork();
                                    device.WaitForSubmittedWork();
                                    break;
                                }
                            }
                            Volatile.Write(ref batch.Completed, 1);
                        }
                        // Do not starve presentation if uncapped guest work keeps
                        // the queue nonempty. Host presentation remains a separate
                        // submission and never precedes an outstanding C0 result.
                        if (!readbackBatch) PresentPendingScanout();
                    }
                }
            }
            catch (Exception ex)
            {
                ErrorContext = ex.Message;
                Volatile.Write(ref error, Processor.CriticalError);
            }
            finally
            {
                ready.Set();
                ReleaseGPU();
                device.Dispose();
            }
        }

        public void Dispose()
        {
            running = false;
            signal.Set();
            if (worker != null && worker.IsAlive)
                worker.Join();
            signal.Dispose();
            ready.Dispose();
        }
    }
}
