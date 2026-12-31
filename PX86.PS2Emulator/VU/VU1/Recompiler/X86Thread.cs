using PX86;
using System;
using System.Threading;

namespace PX86.PS2Emulator.VU.VU1
{
    public unsafe partial class VU1
    {
        internal const int WorkerCycleSlice = 4096;
        // ==============================================================================
        //  VU1 on its own thread, as a parallel path.
        //
        //  Nothing here alters the existing plumbing. The thread drives the SAME
        //  chain the main loop drives (CDI, or smartV2 in mode 3, each through its own
        //  worker entrance) -- what changes is who calls it and how
        //  the budget is decided. Vif.vu1ThreadMode picks between them and defaults off,
        //  so with the switch down the build behaves exactly as it does today.
        //
        //  The pacing rule: VU1 is handed its own copy of the EE's COUNT when a program
        //  starts, and from then on it may only execute cycles the EE has already retired.
        //
        //      distance = (uint)(eeCount - vu1Count)
        //
        //  COUNT is 32 bits and wraps, and that is exactly why the two are equalised at
        //  launch: the modular difference is the true forward distance as long as it stays
        //  under 2^31, and a microprogram is nowhere near that many cycles. So the wrap
        //  needs no special case, only the subtraction in the right order.
        //
        //  The invariant this buys: VU1 never runs ahead of the EE in guest time. Once a
        //  sync returns, everything up to the EE's own COUNT has been executed -- which is
        //  the same guarantee the inline path gives, reached without entering the chain.
        //
        //  What it is for: the inline path enters the chain once per sync point, and a
        //  VPU_STAT wait loop syncs on every poll. That entry is a frame, eight pushes and
        //  the MXCSR round trip, paid to advance a couple of cycles. On the thread the
        //  chain consumes bounded slices asynchronously. Required consumer syncs wait
        //  for architectural COUNT to reach the published EE COUNT.
        // ==============================================================================

        // True only on the worker. The GIF consults it to keep a single consumer: VU1's
        // thread may PUBLISH into the PATH1 ring but must never walk it into the GS, which
        // stays the EE's job. ThreadStatic so the test is a TLS load and nothing more.
        [ThreadStatic] private static bool onVuWorkerThread;
        internal static bool OnVuWorkerThread => onVuWorkerThread;

        private Thread vuThread;
        private volatile bool vuThreadStop;
        // Set when a program is live and the thread should be crunching; cleared when the
        // E bit retires, which is what parks it.
        private volatile bool vuThreadActive;
        // Retained for state-file compatibility, not pacing. Native Count is authoritative.
        private volatile uint vuThreadCount;
        private uint* eeCountPtr;
        // Raised by the worker when the GIF refused a PATH1 qword, so a waiting EE
        // knows it has to go drain instead of spinning.
        private volatile bool vuThreadGifBlocked;
        // Set by the worker when a program retired its E bit, cleared by the EE once it has
        // reopened VIF's gate. The worker must not touch VIF's register file itself.
        private volatile bool vuThreadStopPending;
        private volatile bool vuThreadStatePauseRequested;
        // The worker could not issue its next pair inside every cycle the EE had published
        // (vuThreadParkedAt): VU1 is level for a sync to that count, and the worker waits
        // for the EE to publish more instead of re-entering the chain to refuse again.
        private volatile bool vuThreadParked;
        private volatile uint vuThreadParkedAt;
        private readonly ManualResetEventSlim vuThreadStatePaused = new(false);
        private readonly ManualResetEventSlim vuThreadStateResume = new(true);

        internal void NotifyVuThreadGifBlocked(bool blocked) => vuThreadGifBlocked = blocked;

        internal uint VuThreadCount => Volatile.Read(ref runState->Count);
        internal bool VuThreadActive => vuThreadActive;
        internal bool VuThreadStopPending => vuThreadStopPending;

        // CP0 COUNT: one per EE instruction retired, so the distance below is in the same
        // units the chain retires.
        private uint* EeCountAddress()
        {
            PX86.PS2Emulator.EE.EE ee = Cpu;
            if (ee == null || ee.CPr == null)
                return null;
            return ee.CPr + 9;
        }

