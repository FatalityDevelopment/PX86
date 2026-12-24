using PX86;
using System;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  Builds the GIF's native entry points.
    //
    //  This is not a recompiler: there is no guest code to translate. The functions
    //  are fixed, so they are emitted once when the GIF is constructed, with the
    //  address of GifRuntimeState baked in, and published on the Gif instance for
    //  callers to reach with a direct CALL.
    //
    //  Each one is a leaf -- no calls, no frame, nothing but reads of the one
    //  authoritative copy of GIF state -- so it needs no prologue and no unwind
    //  record, and it clobbers only the volatile registers a Windows ABI callee may.
    // ============================================================================
    internal static unsafe partial class GIFx86
    {
        private static bool _built;

        // Fixed offsets, resolved from the real struct so a layout change cannot
        // silently desynchronize the emitted code.
        private static class St
        {
            internal static readonly int Mode = Off(nameof(GifRuntimeState.Mode));
            internal static readonly int Stat = Off(nameof(GifRuntimeState.Stat));
            internal static readonly int Stopped = Off(nameof(GifRuntimeState.Stopped));
            internal static readonly int Path3MaskedByVif = Off(nameof(GifRuntimeState.Path3MaskedByVif));
            internal static readonly int NoRenderSink = Off(nameof(GifRuntimeState.NoRenderSink));
            internal static readonly int DisabledPathMask = Off(nameof(GifRuntimeState.DisabledPathMask));
            internal static readonly int PendingPath1Publications = Off(nameof(GifRuntimeState.PendingPath1Publications));
            internal static readonly int Path1Count = Off(nameof(GifRuntimeState.Path1Count));
            internal static readonly int Path2Count = Off(nameof(GifRuntimeState.Path2Count));
            internal static readonly int Path3Count = Off(nameof(GifRuntimeState.Path3Count));
            internal static readonly int ActivePath = Off(nameof(GifRuntimeState.ActivePath));
            internal static readonly int Path3ExpectingTag = Off(nameof(GifRuntimeState.Path3ExpectingTag));
            internal static readonly int Path3Eop = Off(nameof(GifRuntimeState.Path3Eop));
            internal static readonly int Path1Head = Off(nameof(GifRuntimeState.Path1Head));
            internal static readonly int Path1Tail = Off(nameof(GifRuntimeState.Path1Tail));
            internal static readonly int Path1Mask = Off(nameof(GifRuntimeState.Path1Mask));
            internal static readonly int Path1Capacity = Off(nameof(GifRuntimeState.Path1Capacity));
            internal static readonly int Path1Payload = Off(nameof(GifRuntimeState.Path1Payload));
            internal static readonly int Path1Sequence = Off(nameof(GifRuntimeState.Path1Sequence));
            internal static readonly int Path1Flags = Off(nameof(GifRuntimeState.Path1Flags));
            internal static readonly int EnqueueSeq = Off(nameof(GifRuntimeState.EnqueueSeq));

            private static int Off(string field) => (int)Marshal.OffsetOf<GifRuntimeState>(field);
        }

        private const uint STAT_P1Q = 1u << 8;
        private const int STAT_APATH_SHIFT = 10;
        private const int FIFO_QWC_CAPACITY = 16;

        /// <summary>Builds the GIF's native entry points once. Safe to call again.</summary>
        internal static void Initialize(Gif gif)
        {
            if (gif == null || gif.runState == null)
                return;
            if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
                return;

            // The PATH1 publish follows the newest GIF; VU1 hands it its state when it
            // publishes the entries (until then the publish defers to managed code).
            *CurrentState = (ulong)gif.runState;
            if (_publish == null)
                _publish = BuildPath1Publish();
            gif.PublishPath1X86 = _publish;
            if (_publish2 == null && OperatingSystem.IsWindows())
                _publish2 = BuildPathPublish(2);
            *Path2PublishCell = (ulong)_publish2;
            gif.PublishPath2X86 = (delegate* unmanaged[Cdecl]<int, ulong*, int, int>)_publish2;
            BuildDrain();
            if (!_path3Built)
            {
                BuildPath3();
                DmacNative.BuildGifChannel();
            }
            BuildRegisters();
            if (_built)
                return;

            X64Emitter admission = new X64Emitter();
            EmitCanAcceptPath1(admission, gif.runState);
            gif.CanAcceptPath1X86 =
                (delegate* unmanaged[SuppressGCTransition]<int>)JITx86ExecutableMemory.AllocateRaw(admission.Code.ToArray());

            X64Emitter enqueue = new X64Emitter();
            EmitEnqueuePath1(enqueue, gif.runState);
            gif.EnqueuePath1X86 =
                (delegate* unmanaged[SuppressGCTransition]<ulong, int, int, int, void>)JITx86ExecutableMemory.AllocateRaw(enqueue.Code.ToArray());

            // VU1's emitted XGKICK drain calls the admission test and the publish
            // directly, so it is handed them as soon as they exist. VU1's own init
            // publishes them the other way round when the GIF was built first.
            if (PX86.PS2Emulator.VU.VU1.VU1.instance != null)
                PX86.PS2Emulator.VU.VU1.VU1.instance.PublishGifNativeEntries(gif);

            _built = true;
        }

        // bool CanAcceptPath1Xgkick, instruction for instruction:
        //
        //   if (noRenderSink || (disabledPathMask & 2) != 0)   return true;
        //   if (pendingPath1Publications != 0)                 return false;
        //   if (!stopped)
        //   {
        //       int p3 = Path3BlockedNow ? 0 : path3Queue.Count;
        //       if (path1Queue.Count + path2Queue.Count + p3 >= 16) return false;
        //       if ((stat & STAT_P1Q) != 0)                         return false;
        //   }
        //   return ((stat >> STAT_APATH_SHIFT) & 3) < 2;
        //
        // with Path3BlockedNow, once `stopped` is known false, reducing to
        //   !path3Active && ((mode & 1) != 0 || path3MaskedByVif)
        // and path3Active being
        //   activePath == 3 && (!ExpectingTag || !Eop)
        private static void EmitCanAcceptPath1(X64Emitter x, GifRuntimeState* state)
        {
            x.MovReg64Imm64(R11, (long)state);

            // Disabled PATH1 has no real consumer, so let the VU retire a full hardware
            // admission window at once rather than parking on a path that is intentionally off.
            x.CmpMem32Imm8(R11, St.NoRenderSink, 0);
            int acceptDisabled = x.JnzRel32Placeholder();
            x.Mov32(RAX, R11, St.DisabledPathMask);
            x.Test32Imm(RAX, 1 << 1);
            int acceptMasked = x.JnzRel32Placeholder();

            // Close the enqueue/publication race.
            x.CmpMem32Imm8(R11, St.PendingPath1Publications, 0);
            int refusePending = x.JnzRel32Placeholder();

            // Only idle or already-PATH1 ownership may accept PATH1 input.
            x.Mov32(RAX, R11, St.Stat);
            x.Shr32Imm(RAX, STAT_APATH_SHIFT);
            x.And32Imm(RAX, 3);
            x.Cmp32Imm(RAX, 2);
            int refuseOwner = x.JgeRel32Placeholder();

            // EAX = 16 - (PATH1 staged/queued + PATH2 staged/queued).
            // The host rings may be much larger; only this credit is guest-visible.
            x.Mov32(RAX, R11, St.Path1Count);
            x.Mov32(R10, R11, St.Path2Count);
            x.Add32RegReg(RAX, R10);
            x.Cmp32Imm(RAX, FIFO_QWC_CAPACITY);
            int refuseFull = x.JgeRel32Placeholder();
            x.MovReg32Imm32(R10, FIFO_QWC_CAPACITY);
            x.Sub32RegReg(R10, RAX);
            x.MovReg32Reg32(RAX, R10);
            x.Ret();

            x.PatchRel32(acceptDisabled, x.Position);
            x.PatchRel32(acceptMasked, x.Position);
            x.MovReg32Imm32(RAX, FIFO_QWC_CAPACITY);
            x.Ret();

            x.PatchRel32(refusePending, x.Position);
            x.PatchRel32(refuseOwner, x.Position);
            x.PatchRel32(refuseFull, x.Position);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
        }

        // QwordRing.EnqueueBulkFromWords for PATH1, as emitted code.
        //
        //   clamp qwordCount to the ring's capacity, advancing the source past what
        //     would have been dropped;
        //   EnsureCapacity -- which never grows the ring, it retires the oldest
        //     entries by advancing head;
        //   then per qword: copy 16 bytes, stamp the publication sequence, stamp the
        //     flag byte;
        //   then advance tail and count.
        //
        // One qword per iteration rather than two bulk copies plus separate fills:
        // the ring wrap falls out of masking the destination index, so there is no
        // split to get wrong, and the three writes for a qword stay together.
        private static void EmitEnqueuePath1(X64Emitter x, GifRuntimeState* state)
        {
            // RCX = source base, EDX = word offset, R8D = qword count, R9D = flag byte.
            x.Push(RBX);
            x.Push(RSI);
            x.Push(RDI);

            x.MovReg64Reg64(RBX, RCX);
            x.MovReg64Imm64(R11, (long)state);

            x.Cmp32Imm(R8, 0);
            int nothingToDo = x.JleRel32Placeholder();

            // More qwords than the ring can hold: the oldest are dropped by starting
            // further into the source, which is what the managed clamp does.
            x.Mov32(RAX, R11, St.Path1Capacity);
            x.Cmp32RegReg(R8, RAX);
            int noClamp = x.JleRel32Placeholder();
            x.MovReg32Reg32(RCX, R8);
            x.Sub32RegReg(RCX, RAX);
            x.Shl32Imm(RCX, 2);
            x.Add32RegReg(RDX, RCX);
            x.MovReg32Reg32(R8, RAX);
            x.PatchRel32(noClamp, x.Position);

            // Overflow guard. This used to make room by advancing Path1Head, but head is
            // the CONSUMER's cursor: with VU1 on its own thread the producer moving it
            // retires qwords the consumer has not read and desynchronises both sides. So
            // the run is clamped to the free space instead -- capacity minus occupancy --
            // and head is never touched from here. Admission is tested before a batch is
            // ever published and capacity is 1<<16 against 32-qword batches, so this is a
            // guard rather than a working path.
            x.Mov32(RAX, R11, St.Path1Capacity);
            x.Sub32(RAX, R11, St.Path1Count);
            x.Cmp32Imm(RAX, 0);
            int ringFull = x.JleRel32Placeholder();
            x.Cmp32RegReg(R8, RAX);
            int runFits = x.JleRel32Placeholder();
            x.MovReg32Reg32(R8, RAX);
            x.PatchRel32(runFits, x.Position);

            // Per-qword copy. R10D is the index.
            x.Xor32RegReg(R10, R10);
            int loopTop = x.Position;
            x.Cmp32RegReg(R10, R8);
            int loopDone = x.JgeRel32Placeholder();

            // EAX = (tail + i) & mask
            x.Mov32(RAX, R11, St.Path1Tail);
            x.Add32RegReg(RAX, R10);
            x.And32(RAX, R11, St.Path1Mask);

            // RSI = sourceBase + wordOffset*4 + i*16
            x.MovReg64Reg64(RSI, RBX);
            x.MovReg32Reg32(RDI, RDX);
            x.Shl64Imm(RDI, 2);
            x.Add64RegReg(RSI, RDI);
            x.MovReg32Reg32(RDI, R10);
            x.Shl64Imm(RDI, 4);
            x.Add64RegReg(RSI, RDI);
            x.MovdquLoad(0, RSI, 0);

            // payload[dstIdx] is 16 bytes wide.
            x.Mov64(RCX, R11, St.Path1Payload);
            x.MovReg32Reg32(RDI, RAX);
            x.Shl64Imm(RDI, 4);
            x.Add64RegReg(RCX, RDI);
            x.MovdquStore(RCX, 0, 0);

            // sequence[dstIdx] = EnqueueSeq++
            x.Mov64(RCX, R11, St.Path1Sequence);
            x.MovReg32Reg32(RDI, RAX);
            x.Shl64Imm(RDI, 3);
            x.Add64RegReg(RCX, RDI);
            x.Mov64(RSI, R11, St.EnqueueSeq);
            x.MovMem64(RCX, 0, RSI);
            x.Add64Imm(RSI, 1);
            x.MovMem64(R11, St.EnqueueSeq, RSI);

            // flags[dstIdx]
            x.Mov64(RCX, R11, St.Path1Flags);
            x.MovReg32Reg32(RDI, RAX);
            x.Add64RegReg(RCX, RDI);
            x.MovMem8FromReg8(RCX, 0, R9);

            x.Add32Imm(R10, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);
            x.PatchRel32(loopDone, x.Position);

            x.Mov32(RAX, R11, St.Path1Tail);
            x.Add32RegReg(RAX, R8);
            x.And32(RAX, R11, St.Path1Mask);
            x.MovMem32(R11, St.Path1Tail, RAX);

            // Locked, and deliberately last. The consumer subtracts from this word on
            // another thread, so a plain load/add/store would drop its decrements; and
            // because occupancy is what lets the consumer read a slot at all, publishing
            // it with a locked add also fences the payload, sequence, flag and tail
            // writes above it.
            x.LockAdd32Mem(R11, St.Path1Count, R8);

            x.PatchRel32(nothingToDo, x.Position);
            x.PatchRel32(ringFull, x.Position);
            x.Pop(RDI);
            x.Pop(RSI);
            x.Pop(RBX);
            x.Ret();
        }
    }
}
