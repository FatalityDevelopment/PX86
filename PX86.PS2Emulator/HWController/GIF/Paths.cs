using PX86;
using PX86.PS2Emulator.Memory;
using PX86.PS2Emulator.GS;
using PX86.PS2Emulator.HWController.X86;
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Threading;
using System.Text;

namespace PX86.PS2Emulator.HWController
{
    internal unsafe partial class Gif
    {
        private bool inlineDrainInProgress { get => runState->InlineDrainInProgress != 0; set => runState->InlineDrainInProgress = value ? 1 : 0; }
        private bool vif1ResumePending { get => runState->Vif1ResumePending != 0; set => runState->Vif1ResumePending = value ? 1 : 0; }
        private bool presentDmaResumeScheduled { get => runState->PresentDmaResumeScheduled != 0; set => runState->PresentDmaResumeScheduled = value ? 1 : 0; }
        private Action presentDmaResume;
        private bool path3StatusPending { get => runState->Path3StatusPending != 0; set => runState->Path3StatusPending = value ? 1 : 0; }
        private ref ulong path3StatusGeneration => ref runState->Path3StatusGeneration;
        private readonly Action<ulong> path3StatusRetire;

        // A fresh GS SIGNAL is observable by the EE concurrently with GIF execution on
        // hardware. Our GIF parser runs synchronously on the emulation thread, so if it
        // continues draining in the same call it can reach a second SIGNAL before the EE
        // has any opportunity to acknowledge the first, manufacturing a collision.
        // This is a scheduler-yield latch only; it is not GIF stopped/PSE state.
        private bool signalSchedulerYieldPending { get => runState->SignalSchedulerYieldPending != 0; set => runState->SignalSchedulerYieldPending = value ? 1 : 0; }

        private void DrainInline(int qwordBudget = int.MaxValue, int cycleBudget = int.MaxValue)
        {
            if (inlineDrainInProgress || signalSchedulerYieldPending)
                return;
            inlineDrainInProgress = true;

            try
            {
                AdvanceQueuedPathsCore(qwordBudget, cycleBudget);
            }
            finally
            {
                inlineDrainInProgress = false;
            }
            ResumeDrainedDma();
        }

        private void ResumeDrainedDma()
        {
            if (vif1ResumePending)
            {
                vif1ResumePending = false;
                if (Vif.Vif1WaitsOnGif)
                {
                    Dmac.ResumeVif1();
                }
            }
            if (path3DrainWake && path3Queue.Count == 0)
            {
                path3DrainWake = false;
                Dmac.ResumeGifPath3();
            }
        }

        // D2 is holding its completion until PATH3 has taken everything it queued.
        private bool path3DrainWake { get => runState->Path3DrainWake != 0; set => runState->Path3DrainWake = value ? 1 : 0; }
        private bool path2TransferEndPending { get => runState->Path2TransferEndPending != 0; set => runState->Path2TransferEndPending = value ? 1 : 0; }
        internal bool Path3Queued => path3Queue.Count != 0;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool PathExecutionBusySynchronous(int path)
        {
            GifPathState ps = paths[path];

            if (path == 1 && path1StagedPending != 0)
                return true;
            if (path == 2 && path2StagedPending != 0)
                return true;

            QwordRing q = path == 1 ? path1Queue : path == 2 ? path2Queue : path3Queue;
            if (q.Count != 0)
                return true;

            return !ps.ExpectingTag && ps.Nloop != 0;
        }

        internal bool IsPath1Or2BusySynchronous
        {
            get
            {
                if (Volatile.Read(ref runState->PendingPath1Publications) != 0)
                    return true;
                return PathExecutionBusySynchronous(1) || PathExecutionBusySynchronous(2);
            }
        }

        internal bool IsAnyPathBusySynchronous
        {
            get
            {
                if (Volatile.Read(ref runState->PendingPath1Publications) != 0)
                    return true;
                return PathExecutionBusySynchronous(1) || PathExecutionBusySynchronous(2) ||
                    (PathExecutionBusySynchronous(3) &&
                     !(((mode & 0x1u) != 0 && !Path3ActivePacketInProgress) || Path3MaskBlocksNow));
            }
        }

        internal void WakeDmacWhenPath3Drained() => path3DrainWake = true;

        public void DrainBeforePresent() =>
            DrainInline(System.Math.Max(1, path1Queue.Count + path2Queue.Count + path3Queue.Count));

        // Service only a slice toward the vsync point on the presentation caller. The
        // drain that reaches the point presents the frame; until then GS comes back on
        // its next advance.
        internal void DrainTowardPresentPoint(int budget)
        {
            if (inlineDrainInProgress || budget <= 0)
                return;
            inlineDrainInProgress = true;
            try
            {
                AdvanceQueuedPathsCore(budget);
            }
            finally
            {
                inlineDrainInProgress = false;
            }

            // DMA resumes can produce another arbitrarily large GIF burst. Keep
            // those on the event scheduler, outside the present catch-up stack.
            if (!presentDmaResumeScheduled && hw != null &&
                (vif1ResumePending || (path3DrainWake && path3Queue.Count == 0)))
            {
                presentDmaResumeScheduled = true;
                hw.ScheduleEvent(1u, presentDmaResume ??= ResumePresentDma);
            }
        }

        private void ResumePresentDma()
        {
            presentDmaResumeScheduled = false;
            ResumeDrainedDma();
        }

