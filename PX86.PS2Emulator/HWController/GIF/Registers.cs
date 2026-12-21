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
    // Process-lifetime GIF state, allocated once in native memory so the emitted
    // GIFx86 entry points and the managed code read and write the one copy. Laid
    // out explicitly for the same reason the EE, IOP and VU states are: the
    // emitter resolves every offset from this struct, so a field moving cannot
    // silently desynchronize the native side.
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0x300)]
    internal unsafe struct GifRuntimeState
    {
        // ---- registers ----
        [System.Runtime.InteropServices.FieldOffset(0x00)] public uint Ctrl;
        [System.Runtime.InteropServices.FieldOffset(0x04)] public uint Mode;
        [System.Runtime.InteropServices.FieldOffset(0x08)] public uint Stat;

        // ---- path admission ----
        [System.Runtime.InteropServices.FieldOffset(0x0C)] public int Stopped;
        [System.Runtime.InteropServices.FieldOffset(0x10)] public int SignalStalled;
        [System.Runtime.InteropServices.FieldOffset(0x14)] public int Path3MaskedByVif;
        [System.Runtime.InteropServices.FieldOffset(0x18)] public int NoRenderSink;
        [System.Runtime.InteropServices.FieldOffset(0x1C)] public int DisabledPathMask;
        [System.Runtime.InteropServices.FieldOffset(0x20)] public int PendingPath1Publications;

        // ---- ring occupancy ----
        // These are the rings' own counts, not copies: QwordRing addresses its
        // count through a pointer into this block.
        [System.Runtime.InteropServices.FieldOffset(0x24)] public int Path1Count;
        [System.Runtime.InteropServices.FieldOffset(0x28)] public int Path2Count;
        [System.Runtime.InteropServices.FieldOffset(0x2C)] public int Path3Count;

        // ---- PATH3 admission inputs ----
        // Path3BlockedNow reduces to these once `stopped` has been tested, so the
        // emitted PATH1 admission test needs them. PATH3's two flags are bound the
        // same way the ring counts are: the path state addresses them here, so
        // there is one copy rather than a mirror.
        [System.Runtime.InteropServices.FieldOffset(0x30)] public int ActivePath;
        [System.Runtime.InteropServices.FieldOffset(0x34)] public int Path3ExpectingTag;
        [System.Runtime.InteropServices.FieldOffset(0x38)] public int Path3Eop;

        // ---- PATH1 ring, for the emitted enqueue ----
        // The rings are a fixed 1<<20 and EnsureCapacity drops the oldest entries
        // instead of growing, so the backing arrays never move: pinned once, their
        // addresses are stable for the process and the emitted code can hold them.
        [System.Runtime.InteropServices.FieldOffset(0x3C)] public int Path1Head;
        [System.Runtime.InteropServices.FieldOffset(0x40)] public int Path1Tail;
        [System.Runtime.InteropServices.FieldOffset(0x44)] public int Path1Mask;
        [System.Runtime.InteropServices.FieldOffset(0x48)] public int Path1Capacity;
        [System.Runtime.InteropServices.FieldOffset(0x50)] public ulong Path1Payload;
        [System.Runtime.InteropServices.FieldOffset(0x58)] public ulong Path1Sequence;
        [System.Runtime.InteropServices.FieldOffset(0x60)] public ulong Path1Flags;
        [System.Runtime.InteropServices.FieldOffset(0x68)] public ulong EnqueueSeq;

        // ---- the GIF's own state, for the emitted PATH1 publish ----
        // The one copy: the managed fields of the same names address these slots.
        [System.Runtime.InteropServices.FieldOffset(0x70)] public fixed uint Tag[4];
        [System.Runtime.InteropServices.FieldOffset(0x80)] public uint Cnt;
        [System.Runtime.InteropServices.FieldOffset(0x84)] public uint P3cnt;
        [System.Runtime.InteropServices.FieldOffset(0x88)] public uint P3tag;
        [System.Runtime.InteropServices.FieldOffset(0x8C)] public int FifoQwc;
        [System.Runtime.InteropServices.FieldOffset(0x90)] public int PendingFifoQwc;
        [System.Runtime.InteropServices.FieldOffset(0x94)] public int Path1Queued;
        [System.Runtime.InteropServices.FieldOffset(0x98)] public int Path2Queued;
        [System.Runtime.InteropServices.FieldOffset(0x9C)] public int Path3Queued;
        [System.Runtime.InteropServices.FieldOffset(0xA0)] public int StatCommitBatchDepth;
        [System.Runtime.InteropServices.FieldOffset(0xA4)] public int StatCommitPending;
        [System.Runtime.InteropServices.FieldOffset(0xA8)] public int InlineDrainInProgress;
        [System.Runtime.InteropServices.FieldOffset(0xAC)] public int SignalSchedulerYieldPending;
        [System.Runtime.InteropServices.FieldOffset(0xB0)] public long PresentMark;
        [System.Runtime.InteropServices.FieldOffset(0xB8)] public int Path3FinishAfterDrain;
        [System.Runtime.InteropServices.FieldOffset(0xBC)] public int Vif1ResumePending;
        [System.Runtime.InteropServices.FieldOffset(0xC0)] public int Path1StagedPending;
        [System.Runtime.InteropServices.FieldOffset(0xC4)] public int Path3StatusPending;
        [System.Runtime.InteropServices.FieldOffset(0xC8)] public int Path3StalledSnapshot;
        // Set once VU1's worker thread exists: PATH1 then has a producer that is not
        // the EE, and only the managed publish knows which thread it is on.
        [System.Runtime.InteropServices.FieldOffset(0xCC)] public int Path1Concurrent;
        [System.Runtime.InteropServices.FieldOffset(0xD0)] public uint CommittedStat;
        [System.Runtime.InteropServices.FieldOffset(0xD4)] public uint CommittedCtrl;
        [System.Runtime.InteropServices.FieldOffset(0xD8)] public uint CommittedMode;
        [System.Runtime.InteropServices.FieldOffset(0xDC)] public uint CommittedCnt;
        [System.Runtime.InteropServices.FieldOffset(0xE0)] public fixed uint CommittedTag[4];
        [System.Runtime.InteropServices.FieldOffset(0xF0)] public uint CommittedP3cnt;
        [System.Runtime.InteropServices.FieldOffset(0xF4)] public uint CommittedP3tag;
        // VIF1's gifWait (int*): whether VIF1 is parked on the GIF, the one case a GIF
        // wake of the VIF1 DMA is for. Null when the VIF was not built first.
        [System.Runtime.InteropServices.FieldOffset(0xF8)] public ulong Vif1GifWait;

        // ---- what the emitted publish reaches outside the GIF ----
        [System.Runtime.InteropServices.FieldOffset(0x100)] public ulong Vu1State;   // VU1.RuntimeState*
        [System.Runtime.InteropServices.FieldOffset(0x108)] public ulong GsFront;    // PS2Vulkan.GsFrontState*
        [System.Runtime.InteropServices.FieldOffset(0x110)] public ulong HwRegs;     // RAM.HW_REGS, pinned
        [System.Runtime.InteropServices.FieldOffset(0x118)] public ulong ReglistPairs;

        // ---- the four paths' parser state (GifPathState addresses these) ----
        [System.Runtime.InteropServices.FieldOffset(0x120)] public GifPathNative Path0;
        [System.Runtime.InteropServices.FieldOffset(0x170)] public GifPathNative Path1;
        [System.Runtime.InteropServices.FieldOffset(0x1C0)] public GifPathNative Path2;
        [System.Runtime.InteropServices.FieldOffset(0x210)] public GifPathNative Path3;
        // Staged PATH2 (Path2Staged) and the drain tail it shares with the ring drain, here
        // so the emitted PATH2 publish reads and writes them too.
        [System.Runtime.InteropServices.FieldOffset(0x260)] public int Path2StagedPending;
        [System.Runtime.InteropServices.FieldOffset(0x264)] public int Path2TransferEndPending;
        [System.Runtime.InteropServices.FieldOffset(0x268)] public int Path3DrainWake;
        [System.Runtime.InteropServices.FieldOffset(0x270)] public long RetiredTotal;
        // The emitted publish's commit leaves the register window (and the Committed* copies)
        // behind and sets this; FlushMirror brings them up to date where they are read.
        [System.Runtime.InteropServices.FieldOffset(0x278)] public int MirrorDirty;

        // PATH2's and PATH3's ring cursors and storage, as PATH1's above (QwordRing.BindRing).
        [System.Runtime.InteropServices.FieldOffset(0x280)] public int Path2Head;
        [System.Runtime.InteropServices.FieldOffset(0x284)] public int Path2Tail;
        [System.Runtime.InteropServices.FieldOffset(0x288)] public int Path2Mask;
        [System.Runtime.InteropServices.FieldOffset(0x28C)] public int Path2Capacity;
        [System.Runtime.InteropServices.FieldOffset(0x290)] public ulong Path2Payload;
        [System.Runtime.InteropServices.FieldOffset(0x298)] public ulong Path2Sequence;
        [System.Runtime.InteropServices.FieldOffset(0x2A0)] public ulong Path2Flags;
        [System.Runtime.InteropServices.FieldOffset(0x2A8)] public int Path3Head;
        [System.Runtime.InteropServices.FieldOffset(0x2AC)] public int Path3Tail;
        [System.Runtime.InteropServices.FieldOffset(0x2B0)] public int Path3Mask;
        [System.Runtime.InteropServices.FieldOffset(0x2B4)] public int Path3Capacity;
        [System.Runtime.InteropServices.FieldOffset(0x2B8)] public ulong Path3Payload;
        [System.Runtime.InteropServices.FieldOffset(0x2C0)] public ulong Path3Sequence;
        [System.Runtime.InteropServices.FieldOffset(0x2C8)] public ulong Path3Flags;
        // The PATH3 status retire scheduled last (its event carries the generation it is for).
        [System.Runtime.InteropServices.FieldOffset(0x2D0)] public ulong Path3StatusGeneration;
        // The FIFO register's partial qword: its words and which of their bytes were written.
        [System.Runtime.InteropServices.FieldOffset(0x2D8)] public fixed uint FifoWords[4];
        [System.Runtime.InteropServices.FieldOffset(0x2E8)] public fixed uint FifoByteMask[4];
        [System.Runtime.InteropServices.FieldOffset(0x2F8)] public int PendingPresentCommand;
        [System.Runtime.InteropServices.FieldOffset(0x2FC)] public int PresentDmaResumeScheduled;
    }

    // One GIF path's tag/register-slot state. ExpectingTag and Eop of PATH3 live in
    // GifRuntimeState.Path3ExpectingTag/Path3Eop instead (the emitted PATH1 admission
    // test reads them there); its slots here are unused.
    [System.Runtime.InteropServices.StructLayout(
        System.Runtime.InteropServices.LayoutKind.Explicit, Size = 0x50)]
    internal unsafe struct GifPathNative
    {
        [System.Runtime.InteropServices.FieldOffset(0x00)] public int ExpectingTag;
        [System.Runtime.InteropServices.FieldOffset(0x04)] public uint Nloop;
        [System.Runtime.InteropServices.FieldOffset(0x08)] public uint Regs;
        [System.Runtime.InteropServices.FieldOffset(0x0C)] public uint Format;
        [System.Runtime.InteropServices.FieldOffset(0x10)] public int Eop;
        [System.Runtime.InteropServices.FieldOffset(0x14)] public uint RegIndex;
        [System.Runtime.InteropServices.FieldOffset(0x18)] public uint RegsConsumedInLoop;
        [System.Runtime.InteropServices.FieldOffset(0x1C)] public uint SingleReg;
        [System.Runtime.InteropServices.FieldOffset(0x20)] public ulong RegList;
        [System.Runtime.InteropServices.FieldOffset(0x28)] public ulong DecodeKeyRegList;
        [System.Runtime.InteropServices.FieldOffset(0x30)] public uint DecodeKeyRegsFormat;
        [System.Runtime.InteropServices.FieldOffset(0x34)] public int DecodeKeyValid;
        [System.Runtime.InteropServices.FieldOffset(0x38)] public int BatchablePackedPattern;
        [System.Runtime.InteropServices.FieldOffset(0x3C)] public int AllAdPattern;
        [System.Runtime.InteropServices.FieldOffset(0x40)] public fixed byte DecodedRegs[16];
    }

    internal unsafe partial class Gif
    {
        public GifRuntimeState* runState;

        public Gif(HWController hw)
        {
            this.hw = hw;

            // Allocated before anything can touch the state it backs, including the
            // rings, whose counts live inside it.
            runState = (GifRuntimeState*)System.Runtime.InteropServices.NativeMemory.AllocZeroed(
                (nuint)sizeof(GifRuntimeState));
            path1Queue.BindCount(&runState->Path1Count);
            path2Queue.BindCount(&runState->Path2Count);
            path3Queue.BindCount(&runState->Path3Count);
            paths = new GifPathState[]
            {
                new GifPathState(&runState->Path0),
                new GifPathState(&runState->Path1),
                new GifPathState(&runState->Path2),
                new GifPathState(&runState->Path3),
            };
            paths[3].BindFlags(&runState->Path3ExpectingTag, &runState->Path3Eop);
            runState->HwRegs = (ulong)hwRegsPin.AddrOfPinnedObject().ToInt64();
            runState->ReglistPairs = (ulong)System.Runtime.InteropServices.NativeMemory.Alloc((nuint)(ReglistPairsPerDrain * 16));
            if (PX86.PS2Emulator.GS.PS2Vulkan.instance != null)
                runState->GsFront = (ulong)PX86.PS2Emulator.GS.PS2Vulkan.instance.front;
            if (Vif.instance != null)
                runState->Vif1GifWait = (ulong)Vif.instance.Vif1GifWaitSlot;
            path1Queue.BindRing(&runState->Path1Head, &runState->Path1Tail,
                &runState->Path1Mask, &runState->Path1Capacity,
                &runState->Path1Payload, &runState->Path1Sequence, &runState->Path1Flags);
            path2Queue.BindRing(&runState->Path2Head, &runState->Path2Tail, &runState->Path2Mask, &runState->Path2Capacity,
                &runState->Path2Payload, &runState->Path2Sequence, &runState->Path2Flags);
            path3Queue.BindRing(&runState->Path3Head, &runState->Path3Tail, &runState->Path3Mask, &runState->Path3Capacity,
                &runState->Path3Payload, &runState->Path3Sequence, &runState->Path3Flags);

            instance = this;
            path3StatusRetire = AdvanceScheduledPath3StatusClear;
            HardwareEventScheduler.RegisterNativeAlias(GIFx86.Path3StatusEventKind, path3StatusRetire);
            Reset();

            // The native entry points are part of building the GIF, the same way the
            // EE and the VUs build their chains from their own Init.
            GIFx86.Initialize(this);
        }

        public static uint Read32(uint offset)
        {
            return instance?.ReadRegister(offset) ?? 0u;
        }

        // An EE store to a GIF register before the native register routines exist.
        [System.Runtime.InteropServices.UnmanagedCallersOnly(CallConvs = new[] { typeof(System.Runtime.CompilerServices.CallConvCdecl) })]
        private static void NativeGifWrite32(uint offset, uint value) => Write32(offset, value);
        internal static readonly nint NativeGifWrite32Entry =
            (nint)(delegate* unmanaged[Cdecl]<uint, uint, void>)&NativeGifWrite32;

        // The register window's GIF slots, for a reader of the window itself (a quadword
        // load, the direct-storage load forms, a savestate): the emitted publish commits
        // STAT into the run state only. Register reads build from the run state already.
        internal static void FlushMirror()
        {
            Gif g = instance;
            if (g == null || g.runState->MirrorDirty == 0)
                return;
            g.runState->MirrorDirty = 0;
            RAM.HW_REGS[STAT >> 2] = g.committedStat = g.stat;
            RAM.HW_REGS[CTRL >> 2] = g.committedCtrl = g.ctrl;
            RAM.HW_REGS[MODE >> 2] = g.committedMode = g.mode;
            for (int i = 0; i < 4; i++)
                RAM.HW_REGS[(TAG0 + ((uint)i << 4)) >> 2] = g.committedTag[i] = g.tag[i];
            RAM.HW_REGS[CNT >> 2] = g.committedCnt = g.cnt;
            RAM.HW_REGS[P3CNT >> 2] = g.committedP3cnt = g.p3cnt;
            RAM.HW_REGS[P3TAG >> 2] = g.committedP3tag = g.p3tag;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
        internal static void FlushMirrorAt(uint hwOffset)
        {
            if ((hwOffset & 0xFFFFu) - 0x3000u < 0x100u)
                FlushMirror();
        }
        public static void Write8(uint offset, byte value)
        {
            instance?.WriteRegister8(offset, value);
        }
        public static void Write16(uint offset, ushort value)
        {
            instance?.WriteRegister16(offset, value);
        }
        public static void Write32(uint offset, uint value)
        {
            instance?.WriteRegister(offset, value);
        }
        public static void Write64(uint offset, ulong value)
        {
            instance?.WriteRegister64(offset, value);
        }
        public static void Write128(uint offset, ulong lo, ulong hi)
        {
            instance?.WriteRegister128(offset, lo, hi);
        }

        // The console stopped: the path rings are empty and their pages go back to the OS.
        public void ReleaseRingPages()
        {
            if (UseWorker) return; // its thread owns the rings; the next reset releases them
            path1Queue.Release();
            path2Queue.Release();
            path3Queue.Release();
        }

        // releaseRingPages: a system reset -- the path rings' pages also go back to the OS.
        // A GIF_CTRL.RST write only empties them (their contents past the count are never
        // read): handing the pages back there cost a decommit/recommit and a page fault per
        // page refilled on every reset a game issued.
        public void Reset(bool releaseRingPages = false)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Reset, Sequence = seq, Flag = releaseRingPages });
                while (Volatile.Read(ref workerCompletedSequence) < seq)
                    workerProgress.WaitOne();
                return;
            }

            ctrl = 0;
            mode = 0;
            stat = 0;
            // Native/JIT-visible suppression flags are not part of GIF_STAT.
            // Clear both so a previous NoRender()/DisablePath() cannot silence
            // the next game's PATH1, PATH2 and PATH3 transfers.
            noRenderSink = false;
            disabledPathMask = 0;
            statCommitBatchDepth = 0;
            statCommitPending = false;
            gifEnqueueSeq = 0;
            runState->EnqueueSeq = 0;
            retiredTotal = 0;
            path2StagedPending = 0;
            presentMark = -1;
            inlineDrainInProgress = false;
            signalSchedulerYieldPending = false;
            path3DrainWake = false;
            path1StagedPending = 0;
            committedStat = committedCtrl = committedMode = 0xFFFFFFFFu;
            committedCnt = committedP3cnt = committedP3tag = 0xFFFFFFFFu;
            committedTag[0] = committedTag[1] = committedTag[2] = committedTag[3] = 0xFFFFFFFFu;
            Volatile.Write(ref pendingPresentCommand, 0);
            tag[0] = tag[1] = tag[2] = tag[3] = 0;
            cnt = 0;
            p3cnt = 0;
            p3tag = 0;

            fifoQwc = 0;
            pendingFifoQwc = 0;
            path3StatusPending = false;
            path3StatusGeneration++;
            stopped = false;
            path3MaskedByVif = false;
            path1Queued = false;
            path2Queued = false;
            path3Queued = false;
            activePath = 0;
            signalStalled = false;
            vif1ResumePending = false;
            presentDmaResumeScheduled = false;
            Interlocked.Exchange(ref runState->PendingPath1Publications, 0);
            if (releaseRingPages)
            {
                path1Queue.Release();
                path2Queue.Release();
                path3Queue.Release();
            }
            else
            {
                path1Queue.Clear();
                path2Queue.Clear();
                path3Queue.Clear();
            }
            path3FinishAfterDrain = false;
            path2TransferEndPending = false;
            foreach (GifPathState path in paths)
                path.Reset();

            fifoWords[0] = fifoWords[1] = fifoWords[2] = fifoWords[3] = 0;
            fifoByteMask[0] = fifoByteMask[1] = fifoByteMask[2] = fifoByteMask[3] = 0;


            CommitStat();
        }
        /*
        public uint ReadRegister(uint offset)
        {
            // Register polling must never drain the async GIF/GS worker. Games poll
            // GIF_STAT and related status registers in tight EE loops; waiting for the
            // complete worker queue here turns every poll into a full GS barrier.
            // CommitStat publishes atomic 32-bit snapshots for producer-side reads.
            offset &= 0xFFFFu;

            uint statSnapshot = System.Threading.Volatile.Read(ref runState->Stat);
            bool stoppedSnapshot = (statSnapshot & STAT_STOP) != 0;
            uint value = offset switch
            {
                CTRL => System.Threading.Volatile.Read(ref runState->Ctrl),
                MODE => System.Threading.Volatile.Read(ref runState->Mode),
                STAT => statSnapshot,
                TAG0 => stoppedSnapshot ? System.Threading.Volatile.Read(ref tag[0]) : 0u,
                TAG1 => stoppedSnapshot ? System.Threading.Volatile.Read(ref tag[1]) : 0u,
                TAG2 => stoppedSnapshot ? System.Threading.Volatile.Read(ref tag[2]) : 0u,
                TAG3 => stoppedSnapshot ? System.Threading.Volatile.Read(ref tag[3]) : 0u,
                CNT => stoppedSnapshot ? System.Threading.Volatile.Read(ref cnt) : 0u,
                P3CNT => stoppedSnapshot ? System.Threading.Volatile.Read(ref p3cnt) : 0u,
                P3TAG => stoppedSnapshot ? System.Threading.Volatile.Read(ref p3tag) : 0u,
                _ => RAM.HW_REGS[offset >> 2]
            };

            return value;
        }
        */
        public uint ReadRegister(uint offset)
        {
            // Register polling must never drain the async GIF/GS worker. Games poll
            // GIF_STAT and related status registers in tight EE loops; waiting for the
            // complete worker queue here turns every poll into a full GS barrier.
            // CommitStat publishes atomic 32-bit snapshots for producer-side reads.
            offset &= 0xFFFFu;

            uint statSnapshot = System.Threading.Volatile.Read(ref runState->Stat);
            bool stoppedSnapshot = (statSnapshot & STAT_STOP) != 0;

            switch (offset)
            {
                case CTRL:
                    return System.Threading.Volatile.Read(ref runState->Ctrl);

                case MODE:
                    return System.Threading.Volatile.Read(ref runState->Mode);

                case STAT:
                    if (pendingFifoQwc != 0)
                    {
                        pendingFifoQwc = 0;
                        CommitStat();
                    }
                    return statSnapshot;

                case TAG0:
                    return stoppedSnapshot
                        ? System.Threading.Volatile.Read(ref tag[0])
                        : 0u;

                case TAG1:
                    return stoppedSnapshot
                        ? System.Threading.Volatile.Read(ref tag[1])
                        : 0u;

                case TAG2:
                    return stoppedSnapshot
                        ? System.Threading.Volatile.Read(ref tag[2])
                        : 0u;

                case TAG3:
                    return stoppedSnapshot
                        ? System.Threading.Volatile.Read(ref tag[3])
                        : 0u;

                case CNT:
                    return stoppedSnapshot
                        ? System.Threading.Volatile.Read(ref cnt)
                        : 0u;

                case P3CNT:
                    return stoppedSnapshot
                        ? System.Threading.Volatile.Read(ref p3cnt)
                        : 0u;

                case P3TAG:
                    return stoppedSnapshot
                        ? System.Threading.Volatile.Read(ref p3tag)
                        : 0u;

                default:
                    return RAM.HW_REGS[offset >> 2];
            }
        }

        public void WriteRegister8(uint offset, byte value)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Write8, Sequence = seq, A = offset, B = value });
                return;
            }

            offset &= 0xFFFFu;

            if (offset >= FIFO && offset < FIFO + 0x10)
            {
                WriteFifoByte(offset, value);
                return;
            }

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 3u) * 8u);
            uint old = ReadRegister(aligned);
            uint next = (old & ~(0xFFu << shift)) | ((uint)value << shift);
            WriteRegister(aligned, next);
        }

        public void WriteRegister16(uint offset, ushort value)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Write16, Sequence = seq, A = offset, B = value });
                return;
            }

            offset &= 0xFFFFu;

            if (offset >= FIFO && offset < FIFO + 0x10)
            {
                WriteFifoByte(offset, (byte)(value & 0xFF));
                WriteFifoByte(offset + 1, (byte)(value >> 8));
                return;
            }

            uint aligned = offset & ~3u;
            int shift = (int)((offset & 2u) * 8u);
            uint old = ReadRegister(aligned);
            uint next = (old & ~(0xFFFFu << shift)) | ((uint)value << shift);
            WriteRegister(aligned, next);
        }

        public void WriteRegister(uint offset, uint value)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Write32, Sequence = seq, A = offset, B = value });
                return;
            }

            offset &= 0xFFFFu;

            switch (offset)
            {
                case CTRL:
                    WriteCtrl(value);
                    return;

                case MODE:
                    WriteMode(value);
                    return;

                case FIFO:
                case FIFO + 0x04:
                case FIFO + 0x08:
                case FIFO + 0x0C:
                    WriteFifoWord(offset, value);
                    return;

                case STAT:
                case TAG0:
                case TAG1:
                case TAG2:
                case TAG3:
                case CNT:
                case P3CNT:
                case P3TAG:
                    return;

                default:
                    RAM.HW_REGS[offset >> 2] = value;
                    return;
            }
        }

        public void WriteRegister64(uint offset, ulong value)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Write64, Sequence = seq, A = offset, Lo = value });
                return;
            }

            offset &= 0xFFFFu;

            if (offset >= FIFO && offset < FIFO + 0x10)
            {
                WriteFifoWord(offset, (uint)(value & 0xFFFFFFFFu));
                WriteFifoWord(offset + 4, (uint)(value >> 32));
                return;
            }

            uint lo = (uint)(value & 0xFFFFFFFFu);
            uint hi = (uint)(value >> 32);
            WriteRegister(offset, lo);
            WriteRegister(offset + 4, hi);
        }

        public void WriteRegister128(uint offset, ulong lo, ulong hi)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Write128, Sequence = seq, A = offset, Lo = lo, Hi = hi });
                return;
            }

            offset &= 0xFFFFu;

            if (offset == FIFO)
            {
                WriteFifo128(lo, hi);
                return;
            }

            WriteRegister64(offset, lo);
            WriteRegister64(offset + 8, hi);
        }

        public void WriteFifo128(ulong lo, ulong hi)
        {
            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path3Qword, Sequence = seq, Lo = lo, Hi = hi });
                return;
            }
            EnqueuePath3Qword(lo, hi);
        }

        public void WritePath3Fifo128(ulong lo, ulong hi)
        {
            if (IsPathDisabled(3))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path3Qword, Sequence = seq, Lo = lo, Hi = hi });
                return;
            }
            EnqueuePath3Qword(lo, hi);
        }

        public void WritePath3Fifo128Bulk(ulong[] qwords, int qwordPairs)
        {
            if (qwords == null || qwordPairs <= 0 || IsPathDisabled(3))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                ulong[] copy = ArrayPool<ulong>.Shared.Rent(qwordPairs << 1);
                NativeHelpers.CopyUnmanaged(
                    qwords,
                    0u,
                    copy,
                    0u,
                    checked((uint)qwordPairs << 4));
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path3BulkUlongs, Sequence = seq, Ulongs = copy, Count = qwordPairs });
                return;
            }

            path3Queue.EnqueueBulkFromUlongs(qwords, qwordPairs, ref gifEnqueueSeq);
            FinishPath3BulkEnqueue();
        }

        public void WritePath3Fifo128BulkFromWords(uint* words, int wordOffset, int qwordPairs)
        {
            if (words == null || qwordPairs <= 0 || IsPathDisabled(3))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                int wordCount = qwordPairs << 2;
                uint[] copy = ArrayPool<uint>.Shared.Rent(wordCount);
                NativeHelpers.CopyUnmanaged(
                    words,
                    checked((uint)wordOffset * sizeof(uint)),
                    copy,
                    0u,
                    checked((uint)wordCount * sizeof(uint)));
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path3BulkWords, Sequence = seq, Words = copy, Count = qwordPairs });
                return;
            }

            ulong enqueueSeq = ReserveEnqueueSequence(qwordPairs);
            path3Queue.EnqueueBulkFromPointer(words + wordOffset, qwordPairs, ref enqueueSeq);
            FinishPath3BulkEnqueue();
        }

        // Same as WritePath3Fifo128Bulk/BulkFromWords but defers the inline drain -- for
        // a caller (the channel-2 source-chain tag walk in DMAC.RunGifDma) that knows
        // it's about to enqueue several DMA tags' payloads back-to-back as part of one
        // atomic DMA activation and will call DrainPath3Deferred() once at the end.
        // Without this, a transfer chained across many small tags (routine for texture/
        // geometry streaming) drained once per TAG instead of once per activation --
        // measured in real gameplay at 100,000+ drain calls/s carrying ~3.5
        // qwords each (PS2_GIF_PERF), the same per-call-overhead-multiplication bug
        // already fixed once for VIF1 DIRECT (see WritePath2Fifo128Deferred).
        public void WritePath3Fifo128BulkFromWordsDeferred(uint* words, int wordOffset, int qwordPairs)
        {
            if (words == null || qwordPairs <= 0 || IsPathDisabled(3))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                int wordCount = qwordPairs << 2;
                uint[] copy = ArrayPool<uint>.Shared.Rent(wordCount);
                NativeHelpers.CopyUnmanaged(
                    words,
                    checked((uint)wordOffset * sizeof(uint)),
                    copy,
                    0u,
                    checked((uint)wordCount * sizeof(uint)));
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path3BulkWords, Sequence = seq, Words = copy, Count = qwordPairs });
                return;
            }

            ulong enqueueSeq = ReserveEnqueueSequence(qwordPairs);
            path3Queue.EnqueueBulkFromPointer(words + wordOffset, qwordPairs, ref enqueueSeq);
            FinishPath3BulkEnqueueNoDrain();
        }

        public void WritePath3Fifo128BulkDeferred(ulong[] qwords, int qwordPairs)
        {
            if (qwords == null || qwordPairs <= 0 || IsPathDisabled(3))
                return;

            if (UseWorker && !IsWorkerThread)
            {
                ulong[] copy = ArrayPool<ulong>.Shared.Rent(qwordPairs << 1);
                NativeHelpers.CopyUnmanaged(
                    qwords,
                    0u,
                    copy,
                    0u,
                    checked((uint)qwordPairs << 4));
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path3BulkUlongs, Sequence = seq, Ulongs = copy, Count = qwordPairs });
                return;
            }

            path3Queue.EnqueueBulkFromUlongs(qwords, qwordPairs, ref gifEnqueueSeq);
            FinishPath3BulkEnqueueNoDrain();
        }

        // Drains once after a batch of WritePath3Fifo128*Deferred calls. No-op under
        // the worker model (EnqueueWorker already handled draining asynchronously).
        public void DrainPath3Deferred()
        {
            if (!UseWorker || IsWorkerThread)
                DrainInline();
        }

        public int WritePath2Fifo128BulkFromWords(uint* words, int wordOffset, int qwordPairs, bool directHl = false)
        {
            if (words == null || qwordPairs <= 0 || IsPathDisabled(2))
                return 0;

            if (UseWorker && !IsWorkerThread)
            {
                int wordCount = qwordPairs << 2;
                uint[] copy = ArrayPool<uint>.Shared.Rent(wordCount);
                NativeHelpers.CopyUnmanaged(
                    words,
                    checked((uint)wordOffset * sizeof(uint)),
                    copy,
                    0u,
                    checked((uint)wordCount * sizeof(uint)));
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.Path2BulkWords, Sequence = seq, Words = copy, Count = qwordPairs, Flag = directHl });
                return qwordPairs;
            }

            if (Path2Staged((ulong*)(words + wordOffset), qwordPairs, directHl))
                return qwordPairs;
            int accepted = path2Queue.EnqueueBulkFromPointer(words + wordOffset, qwordPairs, ref gifEnqueueSeq, directHl ? (byte)1 : (byte)0);
            if (accepted != 0)
                FinishPath2BulkEnqueue();
            return accepted;
        }

        public void FinishPath3Dma()
        {
            if (IsPathDisabled(3))
            {
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
                return;
            }

            if (UseWorker && !IsWorkerThread)
            {
                long seq = NextWorkerSequence();
                EnqueueWorker(new WorkerCommand { Type = WorkerCommandType.FinishPath3Dma, Sequence = seq });
                return;
            }

            // DMA completion should not force the GS to decode/rasterize/present.
            // It only marks that PATH3 completion side effects are due after the
            // GS later drains its queued input from GS.Advance().
            path3FinishAfterDrain = true;
            if (path3Queue.Count == 0 && !Path3ActivePacketInProgress)
            {
                path3FinishAfterDrain = false;
                PX86.PS2Emulator.GS.PS2Vulkan.instance?.FinishIrq();
            }
            CommitStat();
        }

    }
}
