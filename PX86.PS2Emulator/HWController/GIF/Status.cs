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
        private void CaptureTagWords(uint w0, uint w1, uint w2, uint w3)
        {
            tag[0] = w0;
            tag[1] = w1;
            tag[2] = w2;
            tag[3] = w3;
            p3tag = w0;

            uint nloop = w0 & 0x7FFFu;
            cnt = nloop;
            p3cnt = nloop;
        }

        private uint BuildStat()
        {
            uint s = 0;

            if ((mode & 0x1u) != 0) s |= STAT_M3R;
            if (path3MaskedByVif) s |= STAT_M3P;
            if ((mode & 0x4u) != 0) s |= STAT_IMT;
            // GIF_STAT bit 3 is PSE (software-requested pause via CTRL.PSE) on real
            // hardware -- a distinct, independently-tracked condition from our
            // internal SIGNAL-stall gate. `stopped` (signalStalled || ctrl.PSE)
            // correctly drives internal admission/processing (CanDoGif()-equivalent),
            // but exposing it here made a SIGNAL collision look like a software pause
            // to any game polling GIF_STAT.PSE, which it never requested.
            if ((ctrl & 0x8u) != 0) s |= STAT_STOP;

            if (path3Queued) s |= STAT_P3Q;
            if (path2Queued) s |= STAT_P2Q;
            if (path1Queued) s |= STAT_P1Q;

            int visiblePath = activePath != 0 ? activePath : path3StatusPending ? 3 : 0;
            if (visiblePath != 0) s |= STAT_OPH;
            s |= ((uint)visiblePath & 0x3u) << STAT_APATH_SHIFT;
            s |= 0u << STAT_DIR_SHIFT;
            int clippedFifoQwc = fifoQwc < 0 ? 0 : (fifoQwc > FIFO_QWC_CAPACITY ? FIFO_QWC_CAPACITY : fifoQwc);

            // Preserve atomically consumed input until STAT observes it. The read
            // retires only this latch, never the actual FIFO or queued input.
            if (pendingFifoQwc > clippedFifoQwc)
                clippedFifoQwc = Math.Min(pendingFifoQwc, FIFO_QWC_CAPACITY);

            int path3FifoQwc = path3Queue.Count;
            if (path3FifoQwc > FIFO_QWC_CAPACITY)
                path3FifoQwc = FIFO_QWC_CAPACITY;
            if (path3FifoQwc > clippedFifoQwc)
                clippedFifoQwc = path3FifoQwc;

            s |= ((uint)clippedFifoQwc & 0x1Fu) << STAT_FQC_SHIFT;

            return s;
        }

        private void CommitStat()
        {
            path3StalledSnapshot = Path3BlockedNow;
            if (statCommitBatchDepth != 0)
            {
                statCommitPending = true;
                return;
            }

            stat = BuildStat();

            GifRuntimeState* s = runState;
            ulong* live = (ulong*)s->Tag, done = (ulong*)s->CommittedTag;
            if (((s->Stat ^ s->CommittedStat) | (s->Ctrl ^ s->CommittedCtrl) | (s->Mode ^ s->CommittedMode) |
                 (s->Cnt ^ s->CommittedCnt) | (s->P3cnt ^ s->CommittedP3cnt) | (s->P3tag ^ s->CommittedP3tag)) == 0 &&
                ((live[0] ^ done[0]) | (live[1] ^ done[1])) == 0)
                return;
            CommitChangedRegisters();
        }

        private void CommitChangedRegisters()
        {
            if (stat != committedStat) { RAM.HW_REGS[STAT >> 2] = stat; committedStat = stat; }
            if (ctrl != committedCtrl) { RAM.HW_REGS[CTRL >> 2] = ctrl; committedCtrl = ctrl; }
            if (mode != committedMode) { RAM.HW_REGS[MODE >> 2] = mode; committedMode = mode; }
            for (int i = 0; i < 4; i++)
            {
                uint value = tag[i];
                if (value != committedTag[i])
                {
                    RAM.HW_REGS[(TAG0 + ((uint)i << 4)) >> 2] = value;
                    committedTag[i] = value;
                }
            }
            if (cnt != committedCnt) { RAM.HW_REGS[CNT >> 2] = cnt; committedCnt = cnt; }
            if (p3cnt != committedP3cnt) { RAM.HW_REGS[P3CNT >> 2] = p3cnt; committedP3cnt = p3cnt; }
            if (p3tag != committedP3tag) { RAM.HW_REGS[P3TAG >> 2] = p3tag; committedP3tag = p3tag; }
        }

        private void BeginStatCommitBatch()
        {
            statCommitBatchDepth++;
        }

        private void EndStatCommitBatch()
        {
            if (statCommitBatchDepth == 0)
                return;

            statCommitBatchDepth--;
            if (statCommitBatchDepth == 0 && statCommitPending)
            {
                statCommitPending = false;
                CommitStat();
            }
        }

        private static uint ReadEE32(uint addr)
        {
            if (IsSprDmaAddress(addr))
                return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE_SCRATCHPAD[(addr & DmaScratchMask) >> 2]);

            return global::PX86.PS2Emulator.Debugger.MemoryWatches.DmaRead32(&RAM.EE[(addr & DmaMainMask) >> 2]);
        }

        private const uint DmaSprBit = 0x80000000u;
        private const uint DmaMainMask = 0x01FFFFFFu;
        private const uint DmaMainQwordMask = 0x01FFFFF0u;
        private const uint DmaScratchMask = 0x00003FFFu;
        private const uint DmaScratchQwordMask = 0x00003FF0u;

        private static bool IsSprDmaAddress(uint addr) => (addr & DmaSprBit) != 0;

        private static uint AlignDmaAddress(uint addr)
        {
            return IsSprDmaAddress(addr)
                ? DmaSprBit | (addr & DmaScratchQwordMask)
                : addr & DmaMainQwordMask;
        }

        private static uint IncrementDmaAddress(uint addr, uint bytes)
        {
            return IsSprDmaAddress(addr)
                ? DmaSprBit | ((addr + bytes) & DmaScratchQwordMask)
                : (addr + bytes) & DmaMainQwordMask;
        }

        // GIF runs its own background worker thread (see EnqueueWorker/the worker
        // loop). Save()/Load() must only be called while emulation -- and that
        // worker -- are fully paused/idle, same as every other module with async
        // state; this class does not attempt to synchronize against a worker that
        // might still be draining commands mid-dump.
    }
}
