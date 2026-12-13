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
        private bool presentDmaResumeScheduled;
        private Action presentDmaResume;
        private bool path3StatusPending { get => runState->Path3StatusPending != 0; set => runState->Path3StatusPending = value ? 1 : 0; }
        private ulong path3StatusGeneration;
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

        // Pulled out of AdvanceQueuedPathsCore's inner loop: that loop runs per
        // physically-contiguous run (hundreds of thousands of times/sec under real
        // traffic). No exception handling anywhere on this path: a protected region
        // forces the JIT to keep every live local spilled across it, on every run.
        private int DrainOneRun(ulong* words, int payloadIndex, int runQwords, int lockedPath, ulong firstSequence, ref bool processed)
        {


            // The normal GIF fast paths intentionally batch many qwords into one GS call.
            // During an explicit boundary capture, PATH1 is retired one qword at a time so
            // every GS vertex/primitive keeps the exact XGKICK packet + GIF sequence owner.


            // Walk the run. At every position the bulk paths get the rest of it first;
            // only a qword none of them takes -- a GIFtag, or a register the bulk
            // paths leave to the per-qword parser -- goes through WriteFifo128ForPath,
            // and the bulk paths are tried again straight after it. A run that begins
            // with a tag (every XGKICK packet) used to push its entire payload down the
            // per-qword path, one GS register write at a time.
            int consumed = 0;
            while (consumed < runQwords &&
                   activePath == lockedPath &&
                   !stopped && !signalSchedulerYieldPending && (lockedPath != 3 || !Path3BlockedNow))
            {
                int pi = payloadIndex + (consumed << 1);
                int left = runQwords - consumed;
                int bulk = TryDrainImageRun(words, pi, left, lockedPath);
                if (bulk == 0)
                    bulk = TryDrainReglistRun(words, pi, left, lockedPath);
                if (bulk == 0)
                    bulk = TryDrainSingleRegPackedRun(words, pi, left, lockedPath);
                if (bulk == 0)
                    bulk = TryDrainCommonPackedRun(words, pi, left, lockedPath);
                if (bulk != 0)
                {
                    consumed += bulk;
                    processed = true;
                    continue;
                }

                WriteFifo128ForPath(words[pi], words[pi + 1], lockedPath);
                consumed++;
                processed = true;
            }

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

        // A pending higher-priority path can interrupt PATH3 only while its current
        // GIFtag is an IMAGE transfer and GIF_MODE.IMT is enabled. Check this in
        // the fast owner-drain too, not only in slow-path arbitration below: the
        // fast path otherwise consumes an entire queued PATH3 IMAGE without ever
        // reaching the hardware-required intermittent preemption point.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool Path3ImageSliceReady()
        {
            if (activePath != 3 || (mode & 0x4u) == 0 ||
                (path1Queue.Count == 0 && !CanDrainPath2Head()))
                return false;

            GifPathState p3 = paths[3];
            return !p3.ExpectingTag && p3.Format == 2u && p3.Nloop != 0;
        }

        private int AdvanceQueuedPathsCore(int qwordBudget = int.MaxValue, int cycleBudget = int.MaxValue)
        {
            if (qwordBudget <= 0)
                return 0;
            int uncappedBudget = qwordBudget;
            if (presentMark >= 0)
            {
                long room = presentMark - retiredTotal;
                if (room <= 0 || stopped)
                {
                    // At the point, or stopped short of it (SIGNAL): nothing more of
                    // this frame can reach the GS, so it is shown now.
                    if (!PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread)
                    {
                        presentMark = -1;
                        PX86.PS2Emulator.GS.PS2Vulkan.instance?.PresentPendingVulkanVblankFrame();
                    }
                }
                else if (qwordBudget > room)
                    qwordBudget = (int)room;
            }

            bool processed = false;
            bool processedPath3 = false;
            int retiredQwords = 0;
            int remainingBudget = qwordBudget;
            bool timed = cycleBudget != int.MaxValue;

            // SIGNAL/PSE is a global GIF stop. No path ring may retire a qword while
            // stopped; the SIGNAL qword itself is already consumed by the parser before
            // the stall is asserted, and all later qwords must remain queued for resume.
            // Real hardware only clears this when the EE explicitly acks CSR.SIGNAL
            // (see GS.WriteCSR -> ReleaseSignalStall) -- there is deliberately no
            // timeout here. If this ever hangs, the ack-delivery path has a real bug
            // to find and fix, not a stall duration to paper over.
            if (stopped)
            {
                UpdateQueuedFlagsAndFifo();
                CommitStat();
                return 0;
            }

            // The GIF runs only one path at a time. Keep the current path locked
            // until its tag completes. At an idle boundary choose the oldest runnable
            // published qword. The asynchronous worker can already contain complete
            // future bursts, so live priority against ring occupancy would reorder
            // producer-visible GS traffic.
            BeginStatCommitBatch();
            while (true)
            {
                // Once a path owns the GIF parser, keep draining that same path until
                // its current tag/path actually completes. This removes full three-path
                // queue/arbitration work from every payload qword in large DMA/XGKICK bursts.
                int lockedPath = activePath;
                if (lockedPath >= 1 && lockedPath <= 3)
                {
                    QwordRing lockedQueue = lockedPath == 1 ? path1Queue : lockedPath == 2 ? path2Queue : path3Queue;
                    // signalSchedulerYieldPending must gate this exactly like DrainOneRun's
                    // own loop does: a fresh SIGNAL makes DrainOneRun return 0, and without
                    // it here the locked path stayed "runnable", so the break below led
                    // straight back into a zero-progress run -- forever, since only
                    // AdvanceQueuedPaths clears the latch.
                    bool runnable = !stopped && !signalSchedulerYieldPending && lockedQueue.Count != 0 &&
                        (lockedPath != 3 || (!Path3BlockedNow && !Path3ImageSliceReady()));
                    if (runnable)
                    {
                        int retiredBeforeRuns = retiredQwords;

                        // Consume the ring in physical contiguous runs.  This keeps
                        // exact qword/tag ordering, but removes one Dequeue() head/mask/
                        // count update from every GIF qword in large macro bursts.
                        while (activePath == lockedPath &&
                               lockedQueue.Count != 0 &&
                               remainingBudget > 0 &&
                               !stopped && !signalSchedulerYieldPending && (lockedPath != 3 || !Path3BlockedNow))
                        {
                            // A previous run may have decoded the PATH3 IMAGE GIFtag.
                            // Yield at that exact boundary before consuming its pixels.
                            if (lockedPath == 3 && Path3ImageSliceReady())
                                break;

                            int runQwords = lockedQueue.GetContiguousRun(out ulong[] words, out int payloadIndex);
                            if (runQwords > remainingBudget)
                                runQwords = remainingBudget;
                            GifPathState current = paths[lockedPath];
                            // Do not parse an IMAGE GIFtag and consume the entire IMAGE
                            // in one bulk run when PATH1/PATH2 is waiting to interrupt.
                            // Only the tag qword is retired here; the next iteration
                            // observes IMAGE state and goes through arbitration.
                            if (lockedPath == 3 && current.ExpectingTag && (mode & 0x4u) != 0 &&
                                (path1Queue.Count != 0 || CanDrainPath2Head()) &&
                                ((words[payloadIndex] >> 58) & 0x3UL) >= 2UL)
                                runQwords = 1;
                            int cyclesPerQword = current.ExpectingTag ? 2 : current.Format == 0 ? 32 : 64;
                            if (timed)
                            {
                                // Match Gif_Tag's byte-based PACKED/REGLIST/IMAGE
                                // work accounting, without crossing a tag's format.
                                uint registers = current.Nloop * current.Regs - current.RegsConsumedInLoop;
                                int tagQwords = current.ExpectingTag ? 1 : (int)(current.Format == 0 ? registers :
                                    current.Format == 1 ? (registers + 1u) / 2u : current.Nloop);
                                runQwords = Math.Min(runQwords, Math.Min(tagQwords, cycleBudget / cyclesPerQword));
                                if (runQwords <= 0)
                                    remainingBudget = 0;
                            }
                            if (runQwords <= 0)
                                break;

                            ulong runFirstSequence = 0UL;
                            int consumed;
                            fixed (ulong* runWords = words)
                                consumed = DrainOneRun(runWords, payloadIndex, runQwords, lockedPath, runFirstSequence, ref processed);

                            lockedQueue.Consume(consumed);
                            processedPath3 |= lockedPath == 3 && consumed != 0;
                            retiredQwords += consumed;
                            remainingBudget -= consumed;
                            if (timed)
                                cycleBudget -= consumed * cyclesPerQword;
                            if (consumed != runQwords)
                                break;
                        }

                        if (remainingBudget <= 0)
                            break;

                        // The locked-path fast drain must release to normal arbitration
                        // at an IMT IMAGE slice, even when PATH3 still has qwords queued.
                        // Otherwise it loops back and starves higher-priority PATH1/2.
                        if (lockedPath != 3 || !Path3ImageSliceReady())
                        {
                            // No qword retired: a SIGNAL or path stall needs an
                            // external event before making more progress.
                            if (retiredQwords == retiredBeforeRuns && activePath == lockedPath)
                                break;
                            continue;
                        }
                    }
                }

                if (remainingBudget <= 0)
                    break;

                // A fresh SIGNAL is not a hardware stall, but it is a scheduler
                // boundary in this single-threaded GIF model. Do not consume another
                // qword until the EE has had an execution opportunity.
                if (signalSchedulerYieldPending)
                    break;

                // A SIGNAL encountered while draining the locked path can assert the
                // global GIF stop inside this same AdvanceQueuedPathsCore() call.
                // Do not fall through into arbitration and dequeue a later qword: the
                // stopped WriteQword path intentionally does not parse payload, so
                // removing that qword here would lose it and leave NLOOP stranded.
                if (stopped)
                    break;

                // Release a STALE ownership lock. Holding the GIF to EOP is correct -- GS
                // register state is global, so admitting another path mid-packet splices
                // its register writes into the owner's primitive stream. But if the owner's
                // ring is momentarily empty (PATH3's DMA arrives in bursts; the producer can
                // leave the ring transiently drained between them) and it is between packets,
                // there is nothing left to splice into: keeping the lock then starves every
                // other path until more data happens to arrive for the owner. A still-
                // in-progress PATH3 IMAGE transfer is not special-cased here: the
                // slicingPath3Image flush below (right before dispatching to another path)
                // is what keeps that case safe now, not refusing to release ownership.
                if (activePath >= 1 && activePath <= 3)
                {
                    QwordRing ownerQueue = activePath == 1 ? path1Queue : activePath == 2 ? path2Queue : path3Queue;
                    // Same reasoning as the PATH3 burst case below, applied to PATH1:
                    // VU1's own XGKICK delivers in credit-paced bursts (TransferXgkick),
                    // not as one shot, so path1Queue can legitimately empty for a moment
                    // between chunks of the SAME still-in-progress primitive stream. Without
                    // this check, that gap released ownership and let PATH2 (DIRECT)'s
                    // register writes (TEX0/PRIM/...) splice into the middle of VU1's
                    // primitive stream -- invisible until VU1 actually issues real XGKICK
                    // traffic (BIOS/menus driven by PATH3 alone never hit this window).
                    bool path1StillInFlight = activePath == 1 &&
                        (PX86.PS2Emulator.VU.VU1.VU1.instance?.XgkickActive ?? false);
                    bool path3StillInFlight = activePath == 3 && Path3ActivePacketInProgress;

                    // Queue occupancy is not a GIF packet boundary. PATH1 XGKICK and
                    // PATH2 DIRECT/DIRECTHL can both arrive in bursts, so their software
                    // rings may be temporarily empty between GIFtags belonging to the
                    // same packet. EOP is what releases path ownership. Dropping APATH
                    // merely because the ring is empty lets another path splice GS state
                    // into the middle of the owner's packet.
                    GifPathState ownerState = paths[activePath];
                    bool ownerPacketEnded = ownerState.Eop && ownerState.Nloop == 0 && ownerState.ExpectingTag;
                    if (activePath == 1 && ownerQueue.Count == 0 && !path1StillInFlight)
                    {
                        // The XGKICK producer itself is the PATH1 transfer boundary. If it
                        // has ended and there is no published input left, an incomplete tag
                        // cannot remain live forever waiting for qwords that no longer exist.
                        // Temporary queue gaps while XGKICK is active are preserved above.
                        if (TryFinishEndedPath1Xgkick())
                            continue;
                    }
                    else if (ownerQueue.Count == 0 && ownerPacketEnded && !path3StillInFlight)
                    {
                        activePath = 0;
                    }
                    else if (activePath == 3 && Path3TransferEndedBetweenTags)
                    {
                        // Same rule as PATH2 after its DIRECT (SettleEndedPath2Transfer):
                        // the parser keeps the EOP=0 packet open for the next transfer,
                        // but APATH describes the transfer, which has ended.
                        activePath = 0;
                    }
                }

                bool h1 = path1Queue.Count != 0;
                bool h2 = CanDrainPath2Head();
                bool h3 = path3Queue.Count != 0;
                bool p3Ok = h3 && !Path3BlockedNow;

                bool slicingPath3Image = false;
                // A starved PATH1/2 still owns the packet; priority applies only
                // after ownership is released (or at a permitted PATH3 IMAGE slice).
                if (activePath == 1)
                {
                    h2 = false;
                    p3Ok = false;
                }
                else if (activePath == 2)
                {
                    h1 = false;
                    p3Ok = false;
                }
                else if (activePath == 3)
                {
                    bool canSliceP3 = (mode & 0x4u) != 0 && paths[3].Format == 2u &&
                        paths[3].Nloop != 0 && !paths[3].ExpectingTag;
                    slicingPath3Image = canSliceP3 && (h1 || h2);
                    if (!canSliceP3)
                    {
                        h1 = false;
                        h2 = false;
                    }
                }

                int pick = PickRunnableQueuedPath(h1, h2, p3Ok);

                if (pick == 0)
                {
                    // A masked backlog does not defer retirement of work already
                    // consumed on another path, including GS FINISH notifications.
                    break;
                }

                // Slicing PATH1/PATH2 into a still-in-progress PATH3 IMAGE transfer:
                // flush whatever whole rows of it have already arrived to VRAM first,
                // so the interleaved path's own register writes/decodes never observe
                // stale bytes at this address, and a transfer that never gets resumed
                // still reaches VRAM instead of sitting lost in the CPU-side queue.
                if (slicingPath3Image && pick != 3)
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.FlushVulkanImageTransferRowsForGifInterleave();

                QwordRing queue = pick == 1 ? path1Queue : pick == 2 ? path2Queue : path3Queue;
                int singleCost = paths[pick].ExpectingTag ? 2 : paths[pick].Format == 0 ? 32 : 64;
                if (timed && cycleBudget < singleCost)
                    break;
                queue.Dequeue(out ulong firstLo, out ulong firstHi);

                WriteFifo128ForPath(firstLo, firstHi, pick);
                processedPath3 |= pick == 3;

                processed = true;
                retiredQwords++;
                remainingBudget--;
                if (timed)
                    cycleBudget -= singleCost;
            }

            // Settle the queued flags and the finished path inside the batch, so the
            // batch's single commit publishes the final state -- this used to be a
            // second full BuildStat and register compare after the batch closed.
            UpdateQueuedFlagsAndFifo();

            // PATH2 ownership belongs to the current VIF1 DIRECT/DIRECTHL transfer,
            // not to the lifetime of the GIF packet parser. A DIRECT command may end
            // at a clean GIFtag boundary with EOP=0; the parser state must survive so
            // a later DIRECT can continue the packet, but APATH=2 must retire once all
            // qwords from the completed DIRECT have actually drained. Otherwise a
            // following FLUSHA sees a permanently-active PATH2 and waits forever even
            // though PATH2 has no queued input left.
            SettleEndedPath2Transfer();

            if (activePath >= 1 && activePath <= 3 && paths[activePath].Nloop == 0 && paths[activePath].Eop)
                activePath = 0;

            if (processedPath3 && !path3StatusPending)
            {
                path3StatusPending = true;
                hw.ScheduleEvent(1u, path3StatusRetire, ++path3StatusGeneration);
            }
            CommitStat();
            EndStatCommitBatch();

            // path3FinishAfterDrain means a PATH3 DMA transfer that requested a completion
            // interrupt has arrived (FinishPath3Dma) -- "GS later drains its queued input
            // from GS.Advance()" (see that function's own comment) is the promise being kept
            // here. That promise only holds once the queue is ACTUALLY drained, not merely
            // "something was processed this call". Only consume the flag once genuinely
            // empty; a plain processed-qword tick (unrelated to this specific promise) still
            // gets its own idempotent FinishIrq check, matching prior behavior for that case.
            if (path3FinishAfterDrain && path3Queue.Count == 0)
            {
                path3FinishAfterDrain = false;
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }
            else if (processed && (PX86.PS2Emulator.GS.PS2Vulkan.instance?.HasPendingGsFinish ?? false))
            {
                // Same safety net as before (see the comment above), just gated: only
                // actually call FinishIrq() when there is something genuinely pending to
                // resolve, instead of unconditionally on every processed tick. Measured
                // directly (PS2_VK_FLUSHREASON=1): this call was firing 80,000-165,000
                // times/sec -- essentially the entire GPU job count -- while real
                // GIF_FINISH register traffic (PS2_GIF_PERF's AD register breakdown) was
                // 0 the whole time. The "idempotent, so unconditional is fine" assumption
                // was true for cost but not for volume once each call became a real
                // dispatch instead of a free inline no-op.
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }

            // If PATH1/PATH2 consumption returned admission credit, a DIRECT/DIRECTHL
            // DMA may be parked solely because the 16-qword GIF window was full. Wake it
            // once per drain batch; ResumeVif1 is a no-op when DMA1 is not waiting.
            if (retiredQwords != 0 && path1Queue.Count + path2Queue.Count < FIFO_QWC_CAPACITY)
                vif1ResumePending = true;

            // No commit here: the batch above already published the final state, and
            // FinishIrq touches only the GS CSR and INTC, never GIF state.
            retiredTotal += retiredQwords;

            // Reached the vsync point, or ran out of runnable input before it (the rest
            // ahead of it is masked, stopped or behind another path): present here, then
            // carry on with whatever budget the point held back.
            if (presentMark >= 0 && (retiredTotal >= presentMark || remainingBudget > 0) &&
                !PX86.PS2Emulator.VU.VU1.VU1.OnVuWorkerThread)
            {
                presentMark = -1;
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.PresentPendingVulkanVblankFrame();
                if (remainingBudget == 0 && retiredQwords < uncappedBudget)
                    retiredQwords += AdvanceQueuedPathsCore(uncappedBudget - retiredQwords, cycleBudget);
            }
            return retiredQwords;
        }


        // IMAGE/IMAGE2 tags have no per-qword register selection or SIGNAL-style
        // barrier. Drain the physically contiguous ring run straight across the GIF->GS
        // boundary in one managed call while preserving exact qword order and NLOOP.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private int TryDrainImageRun(ulong* words, int payloadIndex, int runQwords, int path)
        {
            GifPathState ps = paths[path];
            if (ps.ExpectingTag || ps.Nloop == 0 || (ps.Format != 2 && ps.Format != 3))
                return 0;

            int available = runQwords;
            if ((uint)available > ps.Nloop)
                available = (int)ps.Nloop;
            if (available <= 0)
                return 0;


            PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifImageQwords(words, payloadIndex, available);

            ps.Nloop -= (uint)available;
            cnt = ps.Nloop;
            if (path == 3)
                p3cnt = ps.Nloop;

            if (ps.Nloop == 0)
            {
                ps.ExpectingTag = true;
                CompletePathPayload(path);
            }

            return available;
        }

        // REGLIST: two GS register writes per qword, the registers from the tag's list
        // (ConsumeReglistQword). No register in a list can stop the GIF, so a run goes to
        // GS as (value, register) pairs in one call -- NOPs dropped, the second write of
        // a tag's last qword dropped when NLOOP x NREG is odd -- with the slot and NLOOP
        // state advanced exactly as AdvanceGifRegisterSlot does per register.
        private const int ReglistPairsPerDrain = 256;
        private ulong* reglistPairs;

        private int TryDrainReglistRun(ulong* words, int payloadIndex, int runQwords, int path)
        {
            GifPathState ps = paths[path];
            if (ps.ExpectingTag || ps.Nloop == 0 || ps.Format != 1)
                return 0;

            if (reglistPairs == null)
                reglistPairs = (ulong*)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(ReglistPairsPerDrain * 16));
            int available = Math.Min(runQwords, ReglistPairsPerDrain / 2);
            uint regs = ps.Regs;
            uint regIndex = ps.RegIndex;
            int pairs = 0;
            int qwords = 0;
            while (qwords < available && ps.Nloop != 0)
            {
                int pi = payloadIndex + (qwords << 1);
                for (int half = 0; half < 2 && ps.Nloop != 0; half++)
                {
                    uint reg = ps.DecodedRegs[regIndex];
                    if (reg != GIF_REG_NOP)
                    {
                        reglistPairs[pairs * 2] = words[pi + half];
                        reglistPairs[pairs * 2 + 1] = reg;
                        pairs++;
                    }
                    if (++regIndex >= regs)
                    {
                        regIndex = 0;
                        ps.Nloop--;
                    }
                }
                qwords++;
            }


            if (pairs != 0)
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifReglistPairs(reglistPairs, pairs);

            ps.RegIndex = regIndex;
            ps.RegsConsumedInLoop = regIndex;
            cnt = ps.Nloop;
            if (path == 3)
                p3cnt = ps.Nloop;

            if (ps.Nloop == 0)
            {
                ps.ExpectingTag = true;
                CompletePathPayload(path);
            }

            return qwords;
        }

        // Fast-drain the dominant macro-GIF shape directly from the contiguous ring:
        // a PACKED tag with one repeated register.  This avoids one FIFO wrapper, one
        // payload format switch, and the generic single-register state path per qword.
        // Ordering is unchanged; SIGNAL can still stop the run on the exact qword that
        // raises the stall.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private int TryDrainSingleRegPackedRun(ulong* words, int payloadIndex, int runQwords, int path)
        {
            GifPathState ps = paths[path];
            if (ps.ExpectingTag || ps.Nloop == 0 || ps.Format != 0 || ps.Regs != 1)
                return 0;

            int available = runQwords;
            if ((uint)available > ps.Nloop)
                available = (int)ps.Nloop;

            uint reg = ps.SingleReg;
            int consumed = 0;

            // Repeated A+D packets dominate many menu/UI command streams. Batch the
            // ordinary prefix across the HWController->GS boundary, but stop before the
            // first ordering-sensitive register. SIGNAL/FINISH/LABEL remain on the exact
            // legacy path below so stalls and ordering are unchanged.
            if (reg == GIF_REG_A_D && !stopped && (path != 3 || !Path3BlockedNow))
            {
                int batch = 0;
                while (batch < available)
                {
                    int pi = payloadIndex + (batch << 1);
                    uint gsReg = (uint)(words[pi + 1] & 0x7FUL);
                    if (gsReg == GS_REG_SIGNAL || gsReg == GS_REG_FINISH || gsReg == GS_REG_LABEL)
                        break;
                    batch++;
                }

                if (batch != 0)
                {


                    // This batch bypasses DispatchAd entirely (WriteGifAdQwords is a
                    // direct bulk forward to GS) -- BITBLTBUF/TRXREG/TRXDIR almost
                    // always arrive as exactly this shape (a burst of single-register
                    // A+D PACKED tags), so gifdump.txt's tracking has to see them here
                    // too or it never sees them at all.
                    // Gated here, not only inside: the flag is static readonly, so the JIT
                    // drops the whole loop -- otherwise every qword paid a call that
                    // returned straight away.


                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifAdQwords(words, payloadIndex, batch);
                    ps.Nloop -= (uint)batch;
                    consumed = batch;
                }
            }

            if (consumed == 0 && available != 0 && reg != GIF_REG_A_D && reg != GIF_REG_NOP &&
                !stopped && (path != 3 || !Path3BlockedNow))
            {

                PX86.PS2Emulator.GS.PS2Vulkan.instance?.WritePackedRegisterQwords(
                    words, payloadIndex, available, ps.DecodedRegs, 1, 0);
                ps.Nloop -= (uint)available;
                consumed = available;
            }

            while (consumed < available && !stopped && !signalSchedulerYieldPending && (path != 3 || !Path3BlockedNow))
            {
                int pi = payloadIndex + (consumed << 1);

                DispatchPackedRegister(reg, words[pi], words[pi + 1]);
                ps.Nloop--;
                consumed++;

                // A stalled SIGNAL owns the exact qword above; leave all later qwords
                // queued for the normal resume path.
                if (signalStalled)
                    break;
            }

            cnt = ps.Nloop;
            if (path == 3)
                p3cnt = ps.Nloop;

            if (ps.Nloop == 0)
            {
                ps.ExpectingTag = true;
                CompletePathPayload(path);
            }

            return consumed;
        }


        // Fast-drain the common compact PACKED macro layouts directly from the ring.
        // Two-, three-, and four-register tags are frequent in menu/UI command streams.
        // Preserve the exact register slot and NLOOP rollover state so a physical ring
        // boundary or SIGNAL stall can resume through the same path without replaying data.
        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private int TryDrainCommonPackedRun(ulong* words, int payloadIndex, int runQwords, int path)
        {
            GifPathState ps = paths[path];
            uint regs = ps.Regs;
            if (ps.ExpectingTag || ps.Nloop == 0 || ps.Format != 0 || regs < 2 || regs > 16)
                return 0;

            ulong remainingSlots = (ulong)ps.Nloop * regs - ps.RegIndex;
            int available = runQwords;
            if ((ulong)available > remainingSlots)
                available = (int)remainingSlots;

            uint regIndex = ps.RegIndex;
            int consumed = 0;

            // Every register A+D: the ordinary prefix goes to GS as one A+D run, exactly as
            // TryDrainSingleRegPackedRun does it, stopping before the first SIGNAL/FINISH/
            // LABEL; the per-qword loop below takes it from there.
            if (ps.AllAdPattern && !stopped && !signalSchedulerYieldPending && (path != 3 || !Path3BlockedNow))
            {
                int batch = 0;
                while (batch < available)
                {
                    uint gsReg = (uint)(words[payloadIndex + (batch << 1) + 1] & 0x7FUL);
                    if (gsReg == GS_REG_SIGNAL || gsReg == GS_REG_FINISH || gsReg == GS_REG_LABEL)
                        break;
                    batch++;
                }

                if (batch != 0)
                {



                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.WriteGifAdQwords(words, payloadIndex, batch);
                    ulong slots = (ulong)regIndex + (uint)batch;
                    ps.Nloop -= (uint)(slots / regs);
                    regIndex = (uint)(slots % regs);
                    consumed = batch;
                }
            }

            if (!stopped && (path != 3 || !Path3BlockedNow) && ps.BatchablePackedPattern)
            {

                PX86.PS2Emulator.GS.PS2Vulkan.instance?.WritePackedRegisterQwords(
                    words, payloadIndex, available, ps.DecodedRegs, (int)regs, (int)regIndex);

                ulong slots = (ulong)regIndex + (uint)available;
                ps.Nloop -= (uint)(slots / regs);
                regIndex = (uint)(slots % regs);
                consumed = available;
            }
            else
            {
                while (consumed < available && !stopped && !signalSchedulerYieldPending && (path != 3 || !Path3BlockedNow))
                {
                    int pi = payloadIndex + (consumed << 1);

                    DispatchPackedRegister(ps.DecodedRegs[regIndex], words[pi], words[pi + 1]);
                    consumed++;

                    regIndex++;
                    if (regIndex == regs)
                    {
                        regIndex = 0;
                        ps.Nloop--;
                    }

                    if (signalStalled)
                        break;
                }
            }

            ps.RegIndex = regIndex;
            ps.RegsConsumedInLoop = regIndex;
            cnt = ps.Nloop;
            if (path == 3)
                p3cnt = ps.Nloop;

            if (ps.Nloop == 0)
            {
                ps.ExpectingTag = true;
                CompletePathPayload(path);
            }

            return consumed;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private int PickRunnableQueuedPath(bool h1, bool h2, bool h3)
        {
            // GIF path priority at an idle/slice boundary is fixed: PATH1, then PATH2,
            // then PATH3.  Sequence ordering is only for preserving qword order inside a
            // path; using it across paths lets a large earlier PATH3 IMAGE stream starve
            // later PATH1/PATH2 draw traffic.
            if (h1) return 1;
            if (h2) return 2;
            if (h3) return 3;
            return 0;
        }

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

        // The emitted PATH2 publish's managed side: the rest of the walk from a run boundary,
        // and the tail's wake-ups when one has something to do.
        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        internal static void NativePath2Resume(ulong* words, int qwordCount, int consumed, int flags) =>
            instance.Path2StagedFrom(words, qwordCount, (flags & 2) != 0, consumed, (flags & 1) != 0);

        // mode 0: Path2StagedFrom's tail from FinishIrq on (the stat batch already closed);
        // mode 1: ResumeDrainedDma alone (the emitted tail did the rest).
        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        internal static void NativePath2Finish(int mode, int processed, int consumed)
        {
            Gif g = instance;
            if (mode == 0)
            {
                if (g.path3FinishAfterDrain && g.path3Queue.Count == 0)
                {
                    g.path3FinishAfterDrain = false;
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
                }
                else if (processed != 0 && (PX86.PS2Emulator.GS.PS2Vulkan.instance?.HasPendingGsFinish ?? false))
                {
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
                }
                if (consumed != 0 && g.path1Queue.Count + g.path2Queue.Count < FIFO_QWC_CAPACITY)
                    g.vif1ResumePending = true;
                g.retiredTotal += consumed;
                g.inlineDrainInProgress = false;
            }
            g.ResumeDrainedDma();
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

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private void WriteFifo128ForPath(ulong lo, ulong hi, int path)
        {
            WriteQword128(lo, hi, path);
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