        private void EnqueuePath1Qword(ulong lo, ulong hi)
        {
            path1Queue.Enqueue(new QueuedQword(lo, hi, gifEnqueueSeq++));
            path1Queued = true;
            // No CommitStat() here: DrainInline commits twice on its own -- once from
            // AdvanceQueuedPathsCore's EndStatCommitBatch and again at its tail, after
            // UpdateQueuedFlagsAndFifo -- so a third full BuildStat plus ten register
            // compares before it was pure waste on a path taken once per published
            // batch. A re-entrant DrainInline that returns early still ends up
            // committed, because the outer drain's tail commit runs at depth 0.
            DrainInline();
        }

        private void EnqueuePath2Qword(ulong lo, ulong hi, bool directHl = false)
        {
            EnqueuePath2QwordNoStat(lo, hi, directHl);
            FinishPath2BulkEnqueue();
        }

        private void EnqueuePath3Qword(ulong lo, ulong hi)
        {
            EnqueuePath3QwordNoStat(lo, hi);
            FinishPath3BulkEnqueue();
        }

        private void EnqueuePath2QwordNoStat(ulong lo, ulong hi, bool directHl = false)
        {
            path2Queue.Enqueue(new QueuedQword(lo, hi, gifEnqueueSeq++, directHl ? (byte)1 : (byte)0));
        }

        private void EnqueuePath3QwordNoStat(ulong lo, ulong hi)
        {
            path3Queue.Enqueue(new QueuedQword(lo, hi, gifEnqueueSeq++));
        }

        private void FinishPath2BulkEnqueueNoDrain()
        {
            path2Queued = path2Queue.Count != 0;
            CommitStat();
        }

        private void FinishPath2BulkEnqueue()
        {
            FinishPath2BulkEnqueueNoDrain();
            // The single-qword Enqueue*Qword path picked up DrainInline() when the
            // async worker was removed; this bulk path (how a whole EE-DMA/VIF1-DIRECT
            // chunk actually arrives -- one call per burst, not one per qword) did not.
            // Without it, bulk-enqueued data just sits in path2Queue forever: STAT/P2Q
            // above already reflects it as received, but nothing ever drains it
            // unless some unrelated later single-qword enqueue happens to trigger a
            // drain that sweeps it up as a side effect.
            DrainInline();
        }

        private void FinishPath3BulkEnqueueNoDrain()
        {
            path3Queued = path3Queue.Count != 0;

            // Atomic processing may drain this input before the EE runs again.
            // ReadRegister returns this occupancy once before retiring the latch.
            pendingFifoQwc = Math.Max(pendingFifoQwc, Math.Min(path3Queue.Count, FIFO_QWC_CAPACITY));
            CommitStat();
        }

        private void AdvanceScheduledFifoClear()
        {
            // Legacy savestates can contain this callback. FQC now retires on read.
        }

        private void AdvanceScheduledPath3StatusClear(ulong generation)
        {
            if (!path3StatusPending || generation != path3StatusGeneration)
                return;

            path3StatusPending = false;
            CommitStat();
        }

        private void FinishPath3BulkEnqueue()
        {
            FinishPath3BulkEnqueueNoDrain();
            // See FinishPath2BulkEnqueue -- same gap, same fix.
            DrainInline();
        }