        /// <summary>
        /// Starts the worker if it is not already up. Called the first time a program
        /// launches with thread mode on, never on the inline path.
        /// </summary>
        internal void EnsureVuThread()
        {
            if (vuThread != null)
                return;

            eeCountPtr = EeCountAddress();
            if (eeCountPtr == null)
                return;

            // From here PATH1 has two threads on it, so its occupancy update has to go
            // atomic. Nothing else in the GIF does, and with the switch down nothing does.
            HWController.Gif.instance?.MarkPath1Concurrent();

            vuThreadStop = false;
            vuThreadStatePauseRequested = false;
            vuThreadStateResume.Set();
            vuThread = new Thread(VUThreadRunX86)
            {
                IsBackground = true,
                Name = "VU1",
            };
            vuThread.Start();
        }

        /// <summary>
        /// A program has launched. Equalise VU1 with the EE and let the thread run.
        /// </summary>
        internal void VuThreadLaunch()
        {
            EnsureVuThread();
            if (vuThread == null)
                return;

            vuThreadCount = runState->Count;
            vuThreadStopPending = false;
            vuThreadGifBlocked = false;
            vuThreadParked = false;
            vuThreadActive = true;
        }

        /// <summary>
        /// Brings VU1 level with the EE from the EE's side. When the thread has already
        /// caught up there is nothing to do and this is a load and a compare -- which is
        /// the whole point of the arrangement.
        /// </summary>
        internal void VuThreadSync()
        {
            if (OnVuWorkerThread || eeCountPtr == null)
                return;

            // Nothing below advances the EE's COUNT, so once the worker is level it has no
            // budget left and stays parked for as long as the EE is in here. That is what
            // bounds this wait to already-published cycles. SaveState uses an explicit pause.
            uint target = Volatile.Read(ref *eeCountPtr);
            while (vuThreadActive && Running &&
                   unchecked((int)(target - Volatile.Read(ref runState->Count))) > 0)
            {
                // The worker had every cycle up to this target and could not issue its
                // next pair inside it (smartV2 holds a Q/P wait that would cross the
                // target until a later budget covers it). VU1 is as level as the inline
                // path leaves it: waiting longer is a deadlock, the EE never publishes more.
                if (vuThreadParked && vuThreadParkedAt == target)
                    break;
                // GIF consumption remains EE-owned. Freeing ring space lets the
                // worker finish the cycles required by this consumer sync.
                if (vuThreadGifBlocked)
                {
                    HWController.Gif gif = HWController.Gif.instance;
                    if (gif != null)
                        gif.DrainForVuThread();
                }

                System.Threading.Thread.SpinWait(16);
            }

            // A program that finished on the worker left VIF's gate shut. Reopen it here,
            // on the EE's thread, where committing the VIF register file is safe.
            VuThreadPublishStop();
        }

        /// <summary>
        /// Reopens VIF's gate for a program the worker finished. A volatile test and
        /// nothing else in the common case, so the main loop can call it every iteration.
        /// </summary>
        internal void VuThreadPublishStop()
        {
            if (!vuThreadStopPending)
                return;

            vuThreadStopPending = false;
            // Retain the serialized T/D latches until EE can update INTC safely.
            bool interrupt = TBitPending || DBitPending;
            if (TBitPending) VpuStat |= 0x0400u;
            if (DBitPending) VpuStat |= 0x0200u;
            TBitPending = false;
            DBitPending = false;
            if (interrupt)
                HWController.Intc.SetInterrupt(HWController.Intc.IRQ.VU1);
            HWController.Vif.NotifyVuMicroStopped(1);
        }

