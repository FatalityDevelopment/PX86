using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.CompilerServices;

namespace PX86.PS2Emulator.GS.Vulkan
{
    internal sealed unsafe class VkImageTransferQueue
    {
        internal struct Command
        {
            public uint DstBaseBytes;
            public uint DstWidthPixels;
            public uint DstPsm;
            public uint DstX;
            public uint DstY;
            public uint Width;
            public uint Height;
            public uint StartQword;
            public uint QwordCount;
            public uint PixelCount, PixelOffset, SourceBitOffset, BitsPerPixel;
            // Identity of the bytes this transfer carries. Only computed while
            // HashEnabled is set (GS.cs turns this on exactly while the displayed
            // screen is static, to answer "is the same texture being re-sent" for
            // gifdump.txt) -- zero cost during normal gameplay.
            public ulong ContentHash;
        }

        // One queue's fixed staging: capacity is a staging boundary, not a GS transfer
        // boundary -- a full queue is published and the transfer carries on in the next
        // (PS2Vulkan.EnsureVulkanImageCapacity). Kept small so the pool can be deep: the
        // emulation thread renting faster than the GPU worker returned them was a fifth
        // of its time in texture-heavy scenes, with the worker idle 40% -- the two
        // lock-stepped a frame apart instead of overlapping.
        private const int MaxTransferQwords = 0x10000;
        internal const int MaxTransferCommands = 0x2000;   // scratch-array bound (renderer)
        internal const int QueueCommandCapacity = 0x400;
        private readonly List<ulong> qwords = new List<ulong>(MaxTransferQwords);
        private readonly List<Command> commands = new List<Command>(QueueCommandCapacity);
        // Native so the GIF's emitted PATH1 publish can tell no transfer is in flight
        // (HasUnpublishedData is then false) without calling in. Pooled instances live for
        // the process, so the slot is never freed.
        private readonly int* activeSlot = (int*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(4);
        private bool active { get => *activeSlot != 0; set => *activeSlot = value ? 1 : 0; }
        internal int* ActiveSlot => activeSlot;
        private Command activeCommand;
        private int activeStartQword;
        private uint activePublishedPixels;
        private uint activeSourceBitOffset;
        private int activePublishedQwords;
        // Set live by GS.cs (not an env var -- this needs to work for anyone who just
        // launches the emulator normally) exactly while the displayed screen is static.
        public static volatile bool HashEnabled;

        private const ulong HashSeed = 0xCBF29CE484222325UL;
        private const ulong HashMul = 0x9E3779B97F4A7C15UL;

        // Real GS hardware never allocates a new transfer buffer -- it claims a
        // fixed slice of its own 4MB local memory. Completing an IMAGE transfer
        // and splitting one mid-flight for GIF interleave both used to `new` a
        // fresh instance (see the old comment above); either can fire many
        // times per frame during a texture-heavy scene, so this is a fixed
        // pool of pre-allocated instances handed out round-robin instead --
        // same cross-thread handoff shape (EE thread keeps writing into a
        // distinct object while the GPU worker thread reads the old one),
        // zero steady-state allocation. Only the EE thread calls Rent()
        // (GS.cs's Complete() and interleave-split call sites are both
        // EE-thread-only), so the scan needs no lock; Return() (GPU worker
        // thread, only after it is fully done reading the instance) is the
        // only cross-thread write, guarded by the volatile field below for
        // correct visibility. Sized generously (measured: the EE thread can
        // rent hundreds of these per second, in bursts, well ahead of the
        // GPU worker thread draining its job queue and returning them. The pool
        // is fixed: if all slots are outstanding, the producer waits for one to
        // return instead of allocating another managed queue in the hot path.
        private const int PoolSize = 256;
        private static readonly VkImageTransferQueue[] pool = CreatePool();
        private static readonly System.Threading.SemaphoreSlim available = new(PoolSize, PoolSize);
        private readonly bool pooled;
        private int inUse;

        public VkImageTransferQueue() : this(pooled: false) { }

        private VkImageTransferQueue(bool pooled)
        {
            this.pooled = pooled;
        }

        private static VkImageTransferQueue[] CreatePool()
        {
            var p = new VkImageTransferQueue[PoolSize];
            for (int i = 0; i < p.Length; i++)
                p[i] = new VkImageTransferQueue(pooled: true);
            return p;
        }

        // Time the emulation thread spent blocked here waiting for the GPU worker to
        // return a transfer queue. Only a wait that actually blocks is timed.
        internal static long RentWaitTicks;
        internal static int AvailableCount => available.CurrentCount;
        internal const int PoolCapacity = PoolSize;

        // The worker that returns queues; woken before a rent blocks (it may be parked
        // with fewer jobs queued than wake it on their own).
        internal static VkHardwareRenderer Consumer;

        public static VkImageTransferQueue Rent()
        {
            if (!available.Wait(0))
            {
                long waitStart = System.Diagnostics.Stopwatch.GetTimestamp();
                if (Consumer != null && Consumer.IsGpuWorkerThread)
                {
                    // The front end on the worker: queues come back from jobs it runs.
                    while (!available.Wait(0))
                        if (!Consumer.RunOneGpuJobInline())
                            System.Threading.Thread.SpinWait(20);
                }
                else
                {
                    while (!available.Wait(0))
                    {
                        Consumer?.WakeGpuWorker();
                        System.Threading.Thread.SpinWait(20);
                    }
                }
                RentWaitTicks += System.Diagnostics.Stopwatch.GetTimestamp() - waitStart;
            }
            while (true)
            {
                for (int i = 0; i < pool.Length; i++)
                {
                    var q = pool[i];
                    if (System.Threading.Interlocked.CompareExchange(ref q.inUse, 1, 0) == 0)
                        return q;
                }

                System.Threading.Thread.SpinWait(64);
            }
        }

        // Full reset to the same blank state as a brand new instance before this
        // goes back into circulation. MarkSubmitted() only trims what a
        // still-in-progress transfer needs to keep, which is exactly wrong for
        // an instance about to be handed to a totally unrelated future
        // transfer -- without this, a leftover in-progress tail (from the
        // GIF-interleave split path, where MarkSubmitted() can legitimately
        // leave `active` true with unpublished qwords still queued) would
        // resurface as a bogus command on the next unrelated Begin(). Call only
        // after the GPU worker thread is completely done reading this instance.
        public void Return()
        {
            if (!pooled)
                return;
            Clear();
            System.Threading.Volatile.Write(ref inUse, 0);
            available.Release();
        }

        // GS shutdown (nothing rented): every pooled queue's staging pages go back to
        // Windows. A run touches as many queues as it ever had in flight, and each one
        // it touched used to stay resident for the life of the process.
        internal static unsafe void ReleasePoolPages()
        {
            for (int i = 0; i < pool.Length; i++)
            {
                // One still rented (never returned) keeps its staging as it is.
                if (System.Threading.Volatile.Read(ref pool[i].inUse) != 0)
                    continue;
                List<ulong> staging = pool[i].qwords;
                staging.Clear();
                System.Runtime.InteropServices.CollectionsMarshal.SetCount(staging, staging.Capacity);
                fixed (ulong* p = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(staging))
                    PageRelease.Clear(p, (nuint)staging.Count * sizeof(ulong));
                staging.Clear();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static ulong MixHash(ulong acc, ulong value) =>
            BitOperations.RotateLeft(acc ^ value, 27) * HashMul;

        public int QwordCount => qwords.Count;
        public int RemainingCapacity => qwords.Capacity - qwords.Count;
        public bool HasPending => commands.Count != 0;
        public bool HasUnpublishedData => active && qwords.Count > activeStartQword + activePublishedQwords;
        public List<ulong> Qwords => qwords;
        public List<Command> Commands => commands;

        public void Clear()
        {
            qwords.Clear();
            commands.Clear();
            active = false;
            activeCommand = default;
            activeStartQword = 0;
            activePublishedPixels = 0;
            activeSourceBitOffset = 0;
            activePublishedQwords = 0;
        }

        public void Begin(uint dstBaseBytes, uint dstWidthPixels, uint dstPsm, uint dstX, uint dstY, uint width, uint height)
        {
            if (active)
                Complete();

            activeStartQword = qwords.Count;
            activeCommand = new Command
            {
                DstBaseBytes = dstBaseBytes,
                DstWidthPixels = dstWidthPixels,
                DstPsm = dstPsm,
                DstX = dstX,
                DstY = dstY,
                Width = width,
                Height = height,
            };
            activePublishedPixels = 0;
            activeSourceBitOffset = 0;
            activePublishedQwords = 0;
            active = true;
        }

        public void Resume(uint dstBaseBytes, uint dstWidthPixels, uint dstPsm, uint dstX, uint dstY,
            uint width, uint height, uint remainingPixels, uint pendingPixel, int pendingBytes)
        {
            Clear();
            if (remainingPixels == 0 || width == 0 || height == 0 || BitsPerPixel(dstPsm) == 0)
                return;
            Begin(dstBaseBytes, dstWidthPixels, dstPsm, dstX, dstY, width, height);
            activeCommand.PixelOffset = width * height - remainingPixels;
            if (pendingBytes > 0 && BitsPerPixel(dstPsm) == 24)
            {
                activeSourceBitOffset = (uint)(64 - pendingBytes * 8);
                qwords.Add((ulong)pendingPixel << (int)activeSourceBitOffset);
            }
        }

        public void Append(ulong value)
        {
            if (!active)
                return;
            if (qwords.Count >= qwords.Capacity)
                throw new InvalidOperationException($"Vulkan IMAGE transfer exceeded fixed qword capacity: capacity={qwords.Capacity}");
            qwords.Add(value);
        }

        // Bulk form of Append: large IMAGE runs (texture/backdrop uploads can be
        // hundreds of thousands of qwords in one DMA burst) were going through this
        // one qword at a time -- one List<ulong>.Add call and one managed method-call
        // boundary per qword, on top of the same per-qword cost already paid in
        // GS.WriteHwreg's own dispatch. Measured (PS2_GIF_PERF=1) at ~50% of a full
        // host CPU core, continuously, during a large burst. This does the same
        // append work without paying a full method-call boundary for each one: one
        // bulk list growth/copy for the whole run.
        public unsafe void AppendRange(ulong* source, int offset, int count)
        {
            if (!active || count <= 0)
                return;

            int oldCount = qwords.Count;
            if (count > qwords.Capacity - oldCount)
                throw new InvalidOperationException($"Vulkan IMAGE transfer exceeded fixed qword capacity: required={oldCount + count} capacity={qwords.Capacity}");
            System.Runtime.InteropServices.CollectionsMarshal.SetCount(qwords, oldCount + count);
            Span<ulong> dst = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(qwords).Slice(oldCount, count);
            new ReadOnlySpan<ulong>(source + offset, count).CopyTo(dst);
        }

        public void Complete()
        {
            Publish();
            active = false;
            activeCommand = default;
            activeStartQword = qwords.Count;
            activePublishedPixels = 0;
            activePublishedQwords = 0;
            activeSourceBitOffset = 0;
        }

        // Publish only complete received pixels. A partial 24-bit pixel stays in
        // the retained qword until its remaining bytes arrive.
        public void Publish()
        {
            if (!active || activeCommand.Width == 0 || activeCommand.Height == 0)
                return;
            uint bpp = BitsPerPixel(activeCommand.DstPsm);
            if (bpp == 0)
                return;
            ulong availableBits = (ulong)(qwords.Count - activeStartQword) * 64u;
            if (availableBits <= activeSourceBitOffset)
                return;
            uint availablePixels = (uint)Math.Min((availableBits - activeSourceBitOffset) / bpp,
                (ulong)activeCommand.Width * activeCommand.Height - activeCommand.PixelOffset);
            if (availablePixels <= activePublishedPixels)
                return;
            if (commands.Count >= commands.Capacity)
                throw new InvalidOperationException("Vulkan IMAGE command capacity exceeded");

            ulong sourceBit = activeSourceBitOffset + (ulong)activePublishedPixels * bpp;
            int start = activeStartQword + (int)(sourceBit >> 6);
            Command command = activeCommand;
            uint pixelOffset = activeCommand.PixelOffset + activePublishedPixels;
            command.DstY += pixelOffset / command.Width;
            command.PixelOffset = pixelOffset % command.Width;
            command.PixelCount = availablePixels - activePublishedPixels;
            command.BitsPerPixel = bpp;
            command.Height = (command.PixelOffset + command.PixelCount + command.Width - 1) / command.Width;
            command.SourceBitOffset = (uint)(sourceBit & 63u);
            command.StartQword = (uint)start;
            command.QwordCount = (command.SourceBitOffset + command.PixelCount * bpp + 63u) >> 6;
            command.ContentHash = HashEnabled ? HashCommandPayload(start, (int)command.QwordCount, in command) : 0;
            commands.Add(command);
            activePublishedPixels = availablePixels;
            activePublishedQwords = (int)((activeSourceBitOffset + (ulong)availablePixels * bpp) >> 6);
        }

        private ulong HashCommandPayload(int startQword, int count, in Command command)
        {
            ulong h = HashSeed;
            int end = startQword + count;
            for (int i = startQword; i < end; i++)
                h = MixHash(h, qwords[i]);

            // Fold the destination geometry in: identical bytes landing at a
            // different address, pitch, format or rect are a different result.
            h = MixHash(h, command.DstBaseBytes | ((ulong)command.DstWidthPixels << 32));
            h = MixHash(h, command.DstPsm | ((ulong)command.DstX << 16) | ((ulong)command.DstY << 32));
            h = MixHash(h, command.Width | ((ulong)command.Height << 32));
            return h != 0 ? h : 1UL;
        }

        private static uint BitsPerPixel(uint psm) => psm switch
        {
            0x00 or 0x30 => 32u,
            0x01 or 0x31 => 24u,
            0x02 or 0x0A or 0x32 or 0x3A => 16u,
            0x13 or 0x1B => 8u,
            0x14 or 0x24 or 0x2C => 4u,
            _ => 0u,
        };

        // The GPU dispatch has consumed this batch. Keep an in-progress transfer's raw
        // qwords, if any, but drop completed commands.
        public void MarkSubmitted()
        {
            if (!active)
            {
                qwords.Clear();
                commands.Clear();
                activeStartQword = 0;
                return;
            }

            int keepStart = activeStartQword + activePublishedQwords;
            int keepCount = qwords.Count - keepStart;
            if (keepStart > 0 && keepCount > 0)
            {
                qwords.RemoveRange(0, keepStart);
                activeStartQword = 0;
            }
            else if (keepCount == 0)
            {
                qwords.Clear();
                activeStartQword = 0;
            }

            activeSourceBitOffset = (uint)((activeSourceBitOffset +
                (ulong)activePublishedPixels * BitsPerPixel(activeCommand.DstPsm)) & 63u);
            activeCommand.PixelOffset += activePublishedPixels;
            activePublishedPixels = 0;
            activePublishedQwords = 0;

            commands.Clear();
        }

        // GIF interleave preempting a still-in-progress PATH3 transfer needs to publish
        // what has arrived so far to the GPU thread NOW (as an upload job) while the
        // transfer's remaining qwords keep landing via Append() right after this call
        // returns. Blocking the EE thread on WaitForGpuJobsIdle() until the GPU thread
        // drained its ENTIRE backlog just to make that safe was a full stop-the-world
        // sync point hit on every interleave, not a narrow/rare path -- same shape as
        // MarkSubmitted's "keep the in-progress remainder, drop what's already
        // published" logic below, just handing the remainder to a NEW instance instead
        // of mutating this one in place, so this instance can go to the GPU thread for
        // upload while the new one keeps accumulating without blocking anything.
        public VkImageTransferQueue SplitActiveTransfer()
        {
            var next = Rent();
            if (!active)
                return next;

            int keepStart = activeStartQword + activePublishedQwords;
            int keepCount = qwords.Count - keepStart;
            if (keepCount > next.qwords.Capacity)
                throw new InvalidOperationException($"Vulkan IMAGE split exceeded fixed qword capacity: required={keepCount} capacity={next.qwords.Capacity}");
            if (keepCount != 0)
            {
                System.Runtime.InteropServices.CollectionsMarshal.SetCount(next.qwords, keepCount);
                System.Runtime.InteropServices.CollectionsMarshal.AsSpan(qwords).Slice(keepStart, keepCount)
                    .CopyTo(System.Runtime.InteropServices.CollectionsMarshal.AsSpan(next.qwords));
            }
            next.active = true;
            next.activeCommand = activeCommand;
            next.activeCommand.PixelOffset += activePublishedPixels;
            next.activeSourceBitOffset = (uint)((activeSourceBitOffset +
                (ulong)activePublishedPixels * BitsPerPixel(activeCommand.DstPsm)) & 63u);
            next.activeStartQword = 0;
            next.activePublishedPixels = 0;
            next.activePublishedQwords = 0;
            return next;
        }
    }
}
