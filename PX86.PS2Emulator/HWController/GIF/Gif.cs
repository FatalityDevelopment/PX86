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
        // EE GIF register window offsets from 0x10000000.
        public const uint CTRL = 0x3000;
        public const uint MODE = 0x3010;
        public const uint STAT = 0x3020;
        public const uint TAG0 = 0x3040;
        public const uint TAG1 = 0x3050;
        public const uint TAG2 = 0x3060;
        public const uint TAG3 = 0x3070;
        public const uint CNT = 0x3080;
        public const uint P3CNT = 0x3090;
        public const uint P3TAG = 0x30A0;

        // GIF FIFO write port. This is not normal register RAM.
        public const uint FIFO = 0x6000;

        // GIF packed register codes.
        private const uint GIF_REG_A_D = 0x0E;
        private const uint GIF_REG_NOP = 0x0F;

        // GS register addresses used through GIF A+D packets.
        private const uint GS_REG_SIGNAL = 0x60;
        private const uint GS_REG_FINISH = 0x61;
        private const uint GS_REG_LABEL = 0x62;

        private const uint STAT_M3R = 1u << 0;
        private const uint STAT_M3P = 1u << 1;
        private const uint STAT_IMT = 1u << 2;
        private const uint STAT_STOP = 1u << 3;
        private const uint STAT_P3Q = 1u << 6;
        private const uint STAT_P2Q = 1u << 7;
        private const uint STAT_P1Q = 1u << 8;
        private const uint STAT_OPH = 1u << 9;
        private const int STAT_APATH_SHIFT = 10;
        private const int STAT_DIR_SHIFT = 12;
        private const int STAT_FQC_SHIFT = 24;

        private const int FIFO_QWC_CAPACITY = 16;

        private readonly HWController hw;

        private uint ctrl { get => runState->Ctrl; set => runState->Ctrl = value; }
        private uint mode { get => runState->Mode; set => runState->Mode = value; }
        private uint stat { get => runState->Stat; set => runState->Stat = value; }
        // GIF_TAG0-3 and the two counters, held in GifRuntimeState (the emitted PATH1
        // publish keeps them as it parses).
        private uint* tag => runState->Tag;
        private ref uint cnt => ref runState->Cnt;
        private ref uint p3cnt => ref runState->P3cnt;
        private ref uint p3tag => ref runState->P3tag;

        private ref int fifoQwc => ref runState->FifoQwc;
        private ref int pendingFifoQwc => ref runState->PendingFifoQwc;
        private bool stopped { get => runState->Stopped != 0; set => runState->Stopped = value ? 1 : 0; }
        private bool path3MaskedByVif { get => runState->Path3MaskedByVif != 0; set => runState->Path3MaskedByVif = value ? 1 : 0; }
        private bool path1Queued { get => runState->Path1Queued != 0; set => runState->Path1Queued = value ? 1 : 0; }
        private bool path2Queued { get => runState->Path2Queued != 0; set => runState->Path2Queued = value ? 1 : 0; }
        private bool path3Queued { get => runState->Path3Queued != 0; set => runState->Path3Queued = value ? 1 : 0; }
        private int activePath { get => runState->ActivePath; set => runState->ActivePath = value; }
        private bool signalStalled { get => runState->SignalStalled != 0; set => runState->SignalStalled = value ? 1 : 0; }
        private ref int statCommitBatchDepth => ref runState->StatCommitBatchDepth;
        private bool statCommitPending { get => runState->StatCommitPending != 0; set => runState->StatCommitPending = value ? 1 : 0; }

        // RAM.HW_REGS pinned for the life of the process: the emitted publish commits
        // GIF_STAT and the tag registers there as CommitStat does.
        private static readonly System.Runtime.InteropServices.GCHandle hwRegsPin =
            System.Runtime.InteropServices.GCHandle.Alloc(RAM.HW_REGS, System.Runtime.InteropServices.GCHandleType.Pinned);

        private const int GifPathRingCapacity = 1 << 20;
        private readonly QwordRing path1Queue = new QwordRing(GifPathRingCapacity);
        private readonly QwordRing path2Queue = new QwordRing(GifPathRingCapacity);
        private readonly QwordRing path3Queue = new QwordRing(GifPathRingCapacity);
        private bool path3FinishAfterDrain { get => runState->Path3FinishAfterDrain != 0; set => runState->Path3FinishAfterDrain = value ? 1 : 0; }

        private readonly struct QueuedQword
        {
            public readonly ulong Lo;
            public readonly ulong Hi;
            public readonly ulong Seq;
            public readonly byte Flags;

            public QueuedQword(ulong lo, ulong hi, ulong seq, byte flags = 0)
            {
                Lo = lo;
                Hi = hi;
                Seq = seq;
                Flags = flags;
            }
        }

        // Hot-path replacement for Queue<QueuedQword>.  GIF DMA can enqueue tens of
        // thousands of qwords per frame; this ring avoids Queue<T>'s modulo-heavy
        // growth path and keeps Count/Peek/Dequeue trivial.
        private sealed unsafe class QwordRing
        {
            // Payload is stored as packed 16-byte qwords so DMA/VIF/GIF bulk input can
            // be copied into the ring directly by the native copier. Sequence metadata
            // remains separate because it is not part of the raw GIF payload.
            private ulong[] payload;
            private ulong[] sequence;
            private byte[] flags;
            private int headLocal;
            private int tailLocal;
            private int head
            {
                get => headSlotPtr != null ? *headSlotPtr : headLocal;
                set { if (headSlotPtr != null) *headSlotPtr = value; else headLocal = value; }
            }
            private int tail
            {
                get => tailSlotPtr != null ? *tailSlotPtr : tailLocal;
                set { if (tailSlotPtr != null) *tailSlotPtr = value; else tailLocal = value; }
            }
            // Bound to a slot inside GifRuntimeState so the emitted admission test
            // reads the same occupancy the managed ring maintains -- one copy, not a
            // mirror. Every count update below goes through it unchanged.
            private int* countSlot;
            private int countLocal;
            private int count
            {
                get => countSlot != null ? *countSlot : countLocal;
                set { if (countSlot != null) *countSlot = value; else countLocal = value; }
            }

            // Occupancy is the one word the producer and the consumer both write: PATH1 is
            // filled by VU1 (its own thread once vu1ThreadMode is up) and drained by the EE.
            // head stays the consumer's alone and tail the producer's alone, so an atomic
            // add on this is all the ring needs to be safe for that pair -- and it doubles
            // as the fence, since the payload a slot holds must be visible before the
            // occupancy that admits it. Every update below goes through here.
            private bool concurrent;

            // Called once, when VU1's worker thread is created, and only for PATH1 -- the one
            // ring with a producer on another thread. PATH2 and PATH3 are the EE's alone.
            public void MarkConcurrent() => concurrent = true;

            private void AddCount(int delta)
            {
                if (!concurrent)
                {
                    count += delta;
                    return;
                }

                if (countSlot != null)
                    System.Threading.Interlocked.Add(
                        ref System.Runtime.CompilerServices.Unsafe.AsRef<int>(countSlot), delta);
                else
                    System.Threading.Interlocked.Add(ref countLocal, delta);
            }

            public void BindCount(int* slot)
            {
                int current = count;
                countSlot = slot;
                count = current;
            }

            // Publishes everything the emitted PATH1 enqueue needs: the cursors, so
            // there is one copy of them, and the pinned base of each backing array.
            // Pinning is permanent and safe because the ring never reallocates -- an
            // overflowing run is clamped to the free space rather than growing the ring.
            public void BindRing(int* headSlot, int* tailSlot, int* maskSlot, int* capacitySlot,
                ulong* payloadBase, ulong* sequenceBase, ulong* flagsBase)
            {
                int currentHead = head;
                int currentTail = tail;

                payloadPin = System.Runtime.InteropServices.GCHandle.Alloc(
                    payload, System.Runtime.InteropServices.GCHandleType.Pinned);
                sequencePin = System.Runtime.InteropServices.GCHandle.Alloc(
                    sequence, System.Runtime.InteropServices.GCHandleType.Pinned);
                flagsPin = System.Runtime.InteropServices.GCHandle.Alloc(
                    flags, System.Runtime.InteropServices.GCHandleType.Pinned);

                *payloadBase = (ulong)payloadPin.AddrOfPinnedObject().ToInt64();
                *sequenceBase = (ulong)sequencePin.AddrOfPinnedObject().ToInt64();
                *flagsBase = (ulong)flagsPin.AddrOfPinnedObject().ToInt64();

                *maskSlot = mask;
                *capacitySlot = sequence.Length;

                headSlotPtr = headSlot;
                tailSlotPtr = tailSlot;
                head = currentHead;
                tail = currentTail;
            }

            private System.Runtime.InteropServices.GCHandle payloadPin;
            private System.Runtime.InteropServices.GCHandle sequencePin;
            private System.Runtime.InteropServices.GCHandle flagsPin;
            private int* headSlotPtr;
            private int* tailSlotPtr;
            private int mask;

            public QwordRing(int capacity)
            {
                int size = 1;
                while (size < capacity)
                    size <<= 1;

                payload = new ulong[size << 1];
                sequence = new ulong[size];
                flags = new byte[size];
                mask = size - 1;
            }

            public int Count => count;

            public void Clear()
            {
                head = 0;
                tail = 0;
                count = 0;
            }

            // Reset: empty, and the ring's pages back with Windows until the next run
            // writes them (a run that filled the ring left all of it resident).
            public void Release()
            {
                Clear();
                PX86.PS2Emulator.Memory.PageRelease.Clear(payload);
                PX86.PS2Emulator.Memory.PageRelease.Clear(sequence);
                PX86.PS2Emulator.Memory.PageRelease.Clear(flags);
            }

            public void Enqueue(QueuedQword value)
            {
                if (count >= sequence.Length)
                    return;

                int pi = tail << 1;
                payload[pi] = value.Lo;
                payload[pi + 1] = value.Hi;
                sequence[tail] = value.Seq;
                flags[tail] = value.Flags;
                tail = (tail + 1) & mask;
                AddCount(1);
            }

            public int EnqueueBulkFromWords(uint[] words, int wordOffset, int qwordCount, ref ulong nextSequence, byte qwordFlags = 0)
            {
                if (qwordCount <= 0)
                    return 0;

                int freeSlots = sequence.Length - count;
                if (qwordCount > freeSlots)
                    qwordCount = freeSlots;
                if (qwordCount <= 0)
                    return 0;

                int first = Math.Min(qwordCount, sequence.Length - tail);
                int second = qwordCount - first;

                NativeHelpers.CopyUnmanaged(
                    words,
                    checked((uint)wordOffset * sizeof(uint)),
                    payload,
                    checked((uint)(tail << 1) * sizeof(ulong)),
                    checked((uint)first * 16u));

                if (second != 0)
                {
                    NativeHelpers.CopyUnmanaged(
                        words,
                        checked((uint)(wordOffset + (first << 2)) * sizeof(uint)),
                        payload,
                        0u,
                        checked((uint)second * 16u));
                }

                nextSequence = NativeHelpers.FillSequence(sequence, tail, nextSequence, first);
                Array.Fill(flags, qwordFlags, tail, first);
                if (second != 0)
                {
                    nextSequence = NativeHelpers.FillSequence(sequence, 0, nextSequence, second);
                    Array.Fill(flags, qwordFlags, 0, second);
                }

                tail = (tail + qwordCount) & mask;
                AddCount(qwordCount);
                return qwordCount;
            }

            // Same as EnqueueBulkFromWords, from native memory (VIF's retained input).
            public unsafe int EnqueueBulkFromPointer(uint* words, int qwordCount, ref ulong nextSequence, byte qwordFlags = 0)
            {
                if (qwordCount <= 0)
                    return 0;

                int freeSlots = sequence.Length - count;
                if (qwordCount > freeSlots)
                    qwordCount = freeSlots;
                if (qwordCount <= 0)
                    return 0;

                int first = Math.Min(qwordCount, sequence.Length - tail);
                int second = qwordCount - first;

                fixed (ulong* ring = payload)
                {
                    NativeHelpers.Copy((nuint)words, 0u, (nuint)ring, checked((uint)(tail << 1) * sizeof(ulong)),
                        checked((uint)first * 16u));
                    if (second != 0)
                        NativeHelpers.Copy((nuint)words, checked((uint)first * 16u), (nuint)ring, 0u,
                            checked((uint)second * 16u));
                }

                nextSequence = NativeHelpers.FillSequence(sequence, tail, nextSequence, first);
                Array.Fill(flags, qwordFlags, tail, first);
                if (second != 0)
                {
                    nextSequence = NativeHelpers.FillSequence(sequence, 0, nextSequence, second);
                    Array.Fill(flags, qwordFlags, 0, second);
                }

                tail = (tail + qwordCount) & mask;
                AddCount(qwordCount);
                return qwordCount;
            }

            public void EnqueueBulkFromUlongs(ulong[] qwords, int qwordCount, ref ulong nextSequence, byte qwordFlags = 0)
            {
                if (qwordCount <= 0)
                    return;

                int sourceQwordOffset = 0;
                if (qwordCount > sequence.Length)
                {
                    sourceQwordOffset = qwordCount - sequence.Length;
                    qwordCount = sequence.Length;
                }

                int freeSlots = sequence.Length - count;
                if (qwordCount > freeSlots)
                    qwordCount = freeSlots;
                if (qwordCount <= 0)
                    return;

                int first = Math.Min(qwordCount, sequence.Length - tail);
                int second = qwordCount - first;

                NativeHelpers.CopyUnmanaged(
                    qwords,
                    checked((uint)(sourceQwordOffset << 1) * sizeof(ulong)),
                    payload,
                    checked((uint)(tail << 1) * sizeof(ulong)),
                    checked((uint)first * 16u));

                if (second != 0)
                {
                    NativeHelpers.CopyUnmanaged(
                        qwords,
                        checked((uint)((sourceQwordOffset + first) << 1) * sizeof(ulong)),
                        payload,
                        0u,
                        checked((uint)second * 16u));
                }

                nextSequence = NativeHelpers.FillSequence(sequence, tail, nextSequence, first);
                Array.Fill(flags, qwordFlags, tail, first);
                if (second != 0)
                {
                    nextSequence = NativeHelpers.FillSequence(sequence, 0, nextSequence, second);
                    Array.Fill(flags, qwordFlags, 0, second);
                }

                tail = (tail + qwordCount) & mask;
                AddCount(qwordCount);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public void Dequeue(out ulong lo, out ulong hi)
            {
                int pi = head << 1;
                lo = payload[pi];
                hi = payload[pi + 1];
                head = (head + 1) & mask;
                AddCount(-1);
            }

            // Exposes the currently contiguous qword run without copying it.  The GIF
            // consumer can walk payload[] directly and retire the whole consumed run
            // with one head/count update instead of paying Dequeue() bookkeeping once
            // per qword.  The run never crosses the physical ring wrap.
            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public int GetContiguousRun(out ulong[] words, out int payloadIndex)
            {
                words = payload;
                payloadIndex = head << 1;
                return Math.Min(count, sequence.Length - head);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public void Consume(int qwordCount)
            {
                head = (head + qwordCount) & mask;
                AddCount(-qwordCount);
            }

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public ulong PeekSequence() => sequence[head];

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public byte PeekFlags() => flags[head];

            [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveInlining)]
            public void Peek(out ulong lo, out ulong hi)
            {
                int pi = head << 1;
                lo = payload[pi];
                hi = payload[pi + 1];
            }

            // Dump only the logically-live entries (count of them, starting at
            // head), not the whole fixed 1<<20 backing array -- physical head/tail
            // offsets don't matter, only FIFO order does, so LoadState rebuilds via
            // Clear()+Enqueue() rather than trying to restore the exact physical
            // wrap position.
            public byte[] DumpState()
            {
                byte[] data = new byte[4 + (count * 25)];
                int offset = 0;

                data[offset++] = (byte)count; data[offset++] = (byte)(count >> 8); data[offset++] = (byte)(count >> 16); data[offset++] = (byte)(count >> 24);

                for (int i = 0; i < count; i++)
                {
                    int idx = (head + i) & mask;

                    ulong lo = payload[idx << 1];
                    data[offset++] = (byte)lo; data[offset++] = (byte)(lo >> 8); data[offset++] = (byte)(lo >> 16); data[offset++] = (byte)(lo >> 24);
                    data[offset++] = (byte)(lo >> 32); data[offset++] = (byte)(lo >> 40); data[offset++] = (byte)(lo >> 48); data[offset++] = (byte)(lo >> 56);

                    ulong hi = payload[(idx << 1) + 1];
                    data[offset++] = (byte)hi; data[offset++] = (byte)(hi >> 8); data[offset++] = (byte)(hi >> 16); data[offset++] = (byte)(hi >> 24);
                    data[offset++] = (byte)(hi >> 32); data[offset++] = (byte)(hi >> 40); data[offset++] = (byte)(hi >> 48); data[offset++] = (byte)(hi >> 56);

                    ulong seq = sequence[idx];
                    data[offset++] = (byte)seq; data[offset++] = (byte)(seq >> 8); data[offset++] = (byte)(seq >> 16); data[offset++] = (byte)(seq >> 24);
                    data[offset++] = (byte)(seq >> 32); data[offset++] = (byte)(seq >> 40); data[offset++] = (byte)(seq >> 48); data[offset++] = (byte)(seq >> 56);

                    data[offset++] = flags[idx];
                }

                return data;
            }

            public void LoadState(byte[] stateData)
            {
                Clear();
                int offset = 0;

                int n = stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24);
                offset += 4;

                for (int i = 0; i < n; i++)
                {
                    ulong lo = (ulong)stateData[offset]
                        | ((ulong)stateData[offset + 1] << 8)
                        | ((ulong)stateData[offset + 2] << 16)
                        | ((ulong)stateData[offset + 3] << 24)
                        | ((ulong)stateData[offset + 4] << 32)
                        | ((ulong)stateData[offset + 5] << 40)
                        | ((ulong)stateData[offset + 6] << 48)
                        | ((ulong)stateData[offset + 7] << 56);
                    offset += 8;

                    ulong hi = (ulong)stateData[offset]
                        | ((ulong)stateData[offset + 1] << 8)
                        | ((ulong)stateData[offset + 2] << 16)
                        | ((ulong)stateData[offset + 3] << 24)
                        | ((ulong)stateData[offset + 4] << 32)
                        | ((ulong)stateData[offset + 5] << 40)
                        | ((ulong)stateData[offset + 6] << 48)
                        | ((ulong)stateData[offset + 7] << 56);
                    offset += 8;

                    ulong seq = (ulong)stateData[offset]
                        | ((ulong)stateData[offset + 1] << 8)
                        | ((ulong)stateData[offset + 2] << 16)
                        | ((ulong)stateData[offset + 3] << 24)
                        | ((ulong)stateData[offset + 4] << 32)
                        | ((ulong)stateData[offset + 5] << 40)
                        | ((ulong)stateData[offset + 6] << 48)
                        | ((ulong)stateData[offset + 7] << 56);
                    offset += 8;

                    byte flag = stateData[offset++];

                    Enqueue(new QueuedQword(lo, hi, seq, flag));
                }
            }
        }

        // Monotonic publication order for the asynchronous path rings.  The worker may
        // have whole future bursts resident at once, so this order is part of preserving
        // producer-visible GIF ordering at packet boundaries.
        // The order PATH1, PATH2 and PATH3 qwords were published in. Each ring has one
        // producer, but this counter is shared between them, so with VU1 on its own
        // thread it is claimed atomically: ReserveEnqueueSequence hands out a block and
        // the caller fills it. Ordering between the paths still comes from the syncs --
        // DMAC brings VU1 level before starting a PATH3 transfer -- not from this.
        private ulong gifEnqueueSeq;

        // Called by a thread that is waiting on VU1 and has found it blocked on PATH1
        // admission. Bounded, because the caller is in a wait loop and will come back.
        // VU1's worker is coming up, so PATH1 now has a producer that is not the EE.
        internal void MarkPath1Concurrent()
        {
            path1Queue.MarkConcurrent();
            // Only the managed publish knows which thread it runs on.
            runState->Path1Concurrent = 1;
        }

        internal void DrainForVuThread()
        {
            AdvanceQueuedPathsCore(4096, 4096);
        }

        private ulong ReserveEnqueueSequence(int qwordCount)
        {
            if (qwordCount <= 0)
                return (ulong)System.Threading.Interlocked.Read(ref System.Runtime.CompilerServices.Unsafe.As<ulong, long>(ref gifEnqueueSeq));

            long claimed = System.Threading.Interlocked.Add(
                ref System.Runtime.CompilerServices.Unsafe.As<ulong, long>(ref gifEnqueueSeq),
                qwordCount);
            return (ulong)claimed - (ulong)qwordCount;
        }

        // A path's parser state, held in GifRuntimeState (GifPathNative) so the emitted
        // PATH1 publish parses with the same copy.
        private sealed unsafe class GifPathState
        {
            private readonly GifPathNative* s;

            // PATH3's two flags live in GifRuntimeState.Path3ExpectingTag/Path3Eop so the
            // emitted PATH1 admission test reads the same values this state machine
            // maintains. The other paths use their own block's slots.
            private int* expectingTagSlot;
            private int* eopSlot;

            public GifPathState(GifPathNative* state)
            {
                s = state;
                expectingTagSlot = &state->ExpectingTag;
                eopSlot = &state->Eop;
                *expectingTagSlot = 1;
            }

            public void BindFlags(int* expectingTag, int* eop)
            {
                bool tag = ExpectingTag;
                bool eopNow = Eop;
                expectingTagSlot = expectingTag;
                eopSlot = eop;
                ExpectingTag = tag;
                Eop = eopNow;
            }

            public bool ExpectingTag
            {
                get => *expectingTagSlot != 0;
                set => *expectingTagSlot = value ? 1 : 0;
            }
            public uint Nloop { get => s->Nloop; set => s->Nloop = value; }
            public uint Regs { get => s->Regs; set => s->Regs = value; }
            public uint Format { get => s->Format; set => s->Format = value; }
            public bool Eop
            {
                get => *eopSlot != 0;
                set => *eopSlot = value ? 1 : 0;
            }
            public ulong RegList { get => s->RegList; set => s->RegList = value; }
            public uint RegIndex { get => s->RegIndex; set => s->RegIndex = value; }
            public uint RegsConsumedInLoop { get => s->RegsConsumedInLoop; set => s->RegsConsumedInLoop = value; }
            public byte* DecodedRegs => s->DecodedRegs;
            public uint SingleReg { get => s->SingleReg; set => s->SingleReg = value; }
            public bool BatchablePackedPattern { get => s->BatchablePackedPattern != 0; set => s->BatchablePackedPattern = value ? 1 : 0; }
            // A PACKED tag of two or more registers, every one A+D: drained as an A+D run
            // like a single-register A+D tag. Derived from the decode (not saved).
            public bool AllAdPattern { get => s->AllAdPattern != 0; set => s->AllAdPattern = value ? 1 : 0; }
            // The register list, count and format DecodedRegs/SingleReg/BatchablePackedPattern
            // were last derived from. A tag repeating them (every packet of a VU1 program)
            // reuses the decode. Cleared whenever those fields are set any other way.
            public bool DecodeKeyValid { get => s->DecodeKeyValid != 0; set => s->DecodeKeyValid = value ? 1 : 0; }
            public ulong DecodeKeyRegList { get => s->DecodeKeyRegList; set => s->DecodeKeyRegList = value; }
            public uint DecodeKeyRegsFormat { get => s->DecodeKeyRegsFormat; set => s->DecodeKeyRegsFormat = value; }

            public void Reset()
            {
                DecodeKeyValid = false;
                ExpectingTag = true;
                Nloop = 0;
                Regs = 0;
                Format = 0;
                Eop = false;
                RegList = 0;
                RegIndex = 0;
                RegsConsumedInLoop = 0;
                SingleReg = 0;
                BatchablePackedPattern = false;
                AllAdPattern = false;
            }

            public byte[] DumpState()
            {
                byte[] data = new byte[51];
                int offset = 0;

                data[offset++] = (byte)(ExpectingTag ? 1 : 0);

                data[offset++] = (byte)Nloop; data[offset++] = (byte)(Nloop >> 8); data[offset++] = (byte)(Nloop >> 16); data[offset++] = (byte)(Nloop >> 24);
                data[offset++] = (byte)Regs; data[offset++] = (byte)(Regs >> 8); data[offset++] = (byte)(Regs >> 16); data[offset++] = (byte)(Regs >> 24);
                data[offset++] = (byte)Format; data[offset++] = (byte)(Format >> 8); data[offset++] = (byte)(Format >> 16); data[offset++] = (byte)(Format >> 24);

                data[offset++] = (byte)(Eop ? 1 : 0);

                data[offset++] = (byte)RegList; data[offset++] = (byte)(RegList >> 8); data[offset++] = (byte)(RegList >> 16); data[offset++] = (byte)(RegList >> 24);
                data[offset++] = (byte)(RegList >> 32); data[offset++] = (byte)(RegList >> 40); data[offset++] = (byte)(RegList >> 48); data[offset++] = (byte)(RegList >> 56);

                data[offset++] = (byte)RegIndex; data[offset++] = (byte)(RegIndex >> 8); data[offset++] = (byte)(RegIndex >> 16); data[offset++] = (byte)(RegIndex >> 24);
                data[offset++] = (byte)RegsConsumedInLoop; data[offset++] = (byte)(RegsConsumedInLoop >> 8); data[offset++] = (byte)(RegsConsumedInLoop >> 16); data[offset++] = (byte)(RegsConsumedInLoop >> 24);

                for (int i = 0; i < 16; i++)
                    data[offset++] = DecodedRegs[i];

                data[offset++] = (byte)SingleReg; data[offset++] = (byte)(SingleReg >> 8); data[offset++] = (byte)(SingleReg >> 16); data[offset++] = (byte)(SingleReg >> 24);

                data[offset++] = (byte)(BatchablePackedPattern ? 1 : 0);

                return data;
            }

            public void LoadState(byte[] stateData)
            {
                int offset = 0;
                DecodeKeyValid = false;

                ExpectingTag = stateData[offset++] != 0;

                Nloop = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
                Regs = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
                Format = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;

                Eop = stateData[offset++] != 0;

                RegList = (ulong)stateData[offset]
                    | ((ulong)stateData[offset + 1] << 8)
                    | ((ulong)stateData[offset + 2] << 16)
                    | ((ulong)stateData[offset + 3] << 24)
                    | ((ulong)stateData[offset + 4] << 32)
                    | ((ulong)stateData[offset + 5] << 40)
                    | ((ulong)stateData[offset + 6] << 48)
                    | ((ulong)stateData[offset + 7] << 56);
                offset += 8;

                RegIndex = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;
                RegsConsumedInLoop = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;

                for (int i = 0; i < 16; i++)
                    DecodedRegs[i] = stateData[offset++];

                SingleReg = (uint)(stateData[offset] | (stateData[offset + 1] << 8) | (stateData[offset + 2] << 16) | (stateData[offset + 3] << 24)); offset += 4;

                BatchablePackedPattern = stateData[offset++] != 0;
                AllAdPattern = Format == 0 && Regs >= 2 && Regs <= 16;
                for (int i = 0; i < Regs && AllAdPattern; i++)
                    AllAdPattern = DecodedRegs[i] == 0xE;
            }
        }

        // Each path's state lives in GifRuntimeState (bound in the constructor).
        private readonly GifPathState[] paths;

        // What CommitStat last wrote to the register window (GifRuntimeState).
        private ref uint committedStat => ref runState->CommittedStat;
        private ref uint committedCtrl => ref runState->CommittedCtrl;
        private ref uint committedMode => ref runState->CommittedMode;
        private uint* committedTag => runState->CommittedTag;
        private ref uint committedCnt => ref runState->CommittedCnt;
        private ref uint committedP3cnt => ref runState->CommittedP3cnt;
        private ref uint committedP3tag => ref runState->CommittedP3tag;

        private readonly uint[] fifoWords = new uint[4];
        private readonly uint[] fifoByteMask = new uint[4];
        // M3R/M3P mask the next packet, not a suspended IMAGE payload. APATH can
        // belong to PATH1/2 during IMT without ending PATH3's packet. Regs is zero
        // only before the first tag/reset; decoded NREG is always in [1,16].
        private bool Path3ActivePacketInProgress =>
            paths[3].Regs != 0 && (!paths[3].ExpectingTag || !paths[3].Eop);

        // PATH3 ended its DMA (D2_CHCR.STR clear; the DMAC clears it only after the ring
        // retired) at a GIFtag boundary of a packet whose last tag had EOP=0 -- often a
        // NLOOP=0 padding tag. The GIF leaves the path waiting for more data but does not
        // keep APATH=3: software that polls GIF_STAT.APATH for 0 after such a list must see it.
        private bool Path3TransferEndedBetweenTags =>
            path3Queue.Count == 0 && paths[3].ExpectingTag && paths[3].Nloop == 0 &&
            (RAM.HW_REGS[0xA000 >> 2] & 0x100u) == 0;

        private bool Path3MaskBlocksNow => path3MaskedByVif && !Path3ActivePacketInProgress;

        private bool Path3BlockedNow => stopped ||
            ((mode & 0x1u) != 0 && !Path3ActivePacketInProgress) ||
            Path3MaskBlocksNow;

        public bool CanAcceptPath3Dma =>
            IsPathDisabled(3) || Path3ActivePacketInProgress || !Path3BlockedNow;

        public int GetPath2AdmissionQwc(bool directHl)
        {
            if (IsPathDisabled(2))
                return FIFO_QWC_CAPACITY;

            bool ownerAllows;
            if (activePath == 0 || activePath == 2)
            {
                ownerAllows = true;
            }
            else if (!directHl && activePath == 3)
            {
                ownerAllows = (mode & 0x4u) != 0 &&
                              paths[3].Format == 2u &&
                              paths[3].Nloop != 0 &&
                              !paths[3].ExpectingTag;
            }
            else
            {
                ownerAllows = false;
            }

            if (!ownerAllows)
                return 0;

            // PATH1 backlog is not PATH2 FIFO occupancy. Charging it against
            // PATH2's admission window creates false DIRECT/DIRECTHL backpressure.
            int used = path2Queue.Count;
            if (used >= FIFO_QWC_CAPACITY)
                return 0;

            return FIFO_QWC_CAPACITY - used;
        }

        public bool CanAcceptPath2Dma(bool directHl) => GetPath2AdmissionQwc(directHl) != 0;

        // [DMAC2-KICK] Diagnostic-only readout of why CanAcceptPath3Dma is refusing,
        // for the Punisher comic-intro stall investigation. Read by DMAC.cs on a
        // retry so the DMAC2-KICK log can show the actual GIF-side reason instead of
        // just "complete=0".
        internal string Path3BlockReasonDiag =>
            IsPathDisabled(3) ? "pathDisabled" :
            stopped ? "stopped" :
            Path3MaskBlocksNow ? "maskedByVif" :
            (mode & 0x1u) != 0 ? "modeBit0NoActivePacket" :
            "notBlocked";

        public bool Path3Stalled => workerStarted && !IsWorkerThread ? path3StalledSnapshot : Path3BlockedNow;

    }
}