        /// <summary>
        /// The worker. It owns no state of its own: the budget comes from the distance to
        /// the EE, and the work is the same chain the inline path runs.
        /// </summary>
        private void VUThreadRunX86()
        {
            onVuWorkerThread = true;

            while (!vuThreadStop)
            {
                if (vuThreadStatePauseRequested)
                {
                    vuThreadStatePaused.Set();
                    while (!vuThreadStateResume.IsSet) Thread.SpinWait(16);
                    vuThreadStatePaused.Reset();
                    continue;
                }
                if (!vuThreadActive)
                {
                    // Remain ready for a launch without a scheduler sleep.
                    Thread.SpinWait(32);
                    continue;
                }

                if (!Running)
                {
                    // Between programs. This is NOT a park to sleep through -- the EE hands
                    // over the next program within a few hundred instructions and a
                    // Thread.Sleep(1) here would stall it for up to 15ms, per program. Stay
                    // hot with a short pause and no yield.
                    System.Threading.Thread.SpinWait(24);
                    continue;
                }

                uint published = Volatile.Read(ref *eeCountPtr);
                uint before = Volatile.Read(ref runState->Count);
                int distance = unchecked((int)(published - before));
                if (distance <= 0 || (vuThreadParked && vuThreadParkedAt == published))
                {
                    // Level with the EE, or parked on a pair the published cycles cannot
                    // cover. The EE is running and will retire more almost at once, so
                    // this is a pause, never a yield -- yielding here would make every
                    // sync point wait a scheduler quantum.
                    System.Threading.Thread.SpinWait(16);
                    continue;
                }
                // CDI or smartV2. Bounded slices permit state/mode pauses while EE keeps
                // advancing. Pacing always uses architectural Count, not return totals.
                if (HWController.Vif.instance?.vu1SmartV2Mode == true)
                    SmartV2RunX86WorkerPairs((uint)Math.Min(distance, WorkerCycleSlice));
                else
                    RunX86WorkerPairs((uint)Math.Min(distance, WorkerCycleSlice));
                vuThreadCount = Volatile.Read(ref runState->Count);
                vuThreadGifBlocked = Running && runState->ExitReason == (int)VU1_JITx86.ExitReason.XGKick;
                // No progress with every published cycle on offer (and not a GIF refusal,
                // which the EE drains): parked until the EE publishes more. The count is
                // written before the flag so an EE that sees the flag sees its count.
                bool parked = Running && !vuThreadGifBlocked && vuThreadCount == before &&
                    distance <= WorkerCycleSlice;
                if (parked)
                    vuThreadParkedAt = published;
                vuThreadParked = parked;
                if (!Running)
                {
                    // Do not publish a stop from inside the native epilogue.
                    vuThreadStopPending = true;
                    vuThreadActive = false;
                }

            }
            onVuWorkerThread = false;
        }

        /// <summary>
        /// Stops the worker. Used by reset, savestate load and shutdown, all of which
        /// need VU1 quiescent before they touch its state.
        /// </summary>
        internal void StopVuThread()
        {
            vuThreadActive = false;
            vuThreadStop = true;
            vuThreadStateResume.Set();

            Thread worker = vuThread;
            worker?.Join();
            vuThread = null;
            vuThreadStatePauseRequested = false;
            vuThreadStatePaused.Reset();
        }

        internal bool PauseVuThreadForState()
        {
            if (vuThread == null || OnVuWorkerThread || vuThreadStatePauseRequested)
                return false;
            vuThreadStatePaused.Reset();
            vuThreadStateResume.Reset();
            vuThreadStatePauseRequested = true;
            while (!vuThreadStatePaused.IsSet) Thread.SpinWait(16);
            return true;
        }

        internal void ResumeVuThreadAfterState()
        {
            if (!vuThreadStatePauseRequested)
            {
                if (vuThread == null && Running && HWController.Vif.instance?.vu1ThreadMode == true)
                    VuThreadLaunch();
                return;
            }
            vuThreadCount = runState->Count;
            vuThreadGifBlocked = false;
            vuThreadParked = false;
            vuThreadActive = Running;
            vuThreadStatePauseRequested = false;
            vuThreadStateResume.Set();
            // Complete the pause handshake before another caller can request a new
            // pause and reset the resume event while the worker is still waking.
            while (vuThreadStatePaused.IsSet)
                Thread.SpinWait(16);
        }
    }
}
