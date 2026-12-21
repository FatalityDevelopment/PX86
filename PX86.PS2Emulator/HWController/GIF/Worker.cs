using PX86;
using PX86.PS2Emulator.Memory;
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
        public static Gif instance;

        // Dumps every GIF texture upload (BITBLTBUF/TRXREG/TRXDIR-tracked host->GS
        // transfers) to .bmp under dumps/gif_textures, plus a gifdump.txt log --
        // decode/hash/dedup work runs on every AD register write and every IMAGE
        // qword drain when this is on, so it must default OFF. Set PS2_GIF_TEXTURE_DUMP=1
        // to enable for debugging.

        private enum WorkerCommandType : byte
        {
            Write8,
            Write16,
            Write32,
            Write64,
            Write128,
            Path1Qword,
            Path2Qword,
            Path3Qword,
            Path2BulkWords,
                Path3BulkWords,
                Path3BulkUlongs,
                XgkickPath1,
                FinishPath3Dma,
                ReleaseSignalStall,
                SetVifPath3Masked,
            SetPathQueued,
            GsWrite64,
            GsPresent,
            Reset,
        }

        private struct WorkerCommand
        {
            public WorkerCommandType Type;
            public long Sequence;
            public uint A;
            public uint B;
            public ulong Lo;
            public ulong Hi;
            public uint[] Words;
            public ulong[] Ulongs;
            public int Count;
            public bool Flag;
        }

        private readonly ConcurrentQueue<WorkerCommand> workerCommands = new();
        private readonly AutoResetEvent workerWake = new(false);
        private readonly AutoResetEvent workerProgress = new(false);
        private Thread workerThread;
        private volatile bool workerStop;
        private int workerThreadId;
        private long workerEnqueuedSequence;
        private long workerCompletedSequence;
        private ref int pendingPresentCommand => ref runState->PendingPresentCommand;
        private volatile bool workerStarted;
        private bool path3StalledSnapshot { get => Volatile.Read(ref runState->Path3StalledSnapshot) != 0; set => Volatile.Write(ref runState->Path3StalledSnapshot, value ? 1 : 0); }
        private volatile bool workerSleeping;
        private int workerQueuedUnits;
        private int pendingPath1Publications { get => runState->PendingPath1Publications; set => runState->PendingPath1Publications = value; }
        private bool noRenderSink { get => runState->NoRenderSink != 0; set => runState->NoRenderSink = value ? 1 : 0; }
        private int disabledPathMask { get => runState->DisabledPathMask; set => runState->DisabledPathMask = value; }
        private readonly object workerStartSync = new();

        private const int WorkerWakeBatchUnits = 0x400;
        // Never let continuous producer traffic starve the actual GIF consumer.
        // After this many published qword/command units, parse the path rings before
        // accepting another worker-command batch.
        private const int WorkerConsumeBatchUnits = 0x1000;

        private bool IsWorkerThread => workerStarted && Environment.CurrentManagedThreadId == workerThreadId;

        // Producer-visible PATH1 admission. The large software rings are staging only;
        // guest-visible producer progress is limited to the GIF's 16-qword admission
        // window. PATH1 and PATH2 share that window. PATH3 keeps its existing atomic
        // DMAC staging model and is excluded here because its software backlog is not
        // physical FIFO occupancy.
        public int Path1AdmissionQwc
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            get
            {
                if (IsPathDisabled(1))
                    return FIFO_QWC_CAPACITY;

                if (Volatile.Read(ref runState->PendingPath1Publications) != 0)
                    return 0;

                uint owner = (Volatile.Read(ref runState->Stat) >> STAT_APATH_SHIFT) & 0x3u;
                if (owner >= 2u)
                    return 0;

                int used = path1Queue.Count + path2Queue.Count;
                if (used >= FIFO_QWC_CAPACITY)
                    return 0;

                return FIFO_QWC_CAPACITY - used;
            }
        }

        public bool CanAcceptPath1Xgkick
        {
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            get => Path1AdmissionQwc != 0;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool IsPathDisabled(int path) =>
            noRenderSink || (path >= 1 && path <= 3 && (Volatile.Read(ref runState->DisabledPathMask) & (1 << path)) != 0);

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static int CommandUnits(in WorkerCommand command) =>
            command.Count > 0 ? command.Count : 1;

        // 2026-08-11: RE-ATTEMPTED enabling this (restoring the pre-Vulkan-rewrite
        // conditional form gated on GS.DedicatedGifWorkerEnabled) on the theory that
        // every call site's existing `if (UseWorker && !IsWorkerThread)` marshaling
        // made it safe. It is NOT safe as this file/GS.cs stand today: live-tested
        // against a real boot+navigation and it produced real visible texture
        // corruption AND a deadlock within the first ~minute. Something in the 785
        // lines that changed in this file during the Vulkan/GPU-worker rewrite
        // (git aab4c38e -> current) broke an invariant the marshaling depended on --
        // NOT yet identified. Reverted to hard-disabled. Do not re-enable without
        // first finding the specific broken invariant; re-testing "does it still
        // corrupt" without a new hypothesis just reproduces the same failure.
        private bool UseWorker => false;

        private long NextWorkerSequence() => Interlocked.Increment(ref workerEnqueuedSequence);

        private void EnqueueWorker(in WorkerCommand command)
        {
            workerCommands.Enqueue(command);

            int queued = Interlocked.Add(ref workerQueuedUnits, CommandUnits(in command));
            if (workerSleeping || queued >= WorkerWakeBatchUnits)
            {
                Interlocked.Exchange(ref workerQueuedUnits, 0);
                workerWake.Set();
            }
        }

        public void SignalWorker()
        {
            if (UseWorker)
            {
                Interlocked.Exchange(ref workerQueuedUnits, 0);
                workerWake.Set();
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool PathExecutionBusy(int path)
        {
            GifPathState ps = paths[path];

            // Buffered/staged input means the path is not done even if the parser is
            // currently sitting at a tag boundary.
            if (path == 1 && path1StagedPending != 0)
                return true;
            if (path == 2 && path2StagedPending != 0)
                return true;

            QwordRing q = path == 1 ? path1Queue : path == 2 ? path2Queue : path3Queue;
            if (q.Count != 0)
                return true;

            // An empty host ring does not make a partially-consumed GIFtag complete.
            // Conversely, stale APATH by itself is not enough to hold FLUSH/MSCALF
            // once the parser has reached a clean tag boundary.
            return !ps.ExpectingTag && ps.Nloop != 0;
        }

        public unsafe bool IsPath1Or2Busy
        {
            get
            {
                PX86.PS2Emulator.HWController.Vif.SyncVu1ToEe();
                if (Volatile.Read(ref runState->PendingPath1Publications) != 0)
                    return true;
                return PathExecutionBusy(1) || PathExecutionBusy(2);
            }
        }

        // [REG-WATCH] Diagnostic-only breakdown of IsPath1Or2Busy, for the Punisher
        // comic-intro stall investigation (VIF1's MSCALF gate). Read by VIF.cs on
        // entry to and resolution of a gifWait defer so the log shows exactly which
        // sub-condition (a stuck pendingPath1Publications counter vs a genuinely
        // still-mid-packet path) is holding it, instead of just the bool.
        internal string Path1Or2BusyReasonDiag
        {
            get
            {
                int pend = Volatile.Read(ref runState->PendingPath1Publications);
                GifPathState p1 = paths[1];
                GifPathState p2 = paths[2];
                return $"pendingPath1Pub={pend} activePath={activePath} " +
                       $"p1[expectTag={p1.ExpectingTag} nloop={p1.Nloop}] " +
                       $"p2[expectTag={p2.ExpectingTag} nloop={p2.Nloop}]";
            }
        }

        public bool IsAnyPathBusy
        {
            get
            {
                if (Volatile.Read(ref runState->PendingPath1Publications) != 0)
                    return true;
                return PathExecutionBusy(1) || PathExecutionBusy(2) ||
                    (PathExecutionBusy(3) &&
                     !(((mode & 0x1u) != 0 && !Path3ActivePacketInProgress) || Path3MaskBlocksNow));
            }
        }

        public void WaitForWorkerIdle(int maxWaitMs = -1)
        {
            if (!UseWorker || IsWorkerThread)
                return;

            long target = Volatile.Read(ref workerEnqueuedSequence);
            if (Volatile.Read(ref workerCompletedSequence) >= target)
                return;

            // Commands can sit below the wake-batching threshold with the worker
            // asleep; kick it or this wait would deadlock on workerProgress.
            Interlocked.Exchange(ref workerQueuedUnits, 0);
            workerWake.Set();

            if (maxWaitMs < 0)
            {
                while (Volatile.Read(ref workerCompletedSequence) < target)
                    workerProgress.WaitOne();
                return;
            }

            // Bounded flush: callers on the EE thread (GS-download DMA) must never
            // hard-deadlock on a wedged/parked worker — a slightly stale VRAM
            // sample beats freezing the machine.
            long deadline = Environment.TickCount64 + maxWaitMs;
            while (Volatile.Read(ref workerCompletedSequence) < target)
            {
                long left = deadline - Environment.TickCount64;
                if (left <= 0)
                    return;
                workerProgress.WaitOne((int)Math.Min(left, 10));
            }
        }

        private void StartWorker()
        {
            if (workerStarted)
                return;

            lock (workerStartSync)
            {
                if (workerStarted)
                    return;

                workerThread = new Thread(WorkerLoop)
                {
                    IsBackground = true,
                    Name = "GIF/GS Worker"
                };
                workerStarted = true;
                workerThread.Start();
            }
        }

        private void WorkerLoop()
        {
            workerThreadId = Environment.CurrentManagedThreadId;

            while (!workerStop)
            {
                bool hadWork = false;
                long completedThrough = 0;

                // Consume the complete published command run, then parse/rasterize the
                // accumulated path rings once. This mirrors MTGS packet-run batching.
                BeginStatCommitBatch();
                try
                {
                    int publishedUnits = 0;
                    while (workerCommands.TryDequeue(out WorkerCommand command))
                    {
                        hadWork = true;
                        int commandUnits = CommandUnits(in command);
                        bool discarded = ShouldDiscardWorkerCommand(in command);
                        try
                        {
                            if (!discarded)
                            {
                                // Preserve producer order between path traffic and GIF/GS
                                // control commands. Flush all previously published path work
                                // before an ordering-sensitive control command is applied.
                                if (WorkerCommandNeedsPathOrderBarrier(command.Type) && HasQueuedPathWork())
                                {
                                    AdvanceQueuedPathsCore();
                                    publishedUnits = 0;
                                }

                                ExecuteWorkerCommand(in command);
                            }

                            completedThrough = command.Sequence;
                        }
                        catch (Exception ex)
                        {
                            // Scoped to ONE command: a failure here used to abort the whole
                            // iteration via the outer catch, which skipped the drain call
                            // below entirely -- so a single bad command meant path1Queue/etc.
                            // never got a chance to shrink, and the very next command (or the
                            // next iteration) hit the same full-ring condition instantly,
                            // spinning in a tight exception loop forever instead of recovering.
                            // Log, drop this one command's effect, and keep going so the drain
                            // below still runs every iteration regardless.
                            completedThrough = command.Sequence;
                            ConsoleOutput.PrintLine(ConsoleColor.Red, $"[GIF WORKER] command {command.Type} threw, dropped: {ex}");
                        }
                        finally
                        {
                            if (command.Words != null)
                                ArrayPool<uint>.Shared.Return(command.Words);
                            if (command.Ulongs != null)
                                ArrayPool<ulong>.Shared.Return(command.Ulongs);
                        }

                        publishedUnits += commandUnits;

                        // ConcurrentQueue may never become empty while the emulator is
                        // producing continuously. Drain the data already published to the
                        // three path rings at a bounded interval so the consumer cannot lag
                        // farther behind every frame.
                        if (publishedUnits >= WorkerConsumeBatchUnits)
                            break;
                    }

                    DropDisabledPathDataCore();

                    if (!noRenderSink &&
                        (hadWork || path1Queue.Count != 0 || path2Queue.Count != 0 || path3Queue.Count != 0 || path3FinishAfterDrain))
                    {
                        AdvanceQueuedPathsCore(WorkerConsumeBatchUnits);
                    }
                    else if (noRenderSink)
                    {
                        DropAllPathDataCore();
                    }
                }
                catch (Exception ex)
                {
                    // Final safety net for anything outside the per-command try above
                    // (e.g. DropDisabledPathDataCore/AdvanceQueuedPathsCore itself).
                    ConsoleOutput.PrintLine(ConsoleColor.Red, $"[GIF WORKER] unhandled exception: {ex}");
                }
                finally
                {
                    EndStatCommitBatch();
                }

                if (completedThrough != 0)
                {
                    Volatile.Write(ref workerCompletedSequence, completedThrough);
                    workerProgress.Set();
                }

                if (!hadWork &&
                    workerCommands.IsEmpty &&
                    path1Queue.Count == 0 &&
                    path2Queue.Count == 0 &&
                    path3Queue.Count == 0 &&
                    !path3FinishAfterDrain)
                {
                    workerSleeping = true;

                    // Close the enqueue-vs-sleep race.
                    if (!workerCommands.IsEmpty ||
                        path1Queue.Count != 0 ||
                        path2Queue.Count != 0 ||
                        path3Queue.Count != 0 ||
                        path3FinishAfterDrain)
                    {
                        workerSleeping = false;
                        continue;
                    }

                    // A bounded idle wait guarantees that a small below-threshold command
                    // run cannot remain unpublished forever if an event edge is lost.
                    // The producer still batches aggressively; idle polling is only 1 kHz.
                    workerWake.WaitOne(1);
                    workerSleeping = false;
                    Interlocked.Exchange(ref workerQueuedUnits, 0);
                }
            }
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool ShouldDiscardWorkerCommand(in WorkerCommand command)
        {
            if (noRenderSink)
            {
                return command.Type != WorkerCommandType.Reset &&
                       command.Type != WorkerCommandType.ReleaseSignalStall &&
                       command.Type != WorkerCommandType.SetVifPath3Masked &&
                       command.Type != WorkerCommandType.SetPathQueued &&
                       command.Type != WorkerCommandType.GsWrite64 &&
                       command.Type != WorkerCommandType.GsPresent &&
                       command.Type != WorkerCommandType.FinishPath3Dma;
            }

            return command.Type switch
            {
                WorkerCommandType.Path1Qword or WorkerCommandType.XgkickPath1 => IsPathDisabled(1),
                WorkerCommandType.Path2Qword or WorkerCommandType.Path2BulkWords => IsPathDisabled(2),
                WorkerCommandType.Path3Qword or WorkerCommandType.Path3BulkWords or WorkerCommandType.Path3BulkUlongs => IsPathDisabled(3),
                _ => false,
            };
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private static bool WorkerCommandNeedsPathOrderBarrier(WorkerCommandType type) => type switch
        {
            WorkerCommandType.ReleaseSignalStall or
            WorkerCommandType.SetVifPath3Masked or
            WorkerCommandType.GsWrite64 => true,
            _ => false,
        };

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        private bool HasQueuedPathWork() =>
            path1Queue.Count != 0 || path2Queue.Count != 0 || path3Queue.Count != 0;

        private void ExecuteWorkerCommand(in WorkerCommand command)
        {
            switch (command.Type)
            {
                case WorkerCommandType.Write8: WriteRegister8(command.A, (byte)command.B); break;
                case WorkerCommandType.Write16: WriteRegister16(command.A, (ushort)command.B); break;
                case WorkerCommandType.Write32: WriteRegister(command.A, command.B); break;
                case WorkerCommandType.Write64: WriteRegister64(command.A, command.Lo); break;
                case WorkerCommandType.Write128: WriteRegister128(command.A, command.Lo, command.Hi); break;
                case WorkerCommandType.Path1Qword: EnqueuePath1Qword(command.Lo, command.Hi); break;
                case WorkerCommandType.Path2Qword: EnqueuePath2Qword(command.Lo, command.Hi, command.Flag); break;
                case WorkerCommandType.Path3Qword: EnqueuePath3Qword(command.Lo, command.Hi); break;
                case WorkerCommandType.Path2BulkWords:
                    path2Queue.EnqueueBulkFromWords(command.Words, 0, command.Count, ref gifEnqueueSeq, command.Flag ? (byte)1 : (byte)0);
                    FinishPath2BulkEnqueue();
                    break;
                case WorkerCommandType.Path3BulkWords:
                    path3Queue.EnqueueBulkFromWords(command.Words, 0, command.Count, ref gifEnqueueSeq);
                    FinishPath3BulkEnqueue();
                    break;
                case WorkerCommandType.Path3BulkUlongs:
                    path3Queue.EnqueueBulkFromUlongs(command.Ulongs, command.Count, ref gifEnqueueSeq);
                    FinishPath3BulkEnqueue();
                    break;
                case WorkerCommandType.XgkickPath1:
                    try
                    {
                        EnqueueXgkickPath1Packet(command.Words, command.Count, command.Flag);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref runState->PendingPath1Publications);
                    }
                    break;
                case WorkerCommandType.FinishPath3Dma:
                    if (IsPathDisabled(3))
                    {
                        path3FinishAfterDrain = false;
                        PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
                    }
                    else
                    {
                        path3FinishAfterDrain = true;
                        CommitStat();
                    }
                    break;
                case WorkerCommandType.ReleaseSignalStall:
                    ReleaseSignalStall();
                    break;
                case WorkerCommandType.SetVifPath3Masked:
                    SetVifPath3Masked(command.Flag);
                    break;
                case WorkerCommandType.SetPathQueued:
                    SetPathQueued((int)command.A, command.Flag);
                    break;
                case WorkerCommandType.GsWrite64:
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.Write64FromGifWorker(command.A, command.Lo);
                    break;
                case WorkerCommandType.GsPresent:
                    try
                    {
                        // Was budgeted at WorkerConsumeBatchUnits (4096 qwords) -- a scene
                        // with more queued primitive data than that would only be partially
                        // pushed through before PresentFromGifWorker() fires, showing a
                        // genuinely incomplete frame. AdvanceQueuedPathsCore already has its
                        // own internal termination (budget exhausted OR a path genuinely not
                        // runnable, e.g. stopped/Path3Blocked); calling it once with its
                        // default (unbounded) budget instead of wrapping it in a retry loop
                        // avoids spinning forever if a path is legitimately blocked rather
                        // than just short on budget.
                        if (HasQueuedPathWork())
                            AdvanceQueuedPathsCore();
                        PX86.PS2Emulator.GS.PS2Vulkan.instance?.PresentFromGifWorker();
                    }
                    finally
                    {
                        Interlocked.Exchange(ref pendingPresentCommand, 0);
                    }
                    break;
                case WorkerCommandType.Reset:
                    Reset(command.Flag);
                    break;
            }
        }

        public void QueueGsWrite64(uint addr, ulong value)
        {
            if (!UseWorker || IsWorkerThread)
            {
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.Write64FromGifWorker(addr, value);
                return;
            }

            long seq = NextWorkerSequence();
            EnqueueWorker(new WorkerCommand
            {
                Type = WorkerCommandType.GsWrite64,
                Sequence = seq,
                A = addr,
                Lo = value,
            });
        }

        public void QueueGsPresent()
        {
            if (!UseWorker || IsWorkerThread)
            {
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.PresentFromGifWorker();
                return;
            }

            if (Interlocked.Exchange(ref pendingPresentCommand, 1) != 0)
            {
                workerWake.Set();
                return;
            }

            long seq = NextWorkerSequence();
            EnqueueWorker(new WorkerCommand
            {
                Type = WorkerCommandType.GsPresent,
                Sequence = seq,
            });
        }

        public void SetNoRender(bool disabled = true)
        {
            noRenderSink = disabled;
            if (disabled)
            {
                Volatile.Write(ref runState->DisabledPathMask, (1 << 1) | (1 << 2) | (1 << 3));
                SignalWorker();
            }
        }

        public void DisablePath(int path)
        {
            if ((uint)(path - 1) >= 3u)
                throw new ArgumentOutOfRangeException(nameof(path), "GIF path must be 1, 2, or 3.");

            Interlocked.Or(ref runState->DisabledPathMask, 1 << path);
            SignalWorker();
        }

        private void DropDisabledPathDataCore()
        {
            int mask = Volatile.Read(ref runState->DisabledPathMask);

            if ((mask & (1 << 1)) != 0)
            {
                path1Queue.Clear();
                paths[1].Reset();
                if (activePath == 1) activePath = 0;
            }

            if ((mask & (1 << 2)) != 0)
            {
                path2Queue.Clear();
                paths[2].Reset();
                if (activePath == 2) activePath = 0;
            }

            if ((mask & (1 << 3)) != 0)
            {
                path3Queue.Clear();
                paths[3].Reset();
                if (activePath == 3) activePath = 0;

                if (path3FinishAfterDrain)
                {
                    path3FinishAfterDrain = false;
                    PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
                }
            }

            UpdateQueuedFlagsAndFifo();
            CommitStat();
        }

        private void DropAllPathDataCore()
        {
            path1Queue.Clear();
            path2Queue.Clear();
            path3Queue.Clear();
            paths[1].Reset();
            paths[2].Reset();
            paths[3].Reset();
            activePath = 0;

            if (path3FinishAfterDrain)
            {
                path3FinishAfterDrain = false;
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }

            UpdateQueuedFlagsAndFifo();
            CommitStat();
        }

    }
}
