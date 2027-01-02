using System;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace PX86.PS2Emulator.GS
{
    // ==================================================================================
    //  The GS front end on the GPU worker.
    //
    //  The GS is write-only to the EE apart from CSR / SIGLBLID (snapshots the emulation
    //  thread owns) and local->host transfers. So the draw side of the front end -- GS
    //  registers, PRIM, the vertex kernels, state application, batching, host->local
    //  IMAGE -- runs behind an ordered queue on the existing Vulkan worker thread: the
    //  emulation thread copies what it hands over into the queue and goes on.
    //
    //  The queue is the order. The worker runs one record, then a job, then the next
    //  record: the jobs a record produces land behind those already queued, which is an
    //  order the old two-thread pipeline (front end on the emulation thread, jobs on the
    //  worker, any lag between them) could also take.
    //
    //  Everything the emulation thread still does to front state -- what the EE can see
    //  (SIGNAL/FINISH/LABEL, TRXDIR and local->host transfers, privileged registers),
    //  presentation, reset, savestates -- first drains the queue (SyncFront) and then
    //  runs inline exactly as before, while the worker leaves the front state alone.
    //  Queue positions are published with release/acquire: whichever thread runs the
    //  front end next sees everything the last one did.
    // ==================================================================================
    internal unsafe partial class PS2Vulkan
    {
        internal const int FrontQueueBytes = 16 << 20;          // a power of two
        // Past this much the queue starts over at its first byte once the worker has nearly
        // caught up, so the same memory is used again while a processor's cache still holds
        // it. Marching through all of it wrote megabytes of cold memory every frame, which
        // pushed everything else (the CPUs' own code first) out of a small shared cache. The
        // full size stays for the frames in which the worker does fall behind. Looked at once
        // per FrontRewindStep, as it reads the worker's position.
        // How far ahead of a record's vertices the worker asks for them: another core wrote them,
        // and a processor's own read-ahead stops at each 4 KB page.
        internal const int ReadAheadBytes = 512;
        internal const int FrontRewindBytes = 1 << 20, FrontRewindStep = 1 << 16;

        // One queue for the process (the emitted GIF publish addresses it): the records, the
        // positions ([0] tail, [8] head), and the worker's wake cells (see VkHardwareRenderer).
        // Allocated once, with the class.
        internal static readonly byte* FrontQueueData = (byte*)NativeMemory.AlignedAlloc(FrontQueueBytes, 64);
        // One block, a cache line per writer, which the emitted publish reaches from one address:
        // [0] tail, [1] the head last read; [8] the worker's head; [16] FrontCellLimit: a record
        // ending at or before this tail needs no look at the ring's end, the rewind or the
        // worker's head (the emitted reserve sets it; tails only grow, so it stays true whoever
        // queues), [17] the records' address, [18] the pending tag, [19] where a recent record starts
        // (the emitted reserve sets it with the limit); [24] on, the wake cells.
        internal const int FrontCellLimit = 16, FrontCellData = 17, FrontCellPendingTag = 18, FrontCellRecent = 19, FrontCellWake = 24;
        internal static readonly long* FrontQueuePositions = AllocFrontCells();
        internal static readonly long* FrontWakeCells = FrontQueuePositions + FrontCellWake;
        private static long* AllocFrontCells()
        {
            long* cells = (long*)NativeMemory.AlignedAlloc(256, 64);
            new Span<long>(cells, 32).Clear();
            cells[FrontCellData] = (long)FrontQueueData;
            // No worker yet: its parked flag is a cell that stays 0.
            cells[FrontCellWake + 1] = (long)(cells + FrontCellWake + 7);
            return cells;
        }
        // A parked worker is woken for queued records once this many bytes have come in since
        // it parked ([4] = the tail it parked at), as GPU jobs wake it per GpuWakeBatch: a wake
        // per record made it park and wake for every short gap between the EE's packets, a
        // SetEvent each time. Everything that waits for the worker wakes it at once (SyncFront,
        // the present wait, a full queue), and the park itself times out.
        internal const int FrontWakeBatchBytes = 256 << 10;
        // Read by the emitted publish: nonzero while the worker consumes the queue.
        internal static readonly int* FrontQueueLive = AllocFrontLive();
        private static int* AllocFrontLive()
        {
            int* live = (int*)NativeMemory.AlignedAlloc(64, 64);
            NativeMemory.Clear(live, 64);
            return live;
        }
        // A GIFtag's GS side not queued yet: bit 0 BeginGifTag, bit 1 PRE PRIM, bits 8-18 the
        // PRIM value; 0 none. The emitted publish sets it at the tag and carries it in the
        // header of the run that follows (FrontRecordHeader.D); anything else queued first
        // queues it as its own records before itself (FlushPendingTag).
        internal static readonly long* FrontPendingTag = FrontQueuePositions + FrontCellPendingTag;

        private enum FrontRecord : int
        {
            Pad = 0,
            Packed,          // A qwords, B regCount, C startRegIndex; regs[16] then the payload
            Ad,              // A qwords
            Reglist,         // A pairs
            Image,           // A qwords
            ImageQword,      // C lo, D hi
            BeginTag,
            Register,        // A reg, C value
            Register128,     // A reg, C lo, D hi
            FlushImageRows,
            FlushPending,
            PackedTags,      // A qwords: whole PATH1 packets as VU1 kicked them, each a PACKED
                             // GIFtag (FLG 0, every descriptor one WritePackedRegisterQwords
                             // batches) and its payload
            Present,         // a vblank's present (PS2Vulkan.QueuedPresent)
            ClearFrameDirty, // the vblank's frame-dirtiness reset, where no present goes with it
            PcrtcWrite,      // A offset, C value: a PCRTC display register write
            Download,        // A qwords, C the staging buffer: a local->host transfer's drain
            GifReset,        // NotifyGifReset
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FrontRecordHeader
        {
            public FrontRecord Kind;
            public int Bytes;                // the whole record, 16-byte multiple
            public int A, B;
            public ulong C, D;
        }

        private byte* frontQueue;
        // [0] tail and [1] the last head the producer read (both the emulation thread's),
        // [8] head (the worker's), a cache line apart. The producer reads the worker's head
        // only when the one it last read leaves no room.
        private long* frontQueueIndex;
        private bool frontQueueActive;
        private long frontQueueReserveTail;

        // Set on the worker while it runs a record: the renderer's "on the worker, inside a
        // job" shortcuts do not apply to front-end work; the GPU jobs a record produces run
        // at once behind the ones ahead of them (VkHardwareRenderer.RunFromFront), and a wait
        // for them runs them.
        internal static bool InFrontRecord;
        // Inside a queued present, which runs under the producer's MXCSR: GPU jobs queued
        // there go through the job ring (to run under the worker's own), not straight away.
        internal static bool InFrontPresent;

        private void StartFrontQueue()
        {
            if (vkRenderer == null || frontQueueActive)
                return;
            frontQueue = FrontQueueData;
            frontQueueIndex = FrontQueuePositions;
            frontQueueIndex[0] = 0;
            frontQueueIndex[1] = 0;
            frontQueueIndex[8] = 0;
            frontQueueIndex[FrontCellLimit] = 0;
            frontQueueIndex[FrontCellRecent] = 0;
            lastPresentTail = 0;
            *FrontPendingTag = 0;
            vkRenderer.FrontRunOne = FrontRunOne;
            vkRenderer.FrontPending = FrontPending;
            SyncPcrtcShadow();
            frontQueueActive = true;
            *FrontQueueLive = 1;
        }

        // On the emulation thread with the queue up: front-end work is queued, not run.
        private bool QueueFront
        {
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            get => frontQueueActive && !vkRenderer.IsGpuWorkerThread;
        }

        private bool FrontPending() =>
            Volatile.Read(ref frontQueueIndex[8]) != Volatile.Read(ref frontQueueIndex[0]);

        // The emulation thread, before it touches front state itself: every record queued
        // so far has run (and the worker is not inside one).
        internal void SyncFront()
        {
            if (!QueueFront)
                return;
            if (*FrontPendingTag != 0)
                FlushPendingTag();
            long tail = frontQueueIndex[0];
            if (Volatile.Read(ref frontQueueIndex[8]) == tail)
                return;
            vkRenderer.WakeGpuWorker();
            int spins = 0;
            while (Volatile.Read(ref frontQueueIndex[8]) != tail)
            {
                if (++spins < 64)
                    Thread.SpinWait(20);
                else
                {
                    vkRenderer.WakeGpuWorker();
                    Thread.SpinWait(20);
                }
            }
        }

        // The queue position past the last queued present.
        private long lastPresentTail;

        // The emulation thread, having queued a present: the worker is let run one frame behind,
        // no more -- it must have finished the previous frame's present before the next frame
        // is produced. Host pacing only: nothing the EE sees waits on it.
        private void WaitForPreviousPresent()
        {
            long previous = lastPresentTail;
            lastPresentTail = frontQueueIndex[0];
            if (Volatile.Read(ref frontQueueIndex[8]) >= previous)
                return;
            vkRenderer.WakeGpuWorker();
            int spins = 0;
            while (Volatile.Read(ref frontQueueIndex[8]) < previous)
            {
                if (++spins < 64)
                    Thread.SpinWait(20);
                else
                {
                    vkRenderer.WakeGpuWorker();
                    Thread.SpinWait(20);
                }
            }
        }

        // Room for a record of payloadBytes; returns its payload (after the header) and
        // the header. Waits while the worker frees room. FrontCommit publishes it.
        private byte* FrontReserve(FrontRecord kind, int payloadBytes, out FrontRecordHeader* header)
        {
            if (*FrontPendingTag != 0)
                FlushPendingTag();
            int bytes = (sizeof(FrontRecordHeader) + payloadBytes + 15) & ~15;
            long tail = frontQueueIndex[0];
            int at = (int)(tail & (FrontQueueBytes - 1));
            int pad = at + bytes > FrontQueueBytes ? FrontQueueBytes - at : 0;
            if (pad == 0 && at >= FrontRewindBytes && (at & (FrontRewindStep - 1)) + bytes > FrontRewindStep)
            {
                long waiting = tail - (frontQueueIndex[1] = Volatile.Read(ref frontQueueIndex[8]));
                if (waiting * 2 + bytes <= at)
                    pad = FrontQueueBytes - at;
            }
            long end = tail + pad + bytes;
            if (end - frontQueueIndex[1] > FrontQueueBytes)
            {
                while (end - (frontQueueIndex[1] = Volatile.Read(ref frontQueueIndex[8])) > FrontQueueBytes)
                {
                    vkRenderer.WakeGpuWorker();
                    Thread.SpinWait(20);
                }
            }
            if (pad != 0)
            {
                FrontRecordHeader* p = (FrontRecordHeader*)(frontQueue + at);
                p->Kind = FrontRecord.Pad;
                p->Bytes = pad;
                tail += pad;
                at = 0;
            }
            header = (FrontRecordHeader*)(frontQueue + at);
            header->Kind = kind;
            header->Bytes = bytes;
            header->D = 0;               // a run's carried tag: none unless the producer sets one
            frontQueueReserveTail = tail + bytes;
            return (byte*)(header + 1);
        }

        // The pending tag's GS side as its own records (BeginGifTag, then PRE PRIM).
        private void FlushPendingTag()
        {
            long t = *FrontPendingTag;
            *FrontPendingTag = 0;
            if ((t & 1) != 0)
                QueueSimple(FrontRecord.BeginTag);
            if ((t & 2) != 0)
                QueueSimple(FrontRecord.Register, 0, (ulong)((t >> 8) & 0x7FF));
        }

        // The worker: the tag a run record carries (FrontRecordHeader.D), before the run.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void ApplyCarriedTag(ulong t)
        {
            if ((t & 1) != 0)
                BeginGifTag();
            if ((t & 2) != 0)
                WriteGifRegister(GIF_PRIM, (t >> 8) & 0x7FF);
        }

        // The worker: a PackedTags record, packet by packet -- what the emitted publish queues
        // for each of them (GIFx86Path1's tag subroutine and run): a tag with a payload is
        // BeginGifTag, PRE PRIM, then its whole payload as one PACKED run from its first
        // register; a tag without one does nothing on the GS side.
        private void RunPackedTags(ulong* words, int qwords)
        {
            byte* regs = stackalloc byte[16];
            int at = 0;
            while (at < qwords)
            {
                ulong lo = words[at * 2], hi = words[at * 2 + 1];
                at++;
                int nloop = (int)(lo & 0x7FFF);
                if (nloop == 0)
                    continue;
                int nreg = (int)(lo >> 60);
                if (nreg == 0)
                    nreg = 16;
                BeginGifTag();
                if (((lo >> 46) & 1) != 0)
                    WriteGifRegister(GIF_PRIM, (lo >> 47) & 0x7FF);
                for (int i = 0; i < 16; i++)
                    regs[i] = (byte)((hi >> (i * 4)) & 0xF);
                int payload = nloop * nreg;
                WritePackedRegisterQwords(words + at * 2, 0, payload, regs, nreg, 0);
                at += payload;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private void FrontCommit()
        {
            long tail = frontQueueReserveTail;
            Volatile.Write(ref frontQueueIndex[0], tail);
            vkRenderer.WakeGpuWorkerForFront(tail);
        }

        // The worker: run the oldest record. False when none waits. The empty test on its own:
        // the worker loop asks on every pass, and the record body's frame (its zeroed locals)
        // is set up only when there is a record to run.
        private bool FrontRunOne()
        {
            long head = frontQueueIndex[8];
            if (head == Volatile.Read(ref frontQueueIndex[0]))
                return false;
            return FrontRunRecord(head);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
        private bool FrontRunRecord(long head)
        {
            FrontRecordHeader* h = (FrontRecordHeader*)(frontQueue + (head & (FrontQueueBytes - 1)));
            byte* p = (byte*)(h + 1);
            InFrontRecord = true;
            try
            {
                switch (h->Kind)
                {
                    case FrontRecord.Pad:
                        break;
                    case FrontRecord.Packed:
                        if (h->D != 0)
                            ApplyCarriedTag(h->D);
                        WritePackedRegisterQwords((ulong*)(p + 16), 0, h->A, p, h->B, (int)h->C);
                        break;
                    case FrontRecord.Ad:
                        if (h->D != 0)
                            ApplyCarriedTag(h->D);
                        WriteGifAdQwords((ulong*)p, 0, h->A);
                        break;
                    case FrontRecord.Reglist:
                        WriteGifReglistPairs((ulong*)p, h->A);
                        break;
                    case FrontRecord.Image:
                        WriteGifImageQwords((ulong*)p, 0, h->A);
                        break;
                    case FrontRecord.ImageQword:
                        WriteGifImageQword(h->C, h->D);
                        break;
                    case FrontRecord.BeginTag:
                        BeginGifTag();
                        break;
                    case FrontRecord.Register:
                        WriteGifRegister((uint)h->A, h->C);
                        break;
                    case FrontRecord.Register128:
                        WritePackedRegister128((uint)h->A, h->C, h->D);
                        break;
                    case FrontRecord.FlushImageRows:
                        FlushVulkanImageTransferRowsForGifInterleave();
                        break;
                    case FrontRecord.FlushPending:
                        VkFlushPendingPrims();
                        break;
                    case FrontRecord.Present:
                        RunQueuedPresent((QueuedPresent*)p);
                        break;
                    case FrontRecord.PcrtcWrite:
                        ApplyPrivilegedWrite((uint)h->A, h->C);
                        break;
                    case FrontRecord.GifReset:
                        NotifyGifReset();
                        break;
                    case FrontRecord.Download:
                        if (!TryPlanDownload((uint*)h->C, (uint)h->A * 4))
                            ReadImageDownloadQwords((uint*)h->C, 0, h->A);
                        break;
                    case FrontRecord.ClearFrameDirty:
                        frameDirty = false;
                        displaySelectionDirty = false;
                        break;
                    case FrontRecord.PackedTags:
                        if (h->D != 0)
                            ApplyCarriedTag(h->D);
                        RunPackedTags((ulong*)p, h->A);
                        break;
                }
            }
            finally
            {
                InFrontRecord = false;
            }
            Volatile.Write(ref frontQueueIndex[8], head + h->Bytes);
            return true;
        }

        // ---- what the EE can see, decided on the emulation thread ----
        // SIGNAL / FINISH / LABEL raise or record CSR events and IRQs at their place in the
        // stream; TRXDIR starts a transfer the EE may read back. A write of one of these runs
        // inline after the queue drains, except a TRXDIR = 1 PS2Vulkan.Downloads can queue.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static bool FrontRegisterIsGuestVisible(uint reg, ulong value)
        {
            reg &= 0x7F;
            return reg == 0x60 || reg == 0x61 || reg == 0x62 || (reg == 0x53 && !((value & 3) == 0 || (value & 3) == 2));
        }

        private static bool FrontAdPairsGuestVisible(ulong* words, int qwords)
        {
            for (int i = 0; i < qwords; i++)
                if (FrontRegisterIsGuestVisible((uint)words[i * 2 + 1], words[i * 2]))
                    return true;
            return false;
        }

        // ---- producers (the public entry points' queued forms) ----
        private void QueuePacked(ulong* words, int qwordCount, byte* regs, int regCount, int startRegIndex)
        {
            byte* p = FrontReserve(FrontRecord.Packed, 16 + qwordCount * 16, out FrontRecordHeader* h);
            h->A = qwordCount; h->B = regCount; h->C = (ulong)startRegIndex;
            for (int i = 0; i < 16; i++)
                p[i] = i < regCount ? regs[i] : (byte)0;
            Buffer.MemoryCopy(words, p + 16, qwordCount * 16, qwordCount * 16);
            FrontCommit();
        }

        private void QueueWords(FrontRecord kind, ulong* words, int qwords)
        {
            byte* p = FrontReserve(kind, qwords * 16, out FrontRecordHeader* h);
            h->A = qwords;
            Buffer.MemoryCopy(words, p, qwords * 16, qwords * 16);
            FrontCommit();
        }

        private void QueueSimple(FrontRecord kind, int a = 0, ulong c = 0, ulong d = 0)
        {
            FrontReserve(kind, 0, out FrontRecordHeader* h);
            h->A = a; h->C = c; h->D = d;
            FrontCommit();
        }
    }
}
