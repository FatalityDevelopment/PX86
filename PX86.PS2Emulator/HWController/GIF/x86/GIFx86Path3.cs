using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  PATH3's DMA side of the GIF, emitted: a DMA payload into the PATH3 ring (copy,
    //  occupancy, the FQC latch, the STAT commit), one
    //  qword (a DMA tag's TTE data), the inline drain the DMAC runs after a transfer
    //  (DrainInline: the drain, then the VIF1 / DMA2 wake-ups it owes), FinishPath3Dma
    //  and CanAcceptPath3Dma. The emitted DMAC's channel 2 calls these through Path3Cells.
    //
    //  Path3Cells: [0] Enqueue(RCX source, EDX qwords, R8D drain)
    //              [1] EnqueueQword(RCX lo, RDX hi)    (and drain)
    //              [2] DrainInline()
    //              [3] FinishPath3Dma()
    //              [4] CanAcceptPath3Dma() -> EAX       (leaf)
    //              [5] DrainInline(ECX qword budget)
    //              [6] CommitStat()
    //              [7] Path2Write(RCX words, EDX qwords, R8D DIRECTHL | 2 ring only) -> EAX qwords taken
    //              [8] Path2Admission(ECX DIRECTHL) -> EAX qwords      (leaf)
    //              [9] Path2RawEnqueue(RCX words, EDX qwords, R8D DIRECTHL)
    //              [10] Path1RawEnqueue(RCX words, EDX qwords)
    //              [11] EnqueuePath3Qword(RCX lo, RDX hi)   (the FIFO register's; and drain)
    //              [12] SettlePath3Lent()   (a transfer given up before its drain)
    // ============================================================================
    internal static unsafe partial class GIFx86
    {
        internal static readonly long* Path3Cells = (long*)NativeMemory.AllocZeroed(16, 8);
        private static bool _path3Built;

        // { int slot; int qwords; ulong source } each: ring slots taken but not filled. Only from
        // an Enqueue to the drain its DMA handler ends with, where what is left goes to the ring.
        private const int Path3LentMax = 128, Path3LendOver = 32;
        private static readonly long* Path3Lent = (long*)NativeMemory.AlignedAlloc(Path3LentMax * 16, 64);
        private static readonly int GP3LentCount = GG(nameof(GifRuntimeState.Path3LentCount));
        private static readonly int GP3LentFirst = GG(nameof(GifRuntimeState.Path3LentFirst));

        private static int GG(string f) => (int)Marshal.OffsetOf<GifRuntimeState>(f);
        private static readonly int GP3Head = GG(nameof(GifRuntimeState.Path3Head));
        private static readonly int GP3Tail = GG(nameof(GifRuntimeState.Path3Tail));
        private static readonly int GP3Mask = GG(nameof(GifRuntimeState.Path3Mask));
        private static readonly int GP3Capacity = GG(nameof(GifRuntimeState.Path3Capacity));
        private static readonly int GP3Payload = GG(nameof(GifRuntimeState.Path3Payload));
        private static readonly int GP2Tail = GG(nameof(GifRuntimeState.Path2Tail));
        private static readonly int GP1Tail = GG(nameof(GifRuntimeState.Path1Tail));
        private static readonly int GP1Mask = GG(nameof(GifRuntimeState.Path1Mask));
        private static readonly int GP1Capacity = GG(nameof(GifRuntimeState.Path1Capacity));
        private static readonly int GP1Payload = GG(nameof(GifRuntimeState.Path1Payload));
        private static readonly int GP2Mask = GG(nameof(GifRuntimeState.Path2Mask));
        private static readonly int GP2Capacity = GG(nameof(GifRuntimeState.Path2Capacity));
        private static readonly int GP2Payload = GG(nameof(GifRuntimeState.Path2Payload));
        private static readonly int GP2Flags = GG(nameof(GifRuntimeState.Path2Flags));

        internal static void BuildPath3()
        {
            if (_path3Built)
                return;
            _path3Built = true;
            DmacNative.Build();
            var x = new X64Emitter();
            var drainInline = new Sub();
            var commit = new Sub();
            var settle = new Sub();

            // ================= Enqueue(RCX source, EDX qwords, R8D drain) =================
            int eEnqueue = x.Position;
            {
                x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(48);                                    // 8 + 56 + 48 = 112: aligned
                var ret = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                // IsPathDisabled(3): nothing is queued.
                x.CmpMem32Imm8(R15, P1.NoRenderSink, 0); ret.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R15, P1.DisabledPathMask);
                x.Test32Imm(RAX, 8); ret.Add(x.JnzRel32Placeholder());
                x.MovReg64Reg64(R12, RCX);                             // source
                x.MovReg32Reg32(R13, RDX);                             // qwords
                x.MovReg32Reg32(R14, R8);                              // drain
                // An empty ring starts over at its first slot: the same memory again, still in
                // the processor's cache, instead of all 25 MB of it in turn.
                x.CmpMem32Imm8(R15, P1.Path3Count, 0);
                int holds = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.InlineDrainInProgress, 0);
                int draining = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R15, GP3Head, 0);
                x.MovMem32Imm32(R15, GP3Tail, 0);
                Here(x, holds);
                Here(x, draining);
                // Clamped to the free slots.
                x.Mov32(RAX, R15, GP3Capacity);
                x.Sub32(RAX, R15, P1.Path3Count);
                x.Cmp32RegReg(R13, RAX);
                int fits = x.JleRel32Placeholder();
                x.MovReg32Reg32(R13, RAX);
                Here(x, fits);
                x.Cmp32Imm(R13, 0); ret.Add(x.JleRel32Placeholder());
                // A large piece that does not reach the ring's end is lent, not copied.
                var fill = new List<int>();
                x.Cmp32Imm(R13, Path3LendOver); fill.Add(x.JleRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.InlineDrainInProgress, 0); fill.Add(x.JnzRel32Placeholder());
                x.MovReg64Imm64(RAX, (long)DmacNative.GatherBuffer);
                x.Cmp64RegReg(R12, RAX); fill.Add(x.JeRel32Placeholder());
                x.Mov32(RAX, R15, GP3Tail);
                x.Cmp32(RAX, R15, GP3Head); fill.Add(x.JlRel32Placeholder());
                x.MovReg32Reg32(RCX, RAX);
                x.Add32RegReg(RCX, R13);
                x.Cmp32(RCX, R15, GP3Capacity); fill.Add(x.JgeRel32Placeholder());
                x.Mov32(RDX, R15, GP3LentFirst);
                x.Add32(RDX, R15, GP3LentCount);
                x.Cmp32Imm(RDX, Path3LentMax); fill.Add(x.JgeRel32Placeholder());
                x.Shl64Imm(RDX, 4);
                x.MovReg64Imm64(R8, (long)Path3Lent);
                x.Add64RegReg(R8, RDX);
                x.MovMem32(R8, 0, RAX);
                x.MovMem32(R8, 4, R13);
                x.MovMem64(R8, 8, R12);
                x.AddMem32Imm32(R15, GP3LentCount, 1);
                x.MovMem32(R15, GP3Tail, RCX);
                x.Mov32(RAX, R15, P1.Path3Count);
                x.Add32RegReg(RAX, R13);
                x.MovMem32(R15, P1.Path3Count, RAX);
                int lent = x.JmpRel32Placeholder();
                Here(x, fill);
                // RSI = first part (to the ring's end), the rest from slot 0.
                x.Mov32(RSI, R15, GP3Capacity);
                x.Sub32(RSI, R15, GP3Tail);
                x.Cmp32RegReg(RSI, R13);
                int firstOk = x.JleRel32Placeholder();
                x.MovReg32Reg32(RSI, R13);
                Here(x, firstOk);
                x.Mov32(RCX, R15, GP3Tail);
                x.MovMem32(X64Reg.RSP, 40, RCX);                       // [rsp+40] slot
                x.Xor32RegReg(RDI, RDI);                               // source byte offset
                int part = x.Position;
                {
                    // copy(source, offset, payload, slot * 16, count * 16)
                    x.MovReg64Reg64(RCX, R12);
                    x.MovReg64Reg64(RDX, RDI);
                    x.Mov64(R8, R15, GP3Payload);
                    x.Mov32(R9, X64Reg.RSP, 40);
                    x.Shl64Imm(R9, 4);
                    x.MovReg32Reg32(RAX, RSI);
                    x.Shl64Imm(RAX, 4);
                    x.MovMem64(X64Reg.RSP, 32, RAX);
                    x.MovReg64Imm64(RAX, X86.NativeHelpers.CopyRoutine);
                    x.CallReg(RAX);
                    // The rest, from slot 0.
                    x.MovReg32Reg32(RAX, RSI);
                    x.Shl64Imm(RAX, 4);
                    x.Add64RegReg(RDI, RAX);
                    x.Sub32RegReg(R13, RSI);
                    x.Mov32(RAX, R15, P1.Path3Count);                  // occupancy as each part lands
                    x.Add32RegReg(RAX, RSI);
                    x.MovMem32(R15, P1.Path3Count, RAX);
                    x.Mov32(RAX, R15, GP3Tail);
                    x.Add32RegReg(RAX, RSI);
                    x.And32(RAX, R15, GP3Mask);
                    x.MovMem32(R15, GP3Tail, RAX);
                    x.MovReg32Reg32(RSI, R13);
                    x.MovMem32Imm32(X64Reg.RSP, 40, 0);
                    x.Test32RegReg(R13, R13);
                    x.PatchRel32(x.JnzRel32Placeholder(), part);
                }
                Here(x, lent);
                // FinishPath3BulkEnqueueNoDrain: the queued flag, the FQC latch, the commit.
                x.MovMem32Imm32(R15, P1.Path3Queued, 1);
                x.Mov32(RAX, R15, P1.Path3Count);
                x.Cmp32Imm(RAX, 16);
                int capped = x.JleRel32Placeholder();
                x.MovReg32Imm32(RAX, 16);
                Here(x, capped);
                x.Cmp32(RAX, R15, P1.PendingFifoQwc);
                int lower = x.JleRel32Placeholder();
                x.MovMem32(R15, P1.PendingFifoQwc, RAX);
                Here(x, lower);
                commit.Call(x);
                x.Test32RegReg(R14, R14);
                ret.Add(x.JzRel32Placeholder());
                x.MovReg32Imm32(RCX, int.MaxValue);
                drainInline.Call(x);
                Here(x, ret);
                x.AddRspImm32(48);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= EnqueueQword(RCX lo, RDX hi): one qword, then the drain =================
            int eQword = x.Position;
            {
                x.Push(R15);
                x.SubRspImm32(32);
                var ret = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.NoRenderSink, 0); ret.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R15, P1.DisabledPathMask);
                x.Test32Imm(RAX, 8); ret.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R15, P1.Path3Count);
                x.Cmp32(RAX, R15, GP3Capacity); ret.Add(x.JgeRel32Placeholder());
                // payload[tail] = lo, hi.
                x.Mov32(R8, R15, GP3Tail);
                x.MovReg64Reg64(R9, R8);
                x.Shl64Imm(R9, 4);
                x.Add64(R9, R15, GP3Payload);
                x.MovMem64(R9, 0, RCX);
                x.MovMem64(R9, 8, RDX);
                x.Add32Imm(R8, 1);
                x.And32(R8, R15, GP3Mask);
                x.MovMem32(R15, GP3Tail, R8);
                x.AddMem32Imm32(R15, P1.Path3Count, 1);
                x.MovMem32Imm32(R15, P1.Path3Queued, 1);
                x.Mov32(RAX, R15, P1.Path3Count);
                x.Cmp32Imm(RAX, 16);
                int capped = x.JleRel32Placeholder();
                x.MovReg32Imm32(RAX, 16);
                Here(x, capped);
                x.Cmp32(RAX, R15, P1.PendingFifoQwc);
                int lower = x.JleRel32Placeholder();
                x.MovMem32(R15, P1.PendingFifoQwc, RAX);
                Here(x, lower);
                commit.Call(x);
                x.MovReg32Imm32(RCX, int.MaxValue);
                drainInline.Call(x);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // ================= EnqueuePath3Qword(RCX lo, RDX hi): the FIFO register's qword =================
            // EnqueuePath3QwordNoStat (dropped when the ring is full) and FinishPath3BulkEnqueue: the queued flag, the FQC latch,
            // the commit, the drain. No path-disabled test: the register path has none.
            int eFifoQword = x.Position;
            {
                x.Push(R15);
                x.SubRspImm32(32);
                var ret = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                x.Mov32(RAX, R15, P1.Path3Count);
                x.Cmp32(RAX, R15, GP3Capacity);
                int full = x.JgeRel32Placeholder();
                x.Mov32(R8, R15, GP3Tail);
                x.MovReg64Reg64(R10, R8);
                x.Shl64Imm(R10, 4);
                x.Add64(R10, R15, GP3Payload);
                x.MovMem64(R10, 0, RCX);
                x.MovMem64(R10, 8, RDX);
                x.Add32Imm(R8, 1);
                x.And32(R8, R15, GP3Mask);
                x.MovMem32(R15, GP3Tail, R8);
                x.AddMem32Imm32(R15, P1.Path3Count, 1);
                Here(x, full);
                x.Xor32RegReg(RAX, RAX);
                x.CmpMem32Imm8(R15, P1.Path3Count, 0);
                int empty = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);
                Here(x, empty);
                x.MovMem32(R15, P1.Path3Queued, RAX);
                x.Mov32(RAX, R15, P1.Path3Count);
                x.Cmp32Imm(RAX, 16);
                int capped = x.JleRel32Placeholder();
                x.MovReg32Imm32(RAX, 16);
                Here(x, capped);
                x.Cmp32(RAX, R15, P1.PendingFifoQwc);
                int lower = x.JleRel32Placeholder();
                x.MovMem32(R15, P1.PendingFifoQwc, RAX);
                Here(x, lower);
                commit.Call(x);
                x.MovReg32Imm32(RCX, int.MaxValue);
                drainInline.Call(x);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // ================= DrainInline() =================
            int eDrain = x.Position;
            {
                x.Push(R15);
                x.SubRspImm32(32);
                var ret = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                x.MovReg32Imm32(RCX, int.MaxValue);
                drainInline.Call(x);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // ================= DrainInline(ECX qword budget) =================
            int eDrainBudget = x.Position;
            {
                x.Push(R15);
                x.SubRspImm32(32);
                var ret = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                drainInline.Call(x);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // ================= CommitStat() =================
            int eCommit = x.Position;
            {
                x.Push(R15);
                x.SubRspImm32(32);
                var ret = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                commit.Call(x);
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // ================= FinishPath3Dma() =================
            int eFinish = x.Position;
            {
                x.Push(R15);
                x.SubRspImm32(32);
                var ret = new List<int>();
                var irq = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret.Add(x.JzRel32Placeholder());
                // A disabled PATH3: the FINISH side at once.
                x.CmpMem32Imm8(R15, P1.NoRenderSink, 0); irq.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R15, P1.DisabledPathMask);
                x.Test32Imm(RAX, 8); irq.Add(x.JnzRel32Placeholder());
                // Due after PATH3 drains; now if nothing of it is left.
                x.MovMem32Imm32(R15, P1.Path3FinishAfterDrain, 1);
                var pending = new List<int>();
                x.CmpMem32Imm8(R15, P1.Path3Count, 0); pending.Add(x.JnzRel32Placeholder());
                EmitPath3ActivePacket(x, pending);
                x.MovMem32Imm32(R15, P1.Path3FinishAfterDrain, 0);
                EmitCall(x, A(&GsFinishIrq));
                Here(x, pending);
                commit.Call(x);
                ret.Add(x.JmpRel32Placeholder());
                Here(x, irq);
                EmitCall(x, A(&GsFinishIrq));
                Here(x, ret);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // ================= CanAcceptPath3Dma() -> EAX (leaf) =================
            int eCanAccept = x.Position;
            {
                var yes = new List<int>();
                x.Push(R15);
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Xor32RegReg(RAX, RAX);
                x.Test64RegReg(R15, R15);
                int none = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.NoRenderSink, 0); yes.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R15, P1.DisabledPathMask);
                x.Test32Imm(RAX, 8); yes.Add(x.JnzRel32Placeholder());
                var notActive = new List<int>();
                EmitPath3ActivePacket(x, notActive);
                yes.Add(x.JmpRel32Placeholder());
                Here(x, notActive);
                var blocked = new List<int>();
                EmitPath3Blocked(x, blocked);
                Here(x, yes);
                x.MovReg32Imm32(RAX, 1);
                int done = x.JmpRel32Placeholder();
                Here(x, blocked);
                x.Xor32RegReg(RAX, RAX);
                Here(x, done, none);
                x.Pop(R15);
                x.Ret();
            }

            // The PATH2 ring enqueue (EnqueueBulkFromPointer): R12 the words, R13D the qwords,
            // R14D PATH2's flag byte, R15 the state, a 48-byte frame. Clamped to the free slots.
            // [rsp+44] = the qwords taken; none taken jumps to `none`.
            void EmitPathRing(int path, List<int> none)
            {
                int rTail = path == 1 ? GP1Tail : GP2Tail, rMask = path == 1 ? GP1Mask : GP2Mask,
                    rCap = path == 1 ? GP1Capacity : GP2Capacity, rPayload = path == 1 ? GP1Payload : GP2Payload,
                    rCount = path == 1 ? P1.Path1Count : P1.Path2Count;
                    // The ring: clamped to the free slots.
                    x.Mov32(RAX, R15, rCap);
                    x.Sub32(RAX, R15, rCount);
                    x.Cmp32RegReg(R13, RAX);
                    int fits = x.JleRel32Placeholder();
                    x.MovReg32Reg32(R13, RAX);
                    Here(x, fits);
                    x.Cmp32Imm(R13, 0); none.Add(x.JleRel32Placeholder());
                    x.MovMem32(X64Reg.RSP, 44, R13);                         // accepted
                    x.Mov32(RSI, R15, rCap);
                    x.Sub32(RSI, R15, rTail);
                    x.Cmp32RegReg(RSI, R13);
                    int firstOk = x.JleRel32Placeholder();
                    x.MovReg32Reg32(RSI, R13);
                    Here(x, firstOk);
                    x.Mov32(RCX, R15, rTail);
                    x.MovMem32(X64Reg.RSP, 40, RCX);
                    x.Xor32RegReg(RDI, RDI);
                    int part = x.Position;
                    {
                        x.MovReg64Reg64(RCX, R12);
                        x.MovReg64Reg64(RDX, RDI);
                        x.Mov64(R8, R15, rPayload);
                        x.Mov32(R9, X64Reg.RSP, 40);
                        x.Shl64Imm(R9, 4);
                        x.MovReg32Reg32(RAX, RSI);
                        x.Shl64Imm(RAX, 4);
                        x.MovMem64(X64Reg.RSP, 32, RAX);
                        x.MovReg64Imm64(RAX, X86.NativeHelpers.CopyRoutine);
                        x.CallReg(RAX);
                        if (path == 2)
                        {
                            x.Mov32(RCX, X64Reg.RSP, 40);
                            x.Mov64(R8, R15, GP2Flags);
                            x.MovReg32Reg32(R9, RSI);
                            int fill = x.Position;
                            x.MovMem8FromReg8BaseIndex(R8, RCX, R14);
                            x.Add32Imm(RCX, 1);
                            x.Sub32Imm(R9, 1);
                            x.PatchRel32(x.JnzRel32Placeholder(), fill);
                        }
                        x.MovReg32Reg32(RAX, RSI);
                        x.Shl64Imm(RAX, 4);
                        x.Add64RegReg(RDI, RAX);
                        x.Sub32RegReg(R13, RSI);
                        x.Mov32(RAX, R15, rCount);
                        x.Add32RegReg(RAX, RSI);
                        x.MovMem32(R15, rCount, RAX);
                        x.Mov32(RAX, R15, rTail);
                        x.Add32RegReg(RAX, RSI);
                        x.And32(RAX, R15, rMask);
                        x.MovMem32(R15, rTail, RAX);
                        x.MovReg32Reg32(RSI, R13);
                        x.MovMem32Imm32(X64Reg.RSP, 40, 0);
                        x.Test32RegReg(R13, R13);
                        x.PatchRel32(x.JnzRel32Placeholder(), part);
                    }
            }

            void EmitPath2Ring(List<int> none) => EmitPathRing(2, none);

            // ================= Path2Admission(ECX DIRECTHL) -> EAX qwords (leaf) =================
            // GetPath2AdmissionQwc: 16 with PATH2 disabled; 0 while another path owns the GIF (PATH3
            // only at an IMT IMAGE slice, and never for DIRECTHL); else the PATH2 ring's free window.
            int eAdmission = x.Position;
            {
                var zero = new List<int>();
                var window = new List<int>();
                x.Push(R15);
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.MovReg32Imm32(RAX, 16);
                x.Test64RegReg(R15, R15);
                int none = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.NoRenderSink, 0);
                int disabled = x.JnzRel32Placeholder();
                x.Mov32(RDX, R15, P1.DisabledPathMask);
                x.Test32Imm(RDX, 4);
                int disabled2 = x.JnzRel32Placeholder();
                x.Mov32(RDX, R15, P1.ActivePath);
                x.Test32RegReg(RDX, RDX); window.Add(x.JzRel32Placeholder());
                x.Cmp32Imm(RDX, 2); window.Add(x.JeRel32Placeholder());
                x.Cmp32Imm(RDX, 3); zero.Add(x.JnzRel32Placeholder());
                x.Test32RegReg(RCX, RCX); zero.Add(x.JnzRel32Placeholder());
                int saved = P1.BuildPath;
                P1.BuildPath = 3;
                x.Mov32(RDX, R15, P1.Mode);
                x.Test32Imm(RDX, 4); zero.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Format, 2); zero.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Nloop, 0); zero.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.ExpectingTag, 0); zero.Add(x.JnzRel32Placeholder());
                P1.BuildPath = saved;
                Here(x, window);
                x.MovReg32Imm32(RAX, 16);
                x.Sub32(RAX, R15, P1.Path2Count);
                x.Cmp32Imm(RAX, 0);
                int positive = x.JgRel32Placeholder();
                Here(x, zero);
                x.Xor32RegReg(RAX, RAX);
                Here(x, positive, none, disabled, disabled2);
                x.Pop(R15);
                x.Ret();
            }

            // ================= Path2Write(RCX words, EDX qwords, R8D DIRECTHL) -> EAX taken =================
            // WritePath2Fifo128BulkFromWords: the emitted PATH2 publish straight from the words
            // when it takes them; otherwise the PATH2 ring (each qword flagged DIRECTHL) and the
            // inline drain -- the GIF consumes them in the same order either way.
            int ePath2Write = x.Position;
            {
                x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(48);
                var ret0 = new List<int>();
                var done = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); ret0.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.NoRenderSink, 0); ret0.Add(x.JnzRel32Placeholder());
                x.Mov32(RAX, R15, P1.DisabledPathMask);
                x.Test32Imm(RAX, 4); ret0.Add(x.JnzRel32Placeholder());
                x.Test32RegReg(RDX, RDX); ret0.Add(x.JleRel32Placeholder());
                x.MovReg64Reg64(R12, RCX);
                x.MovReg32Reg32(R13, RDX);
                x.MovReg32Reg32(R14, R8);
                x.And32Imm(R14, 1);
                x.Test32Imm(R8, 2);                                     // ring only (WritePath2Qwords)
                var noPublish = new List<int> { x.JnzRel32Placeholder() };
                // The publish (it declines touching nothing).
                x.MovReg64Imm64(RAX, (long)Path2PublishCell);
                x.Mov64(RAX, RAX, 0);
                x.Test64RegReg(RAX, RAX);
                noPublish.Add(x.JzRel32Placeholder());
                x.MovReg32Reg32(RCX, R13);
                x.MovReg64Reg64(RDX, R12);
                x.MovReg32Reg32(R8, R14);
                x.CallReg(RAX);
                x.Test32RegReg(RAX, RAX);
                int declined = x.JzRel32Placeholder();
                x.MovReg32Reg32(RAX, R13);
                done.Add(x.JmpRel32Placeholder());
                noPublish.Add(declined);
                Here(x, noPublish);
                EmitPath2Ring(ret0);
                // FinishPath2BulkEnqueue: the queued flag, the commit, the drain.
                x.MovMem32Imm32(R15, P1.Path2Queued, 1);
                commit.Call(x);
                x.MovReg32Imm32(RCX, int.MaxValue);
                drainInline.Call(x);
                x.Mov32(RAX, X64Reg.RSP, 44);
                done.Add(x.JmpRel32Placeholder());
                Here(x, ret0);
                x.Xor32RegReg(RAX, RAX);
                Here(x, done);
                x.AddRspImm32(48);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= Path2RawEnqueue(RCX words, EDX qwords, R8D DIRECTHL) =================
            // Path2StagedFrom's leftover: the qwords the GIF stopped short of wait in the PATH2
            // ring, in order, nothing committed.
            int ePath2Raw = x.Position;
            {
                x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(48);
                var rawOut = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); rawOut.Add(x.JzRel32Placeholder());
                x.Test32RegReg(RDX, RDX); rawOut.Add(x.JleRel32Placeholder());
                x.MovReg64Reg64(R12, RCX);
                x.MovReg32Reg32(R13, RDX);
                x.MovReg32Reg32(R14, R8);
                x.And32Imm(R14, 1);
                EmitPath2Ring(rawOut);
                Here(x, rawOut);
                x.AddRspImm32(48);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ================= Path1RawEnqueue(RCX words, EDX qwords) =================
            // ContinueStagedPath1's leftover: the qwords the GIF stopped short of wait in the
            // PATH1 ring, in order, nothing committed.
            int ePath1Raw = x.Position;
            {
                x.Push(RBX); x.Push(RSI); x.Push(RDI); x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
                x.SubRspImm32(48);
                var rawOut = new List<int>();
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15); rawOut.Add(x.JzRel32Placeholder());
                x.Test32RegReg(RDX, RDX); rawOut.Add(x.JleRel32Placeholder());
                x.MovReg64Reg64(R12, RCX);
                x.MovReg32Reg32(R13, RDX);
                x.Xor32RegReg(R14, R14);
                EmitPathRing(1, rawOut);
                Here(x, rawOut);
                x.AddRspImm32(48);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12); x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // SettlePath3Lent()
            int eSettle = x.Position;
            {
                x.Push(R15);
                x.SubRspImm32(32);
                x.MovReg64Imm64(R15, (long)CurrentState);
                x.Mov64(R15, R15, 0);
                x.Test64RegReg(R15, R15);
                int none = x.JzRel32Placeholder();
                settle.Call(x);
                Here(x, none);
                x.AddRspImm32(32);
                x.Pop(R15);
                x.Ret();
            }

            // What the drain left of the lent pieces goes to its ring slots, R15 the state
            settle.Place(x);
            {
                x.CmpMem32Imm8(R15, GP3LentCount, 0);
                int some = x.JnzRel32Placeholder();
                x.Ret();
                Here(x, some);
                x.Push(RBX); x.Push(RSI); x.Push(RDI);
                x.SubRspImm32(48);
                var cleared = new List<int>();
                x.CmpMem32Imm8(R15, P1.Path3Count, 0); cleared.Add(x.JzRel32Placeholder());
                x.Mov32(RBX, R15, GP3LentFirst);
                x.Shl64Imm(RBX, 4);
                x.MovReg64Imm64(RAX, (long)Path3Lent);
                x.Add64RegReg(RBX, RAX);
                x.Mov32(RSI, R15, GP3LentCount);
                int next = x.Position;
                x.Mov32(R9, RBX, 0);                                   // slot
                x.Mov32(RDX, R15, GP3Head);
                x.Sub32RegReg(RDX, R9);                                // taken by the drain
                int partly = x.JgRel32Placeholder();
                x.Xor32RegReg(RDX, RDX);
                Here(x, partly);
                x.Mov32(RAX, RBX, 4);
                x.Sub32RegReg(RAX, RDX);
                int gone = x.JleRel32Placeholder();
                x.Add32RegReg(R9, RDX);
                x.Shl64Imm(R9, 4);
                x.Shl64Imm(RDX, 4);
                x.Shl64Imm(RAX, 4);
                x.Mov64(RCX, RBX, 8);
                x.Mov64(R8, R15, GP3Payload);
                x.MovMem64(X64Reg.RSP, 32, RAX);
                x.MovReg64Imm64(RAX, X86.NativeHelpers.CopyRoutine);
                x.CallReg(RAX);
                Here(x, gone);
                x.Add64Imm(RBX, 16);
                x.Sub32Imm(RSI, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), next);
                Here(x, cleared);
                x.MovMem32Imm32(R15, GP3LentCount, 0);
                x.MovMem32Imm32(R15, GP3LentFirst, 0);
                x.AddRspImm32(48);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBX);
                x.Ret();
            }

            // ---- DrainInline(ECX budget), R15 the state: the drain, then the wake-ups it owes ----
            drainInline.Place(x);
            {
                var ret = new List<int>();
                var closed = new List<int>();
                x.SubRspImm32(40);
                x.CmpMem32Imm8(R15, P1.InlineDrainInProgress, 0); closed.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); closed.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 1);
                x.MovReg32Imm32(RDX, int.MaxValue);
                x.MovReg32Imm32(R8, 1);
                x.MovReg64Imm64(RAX, (long)DrainEntry);
                x.CallReg(RAX);
                x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 0);
                settle.Call(x);
                // ResumeDrainedDma.
                x.CmpMem32Imm8(R15, P1.Vif1ResumePending, 0);
                int noVif = x.JzRel32Placeholder();
                x.MovMem32Imm32(R15, P1.Vif1ResumePending, 0);
                // VIF1's GIF-wait cell (filled by whichever of GIF and VIF is built second;
                // unknown, there is no VIF1 to resume).
                x.Mov64(RAX, R15, P1.Vif1GifWait);
                x.Test64RegReg(RAX, RAX);
                int unknown = x.JzRel32Placeholder();
                x.CmpMem32Imm8(RAX, 0, 0);
                int notParked = x.JzRel32Placeholder();
                x.MovReg32Imm32(RCX, 1);
                x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
                x.CallReg(RAX);
                Here(x, noVif, notParked, unknown);
                x.CmpMem32Imm8(R15, P1.Path3DrainWake, 0); ret.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Path3Count, 0); ret.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(R15, P1.Path3DrainWake, 0);
                x.MovReg32Imm32(RCX, 2);
                x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
                x.CallReg(RAX);
                Here(x, ret);
                x.AddRspImm32(40);
                x.Ret();
                Here(x, closed);
                settle.Call(x);
                x.AddRspImm32(40);
                x.Ret();
            }

            // ---- CommitStat, R15 the state ----
            commit.Place(x);
            EmitCommitStatMaybeBatched(x);
            x.Ret();

            drainInline.Patch(x);
            commit.Patch(x);
            settle.Patch(x);
            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "GIF PATH3 DMA",
                new[] { "enqueue", "enqueue qword", "drain inline", "finish path3 dma", "can accept", "settle", "drain" },
                new[] { eEnqueue, eQword, eDrain, eFinish, eCanAccept, eSettle, drainInline.Entry });
            long b = (long)code;
            Path3Cells[0] = b + eEnqueue;
            Path3Cells[1] = b + eQword;
            Path3Cells[2] = b + eDrain;
            Path3Cells[3] = b + eFinish;
            Path3Cells[4] = b + eCanAccept;
            Path3Cells[5] = b + eDrainBudget;
            Path3Cells[6] = b + eCommit;
            Path3Cells[7] = b + ePath2Write;
            Path3Cells[8] = b + eAdmission;
            Path3Cells[9] = b + ePath2Raw;
            Path3Cells[10] = b + ePath1Raw;
            Path3Cells[11] = b + eFifoQword;
            Path3Cells[12] = b + eSettle;
        }

        // `head` = where PATH3's head qword is, RAX the run from there, at most what it holds: a
        // lent piece's own memory, or the ring up to the next one. RCX, RDX, R8, R9 clobbered.
        private static void EmitPath3Head(X64Emitter x, X64Reg head)
        {
            x.Mov64(head, R15, GP3Payload);
            x.Mov32(RDX, R15, GP3Head);
            x.Shl64Imm(RDX, 4);
            x.Add64RegReg(head, RDX);
            int top = x.Position;
            x.CmpMem32Imm8(R15, GP3LentCount, 0);
            int none = x.JzRel32Placeholder();
            x.Mov32(RDX, R15, GP3LentFirst);
            x.Shl64Imm(RDX, 4);
            x.MovReg64Imm64(R8, (long)Path3Lent);
            x.Add64RegReg(R8, RDX);
            x.Mov32(RDX, R15, GP3Head);
            x.Sub32(RDX, R8, 0);
            int before = x.JlRel32Placeholder();
            x.Mov32(R9, R8, 4);
            x.Sub32RegReg(R9, RDX);
            int inside = x.JgRel32Placeholder();
            x.AddMem32Imm32(R15, GP3LentFirst, 1);
            x.AddMem32Imm32(R15, GP3LentCount, -1);
            x.PatchRel32(x.JmpRel32Placeholder(), top);
            Here(x, inside);
            x.Shl64Imm(RDX, 4);
            x.Mov64(head, R8, 8);
            x.Add64RegReg(head, RDX);
            int limit = x.JmpRel32Placeholder();
            Here(x, before);
            x.Neg32(RDX);
            x.MovReg32Reg32(R9, RDX);
            Here(x, limit);
            x.Cmp32RegReg(RAX, R9);
            int fits = x.JleRel32Placeholder();
            x.MovReg32Reg32(RAX, R9);
            Here(x, none, fits);
        }

        // Path3ActivePacketInProgress: falls through when PATH3 is inside a packet, jumps to
        // `no` otherwise. R15 the state.
        private static void EmitPath3ActivePacket(X64Emitter x, List<int> no)
        {
            x.CmpMem32Imm8(R15, P1.Path3Regs, 0); no.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path3ExpectingTag, 0);
            int active = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3Eop, 0); no.Add(x.JnzRel32Placeholder());
            Here(x, active);
        }
    }
}