        private bool PathHasQueuedQwords(int path)
        {
            return path switch
            {
                1 => path1Queue.Count != 0 || path1StagedPending != 0,
                2 => path2Queue.Count != 0 || path2StagedPending != 0,
                3 => path3Queue.Count != 0,
                _ => false,
            };
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool CanDrainPath2Head()
        {
            if (path2Queue.Count == 0)
                return false;

            return path2Queue.PeekFlags() == 0 || activePath == 0 || activePath == 2;
        }

        private void UpdateQueuedFlagsAndFifo()
        {
            path1Queued = path1Queue.Count != 0;
            path2Queued = path2Queue.Count != 0;
            path3Queued = path3Queue.Count != 0;
        }

        public void AdvanceQueuedPaths(uint eeCycles = uint.MaxValue)
        {
            if (UseWorker)
            {
                SignalWorker();
                return;
            }

            // A fresh SIGNAL ends the current synchronous GIF slice. Skip exactly one
            // regular GIF service opportunity so the EE gets a scheduling turn to
            // observe/ack CSR.SIGNAL before we can consume another SIGNAL. This models
            // device concurrency without inventing transfer-cycle delays.
            if (signalSchedulerYieldPending)
            {
                signalSchedulerYieldPending = false;
                CommitStat();
                return;
            }

            // The slice's usual case: no path owns the GIF and nothing is queued. Here the
            // drain below picks no path (CanDrainPath2Head is false on an empty ring),
            // retires nothing and schedules nothing; what it does reduces to the queued
            // flags, the STAT commit (its two commits, inside and closing the batch, see
            // the same state) and the DMA wake-ups.
            if (activePath == 0 && path1Queue.Count == 0 && path2Queue.Count == 0 && path3Queue.Count == 0 &&
                presentMark < 0 && !stopped && !inlineDrainInProgress && !path2TransferEndPending &&
                !path3FinishAfterDrain && statCommitBatchDepth == 0)
            {
                UpdateQueuedFlagsAndFifo();
                statCommitPending = false;
                CommitStat();
                ResumeDrainedDma();
            }
            else
                DrainInline(cycleBudget: (int)Math.Min(eeCycles, int.MaxValue));

            // XGKICK is a GIF transfer once issued; it can outlive VU1 micro execution.
            // If VU1 stopped while PATH1 was backpressured, advance one admission-sized
            // batch here on the normal GIF cadence rather than requiring more VU pairs.
            PX86.PS2Emulator.VU.VU1.VU1.instance?.PumpDetachedXgkick();
        }

        // The run walk (DrainOneRun) is the emitted GIF drain's (GIFx86Drain): the bulk walkers
        // and the per-qword parser over a run of the path's input, from words[payloadIndex].
        private int DrainOneRun(ulong* words, int payloadIndex, int runQwords, int lockedPath, ulong firstSequence, ref bool processed)
        {
            int consumed = GIFx86.StepEntry(lockedPath, words + payloadIndex, runQwords, 0);
            if (consumed != 0)
                processed = true;
            return consumed;
        }

        private ref long retiredTotal => ref runState->RetiredTotal;
        private ref long presentMark => ref runState->PresentMark;

        // Always set, even with nothing queued: the point is then already reached, and
        // the first drain after vblank presents before it applies anything the EE queued
        // after servicing the interrupt (the next frame's clear of the buffer just shown).
        internal void MarkPresentPoint() =>
            presentMark = retiredTotal + path1Queue.Count + path2Queue.Count + path3Queue.Count;

        internal void ClearPresentPoint() => presentMark = -1;

        internal bool PresentPointPending => presentMark >= 0;

        // The drain itself -- arbitration, the run walks, the per-qword parser, the present
        // point, the STAT batch and its tail -- is emitted (GIFx86Drain).
        private int AdvanceQueuedPathsCore(int qwordBudget = int.MaxValue, int cycleBudget = int.MaxValue) =>
            GIFx86.DrainEntry(qwordBudget, cycleBudget, PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread ? 0 : 1);

        // The reglist pair buffer the emitted walk builds into (GifRuntimeState.ReglistPairs).
        private const int ReglistPairsPerDrain = 256;

        public void AdvancePath3()
        {
            // Producers never inspect or mutate the worker-owned path rings.
            SignalWorker();
        }



        public void WritePath1Fifo128(ulong lo, ulong hi)
        {
            if (IsPathDisabled(1))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path1Qword, Sequence = seq, Lo = lo, Hi = hi });
                return;
            }
            EnqueuePath1Qword(lo, hi);
        }

        public void WritePath2Fifo128(ulong lo, ulong hi, bool directHl = false)
        {
            if (IsPathDisabled(2))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path2Qword, Sequence = seq, Lo = lo, Hi = hi, Flag = directHl });
                return;
            }
            EnqueuePath2Qword(lo, hi, directHl);
        }

        // Incremental VIF1 DIRECT/DIRECTHL transfer. Enqueue the currently admitted
        // qwords as one batch and immediately run GIF arbitration/consumption before
        // VIF is allowed to consume the next chunk.
        public unsafe int WritePath2Qwords(uint* words, int qwordCount, bool directHl)
        {
            if (qwordCount <= 0 || IsPathDisabled(2))
                return 0;

            if (UseWorker && !IsWorkerThread)
            {
                for (int q = 0; q < qwordCount; q++)
                {
                    uint* w = words + (q << 2);
                    WritePath2Fifo128(((ulong)w[1] << 32) | w[0], ((ulong)w[3] << 32) | w[2], directHl);
                }
                return qwordCount;
            }

            ulong enqueueSeq = ReserveEnqueueSequence(qwordCount);
            int accepted = path2Queue.EnqueueBulkFromPointer(words, qwordCount, ref enqueueSeq, directHl ? (byte)1 : (byte)0);
            if (accepted != 0)
                FinishPath2BulkEnqueue();
            return accepted;
        }




        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static int GetXgkickPacketQwordCount(uint[] vuDataMem, uint qwordAddress)
        {
            uint qword = qwordAddress & 0x3FFu;
            int totalQwords = 0;
            const int MaxVuQwords = 1024;

            while (totalQwords < MaxVuQwords)
            {
                uint wordIndex = (qword << 2) & 0x0FFFu;
                uint w0 = vuDataMem[wordIndex];
                uint w1 = vuDataMem[(wordIndex + 1u) & 0x0FFFu];
                ulong lo = ((ulong)w1 << 32) | w0;

                uint nloop = (uint)(lo & 0x7FFFu);
                bool eop = (lo & 0x8000u) != 0;
                uint flg = (uint)((lo >> 58) & 0x3u);
                uint nreg = (uint)((lo >> 60) & 0xFu);
                if (nreg == 0)
                    nreg = 16;

                uint payloadQwords = flg switch
                {
                    0u => nloop * nreg,
                    1u => ((nloop * nreg) + 1u) >> 1,
                    _ => nloop
                };

                int packetQwords = checked(1 + (int)payloadQwords);
                if (packetQwords > MaxVuQwords - totalQwords)
                    return 0;

                totalQwords += packetQwords;
                qword = (qword + (uint)packetQwords) & 0x3FFu;

                if (eop)
                    break;
            }

            return totalQwords;
        }

        public void XgkickPath1QwordsFromVuMemory(uint[] vuDataMem, uint qwordAddress, int qwordCount, bool countKick = false)
        {
            if (vuDataMem == null || vuDataMem.Length == 0 || qwordCount <= 0 || IsPathDisabled(1))
                return;

            uint startQword = qwordAddress & 0x3FFu;
            if (qwordCount > 1024)
                qwordCount = 1024;

            if (UseWorker && !IsWorkerThread)
            {
                int wordCount = qwordCount << 2;
                uint[] copy = ArrayPool<uint>.Shared.Rent(wordCount);

                int firstQwords = qwordCount;
                int wrapLimit = 1024 - (int)startQword;
                if (firstQwords > wrapLimit)
                    firstQwords = wrapLimit;

                int secondQwords = qwordCount - firstQwords;

                NativeHelpers.CopyUnmanaged(
                    vuDataMem,
                    checked(startQword << 4),
                    copy,
                    0,
                    checked((uint)firstQwords << 4));

                if (secondQwords != 0)
                {
                    NativeHelpers.CopyUnmanaged(
                        vuDataMem,
                        0,
                        copy,
                        checked((uint)firstQwords << 4),
                        checked((uint)secondQwords << 4));
                }

                Interlocked.Increment(ref runState->PendingPath1Publications);
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand
                {
                    Type = WorkerCommandType.XgkickPath1,
                    Sequence = seq,
                    Words = copy,
                    Count = qwordCount,
                    Flag = countKick,
                    A = startQword,
                    B = uint.MaxValue
                });
                return;
            }

            int directFirstQwords = qwordCount;
            int directWrapLimit = 1024 - (int)startQword;
            if (directFirstQwords > directWrapLimit)
                directFirstQwords = directWrapLimit;

            int directSecondQwords = qwordCount - directFirstQwords;


            // The ring write is emitted code when the source is VU1's data memory,
            // which the VU1 recompiler already pins, so the copy, the publication
            // sequence and the flag byte are all written natively. The publication
            // counter lives in the runtime state, so both halves agree on it.
            ulong nativeSource = ReferenceEquals(vuDataMem, RAM.VU1_DATA)
                ? (ulong)PX86.PS2Emulator.VU.VU1.VU1_JITx86.DataBase.ToInt64()
                : 0ul;
            if (nativeSource != 0 && EnqueuePath1X86 != null)
            {
                runState->EnqueueSeq = gifEnqueueSeq;
                EnqueuePath1X86(nativeSource, (int)(startQword << 2), directFirstQwords, 0);
                if (directSecondQwords != 0)
                    EnqueuePath1X86(nativeSource, 0, directSecondQwords, 0);
                gifEnqueueSeq = runState->EnqueueSeq;
            }
            else
            {
                // Claim this block of publication numbers in one atomic step: with VU1 on its
            // own thread, PATH1 and PATH3 bump the same counter from two threads.
            // Both halves of a wrapped packet come out of one claim so they stay
                // consecutive.
                ulong enqueueSeq = ReserveEnqueueSequence(directFirstQwords + directSecondQwords);
                path1Queue.EnqueueBulkFromWords(vuDataMem, (int)(startQword << 2), directFirstQwords, ref enqueueSeq);
                if (directSecondQwords != 0)
                    path1Queue.EnqueueBulkFromWords(vuDataMem, 0, directSecondQwords, ref enqueueSeq);
            }

            path1Queued = true;
            // No CommitStat() here: DrainInline commits twice on its own -- once from
            // AdvanceQueuedPathsCore's EndStatCommitBatch and again at its tail, after
            // UpdateQueuedFlagsAndFifo -- so a third full BuildStat plus ten register
            // compares before it was pure waste on a path taken once per published
            // batch. A re-entrant DrainInline that returns early still ends up
            // committed, because the outer drain's tail commit runs at depth 0.
            // Publish only when this is VU1's own thread: the drain walks the rings into
            // the GS, and exactly one thread may do that. The EE picks it up from its sync.
            if (!PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread)
                DrainInline();
        }

        // Qwords of a staged XGKICK batch the GIF is consuming in place (XgkickPath1Staged).
        // While they are being consumed they count as queued PATH1 input, exactly as they
        // would sitting in path1Queue: CompletePathPayload keeps PATH1 owning the GIF across
        // a packet boundary of one transfer only while more PATH1 input is queued.
        private ref int path1StagedPending => ref runState->Path1StagedPending;

        /// <summary>
        /// A batch VU1's XGKICK drain staged. When PATH1 would be drained the moment it was
        /// queued anyway -- nothing ahead of it on PATH1, the GIF idle or already PATH1's,
        /// not stopped, and this the thread that drains -- the batch is consumed straight
        /// out of the staging buffer by the same run walkers the ring drain uses, instead
        /// of being copied into path1Queue, sequence-filled, flag-filled and walked back out.
        /// Anything else goes through the ring exactly as before.
        /// </summary>
        public void XgkickPath1Staged(ulong* staged, int qwordCount, bool countKick)
        {
            if (qwordCount <= 0 || IsPathDisabled(1))
                return;
            if (qwordCount > 2048)
                qwordCount = 2048;

            bool onVuThread = PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread;
            if (onVuThread || inlineDrainInProgress || stopped || signalSchedulerYieldPending || presentMark >= 0 ||
                path1Queue.Count != 0 || (activePath != 0 && activePath != 1))
            {
                ulong enqueueSeq = ReserveEnqueueSequence(qwordCount);
                path1Queue.EnqueueBulkFromPointer((uint*)staged, qwordCount, ref enqueueSeq);
                path1Queued = true;
                if (!onVuThread)
                    DrainInline();
                return;
            }

            inlineDrainInProgress = true;
            path1Queued = true;

            BeginStatCommitBatch();
            ContinueStagedPath1(staged, qwordCount, 0, false, true);
        }

        /// <summary>
        /// The rest of a staged publish, from <paramref name="consumed"/> on: the idle tag
        /// step when <paramref name="tagStepPending"/>, then the run walk, the tail and the
        /// wake-ups. The emitted PATH1 publish (GIFx86Path1) hands over here at a run
        /// boundary, with the state exactly as this method would have left it there.
        /// </summary>
        internal void ContinueStagedPath1(ulong* staged, int qwordCount, int consumed, bool processed, bool tagStepPending)
        {
            // An idle GIF takes the tag first, as the ring drain's arbitration step does
            // with the one qword it dequeues; that is what makes PATH1 the owner.
            if (tagStepPending && activePath == 0)
            {
                path1StagedPending = qwordCount - 1;
                WriteFifo128ForPath(staged[0], staged[1], 1);
                consumed = 1;
                processed = true;
            }
            if (consumed < qwordCount && activePath == 1 && !stopped && !signalSchedulerYieldPending)
            {
                path1StagedPending = qwordCount - consumed;
                consumed += DrainOneRun(staged, consumed << 1, qwordCount - consumed, 1, 0UL, ref processed);
            }
            path1StagedPending = 0;

            // Whatever the GIF stopped short of (a SIGNAL stall) waits in the ring, in order.
            if (consumed < qwordCount)
            {
                ulong leftoverSeq = ReserveEnqueueSequence(qwordCount - consumed);
                path1Queue.EnqueueBulkFromPointer((uint*)(staged + (consumed << 1)), qwordCount - consumed, ref leftoverSeq);
            }

            bool nothingElseQueued = path1Queue.Count == 0 && path2Queue.Count == 0 && path3Queue.Count == 0;
            if (nothingElseQueued)
            {
                // The ring drain's tail for an emptied PATH1 with nothing else runnable:
                // release a stale ownership, settle the queued flags, retire a finished
                // packet -- all inside the batch, so it commits once.
                if (activePath == 1 && !(PX86.PS2Emulator.VU.VU1.VU1.instance?.XgkickActive ?? false))
                    TryFinishEndedPath1Xgkick();
                UpdateQueuedFlagsAndFifo();
                if (activePath >= 1 && activePath <= 3 && paths[activePath].Nloop == 0 && paths[activePath].Eop)
                    activePath = 0;
                CommitStat();
            }
            EndStatCommitBatch();
            inlineDrainInProgress = false;

            if (!nothingElseQueued)
            {
                // Other work is waiting: the full drain arbitrates it, as it would have
                // straight after this run.
                DrainInline();
                if (processed && (PX86.PS2Emulator.GS.PS2Vulkan.instance?.HasPendingGsFinish ?? false))
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
                return;
            }

            FinishStagedPath1(processed);
        }

        // Qwords of a PATH2 (DIRECT/DIRECTHL) burst the GIF is consuming in place
        // (Path2Staged): they count as queued PATH2 input while they are consumed, as they
        // would sitting in path2Queue.
        private ref int path2StagedPending => ref runState->Path2StagedPending;

        /// <summary>
        /// A VIF1 DIRECT/DIRECTHL burst, consumed straight out of EE memory when the ring
        /// drain would take it the moment it was queued and nothing else could interleave:
        /// no path queued, the GIF idle or PATH2's, not stopped, no SIGNAL yield, no present
        /// point waiting, this the draining thread. The same steps as that drain -- the idle
        /// tag step, PATH2's runs through DrainOneRun, a tag step at each packet boundary --
        /// and the same tail, without the copy into path2Queue, its sequence fill and the
        /// arbitration around it. Returns false (nothing done) for anything else: the caller
        /// queues the burst as before.
        /// </summary>
        internal bool Path2Staged(ulong* words, int qwordCount, bool directHl)
        {
            if (qwordCount <= 0 || UseWorker || inlineDrainInProgress || stopped || signalSchedulerYieldPending ||
                presentMark >= 0 || path1Queue.Count != 0 || path2Queue.Count != 0 || path3Queue.Count != 0 ||
                (activePath != 0 && activePath != 2) || PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread)
                return false;

            if (PublishPath2X86 != null && OperatingSystem.IsWindows())
                return PublishPath2X86(qwordCount, words, directHl ? 1 : 0) != 0 || Path2StagedEntered(words, qwordCount, directHl);
            return Path2StagedEntered(words, qwordCount, directHl);
        }

        // The emitted PATH2 publish (GIFx86Path1, path 2) when built: it takes what it owns and
        // returns 1, or 0 having touched nothing.
        internal delegate* unmanaged[Cdecl]<int, ulong*, int, int> PublishPath2X86;

        private bool Path2StagedEntered(ulong* words, int qwordCount, bool directHl)
        {
            inlineDrainInProgress = true;
            path2Queued = true;
            BeginStatCommitBatch();
            Path2StagedFrom(words, qwordCount, directHl, 0, false);
            return true;
        }

        /// <summary>
        /// Path2Staged from <paramref name="consumed"/> on, inside its stat batch: the walk and
        /// the drain tail. The emitted PATH2 publish hands over here at a run boundary with the
        /// state exactly as this method would have left it there.
        /// </summary>
        internal void Path2StagedFrom(ulong* words, int qwordCount, bool directHl, int consumed, bool processed)
        {
            while (consumed < qwordCount && !stopped && !signalSchedulerYieldPending)
            {
                if (activePath == 0)
                {
                    // The arbitration step: PATH2 is the only runnable path, its head the tag.
                    path2StagedPending = qwordCount - consumed - 1;
                    WriteFifo128ForPath(words[consumed << 1], words[(consumed << 1) + 1], 2);
                    consumed++;
                    processed = true;
                    continue;
                }
                if (activePath != 2)
                    break;
                path2StagedPending = qwordCount - consumed;
                int run = DrainOneRun(words, consumed << 1, qwordCount - consumed, 2, 0UL, ref processed);
                consumed += run;
                if (run == 0)
                    break;
            }
            path2StagedPending = 0;

            // What the GIF stopped short of (SIGNAL, a stop) waits in the ring, in order.
            if (consumed < qwordCount)
            {
                ulong leftoverSeq = ReserveEnqueueSequence(qwordCount - consumed);
                path2Queue.EnqueueBulkFromPointer((uint*)(words + (consumed << 1)), qwordCount - consumed,
                    ref leftoverSeq, directHl ? (byte)1 : (byte)0);
            }

            // AdvanceQueuedPathsCore's tail.
            UpdateQueuedFlagsAndFifo();
            SettleEndedPath2Transfer();
            if (activePath >= 1 && activePath <= 3 && paths[activePath].Nloop == 0 && paths[activePath].Eop)
                activePath = 0;
            CommitStat();
            EndStatCommitBatch();
            if (path3FinishAfterDrain && path3Queue.Count == 0)
            {
                path3FinishAfterDrain = false;
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }
            else if (processed && (PX86.PS2Emulator.GS.PS2Vulkan.instance?.HasPendingGsFinish ?? false))
            {
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }
            if (consumed != 0 && path1Queue.Count + path2Queue.Count < FIFO_QWC_CAPACITY)
                vif1ResumePending = true;
            retiredTotal += consumed;
            inlineDrainInProgress = false;
            ResumeDrainedDma();
        }

        // A staged publish's wake-ups once its batch is through and nothing else is queued.
        // The emitted publish calls this only when one of them has something to do.
        internal void FinishStagedPath1(bool processed)
        {
            if (path3FinishAfterDrain)
            {
                path3FinishAfterDrain = false;
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }
            else if (processed && (PX86.PS2Emulator.GS.PS2Vulkan.instance?.HasPendingGsFinish ?? false))
            {
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }

            if (vif1ResumePending)
            {
                vif1ResumePending = false;
                if (Vif.Vif1WaitsOnGif)
                {
                    Dmac.ResumeVif1();
                }
            }
        }

        private void EnqueueXgkickPath1Packet(uint[] packetWords, int qwordCount, bool countKick = true)
        {
            if (packetWords == null || qwordCount <= 0)
                return;

            // Claim this block of publication numbers in one atomic step: with VU1 on its
            // own thread, PATH1 and PATH3 bump the same counter from two threads.
            ulong enqueueSeq = ReserveEnqueueSequence(qwordCount);
            path1Queue.EnqueueBulkFromWords(packetWords, 0, qwordCount, ref enqueueSeq);
            path1Queued = true;

            // No CommitStat() here: DrainInline commits twice on its own -- once from
            // AdvanceQueuedPathsCore's EndStatCommitBatch and again at its tail, after
            // UpdateQueuedFlagsAndFifo -- so a third full BuildStat plus ten register
            // compares before it was pure waste on a path taken once per published
            // batch. A re-entrant DrainInline that returns early still ends up
            // committed, because the outer drain's tail commit runs at depth 0.
            // Publish only when this is VU1's own thread: the drain walks the rings into
            // the GS, and exactly one thread may do that. The EE picks it up from its sync.
            if (!PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread)
                DrainInline();
        }

        public void XgkickPath1FromVuMemory(uint[] vuDataMem, uint qwordAddress)
        {
            if (vuDataMem == null || vuDataMem.Length == 0 || IsPathDisabled(1))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                int packetQwords = GetXgkickPacketQwordCount(vuDataMem, qwordAddress);
                if (packetQwords <= 0)
                    return;

                int wordCount = packetQwords << 2;
                uint[] copy = ArrayPool<uint>.Shared.Rent(wordCount);

                uint startQword = qwordAddress & 0x3FFu;
                int firstQwords = Math.Min(packetQwords, 1024 - (int)startQword);
                int secondQwords = packetQwords - firstQwords;

                NativeHelpers.CopyUnmanaged(
                    vuDataMem,
                    checked(startQword << 4),
                    copy,
                    0u,
                    checked((uint)firstQwords << 4));

                if (secondQwords != 0)
                {
                    NativeHelpers.CopyUnmanaged(
                        vuDataMem,
                        0u,
                        copy,
                        checked((uint)firstQwords << 4),
                        checked((uint)secondQwords << 4));
                }

                Interlocked.Increment(ref runState->PendingPath1Publications);
                long sequence = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand
                {
                    Type = WorkerCommandType.XgkickPath1,
                    Sequence = sequence,
                    Words = copy,
                    Count = packetQwords,
                    Flag = true,
                    A = startQword,
                    B = uint.MaxValue
                });
                return;
            }

            XgkickPath1FromVuMemoryFast(vuDataMem, qwordAddress);
        }

        private void XgkickPath1FromVuMemoryFast(uint[] vuDataMem, uint qwordAddress)
        {
            uint startQword = qwordAddress & 0x3FFu;
            uint qword = startQword;
            int totalQwords = 0;
            const int MaxVuQwords = 1024;

            while (totalQwords < MaxVuQwords)
            {
                uint wordIndex = (qword << 2) & 0x0FFFu;
                uint w0 = vuDataMem[wordIndex];
                uint w1 = vuDataMem[(wordIndex + 1u) & 0x0FFFu];
                ulong lo = ((ulong)w1 << 32) | w0;

                uint nloop = (uint)(lo & 0x7FFFu);
                bool eop = (lo & 0x8000u) != 0;
                uint flg = (uint)((lo >> 58) & 0x3u);
                uint nreg = (uint)((lo >> 60) & 0xFu);
                if (nreg == 0)
                    nreg = 16;

                uint payloadQwords = flg switch
                {
                    0u => nloop * nreg,
                    1u => ((nloop * nreg) + 1u) >> 1,
                    _ => nloop
                };

                int packetQwords = checked(1 + (int)payloadQwords);
                if (packetQwords > MaxVuQwords - totalQwords)
                    return;

                totalQwords += packetQwords;
                qword = (qword + (uint)packetQwords) & 0x3FFu;

                if (eop)
                    break;
            }

            if (totalQwords == 0)
                return;

            int firstQwords = Math.Min(totalQwords, MaxVuQwords - (int)startQword);
            int secondQwords = totalQwords - firstQwords;

            // Claim this block of publication numbers in one atomic step: with VU1 on its
            // own thread, PATH1 and PATH3 bump the same counter from two threads.
            ulong enqueueSeq = ReserveEnqueueSequence(firstQwords + secondQwords);
            path1Queue.EnqueueBulkFromWords(vuDataMem, (int)(startQword << 2), firstQwords, ref enqueueSeq);
            if (secondQwords != 0)
                path1Queue.EnqueueBulkFromWords(vuDataMem, 0, secondQwords, ref enqueueSeq);

            path1Queued = true;
            // No CommitStat() here: DrainInline commits twice on its own -- once from
            // AdvanceQueuedPathsCore's EndStatCommitBatch and again at its tail, after
            // UpdateQueuedFlagsAndFifo -- so a third full BuildStat plus ten register
            // compares before it was pure waste on a path taken once per published
            // batch. A re-entrant DrainInline that returns early still ends up
            // committed, because the outer drain's tail commit runs at depth 0.
            // Publish only when this is VU1's own thread: the drain walks the rings into
            // the GS, and exactly one thread may do that. The EE picks it up from its sync.
            if (!PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread)
                DrainInline();
        }

        // One qword into the GIF FIFO (WriteQword128): the emitted drain's qword step.
        private void WriteFifo128ForPath(ulong lo, ulong hi, int path)
        {
            ulong* q = stackalloc ulong[2];
            q[0] = lo;
            q[1] = hi;
            GIFx86.StepEntry(path, q, 1, 1);
        }

        private void WriteFifoByte(uint offset, byte value)
        {
            uint rel = (offset - FIFO) & 0x0Fu;
            uint word = rel >> 2;
            uint b = rel & 3u;
            int shift = (int)(b * 8u);
            fifoWords[word] = (fifoWords[word] & ~(0xFFu << shift)) | ((uint)value << shift);
            fifoByteMask[word] |= 1u << (int)b;
            TryFlushFifoWords();
        }

        private void WriteFifoWord(uint offset, uint value)
        {
            uint rel = (offset - FIFO) & 0x0Fu;
            uint word = rel >> 2;
            fifoWords[word] = value;
            fifoByteMask[word] = 0xFu;
            TryFlushFifoWords();
        }

        private void TryFlushFifoWords()
        {
            if ((fifoByteMask[0] & fifoByteMask[1] & fifoByteMask[2] & fifoByteMask[3] & 0xFu) != 0xFu)
                return;

            uint w0 = fifoWords[0];
            uint w1 = fifoWords[1];
            uint w2 = fifoWords[2];
            uint w3 = fifoWords[3];

            fifoWords[0] = fifoWords[1] = fifoWords[2] = fifoWords[3] = 0;
            fifoByteMask[0] = fifoByteMask[1] = fifoByteMask[2] = fifoByteMask[3] = 0;

            EnqueuePath3Qword(((ulong)w1 << 32) | w0, ((ulong)w3 << 32) | w2);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void RefreshStoppedState() => stopped = signalStalled || (ctrl & 0x8u) != 0;

        private void WriteCtrl(uint value)
        {
            ctrl = value & 0x00000009u;

            if ((value & 0x1u) != 0)
            {
                // The packet FIFO is reset, not GS VRAM. Rebind GPU state at the
                // next ordered draw boundary so cached views follow the new stream.
                PS2Vulkan.instance?.NotifyGifReset();
                Reset();
                return;
            }

            RefreshStoppedState();
            CommitStat();
        }

        private void WriteMode(uint value)
        {
            uint oldMode = mode;
            mode = value & 0x00000005u;
            CommitStat();

            if ((oldMode & 0x1u) != 0 && (mode & 0x1u) == 0)
            {
                DrainInline();
                Dmac.ResumeGifPath3();
            }
        }

        public void ReleaseSignalStall()
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.ReleaseSignalStall, Sequence = seq });
                return;
            }

            if (!signalStalled)
                return;

            signalStalled = false;
            RefreshStoppedState();
            CommitStat();

            // GS CSR.SIGNAL acknowledgement releases a paused GIF transfer. Resume
            // the queued paths immediately and wake DMA producers which may have
            // been parked behind the SIGNAL barrier.
            DrainInline();
            Dmac.ResumeVif1();
            Dmac.ResumeGifPath3();
        }

        public void SetVifPath3Masked(bool masked)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.SetVifPath3Masked, Sequence = seq, Flag = masked });
                return;
            }

            // MSKPATH3/M3P is delayed until the active PATH3 packet completes. The
            // Path3MaskBlocksNow predicate keeps an already-owned PATH3 payload running
            // and blocks acquisition of the next PATH3 GIFtag.
            bool wasMasked = path3MaskedByVif;
            path3MaskedByVif = masked;
            CommitStat();


            // Unmask makes PATH3 runnable; it does not finish its entire DMA chain
            // before the next VIF command. Publish any waiting DMA input without
            // recursively draining it, then acquire the first GIFtag. Payload work
            // continues through the normal GIF advancement. A following MSKPATH3
            // takes effect at EOP, after this acquired packet, not before it starts.
            if (wasMasked && !masked)
            {
                bool wasDraining = inlineDrainInProgress;
                inlineDrainInProgress = true;
                Dmac.ResumeGifPath3();
                inlineDrainInProgress = wasDraining;
                if (!wasDraining && activePath == 0)
                    DrainInline(1);
                Dmac.ResumeVif1();
            }
        }

        public void SetPathQueued(int path, bool queued)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.SetPathQueued, Sequence = seq, A = (uint)path, Flag = queued });
                return;
            }

            switch (path)
            {
                case 1: path1Queued = queued; break;
                case 2: path2Queued = queued; break;
                case 3: path3Queued = queued; break;
            }

            CommitStat();
        }

        private bool TryFinishEndedPath1Xgkick()
        {
            if (activePath != 1 || signalStalled || path1StagedPending != 0 ||
                path1Queue.Count != 0 || Volatile.Read(ref runState->PendingPath1Publications) != 0)
                return false;

            if (PX86.PS2Emulator.VU.VU1.VU1.instance?.XgkickActive ?? false)
                return false;

            GifPathState ps = paths[1];

            // A naturally completed EOP packet is normally released by
            // CompletePathPayload. If it is still marked active here, settle it through
            // the same release path instead of treating it as a truncated stream.
            if (ps.ExpectingTag && ps.Nloop == 0 && ps.Eop)
            {
                ClearActivePathIfComplete(1);
                return activePath != 1;
            }

            // The producer has ended with no input left. Discard only the parser's
            // unfinished tail; all qwords that actually arrived were already consumed.
            ps.Reset();
            cnt = 0;
            activePath = 0;
            path1Queued = false;
            vif1ResumePending = true;
            UpdateQueuedFlagsAndFifo();
            CommitStat();
            return true;
        }

        // Called by VU1 exactly when an XGKICK transfer reaches its real producer end.
        // If the last published batch drained synchronously this retires an incomplete
        // PATH1 parser immediately; if qwords remain queued, the normal drain calls the
        // helper when the final qword leaves the queue.
        internal void EndPath1XgkickTransfer()
        {
            // The producer may finish on VU1's worker. Parser retirement and VIF/DMA
            // resumption belong to the consumer's existing drain path.
            if (PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread)
                return;
            if (TryFinishEndedPath1Xgkick() && Vif.Vif1WaitsOnGif)
            {
                Dmac.ResumeVif1();
            }
        }

        // VIF1 calls this exactly when a DIRECT/DIRECTHL command has delivered its
        // final qword. Keep the GIF parser state intact -- EOP can legitimately be
        // false here -- but retire PATH2 ownership after every qword from this DIRECT
        // has drained. APATH describes the active transfer; it must not stay latched
        // merely because the parser is waiting for a future GIFtag.
        internal void EndPath2DirectTransfer()
        {
            path2TransferEndPending = true;

            if (UseWorker && !IsWorkerThread)
            {
                SignalWorker();
                return;
            }

            // Usually the incremental DIRECT writer already drained the final qword.
            // Run the normal drain once more so a queued tail can retire through the
            // same arbitration path, then SettleEndedPath2Transfer() is reached from
            // AdvanceQueuedPathsCore before its final STAT commit/wakeup.
            DrainInline();
        }

        private void SettleEndedPath2Transfer()
        {
            if (!path2TransferEndPending || path2Queue.Count != 0)
                return;

            path2TransferEndPending = false;
            path2Queued = false;

            if (activePath == 2)
            {
                activePath = 0;
                vif1ResumePending = true;
            }
        }

        private void ClearActivePathIfComplete(int path)
        {
            GifPathState ps = paths[path];
            if (ps.Nloop != 0)
                return;

            ps.ExpectingTag = true;
            cnt = 0;
            if (path == 3)
                p3cnt = 0;

            if (activePath == path)
            {
                activePath = 0;
                // VIF1 owns PATH2 (DIRECT/DIRECTHL) and can also be parked by
                // FLUSH/MSCALF waiting for PATH2 to become idle.  PATH2 completion
                // must therefore wake DMA1/VIF1 just like PATH1/PATH3 completion.
                // Without this edge the VIF1 source chain can remain parked forever
                // after PATH2 drains, so its next IRQ/TIE tag is never reached.
                if (path == 1 || path == 2 || path == 3)
                    vif1ResumePending = true;
            }

            switch (path)
            {
                case 1: path1Queued = false; break;
                case 2: path2Queued = false; break;
                case 3: path3Queued = false; break;
            }

        }

        private void CompletePathPayload(int path)
        {
            GifPathState ps = paths[path];
            if (ps.Nloop != 0)
                return;

            ps.ExpectingTag = true;
            cnt = 0;
            if (path == 3)
                p3cnt = 0;

            // EOP, not temporary producer availability, ends a GIF packet. PATH1
            // XGKICK and PATH2 DIRECT/DIRECTHL are published in bursts and their rings
            // can legitimately be empty between two GIFtags of the same packet. Keep
            // APATH with the current owner across that gap so another path cannot splice
            // GS register writes into the packet.
            if (!ps.Eop)
            {
                // IMT can yield IMAGE data, not PACKED/REGLIST setup before it.
                // DIRECTHL cannot interrupt PATH3 even at an IMAGE tag boundary.
                bool releaseForImt = path == 3 && ps.Format == 2u && (mode & 0x4u) != 0 &&
                    (path1Queue.Count != 0 || CanDrainPath2Head());
                activePath = releaseForImt ? 0 : path;
                SetPathQueued(path, PathHasQueuedQwords(path));
                return;
            }

            ClearActivePathIfComplete(path);
        }

    }
}
