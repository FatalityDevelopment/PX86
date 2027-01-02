using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using Gs = PX86.PS2Emulator.GS.PS2Vulkan;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  The PATH1 publish, emitted: what VU1's XGKICK drain calls for every batch.
    //
    //  It is NativeXgkickPublish -> Gif.XgkickPath1Staged -> DrainOneRun and its run
    //  walkers, instruction for instruction, for the shapes a VU1 packet is made of:
    //  GIFtags (PRE PRIM included), PACKED runs (all-A+D, single-register and batchable
    //  register lists) and REGLIST runs. The GS front end runs on the GPU worker
    //  (PS2Vulkan.FrontQueue): what the walk hands it -- BeginGifTag, PRE PRIM, each run
    //  -- is appended to the front queue as the managed entry points queue it.
    //
    //  Anything else goes back to managed code, unchanged:
    //    - before anything is done (the conditions under which XgkickPath1Staged would
    //      queue the batch, a VU1 worker thread, a disabled path): the whole call is
    //      NativeXgkickPublish's;
    //  At a run boundary (an IMAGE run, an A+D run holding SIGNAL/FINISH/LABEL, a per-
    //  register PACKED run, a GS call off the direct Vulkan path, an IMAGE transfer in
    //  flight, leftovers, other paths queued) the rest is ContinueStagedPath1, emitted: the
    //  drain's step entry for the tag and the runs, the PATH1 ring for what is left, its
    //  tail or the full drain. After the tail, FinishStagedPath1 and EndPath1XgkickTransfer
    //  are emitted too; only the GS's own FinishIrq is a call out.
    //
    //  Stat commits inside the batch are deferred exactly as BeginStatCommitBatch defers
    //  them; the one commit at the end is CommitStat's.
    // ============================================================================
    internal static unsafe partial class GIFx86
    {
        private static class P1
        {
            private static int G(string f) => (int)Marshal.OffsetOf<GifRuntimeState>(f);
            private static int P(int path, string f) => G("Path" + path) + (int)Marshal.OffsetOf<GifPathNative>(f);

            internal static readonly int Ctrl = G(nameof(GifRuntimeState.Ctrl));
            internal static readonly int Mode = G(nameof(GifRuntimeState.Mode));
            internal static readonly int Stat = G(nameof(GifRuntimeState.Stat));
            internal static readonly int Stopped = G(nameof(GifRuntimeState.Stopped));
            internal static readonly int SignalStalled = G(nameof(GifRuntimeState.SignalStalled));
            internal static readonly int Path3MaskedByVif = G(nameof(GifRuntimeState.Path3MaskedByVif));
            internal static readonly int NoRenderSink = G(nameof(GifRuntimeState.NoRenderSink));
            internal static readonly int DisabledPathMask = G(nameof(GifRuntimeState.DisabledPathMask));
            internal static readonly int PendingPath1Publications = G(nameof(GifRuntimeState.PendingPath1Publications));
            internal static readonly int Path1Count = G(nameof(GifRuntimeState.Path1Count));
            internal static readonly int Path2Count = G(nameof(GifRuntimeState.Path2Count));
            internal static readonly int Path3Count = G(nameof(GifRuntimeState.Path3Count));
            internal static readonly int ActivePath = G(nameof(GifRuntimeState.ActivePath));
            internal static readonly int Path3ExpectingTag = G(nameof(GifRuntimeState.Path3ExpectingTag));
            internal static readonly int Path3Eop = G(nameof(GifRuntimeState.Path3Eop));
            internal static readonly int Tag = G(nameof(GifRuntimeState.Tag));
            internal static readonly int Cnt = G(nameof(GifRuntimeState.Cnt));
            internal static readonly int P3cnt = G(nameof(GifRuntimeState.P3cnt));
            internal static readonly int P3tag = G(nameof(GifRuntimeState.P3tag));
            internal static readonly int FifoQwc = G(nameof(GifRuntimeState.FifoQwc));
            internal static readonly int PendingFifoQwc = G(nameof(GifRuntimeState.PendingFifoQwc));
            internal static readonly int Path1Queued = G(nameof(GifRuntimeState.Path1Queued));
            internal static readonly int Path2Queued = G(nameof(GifRuntimeState.Path2Queued));
            internal static readonly int Path3Queued = G(nameof(GifRuntimeState.Path3Queued));
            internal static readonly int StatCommitBatchDepth = G(nameof(GifRuntimeState.StatCommitBatchDepth));
            internal static readonly int StatCommitPending = G(nameof(GifRuntimeState.StatCommitPending));
            internal static readonly int InlineDrainInProgress = G(nameof(GifRuntimeState.InlineDrainInProgress));
            internal static readonly int SignalSchedulerYieldPending = G(nameof(GifRuntimeState.SignalSchedulerYieldPending));
            internal static readonly int PresentMark = G(nameof(GifRuntimeState.PresentMark));
            internal static readonly int Path3FinishAfterDrain = G(nameof(GifRuntimeState.Path3FinishAfterDrain));
            internal static readonly int Vif1ResumePending = G(nameof(GifRuntimeState.Vif1ResumePending));
            internal static readonly int Path1StagedPending = G(nameof(GifRuntimeState.Path1StagedPending));
            internal static readonly int Path3StatusPending = G(nameof(GifRuntimeState.Path3StatusPending));
            internal static readonly int Path3StalledSnapshot = G(nameof(GifRuntimeState.Path3StalledSnapshot));
            internal static readonly int Path1Concurrent = G(nameof(GifRuntimeState.Path1Concurrent));
            internal static readonly int MirrorDirty = G(nameof(GifRuntimeState.MirrorDirty));
            internal static readonly int Vu1State = G(nameof(GifRuntimeState.Vu1State));
            internal static readonly int GsFront = G(nameof(GifRuntimeState.GsFront));
            internal static readonly int ReglistPairs = G(nameof(GifRuntimeState.ReglistPairs));
            internal static readonly int Vif1GifWait = G(nameof(GifRuntimeState.Vif1GifWait));

            // The path the publish is being built for (1: VU1 XGKICK, 2: VIF1 DIRECT), and its
            // parser state; PATH3's register count (Path3ActivePacketInProgress).
            internal static int BuildPath = 1;
            internal static readonly int Path2StagedPending = G(nameof(GifRuntimeState.Path2StagedPending));
            internal static readonly int Path2TransferEndPending = G(nameof(GifRuntimeState.Path2TransferEndPending));
            internal static readonly int Path3DrainWake = G(nameof(GifRuntimeState.Path3DrainWake));
            internal static readonly int RetiredTotal = G(nameof(GifRuntimeState.RetiredTotal));
            internal static int PathCount => BuildPath == 1 ? Path1Count : BuildPath == 2 ? Path2Count : Path3Count;
            internal static int PathQueued => BuildPath == 1 ? Path1Queued : BuildPath == 2 ? Path2Queued : Path3Queued;
            internal static int PathStagedPending => BuildPath == 1 ? Path1StagedPending :
                BuildPath == 2 ? Path2StagedPending : throw new InvalidOperationException("PATH3 has no staged input");
            // PATH3's ExpectingTag/Eop live in GifRuntimeState (GifPathState.BindFlags).
            internal static int ExpectingTag => BuildPath == 3 ? Path3ExpectingTag : P(BuildPath, nameof(GifPathNative.ExpectingTag));
            internal static int Nloop => P(BuildPath, nameof(GifPathNative.Nloop));
            internal static int Regs => P(BuildPath, nameof(GifPathNative.Regs));
            internal static int Format => P(BuildPath, nameof(GifPathNative.Format));
            internal static int Eop => BuildPath == 3 ? Path3Eop : P(BuildPath, nameof(GifPathNative.Eop));
            internal static int RegIndex => P(BuildPath, nameof(GifPathNative.RegIndex));
            internal static int RegsConsumedInLoop => P(BuildPath, nameof(GifPathNative.RegsConsumedInLoop));
            internal static int SingleReg => P(BuildPath, nameof(GifPathNative.SingleReg));
            internal static int RegList => P(BuildPath, nameof(GifPathNative.RegList));
            internal static int DecodeKeyRegList => P(BuildPath, nameof(GifPathNative.DecodeKeyRegList));
            internal static int DecodeKeyRegsFormat => P(BuildPath, nameof(GifPathNative.DecodeKeyRegsFormat));
            internal static int DecodeKeyValid => P(BuildPath, nameof(GifPathNative.DecodeKeyValid));
            internal static int BatchablePackedPattern => P(BuildPath, nameof(GifPathNative.BatchablePackedPattern));
            internal static int AllAdPattern => P(BuildPath, nameof(GifPathNative.AllAdPattern));
            internal static int DecodedRegs => P(BuildPath, nameof(GifPathNative.DecodedRegs));
            internal static readonly int Path3Regs = P(3, nameof(GifPathNative.Regs));

            // PS2Vulkan.GsFrontState.
            private static int F(string f) => (int)Marshal.OffsetOf<Gs.GsFrontState>(f);
            internal static readonly int FNoRender = F(nameof(Gs.GsFrontState.NoRender));
            internal static readonly int FVkEnabled = F(nameof(Gs.GsFrontState.VkEnabled));
            internal static readonly int FHasRenderer = F(nameof(Gs.GsFrontState.HasRenderer));
            internal static readonly int FRasterize = F(nameof(Gs.GsFrontState.RasterizeCurrentFrame));
            internal static readonly int FDebugLight = F(nameof(Gs.GsFrontState.DebugGraphicsLightMode));
            internal static readonly int FDebugSkip = F(nameof(Gs.GsFrontState.DebugSkipPrimitiveRasterization));
            internal static readonly int FDebugRender = F(nameof(Gs.GsFrontState.DebugRenderCurrentFrame));
            internal static readonly int FGsFinishPending = F(nameof(Gs.GsFrontState.GsFinishPending));

            // GsPackedRun, the vertex registers and the frame context (the kernel's own table).

            // VU1.RuntimeState.
            private static int V(string f) => (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VU1.RuntimeState>(f);
            internal static readonly int VEndPacket = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickEndPacket));
            internal static readonly int VQwordsRemaining = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickQwordsRemaining));
            internal static readonly int VTransferable = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickTransferable));
            internal static readonly int VEnabled = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickEnabled));
            internal static readonly int VCountPending = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickCountPending));
            internal static readonly int VAdmissionOpen = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickAdmissionOpen));
            internal static readonly int VAdmissionAllowed = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickAdmissionAllowed));
            internal static readonly int VMergeMode = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickMergeMode));
            internal static readonly int VPublishTaken = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickPublishTaken));
            internal static readonly int VMergeQwords = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickMergeQwords));
            internal static readonly int VMergeEop = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickMergeEop));
            internal static readonly int VMergeLast = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickMergeLast));
        }

        // GIF_REG_A_D / NOP, the A+D barriers SIGNAL/FINISH/LABEL (0x60-0x62), and the
        // register descriptors BatchablePackedPattern accepts: 0-5, A, C, D, F.
        private const int RegAd = 0xE, RegNop = 0xF;
        private const int BatchableRegMask = 0xB43F;

        // Register use, for the whole routine and both subroutines:
        //   R15 GifRuntimeState*   R14 GsFrontState*   R13 the batch   R12D its qwords
        //   EBX consumed           ESI 1 processed | 2 ends the transfer
        //   RDI VU1.RuntimeState*  EBP the current run's qwords
        // The subroutines use only the volatile registers.
        // The GIF the publish works on. The entry points are built once per process and
        // a boot builds a new Gif, so the routine reads its state through this slot
        // rather than having the first one's address baked in. Gif's constructor sets it.
        // Read at every publish: a cache line of its own.
        internal static readonly ulong* CurrentState = AllocSlot();
        private static ulong* AllocSlot()
        {
            ulong* slot = (ulong*)NativeMemory.AlignedAlloc(64, 64);
            new Span<ulong>(slot, 8).Clear();
            return slot;
        }
        // The emitted PATH2 publish, for VIF1's emitted walk (0 until built).
        internal static readonly ulong* Path2PublishCell = (ulong*)NativeMemory.AllocZeroed(8);
        private static void* _publish;
        private static void* _publish2;

        // Section starts, for the profiler's region labels.
        private static readonly List<(string Name, int Offset)> marks = new();
        private static void Mark(X64Emitter x, string name) => marks.Add((name, x.Position));

        internal static void* BuildPath1Publish() => BuildPathPublish(1);

        // The emitted publish for PATH1 (VU1's XGKICK batches, XgkickPath1Staged) or PATH2
        // (VIF1 DIRECT/DIRECTHL bursts, Gif.Path2Staged): the same tag step and run walkers
        // over the path's own parser state. PATH2 is called with RCX qwords, RDX the words in
        // EE memory, R8D DIRECTHL; it returns 1 having taken the burst (and run its drain
        // tail), or 0 having touched nothing.
        internal static void* BuildPathPublish(int path)
        {
            P1.BuildPath = path;
            gateHeld = true;
            try { return BuildPathPublishCore(path); }
            finally { P1.BuildPath = 1; gateHeld = false; }
        }

        // While the publish is built: EmitGate tests the answer its frame worked out once (ESI
        // GateOpen), as nothing inside the call changes what the gate reads.
        [ThreadStatic] private static bool gateHeld;
        private const int GateOpen = 0x10;

        private static void* BuildPathPublishCore(int path)
        {
            var x = new X64Emitter();
            marks.Clear();
            pendingTagFlushCalls = new List<int>();
            BeginFrontRoutines();
            var toManaged = new List<int>();
            var toHandover = new List<int>();
            Mark(x, "precheck");

            long managedPublish = (long)(delegate* unmanaged[Cdecl]<int, ulong*, void>)&PX86.PS2Emulator.VU.VU1.VU1_JITx86.NativeXgkickPublish;

            // ---- before anything is touched: what XgkickPath1Staged would queue, and
            // what only managed code can do, is NativeXgkickPublish's whole call. RCX and
            // RDX are still the arguments, so it is a tail jump. ----
            x.MovReg64Imm64(R11, (long)CurrentState);
            x.Mov64(R11, R11, 0);
            x.Test64RegReg(R11, R11); toManaged.Add(x.JzRel32Placeholder());
            x.CmpMem64Imm8(R11, P1.GsFront, 0); toManaged.Add(x.JeRel32Placeholder());
            if (path == 1)
            {
                x.CmpMem64Imm8(R11, P1.Vu1State, 0); toManaged.Add(x.JeRel32Placeholder());
            }
            x.CmpMem64Imm8(R11, P1.ReglistPairs, 0); toManaged.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RCX, 0); toManaged.Add(x.JleRel32Placeholder());
            x.Cmp32Imm(RCX, 2048); toManaged.Add(x.JgRel32Placeholder());
            x.TestMem32Imm32(R11, P1.DisabledPathMask, 1 << path); toManaged.Add(x.JnzRel32Placeholder());
            x.CmpMem64Imm8(R11, P1.PresentMark, 0); toManaged.Add(x.JgeRel32Placeholder());
            // All of these clear. (Path2Staged's own: nothing queued on any path.)
            x.Mov32(RAX, R11, P1.Path1Concurrent);
            x.Or32(RAX, R11, P1.NoRenderSink);
            x.Or32(RAX, R11, P1.InlineDrainInProgress);
            x.Or32(RAX, R11, P1.Stopped);
            x.Or32(RAX, R11, P1.SignalSchedulerYieldPending);
            x.Or32(RAX, R11, P1.Path1Count);
            x.Or32(RAX, R11, P1.StatCommitBatchDepth);
            if (path == 2)
            {
                x.Or32(RAX, R11, P1.Path2Count);
                x.Or32(RAX, R11, P1.Path3Count);
            }
            toManaged.Add(x.JnzRel32Placeholder());
            // The GIF idle or this path's: ActivePath 0 or `path`.
            if (path == 1)
            {
                x.CmpMem32Imm8(R11, P1.ActivePath, 1); toManaged.Add(x.JaRel32Placeholder());
            }
            else
            {
                x.TestMem32Imm32(R11, P1.ActivePath, ~2); toManaged.Add(x.JnzRel32Placeholder());
            }
            // Nothing is queued before the worker consumes the front queue.
            x.MovReg64Imm64(RAX, (long)Gs.FrontQueueLive);
            x.CmpMem32Imm8(RAX, 0, 0); toManaged.Add(x.JeRel32Placeholder());

            // ---- frame ----
            Mark(x, "frame");
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.SubRspImm32(40);
            x.MovReg64Reg64(R15, R11);
            x.MovReg32Reg32(R12, RCX);
            x.MovReg64Reg64(R13, RDX);
            x.Mov64(R14, R15, P1.GsFront);
            x.Mov64(RDI, R15, P1.Vu1State);
            x.Xor32RegReg(RBX, RBX);
            x.Xor32RegReg(RSI, RSI);
            {
                var shut = new List<int>();
                EmitGateTests(x, shut);
                x.Or32Imm(RSI, GateOpen);
                foreach (int j in shut) x.PatchRel32(j, x.Position);
            }
            if (path == 2)
            {
                // DIRECTHL, kept for the hand-over: ESI bit 8.
                x.Cmp32Imm(R8, 0);
                int notHl = x.JzRel32Placeholder();
                x.Or32Imm(RSI, 0x100);
                x.PatchRel32(notHl, x.Position);
            }

            // A merged batch whose first packet would not stay native takes nothing (nothing is
            // touched yet): the drain publishes it packet by packet as before.
            if (path == 1)
            {
                var refuse = new List<int>();
                x.CmpMem32Imm8(RDI, P1.VMergeMode, 0);
                int notMerged = x.JzRel32Placeholder();
                x.MovReg64Reg64(RDX, R13);
                EmitNativePacketCheck(x, refuse);
                int accepted = x.JmpRel32Placeholder();
                foreach (int j in refuse) x.PatchRel32(j, x.Position);
                x.MovMem32Imm32(RDI, P1.VPublishTaken, 0);
                x.AddRspImm32(40);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
                x.Ret();
                x.PatchRel32(accepted, x.Position);
                x.PatchRel32(notMerged, x.Position);
                // MergeMode 2: the batch's last packet is the transfer's EOP packet. The walk
                // takes the packets before it first (R12 short of it); the EOP packet is then
                // taken as its own final publication would take it (below, after the walk).
                x.CmpMem32Imm8(RDI, P1.VMergeMode, 2);
                int notFinalBatch = x.JnzRel32Placeholder();
                x.Sub32(R12, RDI, P1.VMergeEop);
                x.PatchRel32(notFinalBatch, x.Position);
            }

            // ---- NativeXgkickPublish: the final publication tells the GIF the XGKICK has ended ----
            if (path == 1)
            {
                x.CmpMem32Imm8(RDI, P1.VEndPacket, 0);
                int notEnd = x.JzRel32Placeholder();
                x.Mov32(RAX, RDI, P1.VQwordsRemaining);
                x.Cmp32(RAX, RDI, P1.VTransferable);
                int notEnd2 = x.JnzRel32Placeholder();
                x.Or32Imm(RSI, 2);
                x.MovMem32Imm32(RDI, P1.VEnabled, 0);
                x.PatchRel32(notEnd, x.Position);
                x.PatchRel32(notEnd2, x.Position);
            }

            // ---- XgkickPath1Staged's prologue ----
            // (PATH1's inline-drain and stat-batch marks matter only to what it hands over to:
            // set there.)
            if (path == 2)
            {
                x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 1);
                x.MovMem32Imm32(R15, P1.StatCommitBatchDepth, 1);
            }
            x.MovMem32Imm32(R15, P1.PathQueued, 1);

            // Subroutine entry points, emitted after the body.
            var callRunFront = new List<int>();
            var callTag = new List<int>();
            var callRaw = new List<int>();

            // ---- a merged batch: the packets before its last go to the worker whole ----
            // Every packet of a merged batch is a native PACKED one (the drain deferred only
            // those, and nothing ran between), and the walk takes them all where the GIF is at a
            // tag boundary, its FIFO count is one the tag steps leave as it is, and each later
            // packet goes on as its own publication would (the stops below, which none of them
            // changes). What the walk would leave behind after the packets before the last is
            // then rewritten by the last one's tag and run, except the path's ownership and the
            // processed flag, set here; their GS side -- each tag's BeginGifTag, PRE PRIM and
            // PACKED run, the tag pending from before first -- is one PackedTags record the
            // worker runs packet by packet. The last packet is walked as before -- or, in a final
            // batch (MergeMode 2), every packet before the EOP packet goes in the record: the
            // walk is then always extended to the EOP packet (the extension's refusals are among
            // the stops), whose tag and run rewrite what the others would have left.
            int rawToWalk = -1;
            if (path == 1)
            {
                Mark(x, "raw batch");
                var noRaw = new List<int>();
                x.CmpMem32Imm8(RDI, P1.VMergeMode, 0); noRaw.Add(x.JzRel32Placeholder());
                x.Mov32(RBP, RDI, P1.VMergeLast);
                x.Cmp32RegReg(RBP, R12); noRaw.Add(x.JgeRel32Placeholder());   // the last packet is in the batch
                x.CmpMem32Imm8(RDI, P1.VMergeMode, 2);
                int notFinal = x.JnzRel32Placeholder();
                x.MovReg32Reg32(RBP, R12);                           // R12: the batch short of the EOP packet
                x.PatchRel32(notFinal, x.Position);
                x.Cmp32Imm(RBP, 0); noRaw.Add(x.JleRel32Placeholder());
                // The walk takes the last packet's first qword as a tag (idle or not).
                x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
                int atTag = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Nloop, 0); noRaw.Add(x.JnzRel32Placeholder());
                x.PatchRel32(atTag, x.Position);
                x.Mov32(RAX, R15, P1.FifoQwc);
                x.Cmp32Imm(RAX, 16); noRaw.Add(x.JaeRel32Placeholder());   // 0..15: +1 then -1
                EmitMergeStops(x, noRaw);
                EmitGate(x, noRaw);
                x.MovReg64Reg64(RDX, R13);
                x.MovReg32Reg32(R8, RBP);
                callRaw.Add(x.CallRel32Placeholder());
                x.MovReg32Reg32(RBX, RBP);
                x.Or32Imm(RSI, 1);
                x.MovMem32Imm32(R15, P1.ActivePath, 1);
                rawToWalk = x.JmpRel32Placeholder();
                foreach (int j in noRaw) x.PatchRel32(j, x.Position);
            }

            // ---- the idle tag step ----
            Mark(x, "idle tag");
            var toHandoverTag = new List<int>();
            x.CmpMem32Imm8(R15, P1.ActivePath, 0);
            int notIdle = x.JnzRel32Placeholder();
            EmitTagGate(x, toHandoverTag);
            x.MovReg32Reg32(RAX, R12);
            x.Sub32Imm(RAX, 1);
            x.MovMem32(R15, P1.PathStagedPending, RAX);
            callTag.Add(x.CallRel32Placeholder());
            x.MovReg32Imm32(RBX, 1);
            x.Or32Imm(RSI, 1);
            x.PatchRel32(notIdle, x.Position);

            // ---- the run walk (ContinueStagedPath1 -> DrainOneRun) ----
            var toAfterLoop = new List<int>();
            int walkEntry = x.Position;
            if (rawToWalk >= 0) x.PatchRel32(rawToWalk, walkEntry);
            x.Cmp32RegReg(RBX, R12); toAfterLoop.Add(x.JgeRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)path); toAfterLoop.Add(x.JnzRel32Placeholder());
            // (The GIF neither stopped nor yielding: the precheck's, and nothing here changes it.)
            x.MovReg32Reg32(RAX, R12);
            x.Sub32RegReg(RAX, RBX);
            x.MovMem32(R15, P1.PathStagedPending, RAX);
            int walkOn = x.JmpRel32Placeholder();

            int loopTop = x.Position;
            Mark(x, "walk");
            x.Cmp32RegReg(RBX, R12); toAfterLoop.Add(x.JgeRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)path); toAfterLoop.Add(x.JnzRel32Placeholder());
            x.PatchRel32(walkOn, x.Position);

            // A qword none of the run walkers takes -- the path wants a tag -- goes
            // through WriteFifo128ForPath.
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
            int tagQword = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Nloop, 0);
            int tagQword2 = x.JzRel32Placeholder();
            x.Mov32(RAX, R15, P1.Format);
            x.Cmp32Imm(RAX, 2);
            int imageRun = x.JaeRel32Placeholder();                       // IMAGE: TryDrainImageRun
            x.Cmp32Imm(RAX, 1);
            int reglist = x.JeRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Regs, 1);
            int common = x.JnzRel32Placeholder();

            Mark(x, "single");
            // ---- TryDrainSingleRegPackedRun ----
            // available = min(left, NLOOP)
            x.Mov32(RBP, R15, P1.Nloop);
            x.MovReg32Reg32(RAX, R12);
            x.Sub32RegReg(RAX, RBX);
            x.Cmp32RegReg(RAX, RBP);
            int singleKeep = x.JgeRel32Placeholder();
            x.MovReg32Reg32(RBP, RAX);
            x.PatchRel32(singleKeep, x.Position);
            x.Mov32(RAX, R15, P1.SingleReg);
            x.Cmp32Imm(RAX, RegAd);
            int singleAd = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, RegNop);
            int singleNop = x.JeRel32Placeholder();
            // Any other register: WritePackedRegisterQwords(available, DecodedRegs, 1, 0).
            EmitGate(x, toHandover);
            EmitRunWords(x);
            x.Xor32RegReg(RCX, RCX);
            x.MovReg32Reg32(R8, RBP);
            x.Lea64(R9, R15, P1.DecodedRegs);
            x.MovReg32Imm32(R10, 1);
            x.Xor32RegReg(R11, R11);
            callRunFront.Add(x.CallRel32Placeholder());
            int singleTail = x.JmpRel32Placeholder();
            // A+D: WriteGifAdQwords over the whole run, which holds no barrier register.
            x.PatchRel32(singleAd, x.Position);
            EmitBarrierScan(x, toHandover);
            EmitGate(x, toHandover);
            EmitAdRun(x, callRunFront);
            int singleTail2 = x.JmpRel32Placeholder();
            // NOP: the per-qword walk (WriteQword128 -> ConsumePackedQword) writes no register,
            // only counts the loops down; its FIFO count goes up and back down each qword,
            // except that at capacity the first qword's increment is refused and its decrement
            // is not. Its per-qword stat commits are the batch's one commit.
            x.PatchRel32(singleNop, x.Position);
            x.CmpMem32Imm8(R15, P1.FifoQwc, 16);                          // FIFO_QWC_CAPACITY
            int nopFifoBelow = x.JlRel32Placeholder();
            x.Mov32(RAX, R15, P1.FifoQwc);
            x.Sub32Imm(RAX, 1);
            x.MovMem32(R15, P1.FifoQwc, RAX);
            x.PatchRel32(nopFifoBelow, x.Position);
            x.PatchRel32(singleTail, x.Position);
            x.PatchRel32(singleTail2, x.Position);
            x.Mov32(RAX, R15, P1.Nloop);
            x.Sub32RegReg(RAX, RBP);
            x.MovMem32(R15, P1.Nloop, RAX);
            int payloadTaken = x.JzRel32Placeholder();
            int toRunTail = x.JmpRel32Placeholder();

            // ---- TryDrainCommonPackedRun ----
            x.PatchRel32(common, x.Position);
            Mark(x, "common");
            // available = min(left, NLOOP * NREG - RegIndex)
            x.Mov32(RAX, R15, P1.Nloop);
            x.Mov32(RCX, R15, P1.Regs);
            x.Imul32RegReg(RAX, RCX);
            x.Sub32(RAX, R15, P1.RegIndex);
            x.MovReg32Reg32(RBP, R12);
            x.Sub32RegReg(RBP, RBX);
            x.Cmp32RegReg(RBP, RAX);
            int commonKeep = x.JleRel32Placeholder();
            x.MovReg32Reg32(RBP, RAX);
            x.PatchRel32(commonKeep, x.Position);
            x.CmpMem32Imm8(R15, P1.AllAdPattern, 0);
            int notAllAd = x.JzRel32Placeholder();
            EmitBarrierScan(x, toHandover);
            EmitGate(x, toHandover);
            EmitAdRun(x, callRunFront);
            int commonSlots = x.JmpRel32Placeholder();
            x.PatchRel32(notAllAd, x.Position);
            x.CmpMem32Imm8(R15, P1.BatchablePackedPattern, 0);
            int notBatchable = x.JzRel32Placeholder();
            EmitGate(x, toHandover);
            EmitRunWords(x);
            x.Xor32RegReg(RCX, RCX);
            x.MovReg32Reg32(R8, RBP);
            x.Lea64(R9, R15, P1.DecodedRegs);
            x.Mov32(R10, R15, P1.Regs);
            x.Mov32(R11, R15, P1.RegIndex);
            callRunFront.Add(x.CallRel32Placeholder());
            int adPrefixDone = x.JmpRel32Placeholder();

            // ---- a PACKED list of A+D descriptors, then batchable ones ----
            // What the per-qword walker does with it, loop by loop, as the two bulk paths it
            // stands for: the leading A+D qwords through the A+D kernel (WriteGifAdQwords; none
            // SIGNAL/FINISH/LABEL), then the rest of the loop through the PACKED kernel from
            // that register (WritePackedRegisterQwords). Each run starts unprepared, so what an
            // A+D write changed is prepared for before the next vertex. Only the whole of a tag's
            // loops in this batch, from its first register; anything else is the walker's.
            x.PatchRel32(notBatchable, x.Position);
            Mark(x, "ad prefix");
            x.CmpMem32Imm8(R15, P1.RegIndex, 0); toHandover.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R15, P1.Nloop);
            x.Mov32(RCX, R15, P1.Regs);
            x.Imul32RegReg(RAX, RCX);
            x.Cmp32RegReg(RAX, RBP); toHandover.Add(x.JnzRel32Placeholder());
            // EDX = k, the leading A+D descriptors (1 .. NREG-1).
            x.Xor32RegReg(RDX, RDX);
            int kTop = x.Position;
            x.Cmp32RegReg(RDX, RCX); toHandover.Add(x.JgeRel32Placeholder());
            x.Movzx32FromMem8BaseIndexDisp(RAX, R15, RDX, P1.DecodedRegs);
            x.Cmp32Imm(RAX, RegAd);
            int kEnd = x.JnzRel32Placeholder();
            x.Add32Imm(RDX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), kTop);
            x.PatchRel32(kEnd, x.Position);
            x.Test32Imm(RDX, -1); toHandover.Add(x.JzRel32Placeholder());
            // The rest: every one batchable (A+D is not).
            x.MovReg32Reg32(R8, RDX);
            x.MovReg32Reg32(R9, RCX);                         // NREG, kept for below
            int restTop = x.Position;
            x.Cmp32RegReg(R8, R9);
            int restDone = x.JgeRel32Placeholder();
            x.Movzx32FromMem8BaseIndexDisp(RCX, R15, R8, P1.DecodedRegs);
            x.MovReg32Imm32(RAX, BatchableRegMask);
            x.Shr32Cl(RAX);
            x.Test32Imm(RAX, 1); toHandover.Add(x.JzRel32Placeholder());
            x.Add32Imm(R8, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), restTop);
            x.PatchRel32(restDone, x.Position);
            // No barrier among the A+D qwords of any loop.
            x.MovMem32(X64Reg.RSP, 32, RDX);                  // k
            EmitRunWords(x);                                  // RDX = the run's first qword
            x.Mov32(R10, R15, P1.Nloop);
            int scanLoop = x.Position;
            x.Mov32(R8, X64Reg.RSP, 32);
            x.MovReg64Reg64(R11, RDX);
            int scanReg = x.Position;
            EmitBarrierTest(x, R11, toHandover);
            x.Add64Imm(R11, 16);
            x.Sub32Imm(R8, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), scanReg);
            x.MovReg32Reg32(RAX, R9);
            x.Shl32Imm(RAX, 4);
            x.Add64RegReg(RDX, RAX);                          // the next loop's first qword
            x.Sub32Imm(R10, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), scanLoop);
            EmitGate(x, toHandover);
            // [RSP+32] k, [RSP+36] the qword offset into the run.
            x.MovMem32Imm32(X64Reg.RSP, 36, 0);
            int loopTop2 = x.Position;
            // The A+D qwords.
            EmitRunWords(x);
            x.Mov32(RAX, X64Reg.RSP, 36);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RDX, RAX);
            x.MovReg32Imm32(RCX, 1);
            x.Mov32(R8, X64Reg.RSP, 32);
            x.Xor32RegReg(R9, R9);
            x.Xor32RegReg(R10, R10);
            x.Xor32RegReg(R11, R11);
            callRunFront.Add(x.CallRel32Placeholder());
            x.Mov32(RAX, X64Reg.RSP, 32);
            x.Add32MemReg(X64Reg.RSP, 36, RAX);
            // The rest of the loop.
            EmitRunWords(x);
            x.Mov32(RAX, X64Reg.RSP, 36);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RDX, RAX);
            x.Xor32RegReg(RCX, RCX);
            x.Mov32(R8, R15, P1.Regs);
            x.Sub32(R8, X64Reg.RSP, 32);
            x.Lea64(R9, R15, P1.DecodedRegs);
            x.Mov32(R10, R15, P1.Regs);
            x.Mov32(R11, X64Reg.RSP, 32);
            callRunFront.Add(x.CallRel32Placeholder());
            x.Mov32(RAX, R15, P1.Regs);
            x.Sub32(RAX, X64Reg.RSP, 32);
            x.Add32MemReg(X64Reg.RSP, 36, RAX);
            x.Mov32(RAX, X64Reg.RSP, 36);
            x.Cmp32RegReg(RAX, RBP);
            x.PatchRel32(x.JbRel32Placeholder(), loopTop2);
            x.PatchRel32(adPrefixDone, x.Position);
            x.PatchRel32(commonSlots, x.Position);
            // The whole of what the tag had left: NLOOP and the register both come to 0.
            x.Mov32(RAX, R15, P1.Nloop);
            x.Mov32(RCX, R15, P1.Regs);
            x.Imul32RegReg(RAX, RCX);
            x.Sub32(RAX, R15, P1.RegIndex);
            x.Cmp32RegReg(RAX, RBP);
            int part = x.JnzRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            x.MovMem32(R15, P1.Nloop, RAX);
            x.MovMem32(R15, P1.RegIndex, RAX);
            x.MovMem32(R15, P1.RegsConsumedInLoop, RAX);
            int payloadTaken2 = x.JmpRel32Placeholder();
            x.PatchRel32(part, x.Position);
            // slots = RegIndex + available: NLOOP -= slots / NREG, RegIndex = slots % NREG.
            x.Mov32(RAX, R15, P1.RegIndex);
            x.Add32RegReg(RAX, RBP);
            x.Xor32RegReg(RDX, RDX);
            x.Mov32(RCX, R15, P1.Regs);
            x.Div32Reg(RCX);
            x.Mov32(R8, R15, P1.Nloop);
            x.Sub32RegReg(R8, RAX);
            x.MovMem32(R15, P1.Nloop, R8);
            x.MovMem32(R15, P1.RegIndex, RDX);
            x.MovMem32(R15, P1.RegsConsumedInLoop, RDX);
            int toRunTail2 = x.JmpRel32Placeholder();

            // ---- TryDrainImageRun ----
            // available = min(left, NLOOP): WriteGifImageQwords queues them as one Image record
            // (the pending tag first, as FrontReserve queues it), NLOOP -= available, and the
            // run's epilogue completes the payload at NLOOP 0.
            x.PatchRel32(imageRun, x.Position);
            Mark(x, "image");
            EmitGate(x, toHandover);
            x.Mov32(RBP, R15, P1.Nloop);
            x.MovReg32Reg32(RAX, R12);
            x.Sub32RegReg(RAX, RBX);
            x.Cmp32RegReg(RAX, RBP);
            int imageKeep = x.JgeRel32Placeholder();
            x.MovReg32Reg32(RBP, RAX);
            x.PatchRel32(imageKeep, x.Position);
            EmitRunWords(x);
            x.MovReg32Reg32(R8, RBP);
            var callImage = new List<int> { x.CallRel32Placeholder() };
            x.Mov32(RAX, R15, P1.Nloop);
            x.Sub32RegReg(RAX, RBP);
            x.MovMem32(R15, P1.Nloop, RAX);
            int toRunTail3 = x.JmpRel32Placeholder();

            // ---- TryDrainReglistRun ----
            x.PatchRel32(reglist, x.Position);
            Mark(x, "reglist");
            EmitGate(x, toHandover);
            // available = min(left, ReglistPairsPerDrain / 2)
            x.MovReg32Reg32(RBP, R12);
            x.Sub32RegReg(RBP, RBX);
            x.Cmp32Imm(RBP, 128);
            int rlKeep = x.JleRel32Placeholder();
            x.MovReg32Imm32(RBP, 128);
            x.PatchRel32(rlKeep, x.Position);
            // RAX source qword, RDX next pair, ECX RegIndex, R9D NREG, R10D qwords taken.
            EmitRunWords(x);
            x.MovReg64Reg64(RAX, RDX);
            x.Mov64(RDX, R15, P1.ReglistPairs);
            x.Mov32(RCX, R15, P1.RegIndex);
            x.Mov32(R9, R15, P1.Regs);
            x.Xor32RegReg(R10, R10);
            int rlLoop = x.Position;
            x.Cmp32RegReg(R10, RBP);
            int rlBuilt = x.JgeRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Nloop, 0);
            int rlBuilt2 = x.JzRel32Placeholder();
            for (int half = 0; half < 2; half++)
            {
                x.CmpMem32Imm8(R15, P1.Nloop, 0);
                int halfSkip = x.JzRel32Placeholder();
                x.Movzx32FromMem8BaseIndexDisp(R8, R15, RCX, P1.DecodedRegs);
                x.Cmp32Imm(R8, RegNop);
                int noPair = x.JeRel32Placeholder();
                x.MovMem64(RDX, 8, R8);
                x.Mov64(R8, RAX, half * 8);
                x.MovMem64(RDX, 0, R8);
                x.Add64Imm(RDX, 16);
                x.PatchRel32(noPair, x.Position);
                x.Add32Imm(RCX, 1);
                x.Cmp32RegReg(RCX, R9);
                int noWrap = x.JbRel32Placeholder();
                x.Xor32RegReg(RCX, RCX);
                x.AddMem32Imm32(R15, P1.Nloop, -1);
                x.PatchRel32(noWrap, x.Position);
                x.PatchRel32(halfSkip, x.Position);
            }
            x.Add64Imm(RAX, 16);
            x.Add32Imm(R10, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), rlLoop);
            x.PatchRel32(rlBuilt, x.Position);
            x.PatchRel32(rlBuilt2, x.Position);
            x.MovMem32(R15, P1.RegIndex, RCX);
            x.MovMem32(R15, P1.RegsConsumedInLoop, RCX);
            x.MovReg32Reg32(RBP, R10);
            // pairs = (next pair - ReglistPairs) / 16; WriteGifReglistPairs when any.
            x.MovReg64Reg64(R8, RDX);
            x.Sub64(R8, R15, P1.ReglistPairs);
            x.Shr64Imm(R8, 4);
            x.Test64RegReg(R8, R8);
            int noPairs = x.JzRel32Placeholder();
            x.MovReg32Imm32(RCX, 1);
            x.Mov64(RDX, R15, P1.ReglistPairs);
            x.Xor32RegReg(R9, R9);
            x.Xor32RegReg(R10, R10);
            x.Xor32RegReg(R11, R11);
            callRunFront.Add(x.CallRel32Placeholder());
            x.PatchRel32(noPairs, x.Position);

            // ---- a run's epilogue: cnt = NLOOP; the payload complete at NLOOP 0 ----
            x.PatchRel32(toRunTail, x.Position);
            x.PatchRel32(toRunTail2, x.Position);
            x.PatchRel32(toRunTail3, x.Position);
            Mark(x, "run tail");
            x.Mov32(RAX, R15, P1.Nloop);
            x.MovMem32(R15, P1.Cnt, RAX);
            x.Test64RegReg(RAX, RAX);
            int payloadContinues = x.JnzRel32Placeholder();
            x.PatchRel32(payloadTaken, x.Position);
            x.PatchRel32(payloadTaken2, x.Position);
            EmitCompletePath1(x, owner: true);
            x.PatchRel32(payloadContinues, x.Position);
            x.Add32RegReg(RBX, RBP);
            x.Or32Imm(RSI, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            // ---- a tag qword inside the walk ----
            x.PatchRel32(tagQword, x.Position);
            x.PatchRel32(tagQword2, x.Position);
            Mark(x, "tag in walk");
            if (path == 1)
            {
                // A merged batch (VU1's drain deferred whole packets into one publication): at a
                // later packet's tag, go on only where its own publication would have run as this
                // one does -- the GIF wholly open to PATH1 (CanAcceptPath1's whole window), the
                // previous publication's tail doing nothing (no finish, no wake-up, nothing queued),
                // its precheck passing, and this packet staying native (PACKED, every descriptor
                // one the walkers batch, the direct-Vulkan gate). Otherwise the batch ends here:
                // the drain takes the rest back and publishes it as before.
                var stop = new List<int>();
                x.CmpMem32Imm8(RDI, P1.VMergeMode, 0);
                int notMerged = x.JzRel32Placeholder();
                x.Test64RegReg(RBX, RBX);
                int firstPacket = x.JzRel32Placeholder();
                EmitMergeStops(x, stop);
                EmitRunWords(x);                                   // RDX = the tag qword
                EmitNativePacketCheck(x, stop);
                int goOn = x.JmpRel32Placeholder();
                // Stop: the batch is what was walked so far.
                foreach (int j in stop) x.PatchRel32(j, x.Position);
                x.CmpMem32Imm8(RDI, P1.VMergeMode, 3);
                int notEopStop = x.JnzRel32Placeholder();
                x.And32Imm(RSI, ~2);
                x.MovMem32Imm32(RDI, P1.VEnabled, 1);
                x.MovMem32Imm32(RDI, P1.VMergeMode, 4);
                x.PatchRel32(notEopStop, x.Position);
                x.MovMem32(RDI, P1.VPublishTaken, RBX);
                x.MovReg32Reg32(R12, RBX);
                toAfterLoop.Add(x.JmpRel32Placeholder());
                x.PatchRel32(goOn, x.Position);
                x.PatchRel32(notMerged, x.Position);
                x.PatchRel32(firstPacket, x.Position);
            }
            EmitTagGate(x, toHandover);
            callTag.Add(x.CallRel32Placeholder());
            x.Add32Imm(RBX, 1);
            x.Or32Imm(RSI, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            if (path == 1)
            {
                Mark(x, "tail");
                // ---- after the walk ----
                foreach (int j in toAfterLoop) x.PatchRel32(j, x.Position);
                {
                    // A final merged batch (MergeMode 2) whose packets before the EOP packet were
                    // all walked here, unstopped: the EOP packet goes on as its own final
                    // publication would -- marked the transfer's end (as NativeXgkickPublish's
                    // prologue marks it) where that publication's precheck would pass; else it
                    // is given back (PublishTaken short of it) and published alone.
                    var noExtend = new List<int>();
                    x.CmpMem32Imm8(RDI, P1.VMergeMode, 2); noExtend.Add(x.JnzRel32Placeholder());
                    x.Cmp32RegReg(RBX, R12); noExtend.Add(x.JnzRel32Placeholder());
                    x.Mov32(RAX, RDI, P1.VPublishTaken);
                    x.Cmp32(RAX, RDI, P1.VMergeQwords); noExtend.Add(x.JnzRel32Placeholder());
                    var refuseEop = new List<int>();
                    x.CmpMem32Imm8(R15, P1.ActivePath, 1); refuseEop.Add(x.JaRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.Stopped, 0); refuseEop.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); refuseEop.Add(x.JnzRel32Placeholder());
                    x.Add32(R12, RDI, P1.VMergeEop);
                    x.MovMem32Imm32(RDI, P1.VMergeMode, 3);
                    x.Or32Imm(RSI, 2);
                    x.MovMem32Imm32(RDI, P1.VEnabled, 0);
                    x.PatchRel32(x.JmpRel32Placeholder(), walkEntry);
                    foreach (int j in refuseEop) x.PatchRel32(j, x.Position);
                    x.MovMem32(RDI, P1.VPublishTaken, R12);
                    x.MovMem32Imm32(RDI, P1.VMergeMode, 4);
                    foreach (int j in noExtend) x.PatchRel32(j, x.Position);
                }
                // Leftovers (a packet ended inside the batch) go to the ring: managed.
                x.Cmp32RegReg(RBX, R12); toHandover.Add(x.JlRel32Placeholder());
                x.MovMem32Imm32(R15, P1.Path1StagedPending, 0);
                x.Mov32(RAX, R15, P1.Path1Count);
                x.Or32(RAX, R15, P1.Path2Count);
                x.Or32(RAX, R15, P1.Path3Count); toHandover.Add(x.JnzRel32Placeholder());

                // ---- FinishStagedPath1, TryFinishEndedPath1Xgkick, EndPath1XgkickTransfer ----
                // (R15 the GIF, R14 the GS front, RDI VU1's state, RSI the flags: 1 processed,
                // 2 the transfer ends, 4 the tag step pending.)
                void ResumeVif1IfParked()
                {
                    x.Mov64(RAX, R15, P1.Vif1GifWait);
                    x.Test64RegReg(RAX, RAX);
                    int unknown = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(RAX, 0, 0);
                    int notParked = x.JzRel32Placeholder();
                    x.MovReg32Imm32(RCX, 1);
                    x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
                    x.CallReg(RAX);
                    x.PatchRel32(unknown, x.Position);
                    x.PatchRel32(notParked, x.Position);
                }
                void FinishStagedPath1()
                {
                    x.CmpMem32Imm8(R15, P1.Path3FinishAfterDrain, 0);
                    int noP3 = x.JzRel32Placeholder();
                    x.MovMem32Imm32(R15, P1.Path3FinishAfterDrain, 0);
                    int callIrq = x.JmpRel32Placeholder();
                    x.PatchRel32(noP3, x.Position);
                    x.Test32Imm(RSI, 1);
                    int noIrq = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(R14, P1.FGsFinishPending, 0);
                    int noIrq2 = x.JzRel32Placeholder();
                    x.PatchRel32(callIrq, x.Position);
                    x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<void>)&GsFinishIrq);
                    x.CallReg(RAX);
                    x.PatchRel32(noIrq, x.Position);
                    x.PatchRel32(noIrq2, x.Position);
                    x.CmpMem32Imm8(R15, P1.Vif1ResumePending, 0);
                    int noWake = x.JzRel32Placeholder();
                    x.MovMem32Imm32(R15, P1.Vif1ResumePending, 0);
                    ResumeVif1IfParked();
                    x.PatchRel32(noWake, x.Position);
                }
                // Jumps to `taken` when it settled PATH1 (returned true), else falls through.
                void TryFinishEndedPath1(List<int> taken)
                {
                    var no = new List<int>();
                    x.CmpMem32Imm8(R15, P1.ActivePath, 1); no.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.SignalStalled, 0); no.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.Path1StagedPending, 0); no.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.Path1Count, 0); no.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.PendingPath1Publications, 0); no.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(RDI, P1.VEnabled, 0); no.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
                    int trunc = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(R15, P1.Nloop, 0);
                    int trunc2 = x.JnzRel32Placeholder();
                    x.CmpMem32Imm8(R15, P1.Eop, 0);
                    int trunc3 = x.JzRel32Placeholder();
                    EmitClearActivePath1(x);                                 // ClearActivePathIfComplete(1)
                    taken.Add(x.JmpRel32Placeholder());
                    x.PatchRel32(trunc, x.Position);
                    x.PatchRel32(trunc2, x.Position);
                    x.PatchRel32(trunc3, x.Position);
                    // The producer ended with no input left: the parser's unfinished tail goes.
                    x.MovMem32Imm32(R15, P1.DecodeKeyValid, 0);
                    x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
                    x.MovMem32Imm32(R15, P1.Nloop, 0);
                    x.MovMem32Imm32(R15, P1.Regs, 0);
                    x.MovMem32Imm32(R15, P1.Format, 0);
                    x.MovMem32Imm32(R15, P1.Eop, 0);
                    x.MovMem64Imm32(R15, P1.RegList, 0);
                    x.MovMem32Imm32(R15, P1.RegIndex, 0);
                    x.MovMem32Imm32(R15, P1.RegsConsumedInLoop, 0);
                    x.MovMem32Imm32(R15, P1.SingleReg, 0);
                    x.MovMem32Imm32(R15, P1.BatchablePackedPattern, 0);
                    x.MovMem32Imm32(R15, P1.AllAdPattern, 0);
                    x.MovMem32Imm32(R15, P1.Cnt, 0);
                    x.MovMem32Imm32(R15, P1.ActivePath, 0);
                    x.MovMem32Imm32(R15, P1.Path1Queued, 0);
                    x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
                    EmitQueuedFlag(x, P1.Path1Count, P1.Path1Queued);
                    EmitQueuedFlag(x, P1.Path2Count, P1.Path2Queued);
                    EmitQueuedFlag(x, P1.Path3Count, P1.Path3Queued);
                    EmitCommitStatMaybeBatched(x);
                    taken.Add(x.JmpRel32Placeholder());
                    foreach (int j in no) x.PatchRel32(j, x.Position);
                }
                void EndPath1XgkickTransfer()
                {
                    var settled = new List<int>();
                    TryFinishEndedPath1(settled);
                    int notSettled = x.JmpRel32Placeholder();
                    foreach (int j in settled) x.PatchRel32(j, x.Position);
                    ResumeVif1IfParked();
                    x.PatchRel32(notSettled, x.Position);
                }
                // The XGKICK shim's tail around either: XgkickCountPending cleared, the end of
                // the transfer when this batch is its last.
                void XgkickTail()
                {
                    x.MovMem32Imm32(RDI, P1.VCountPending, 0);
                    x.Test32Imm(RSI, 2);
                    int notEnd = x.JzRel32Placeholder();
                    EndPath1XgkickTransfer();
                    x.PatchRel32(notEnd, x.Position);
                }

                // ---- the tail, nothing else queued ----
                // UpdateQueuedFlagsAndFifo, first: nothing is queued on any path, and nothing
                // below reads the flags before the commit (what it writes to PATH1's is 0 too).
                x.Xor32RegReg(RAX, RAX);
                x.MovMem32(R15, P1.Path1Queued, RAX);
                x.MovMem32(R15, P1.Path2Queued, RAX);
                x.MovMem32(R15, P1.Path3Queued, RAX);
                // activePath == 1 && !XgkickActive: TryFinishEndedPath1Xgkick.
                x.CmpMem32Imm8(R15, P1.ActivePath, 1);
                int notOwner = x.JnzRel32Placeholder();
                var skipFinish = new List<int>();
                x.CmpMem32Imm8(RDI, P1.VEnabled, 0); skipFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.SignalStalled, 0); skipFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.PendingPath1Publications, 0); skipFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
                int truncated = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Nloop, 0);
                int truncated2 = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Eop, 0);
                int truncated3 = x.JzRel32Placeholder();
                EmitClearActivePath1(x);
                skipFinish.Add(x.JmpRel32Placeholder());
                // The producer ended with no input left: the parser's unfinished tail is dropped.
                x.PatchRel32(truncated, x.Position);
                x.PatchRel32(truncated2, x.Position);
                x.PatchRel32(truncated3, x.Position);
                x.MovMem32Imm32(R15, P1.DecodeKeyValid, 0);
                x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
                x.MovMem32Imm32(R15, P1.Nloop, 0);
                x.MovMem32Imm32(R15, P1.Regs, 0);
                x.MovMem32Imm32(R15, P1.Format, 0);
                x.MovMem32Imm32(R15, P1.Eop, 0);
                x.MovMem64Imm32(R15, P1.RegList, 0);
                x.MovMem32Imm32(R15, P1.RegIndex, 0);
                x.MovMem32Imm32(R15, P1.RegsConsumedInLoop, 0);
                x.MovMem32Imm32(R15, P1.SingleReg, 0);
                x.MovMem32Imm32(R15, P1.BatchablePackedPattern, 0);
                x.MovMem32Imm32(R15, P1.AllAdPattern, 0);
                x.MovMem32Imm32(R15, P1.Cnt, 0);
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
                x.MovMem32Imm32(R15, P1.Path1Queued, 0);
                x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
                foreach (int j in skipFinish) x.PatchRel32(j, x.Position);

                // A finished packet releases the GIF.
                x.CmpMem32Imm8(R15, P1.ActivePath, 1);
                int noRelease = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Nloop, 0);
                int noRelease2 = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Eop, 0);
                int noRelease3 = x.JzRel32Placeholder();
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
                x.PatchRel32(noRelease, x.Position);
                x.PatchRel32(noRelease2, x.Position);
                x.PatchRel32(noRelease3, x.Position);
                x.PatchRel32(notOwner, x.Position);

                Mark(x, "commit");
                // EndStatCommitBatch: the deferred commit.
                x.MovMem32Imm32(R15, P1.StatCommitPending, 0);
                EmitCommitStatEmptied(x);

                Mark(x, "finish");
                // The wake-ups and the end of the transfer, when there is one to do.
                var callFinish = new List<int>();
                x.CmpMem32Imm8(R15, P1.Path3FinishAfterDrain, 0); callFinish.Add(x.JnzRel32Placeholder());
                x.Test32Imm(RSI, 1);
                int notProcessed = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R14, P1.FGsFinishPending, 0); callFinish.Add(x.JnzRel32Placeholder());
                x.PatchRel32(notProcessed, x.Position);
                // FinishStagedPath1's VIF1 wake: with VIF1 not parked on the GIF it only clears
                // the request, which is done here. Parked (or VIF1 unknown): managed.
                x.CmpMem32Imm8(R15, P1.Vif1ResumePending, 0);
                int noWake = x.JzRel32Placeholder();
                x.Mov64(RAX, R15, P1.Vif1GifWait);
                x.Test64RegReg(RAX, RAX); callFinish.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(RAX, 0, 0); callFinish.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(R15, P1.Vif1ResumePending, 0);
                x.PatchRel32(noWake, x.Position);
                var noFinish = new List<int>();
                x.Test32Imm(RSI, 2); noFinish.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.ActivePath, 1); noFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.SignalStalled, 0); noFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Path1StagedPending, 0); noFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Path1Count, 0); noFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.PendingPath1Publications, 0); noFinish.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(RDI, P1.VEnabled, 0); noFinish.Add(x.JnzRel32Placeholder());
                foreach (int j in callFinish) x.PatchRel32(j, x.Position);
                FinishStagedPath1();
                XgkickTail();
                int toEpilogue = x.JmpRel32Placeholder();
                foreach (int j in noFinish) x.PatchRel32(j, x.Position);
                x.MovMem32Imm32(RDI, P1.VCountPending, 0);
                var toEpilogues = new List<int> { toEpilogue };
                toEpilogues.Add(x.JmpRel32Placeholder());

                Mark(x, "handover");
                // ---- hand the rest to ContinueStagedPath1 ----
                foreach (int j in toHandoverTag) x.PatchRel32(j, x.Position);
                x.Or32Imm(RSI, 4);
                foreach (int j in toHandover) x.PatchRel32(j, x.Position);
                x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 1);
                x.MovMem32Imm32(R15, P1.StatCommitBatchDepth, 1);
                {
                    x.CmpMem32Imm8(RDI, P1.VMergeMode, 2);
                    int before = x.JeRel32Placeholder();
                    x.CmpMem32Imm8(RDI, P1.VMergeMode, 4);
                    int notShort = x.JnzRel32Placeholder();
                    x.PatchRel32(before, x.Position);
                    x.MovMem32(RDI, P1.VPublishTaken, R12);
                    x.PatchRel32(notShort, x.Position);
                }
                // ContinueStagedPath1: an idle GIF takes the tag first; PATH1 owning it walks a
                // run; the rest waits in the ring. Nothing else queued: the ring drain's tail for
                // an emptied PATH1; else the full drain arbitrates the rest.
                {
                    x.Test32Imm(RSI, 4);
                    int noTag = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(R15, P1.ActivePath, 0);
                    int noTag2 = x.JnzRel32Placeholder();
                    x.MovReg32Reg32(RAX, R12);
                    x.Sub32Imm(RAX, 1);
                    x.MovMem32(R15, P1.Path1StagedPending, RAX);
                    x.MovReg32Imm32(RCX, 1);
                    x.MovReg64Reg64(RDX, R13);
                    x.MovReg32Imm32(R8, 1);
                    x.MovReg32Imm32(R9, 1);                                  // WriteFifo128ForPath
                    x.MovReg64Imm64(RAX, (long)StepCell);
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.MovReg32Imm32(RBX, 1);
                    x.Or32Imm(RSI, 1);
                    x.PatchRel32(noTag, x.Position);
                    x.PatchRel32(noTag2, x.Position);
                    var noRun = new List<int>();
                    x.Cmp32RegReg(RBX, R12); noRun.Add(x.JgeRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.ActivePath, 1); noRun.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.Stopped, 0); noRun.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); noRun.Add(x.JnzRel32Placeholder());
                    x.MovReg32Reg32(R8, R12);
                    x.Sub32RegReg(R8, RBX);
                    x.MovMem32(R15, P1.Path1StagedPending, R8);
                    x.MovReg32Reg32(RDX, RBX);
                    x.Shl64Imm(RDX, 4);
                    x.Add64RegReg(RDX, R13);
                    x.MovReg32Imm32(RCX, 1);
                    x.Xor32RegReg(R9, R9);                                   // DrainOneRun
                    x.MovReg64Imm64(RAX, (long)StepCell);
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.Test32RegReg(RAX, RAX); noRun.Add(x.JzRel32Placeholder());
                    x.Add32RegReg(RBX, RAX);
                    x.Or32Imm(RSI, 1);
                    foreach (int j in noRun) x.PatchRel32(j, x.Position);
                    x.MovMem32Imm32(R15, P1.Path1StagedPending, 0);
                    x.Cmp32RegReg(RBX, R12);
                    int noLeft = x.JgeRel32Placeholder();
                    x.MovReg32Reg32(RDX, R12);
                    x.Sub32RegReg(RDX, RBX);
                    x.MovReg32Reg32(RCX, RBX);
                    x.Shl64Imm(RCX, 4);
                    x.Add64RegReg(RCX, R13);
                    x.MovReg64Imm64(RAX, (long)(Path3Cells + 10));          // Path1RawEnqueue
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.PatchRel32(noLeft, x.Position);
                    x.Mov32(RAX, R15, P1.Path1Count);
                    x.Or32(RAX, R15, P1.Path2Count);
                    x.Or32(RAX, R15, P1.Path3Count);
                    int others = x.JnzRel32Placeholder();
                    // Nothing else queued.
                    x.CmpMem32Imm8(R15, P1.ActivePath, 1);
                    int noTry = x.JnzRel32Placeholder();
                    x.CmpMem32Imm8(RDI, P1.VEnabled, 0);
                    int noTry2 = x.JnzRel32Placeholder();
                    var tried = new List<int>();
                    TryFinishEndedPath1(tried);
                    foreach (int j in tried) x.PatchRel32(j, x.Position);
                    x.PatchRel32(noTry, x.Position);
                    x.PatchRel32(noTry2, x.Position);
                    EmitQueuedFlag(x, P1.Path1Count, P1.Path1Queued);
                    EmitQueuedFlag(x, P1.Path2Count, P1.Path2Queued);
                    EmitQueuedFlag(x, P1.Path3Count, P1.Path3Queued);
                    {
                        int savedBuild = P1.BuildPath;
                        var released = new List<int>();
                        for (int p = 1; p <= 3; p++)
                        {
                            P1.BuildPath = p;
                            x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)p);
                            int notThis = x.JnzRel32Placeholder();
                            x.CmpMem32Imm8(R15, P1.Nloop, 0);
                            released.Add(x.JnzRel32Placeholder());
                            x.CmpMem32Imm8(R15, P1.Eop, 0);
                            released.Add(x.JzRel32Placeholder());
                            x.MovMem32Imm32(R15, P1.ActivePath, 0);
                            released.Add(x.JmpRel32Placeholder());
                            x.PatchRel32(notThis, x.Position);
                        }
                        foreach (int j in released) x.PatchRel32(j, x.Position);
                        P1.BuildPath = savedBuild;
                    }
                    EmitCommitStatMaybeBatched(x);
                    EmitEndStatBatch(x);
                    x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 0);
                    FinishStagedPath1();
                    int continued = x.JmpRel32Placeholder();
                    // Other work waits: the full drain arbitrates it.
                    x.PatchRel32(others, x.Position);
                    EmitEndStatBatch(x);
                    x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 0);
                    x.MovReg32Imm32(RCX, int.MaxValue);
                    x.MovReg64Imm64(RAX, (long)(Path3Cells + 5));           // DrainInline
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.Test32Imm(RSI, 1);
                    int noIrq = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(R14, P1.FGsFinishPending, 0);
                    int noIrq2 = x.JzRel32Placeholder();
                    x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<void>)&GsFinishIrq);
                    x.CallReg(RAX);
                    x.PatchRel32(noIrq, x.Position);
                    x.PatchRel32(noIrq2, x.Position);
                    x.PatchRel32(continued, x.Position);
                    XgkickTail();
                }

                foreach (int j in toEpilogues) x.PatchRel32(j, x.Position);
                // The GIF's PATH1 admission as it now stands, for VU1's drain (which cleared its
                // remembered one before calling): open exactly when CanAcceptPath1X86 would return
                // the whole 16-qword window -- no consumer (or PATH1 masked), or nothing pending,
                // owned, or queued. Read after everything this call did, so it is what the drain's
                // own admission call would read next.
                {
                    var open = new List<int>();
                    var closed = new List<int>();
                    // Nothing pending, owned (APATH 2 or 3) or queued: open, whoever consumes.
                    x.Mov32(RAX, R15, P1.Stat);
                    x.And32Imm(RAX, 2 << STAT_APATH_SHIFT);
                    x.Or32(RAX, R15, P1.PendingPath1Publications);
                    x.Or32(RAX, R15, P1.Path1Count);
                    x.Or32(RAX, R15, P1.Path2Count);
                    open.Add(x.JzRel32Placeholder());
                    x.Xor32RegReg(RAX, RAX);
                    x.CmpMem32Imm8(R15, P1.NoRenderSink, 0); open.Add(x.JnzRel32Placeholder());
                    x.Mov32(RCX, R15, P1.DisabledPathMask);
                    x.Test32Imm(RCX, 1 << 1); open.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.PendingPath1Publications, 0); closed.Add(x.JnzRel32Placeholder());
                    x.Mov32(RCX, R15, P1.Stat);
                    x.Shr32Imm(RCX, STAT_APATH_SHIFT);
                    x.And32Imm(RCX, 3);
                    x.Cmp32Imm(RCX, 2); closed.Add(x.JgeRel32Placeholder());
                    x.Mov32(RCX, R15, P1.Path1Count);
                    x.Add32(RCX, R15, P1.Path2Count); closed.Add(x.JnzRel32Placeholder());
                    foreach (int j in open) x.PatchRel32(j, x.Position);
                    x.Mov32(RAX, RDI, P1.VAdmissionAllowed);
                    foreach (int j in closed) x.PatchRel32(j, x.Position);
                    x.MovMem32(RDI, P1.VAdmissionOpen, RAX);
                }
                x.AddRspImm32(40);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
                x.Ret();

            }
            else
            {
                Mark(x, "tail");
                foreach (int j in toAfterLoop) x.PatchRel32(j, x.Position);
                var handover2 = new List<int>();
                // Path2StagedFrom's loop: an idle GIF at a packet boundary with qwords left takes
                // the next tag (the arbitration step, PATH2 the only runnable path) and walks on.
                x.Cmp32RegReg(RBX, R12);
                int allTaken = x.JgeRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Stopped, 0); handover2.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); handover2.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.ActivePath, 0); handover2.Add(x.JnzRel32Placeholder());
                EmitTagGate(x, handover2);
                x.MovReg32Reg32(RAX, R12);
                x.Sub32RegReg(RAX, RBX);
                x.Sub32Imm(RAX, 1);
                x.MovMem32(R15, P1.Path2StagedPending, RAX);
                callTag.Add(x.CallRel32Placeholder());
                x.Add32Imm(RBX, 1);
                x.Or32Imm(RSI, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), walkEntry);
                x.PatchRel32(allTaken, x.Position);
                x.MovMem32Imm32(R15, P1.Path2StagedPending, 0);

                // ---- AdvanceQueuedPathsCore's tail, as Path2StagedFrom runs it ----
                int tailEntry = x.Position;
                EmitQueuedFlag(x, P1.Path1Count, P1.Path1Queued);
                EmitQueuedFlag(x, P1.Path2Count, P1.Path2Queued);
                EmitQueuedFlag(x, P1.Path3Count, P1.Path3Queued);
                // SettleEndedPath2Transfer.
                x.CmpMem32Imm8(R15, P1.Path2TransferEndPending, 0);
                int noSettle = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Path2Count, 0);
                int noSettle2 = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R15, P1.Path2TransferEndPending, 0);
                x.MovMem32Imm32(R15, P1.Path2Queued, 0);
                x.CmpMem32Imm8(R15, P1.ActivePath, 2);
                int noSettle3 = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
                x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
                x.PatchRel32(noSettle, x.Position);
                x.PatchRel32(noSettle2, x.Position);
                x.PatchRel32(noSettle3, x.Position);
                // A finished packet releases the GIF (whichever path owns it).
                {
                    int savedBuild = P1.BuildPath;
                    var released = new List<int>();
                    for (int p = 1; p <= 3; p++)
                    {
                        P1.BuildPath = p;
                        x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)p);
                        int notThis = x.JnzRel32Placeholder();
                        x.CmpMem32Imm8(R15, P1.Nloop, 0);
                        released.Add(x.JnzRel32Placeholder());
                        x.CmpMem32Imm8(R15, P1.Eop, 0);
                        released.Add(x.JzRel32Placeholder());
                        x.MovMem32Imm32(R15, P1.ActivePath, 0);
                        released.Add(x.JmpRel32Placeholder());
                        x.PatchRel32(notThis, x.Position);
                    }
                    foreach (int j in released) x.PatchRel32(j, x.Position);
                    P1.BuildPath = savedBuild;
                }
                Mark(x, "commit");
                x.MovMem32Imm32(R15, P1.StatCommitBatchDepth, 0);
                x.MovMem32Imm32(R15, P1.StatCommitPending, 0);
                EmitCommitStat(x);
                // FinishIrq when it has something to resolve (the GS's own).
                {
                    var finishIrq = new List<int>();
                    x.CmpMem32Imm8(R15, P1.Path3FinishAfterDrain, 0);
                    int noP3Finish = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(R15, P1.Path3Count, 0);
                    int p3Busy = x.JnzRel32Placeholder();
                    x.MovMem32Imm32(R15, P1.Path3FinishAfterDrain, 0);
                    finishIrq.Add(x.JmpRel32Placeholder());
                    x.PatchRel32(noP3Finish, x.Position);
                    x.PatchRel32(p3Busy, x.Position);
                    x.Test32Imm(RSI, 1);
                    int notProcessed = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(R14, P1.FGsFinishPending, 0);
                    int noFinish = x.JzRel32Placeholder();
                    foreach (int j in finishIrq) x.PatchRel32(j, x.Position);
                    x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<void>)&GsFinishIrq);
                    x.CallReg(RAX);
                    x.PatchRel32(notProcessed, x.Position);
                    x.PatchRel32(noFinish, x.Position);
                }
                // Admission credit returned: VIF1 may be parked on the GIF window.
                x.Cmp32Imm(RBX, 0);
                int noneTaken = x.JzRel32Placeholder();
                x.Mov32(RAX, R15, P1.Path1Count);
                x.Add32(RAX, R15, P1.Path2Count);
                x.Cmp32Imm(RAX, 16);
                int windowFull = x.JgeRel32Placeholder();
                x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
                x.PatchRel32(noneTaken, x.Position);
                x.PatchRel32(windowFull, x.Position);
                x.MovReg32Reg32(RAX, RBX);
                x.Mov64(RCX, R15, P1.RetiredTotal);
                x.Add64RegReg(RCX, RAX);
                x.MovMem64(R15, P1.RetiredTotal, RCX);
                x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 0);
                // ResumeDrainedDma: a parked VIF1 (its GIF-wait cell; unknown, there is no VIF1),
                // then a PATH3 DMA held until PATH3 took everything it queued.
                var p2Done = new List<int>();
                {
                    x.CmpMem32Imm8(R15, P1.Vif1ResumePending, 0);
                    int noVif = x.JzRel32Placeholder();
                    x.MovMem32Imm32(R15, P1.Vif1ResumePending, 0);
                    x.Mov64(RAX, R15, P1.Vif1GifWait);
                    x.Test64RegReg(RAX, RAX);
                    int unknown = x.JzRel32Placeholder();
                    x.CmpMem32Imm8(RAX, 0, 0);
                    int notParked = x.JzRel32Placeholder();
                    x.MovReg32Imm32(RCX, 1);
                    x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);
                    x.CallReg(RAX);
                    x.PatchRel32(noVif, x.Position);
                    x.PatchRel32(unknown, x.Position);
                    x.PatchRel32(notParked, x.Position);
                    x.CmpMem32Imm8(R15, P1.Path3DrainWake, 0);
                    p2Done.Add(x.JzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.Path3Count, 0);
                    p2Done.Add(x.JnzRel32Placeholder());
                    x.MovMem32Imm32(R15, P1.Path3DrainWake, 0);
                    x.MovReg32Imm32(RCX, 2);
                    x.MovReg64Imm64(RAX, DmacNative.ResumeEntry);            // Dmac.ResumeGifPath3
                    x.CallReg(RAX);
                    p2Done.Add(x.JmpRel32Placeholder());
                }

                // ---- Path2StagedFrom from a run boundary ----
                // While qwords are left and the GIF neither stopped nor yields: an idle GIF takes
                // the next tag (the arbitration step), PATH2 owning it walks a run; anything else
                // owning it ends the walk. The rest waits in the ring, then the same tail.
                Mark(x, "handover");
                foreach (int j in handover2) x.PatchRel32(j, x.Position);
                foreach (int j in toHandoverTag) x.PatchRel32(j, x.Position);
                foreach (int j in toHandover) x.PatchRel32(j, x.Position);
                {
                    var staged = new List<int>();
                    int stagedLoop = x.Position;
                    x.Cmp32RegReg(RBX, R12);
                    staged.Add(x.JgeRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.Stopped, 0); staged.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); staged.Add(x.JnzRel32Placeholder());
                    x.MovReg32Reg32(RAX, R12);
                    x.Sub32RegReg(RAX, RBX);                                 // qwords left
                    x.MovReg32Reg32(RDX, RBX);
                    x.Shl64Imm(RDX, 4);
                    x.Add64RegReg(RDX, R13);                                 // their words
                    x.CmpMem32Imm8(R15, P1.ActivePath, 0);
                    int owned = x.JnzRel32Placeholder();
                    x.Sub32Imm(RAX, 1);
                    x.MovMem32(R15, P1.Path2StagedPending, RAX);
                    x.MovReg32Imm32(RCX, 2);
                    x.MovReg32Imm32(R8, 1);
                    x.MovReg32Imm32(R9, 1);                                  // WriteFifo128ForPath
                    x.MovReg64Imm64(RAX, (long)StepCell);
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.Add32Imm(RBX, 1);
                    x.Or32Imm(RSI, 1);
                    x.PatchRel32(x.JmpRel32Placeholder(), stagedLoop);
                    x.PatchRel32(owned, x.Position);
                    x.CmpMem32Imm8(R15, P1.ActivePath, 2);
                    staged.Add(x.JnzRel32Placeholder());
                    x.MovMem32(R15, P1.Path2StagedPending, RAX);
                    x.MovReg32Imm32(RCX, 2);
                    x.MovReg32Reg32(R8, RAX);
                    x.Xor32RegReg(R9, R9);                                   // DrainOneRun
                    x.MovReg64Imm64(RAX, (long)StepCell);
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.Test32RegReg(RAX, RAX);
                    staged.Add(x.JzRel32Placeholder());
                    x.Add32RegReg(RBX, RAX);
                    x.Or32Imm(RSI, 1);
                    x.PatchRel32(x.JmpRel32Placeholder(), stagedLoop);
                    foreach (int j in staged) x.PatchRel32(j, x.Position);
                    x.MovMem32Imm32(R15, P1.Path2StagedPending, 0);
                    x.Cmp32RegReg(RBX, R12);
                    x.PatchRel32(x.JgeRel32Placeholder(), tailEntry);
                    x.MovReg32Reg32(RDX, R12);
                    x.Sub32RegReg(RDX, RBX);
                    x.MovReg32Reg32(RCX, RBX);
                    x.Shl64Imm(RCX, 4);
                    x.Add64RegReg(RCX, R13);
                    x.MovReg32Reg32(R8, RSI);
                    x.Shr32Imm(R8, 8);
                    x.And32Imm(R8, 1);                                       // DIRECTHL
                    x.MovReg64Imm64(RAX, (long)(Path3Cells + 9));           // Path2RawEnqueue
                    x.Mov64(RAX, RAX, 0);
                    x.CallReg(RAX);
                    x.PatchRel32(x.JmpRel32Placeholder(), tailEntry);
                }

                foreach (int j in p2Done) x.PatchRel32(j, x.Position);
                x.MovReg32Imm32(RAX, 1);
                x.AddRspImm32(40);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
                x.Ret();
            }

            Mark(x, "managed");
            // ---- the whole call is managed ----
            foreach (int j in toManaged) x.PatchRel32(j, x.Position);
            if (path == 2)
            {
                // Nothing touched: Path2Staged walks the burst itself.
                x.Xor32RegReg(RAX, RAX);
                x.Ret();
            }
            else
            {
                // A merged batch is not handed to managed code whole: it takes nothing, and the
                // drain publishes the packets one by one as before.
                x.MovReg64Imm64(R11, (long)CurrentState);
                x.Mov64(R11, R11, 0);
                x.Test64RegReg(R11, R11);
                int noGif = x.JzRel32Placeholder();
                x.Mov64(RAX, R11, P1.Vu1State);
                x.Test64RegReg(RAX, RAX);
                int noVu1 = x.JzRel32Placeholder();
                x.CmpMem32Imm8(RAX, P1.VMergeMode, 0);
                int single = x.JzRel32Placeholder();
                x.MovMem32Imm32(RAX, P1.VPublishTaken, 0);
                x.Ret();
                x.PatchRel32(noGif, x.Position);
                x.PatchRel32(noVu1, x.Position);
                x.PatchRel32(single, x.Position);
            }
            if (path == 1)
            {
                x.MovReg64Imm64(RAX, managedPublish);
                x.JmpReg(RAX);
            }

            // ---- subroutines ----
            int imageEntry = x.Position;
            Mark(x, "image record");
            EmitFrontAppendImage(x);
            foreach (int c in callImage) x.PatchRel32(c, imageEntry);
            int tagEntry = x.Position;
            Mark(x, "tag sub");
            EmitTagSubroutine(x, callRunFront);
            int runFrontEntry = x.Position;
            Mark(x, "run setup");
            EmitFrontAppendRoutines(x);
            int rawEntry = x.Position;
            Mark(x, "raw record");
            if (path == 1) EmitFrontAppendRaw(x);
            Mark(x, "room");
            EmitFrontRoomRoutines(x);
            foreach (int c in callTag) x.PatchRel32(c, tagEntry);
            foreach (int c in callRunFront) x.PatchRel32(c, runFrontEntry);
            foreach (int c in callRaw) x.PatchRel32(c, rawEntry);

            IntPtr entry = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(entry, path == 1 ? "GIF PATH1 publish" : "GIF PATH2 publish", marks.ConvertAll(m => m.Name).ToArray(), marks.ConvertAll(m => m.Offset).ToArray());
            return (void*)entry;
        }

        // Where a merged batch's later packet goes on as its own publication would have: the GIF
        // wholly open to PATH1, the previous publication's tail doing nothing, its precheck
        // passing. Nothing a native packet's walk does changes any of these. Clobbers RAX.
        private static void EmitMergeStops(X64Emitter x, List<int> stop)
        {
            x.CmpMem32Imm8(R15, P1.PendingPath1Publications, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1Count, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path2Count, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path3Count, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path3FinishAfterDrain, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FGsFinishPending, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Vif1ResumePending, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1Concurrent, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.NoRenderSink, 0); stop.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R15, P1.DisabledPathMask);
            x.Test32Imm(RAX, 2); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Stopped, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); stop.Add(x.JnzRel32Placeholder());
            x.CmpMem64Imm8(R15, P1.PresentMark, 0); stop.Add(x.JgeRel32Placeholder());
            x.Mov32(RAX, R15, P1.ActivePath);
            x.Cmp32Imm(RAX, 1); stop.Add(x.JaRel32Placeholder());
        }

        // A merged batch's packet, tag qword at RDX: PACKED, every descriptor one the walkers
        // batch (a single register not NOP), and the direct-Vulkan gate when it has a payload --
        // a packet the walk takes natively to its end, never handing it over. Anything else
        // jumps to `stop`. Clobbers RAX, RCX, RDX, R8, R9.
        private static void EmitNativePacketCheck(X64Emitter x, List<int> stop)
        {
            x.Mov64(RAX, RDX, 0);
            x.MovReg64Reg64(RCX, RAX);
            x.Shr64Imm(RCX, 58);
            x.Test32Imm(RCX, 3); stop.Add(x.JnzRel32Placeholder());
            x.Test32Imm(RAX, 0x7FFF);
            int noPayload = x.JzRel32Placeholder();
            x.MovReg64Reg64(R8, RAX);
            x.Shr64Imm(R8, 60);                                // NREG (0 = 16)
            x.Test64RegReg(R8, R8);
            int nregGiven = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R8, 16);
            x.PatchRel32(nregGiven, x.Position);
            x.Mov64(R9, RDX, 8);                               // the register list
            x.Cmp32Imm(R8, 1);
            int several = x.JnzRel32Placeholder();
            x.MovReg32Reg32(RAX, R9);
            x.And32Imm(RAX, 0xF);
            x.Cmp32Imm(RAX, RegNop); stop.Add(x.JeRel32Placeholder());
            x.PatchRel32(several, x.Position);
            int descTop = x.Position;
            x.MovReg32Reg32(RCX, R9);
            x.And32Imm(RCX, 0xF);
            x.MovReg32Imm32(RAX, BatchableRegMask);
            x.Shr32Cl(RAX);
            x.Test32Imm(RAX, 1); stop.Add(x.JzRel32Placeholder());
            x.Shr64Imm(R9, 4);
            x.Sub32Imm(R8, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), descTop);
            EmitGate(x, stop);
            x.PatchRel32(noPayload, x.Position);
        }

        // RDX = the batch at qword EBX (the run's words).
        private static void EmitRunWords(X64Emitter x)
        {
            x.MovReg64Reg64(RDX, RBX);
            x.Shl64Imm(RDX, 4);
            x.Add64RegReg(RDX, R13);
        }

        // WriteGifAdQwords(EBP qwords at EBX): RunFront(1, ...).
        private static void EmitAdRun(X64Emitter x, List<int> callRunFront)
        {
            EmitRunWords(x);
            x.MovReg32Imm32(RCX, 1);
            x.MovReg32Reg32(R8, RBP);
            x.Xor32RegReg(R9, R9);
            x.Xor32RegReg(R10, R10);
            x.Xor32RegReg(R11, R11);
            callRunFront.Add(x.CallRel32Placeholder());
        }

        // The A+D batch stops before SIGNAL/FINISH/LABEL; a run holding one is the
        // per-qword walker's, so it is handed over whole.
        private static void EmitBarrierScan(X64Emitter x, List<int> toHandover)
        {
            EmitRunWords(x);
            x.MovReg32Reg32(RCX, RBP);
            int scan = x.Position;
            EmitBarrierTest(x, RDX, toHandover);
            x.Add64Imm(RDX, 16);
            x.Sub32Imm(RCX, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), scan);
        }

        // SIGNAL, FINISH, LABEL, or a TRXDIR that starts a local to host transfer.
        private static void EmitBarrierTest(X64Emitter x, X64Reg qword, List<int> toHandover)
        {
            x.Mov32(RAX, qword, 8);
            x.And32Imm(RAX, 0x7F);
            x.Cmp32Imm(RAX, 0x53);
            int other = x.JnzRel32Placeholder();
            x.TestMem8Imm8(qword, 0, 1);
            toHandover.Add(x.JnzRel32Placeholder());
            x.PatchRel32(other, x.Position);
            x.Sub32Imm(RAX, 0x60);
            x.Cmp32Imm(RAX, 2);
            toHandover.Add(x.JbeRel32Placeholder());
        }

        // The GIF entry points' direct-Vulkan test (noRender, vkEnabled, vkRenderer,
        // SkipPrimitiveRasterization), the emitted kernels, and no IMAGE transfer in
        // flight (so the run's ImagePending is 0 without asking the queue).
        private static void EmitGate(X64Emitter x, List<int> fail)
        {
            if (gateHeld)
            {
                x.Test32Imm(RSI, GateOpen); fail.Add(x.JzRel32Placeholder());
                return;
            }
            EmitGateTests(x, fail);
        }

        private static void EmitGateTests(X64Emitter x, List<int> fail)
        {
            x.CmpMem32Imm8(R14, P1.FNoRender, 0); fail.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FVkEnabled, 0); fail.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FHasRenderer, 0); fail.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FRasterize, 0); fail.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FDebugLight, 0);
            int debugOff = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R14, P1.FDebugSkip, 0);
            int debugOff2 = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R14, P1.FDebugRender, 0); fail.Add(x.JzRel32Placeholder());
            x.PatchRel32(debugOff, x.Position);
            x.PatchRel32(debugOff2, x.Position);
        }

        // The tag at qword EBX writes PRIM through the A+D kernel when it carries PRE on a
        // PACKED payload: that needs the direct-Vulkan path, tested before the tag is taken.
        private static void EmitTagGate(X64Emitter x, List<int> fail)
        {
            int open = -1;
            if (gateHeld)
            {
                x.Test32Imm(RSI, GateOpen);
                open = x.JnzRel32Placeholder();
            }
            x.MovReg64Reg64(RAX, RBX);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RAX, R13);
            x.Mov64(RAX, RAX, 0);
            x.Test32Imm(RAX, 0x7FFF);
            int noPayload = x.JzRel32Placeholder();
            x.MovReg64Reg64(RCX, RAX);
            x.Shr64Imm(RCX, 58);
            x.Test32Imm(RCX, 3);
            int notPacked = x.JnzRel32Placeholder();
            x.Shr64Imm(RAX, 46);
            x.Test32Imm(RAX, 1);
            int noPre = x.JzRel32Placeholder();
            EmitGate(x, fail);
            x.PatchRel32(noPayload, x.Position);
            x.PatchRel32(notPacked, x.Position);
            x.PatchRel32(noPre, x.Position);
            if (open >= 0) x.PatchRel32(open, x.Position);
        }

        // CompletePathPayload(1) at NLOOP 0.
        // owner: the path is known to have the GIF.
        private static void EmitCompletePath1(X64Emitter x, bool owner = false)
        {
            if (P1.BuildPath == 3)
            {
                EmitCompletePath3(x);
                return;
            }
            x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
            x.MovMem32Imm32(R15, P1.Cnt, 0);
            x.CmpMem32Imm8(R15, P1.Eop, 0);
            int eop = x.JnzRel32Placeholder();
            // No EOP: the path keeps the GIF; its queued flag while its input remains.
            x.MovMem32Imm32(R15, P1.ActivePath, P1.BuildPath);
            x.Xor32RegReg(RAX, RAX);
            x.CmpMem32Imm8(R15, P1.PathCount, 0);
            int queued = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.PathStagedPending, 0);
            int notQueued = x.JzRel32Placeholder();
            x.PatchRel32(queued, x.Position);
            x.MovReg32Imm32(RAX, 1);
            x.PatchRel32(notQueued, x.Position);
            x.MovMem32(R15, P1.PathQueued, RAX);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(eop, x.Position);
            EmitClearActivePath1(x, tagTaken: true, owner);
            x.PatchRel32(done, x.Position);
        }

        // CompletePathPayload(3) at NLOOP 0: without EOP PATH3 keeps the GIF, except at an
        // IMAGE tag a waiting PATH1/2 may interrupt under IMT.
        private static void EmitCompletePath3(X64Emitter x)
        {
            x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
            x.MovMem32Imm32(R15, P1.Cnt, 0);
            x.MovMem32Imm32(R15, P1.P3cnt, 0);
            x.CmpMem32Imm8(R15, P1.Eop, 0);
            int eop = x.JnzRel32Placeholder();
            var keep = new List<int>();
            x.MovReg32Imm32(R8, 3);
            x.CmpMem32Imm8(R15, P1.Format, 2); keep.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R15, P1.Mode);
            x.Test32Imm(RAX, 4); keep.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1Count, 0);
            int release = x.JnzRel32Placeholder();
            EmitCanDrainPath2Head(x, keep);
            Here(x, release);
            x.Xor32RegReg(R8, R8);
            Here(x, keep);
            x.MovMem32(R15, P1.ActivePath, R8);
            EmitQueuedFlag(x, P1.Path3Count, P1.Path3Queued);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(eop, x.Position);
            EmitClearActivePath1(x);
            x.PatchRel32(done, x.Position);
        }

        // ClearActivePathIfComplete(1), NLOOP known 0.
        // tagTaken: ExpectingTag and the counts were just written so. owner: the path has the GIF.
        private static void EmitClearActivePath1(X64Emitter x, bool tagTaken = false, bool owner = false)
        {
            if (!tagTaken)
            {
                x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
                x.MovMem32Imm32(R15, P1.Cnt, 0);
                if (P1.BuildPath == 3)
                    x.MovMem32Imm32(R15, P1.P3cnt, 0);
            }
            int notOwner = -1;
            if (!owner)
            {
                x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)P1.BuildPath);
                notOwner = x.JnzRel32Placeholder();
            }
            x.MovMem32Imm32(R15, P1.ActivePath, 0);
            x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
            if (!owner) x.PatchRel32(notOwner, x.Position);
            x.MovMem32Imm32(R15, P1.PathQueued, 0);
        }

        private static void EmitQueuedFlag(X64Emitter x, int count, int flag)
        {
            x.Xor32RegReg(RAX, RAX);
            x.CmpMem32Imm8(R15, count, 0);
            int empty = x.JzRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            x.PatchRel32(empty, x.Position);
            x.MovMem32(R15, flag, RAX);
        }

        // CommitStat outside a batch: the PATH3 stall snapshot, BuildStat, and every
        // register that changed written to the register window.
        private static void EmitCommitStat(X64Emitter x)
        {
            // path3StalledSnapshot = Path3BlockedNow.
            x.Xor32RegReg(RAX, RAX);
            x.CmpMem32Imm8(R15, P1.Stopped, 0);
            int blocked = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3Regs, 0);
            int inactive = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3ExpectingTag, 0);
            int active = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3Eop, 0);
            int active2 = x.JzRel32Placeholder();
            x.PatchRel32(inactive, x.Position);
            x.Mov32(RCX, R15, P1.Mode);
            x.Test32Imm(RCX, 1);
            int blocked2 = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3MaskedByVif, 0);
            int blocked3 = x.JnzRel32Placeholder();
            int notBlocked = x.JmpRel32Placeholder();
            x.PatchRel32(blocked, x.Position);
            x.PatchRel32(blocked2, x.Position);
            x.PatchRel32(blocked3, x.Position);
            x.MovReg32Imm32(RAX, 1);
            x.PatchRel32(active, x.Position);
            x.PatchRel32(active2, x.Position);
            x.PatchRel32(notBlocked, x.Position);
            x.MovMem32(R15, P1.Path3StalledSnapshot, RAX);

            // BuildStat into EAX.
            x.Xor32RegReg(RAX, RAX);
            x.Mov32(RCX, R15, P1.Mode);
            EmitStatBitIfReg(x, RCX, 1, 1u << 0);          // M3R
            EmitStatBitIfMem(x, P1.Path3MaskedByVif, 1u << 1);  // M3P
            EmitStatBitIfReg(x, RCX, 4, 1u << 2);          // IMT
            x.Mov32(RCX, R15, P1.Ctrl);
            EmitStatBitIfReg(x, RCX, 8, 1u << 3);          // PSE
            EmitStatBitIfMem(x, P1.Path3Queued, 1u << 6);
            EmitStatBitIfMem(x, P1.Path2Queued, 1u << 7);
            EmitStatBitIfMem(x, P1.Path1Queued, 1u << 8);
            // APATH/OPH: the active path, or PATH3 while its completion is pending.
            x.Mov32(RCX, R15, P1.ActivePath);
            x.Test64RegReg(RCX, RCX);
            int visible = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3StatusPending, 0);
            int invisible = x.JzRel32Placeholder();
            x.MovReg32Imm32(RCX, 3);
            x.PatchRel32(visible, x.Position);
            x.Or32Imm(RAX, 1 << 9);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 10);
            x.Or32RegReg(RAX, RCX);
            x.PatchRel32(invisible, x.Position);
            // FQC: the FIFO clipped to 16, raised to the unread latch and PATH3's occupancy.
            x.Mov32(RCX, R15, P1.FifoQwc);
            x.Cmp32Imm(RCX, 0);
            int nonNegative = x.JgeRel32Placeholder();
            x.Xor32RegReg(RCX, RCX);
            x.PatchRel32(nonNegative, x.Position);
            EmitClamp16(x, RCX);
            x.Mov32(RDX, R15, P1.PendingFifoQwc);
            x.Cmp32RegReg(RDX, RCX);
            int latchBelow = x.JleRel32Placeholder();
            EmitClamp16(x, RDX);
            x.MovReg32Reg32(RCX, RDX);
            x.PatchRel32(latchBelow, x.Position);
            x.Mov32(RDX, R15, P1.Path3Count);
            EmitClamp16(x, RDX);
            x.Cmp32RegReg(RDX, RCX);
            int p3Below = x.JleRel32Placeholder();
            x.MovReg32Reg32(RCX, RDX);
            x.PatchRel32(p3Below, x.Position);
            x.And32Imm(RCX, 0x1F);
            x.Shl32Imm(RCX, 24);
            x.Or32RegReg(RAX, RCX);
            x.MovMem32(R15, P1.Stat, RAX);

            // The register window is read only where Gif.FlushMirror runs first: it is left
            // behind here and marked.
            x.MovMem32Imm32(R15, P1.MirrorDirty, 1);
        }

        // EmitCommitStat where nothing is queued on any path (counts and flags 0) and the GIF is
        // not stopped: PATH1's own tail. RAX, RCX, RDX, R8.
        private static void EmitCommitStatEmptied(X64Emitter x)
        {
            x.Xor32RegReg(R8, R8);                          // Path3BlockedNow
            x.Mov32(RAX, R15, P1.Mode);
            x.And32Imm(RAX, 5);                             // M3R, IMT: STAT's bits 0 and 2
            x.CmpMem32Imm8(R15, P1.Path3MaskedByVif, 0);
            int unmasked = x.JzRel32Placeholder();
            x.Or32Imm(RAX, 1 << 1);                         // M3P
            x.PatchRel32(unmasked, x.Position);
            x.Test32Imm(RAX, 3);
            int notBlocked = x.JzRel32Placeholder();
            // PATH3 masked: blocked unless it is inside a packet.
            x.CmpMem32Imm8(R15, P1.Path3Regs, 0);
            int inactive = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3ExpectingTag, 0);
            int active = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3Eop, 0);
            int active2 = x.JzRel32Placeholder();
            x.PatchRel32(inactive, x.Position);
            x.MovReg32Imm32(R8, 1);
            x.PatchRel32(notBlocked, x.Position);
            x.PatchRel32(active, x.Position);
            x.PatchRel32(active2, x.Position);
            x.MovMem32(R15, P1.Path3StalledSnapshot, R8);
            x.Mov32(RCX, R15, P1.Ctrl);
            x.And32Imm(RCX, 8);                             // PSE: STAT's bit 3
            x.Or32RegReg(RAX, RCX);
            // APATH/OPH: the active path, or PATH3 while its completion is pending.
            x.Mov32(RCX, R15, P1.ActivePath);
            x.Test32RegReg(RCX, RCX);
            int visible = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3StatusPending, 0);
            int invisible = x.JzRel32Placeholder();
            x.MovReg32Imm32(RCX, 3);
            x.PatchRel32(visible, x.Position);
            x.Or32Imm(RAX, 1 << 9);
            x.And32Imm(RCX, 3);
            x.Shl32Imm(RCX, 10);
            x.Or32RegReg(RAX, RCX);
            x.PatchRel32(invisible, x.Position);
            // FQC: the FIFO clipped to 16, raised to the unread latch; both mostly 0.
            x.Mov32(RCX, R15, P1.FifoQwc);
            x.Mov32(RDX, R15, P1.PendingFifoQwc);
            x.Or32RegReg(RCX, RDX);
            int noFifo = x.JzRel32Placeholder();
            x.Mov32(RCX, R15, P1.FifoQwc);
            x.Cmp32Imm(RCX, 0);
            int nonNegative = x.JgeRel32Placeholder();
            x.Xor32RegReg(RCX, RCX);
            x.PatchRel32(nonNegative, x.Position);
            EmitClamp16(x, RCX);
            x.Cmp32RegReg(RDX, RCX);
            int latchBelow = x.JleRel32Placeholder();
            EmitClamp16(x, RDX);
            x.MovReg32Reg32(RCX, RDX);
            x.PatchRel32(latchBelow, x.Position);
            x.Shl32Imm(RCX, 24);
            x.Or32RegReg(RAX, RCX);
            x.PatchRel32(noFifo, x.Position);
            x.MovMem32(R15, P1.Stat, RAX);
            x.MovMem32Imm32(R15, P1.MirrorDirty, 1);
        }

        private static void EmitStatBitIfReg(X64Emitter x, X64Reg r, int test, uint bit)
        {
            x.Test32Imm(r, test);
            int clear = x.JzRel32Placeholder();
            x.Or32Imm(RAX, (int)bit);
            x.PatchRel32(clear, x.Position);
        }

        private static void EmitStatBitIfMem(X64Emitter x, int flag, uint bit)
        {
            x.CmpMem32Imm8(R15, flag, 0);
            int clear = x.JzRel32Placeholder();
            x.Or32Imm(RAX, (int)bit);
            x.PatchRel32(clear, x.Position);
        }

        private static void EmitClamp16(X64Emitter x, X64Reg r)
        {
            x.Cmp32Imm(r, 16);
            int within = x.JleRel32Placeholder();
            x.MovReg32Imm32(r, 16);
            x.PatchRel32(within, x.Position);
        }

        // The tag decode's constants: [0] 0x0F in every byte, [16] per descriptor 0xFF where
        // BatchableRegMask has it, [32] A+D (0x0E) in every byte, [48] per NREG (0-16) a word of
        // its first NREG bits.
        private static readonly byte* DecodeConstants = InitDecodeConstants();
        private static byte* InitDecodeConstants()
        {
            byte* t = (byte*)NativeMemory.AlignedAlloc(96, 16);
            for (int n = 0; n <= 16; n++)
                ((ushort*)(t + 48))[n] = (ushort)((1 << n) - 1);
            for (int i = 0; i < 16; i++)
            {
                t[i] = 0x0F;
                t[16 + i] = (byte)(((BatchableRegMask >> i) & 1) != 0 ? 0xFF : 0);
                t[32 + i] = (byte)RegAd;
            }
            return t;
        }

        // WriteFifo128ForPath(tag qword at EBX, PATH1): WriteQword128 -> CaptureTagWords,
        // DecodeGifTag (register list decode, BeginGifTag, PRE PRIM), the FIFO count, and
        // the payload completed at once for NLOOP 0. Volatile registers only.
        private static void EmitTagSubroutine(X64Emitter x, List<int> callRunFront, bool liveCheck = false)
        {
            x.SubRspImm32(40);
            x.MovReg64Reg64(RAX, RBX);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RAX, R13);
            x.Mov64(RCX, RAX, 0);                    // lo: w0 | w1 << 32
            x.Mov64(RDX, RAX, 8);                    // hi: the register list

            x.MovMem32Imm32(R15, P1.ActivePath, P1.BuildPath);
            // The FIFO takes the qword and gives it back once decoded: its count changes only
            // from 16 up (refused, then one less) or below 0.
            x.Mov32(R8, R15, P1.FifoQwc);
            x.Cmp32Imm(R8, 16);
            int fifoSame = x.JbRel32Placeholder();
            int full = x.JgeRel32Placeholder();
            x.Add32Imm(R8, 1);
            x.PatchRel32(full, x.Position);
            x.Cmp32Imm(R8, 0);
            int fifoEmpty = x.JleRel32Placeholder();
            x.Sub32Imm(R8, 1);
            x.PatchRel32(fifoEmpty, x.Position);
            x.MovMem32(R15, P1.FifoQwc, R8);
            x.PatchRel32(fifoSame, x.Position);

            // CaptureTagWords.
            x.MovMem64(R15, P1.Tag, RCX);
            x.MovMem64(R15, P1.Tag + 8, RDX);
            x.MovMem32(R15, P1.P3tag, RCX);
            x.MovReg32Reg32(R8, RCX);
            x.And32Imm(R8, 0x7FFF);
            x.MovMem32(R15, P1.Cnt, R8);
            x.MovMem32(R15, P1.P3cnt, R8);

            // DecodeGifTag. R8D NLOOP, R9D FLG, R10D NREG, R11D NREG | FLG << 8.
            x.MovMem32(R15, P1.Nloop, R8);
            x.MovReg32Reg32(R9, RCX);
            x.Shr32Imm(R9, 15);
            x.And32Imm(R9, 1);
            x.MovMem32(R15, P1.Eop, R9);
            x.MovReg64Reg64(R9, RCX);
            x.Shr64Imm(R9, 58);
            x.And32Imm(R9, 3);
            x.MovMem32(R15, P1.Format, R9);
            x.MovReg64Reg64(R10, RCX);
            x.Shr64Imm(R10, 60);
            int nregGiven = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R10, 16);
            x.PatchRel32(nregGiven, x.Position);
            x.MovMem32(R15, P1.Regs, R10);
            x.MovMem64(R15, P1.RegList, RDX);
            x.MovMem32Imm32(R15, P1.RegIndex, 0);
            x.MovMem32Imm32(R15, P1.RegsConsumedInLoop, 0);
            x.MovReg32Reg32(R11, R9);
            x.Shl32Imm(R11, 8);
            x.Or32RegReg(R11, R10);

            // The descriptors are derived only when the list, count or format changed.
            x.CmpMem32Imm8(R15, P1.DecodeKeyValid, 0);
            int decode = x.JzRel32Placeholder();
            x.Cmp64(RDX, R15, P1.DecodeKeyRegList);
            int decode2 = x.JnzRel32Placeholder();
            x.Cmp32(R11, R15, P1.DecodeKeyRegsFormat);
            int decoded = x.JeRel32Placeholder();
            x.PatchRel32(decode, x.Position);
            x.PatchRel32(decode2, x.Position);
            Mark(x, "tag decode");
            // DecodeGifRegisterList.
            x.MovMem32Imm32(R15, P1.DecodeKeyValid, 1);
            x.MovMem64(R15, P1.DecodeKeyRegList, RDX);
            x.MovMem32(R15, P1.DecodeKeyRegsFormat, R11);
            // The sixteen descriptors at once: the low and high nibble of each byte, interleaved.
            x.MovReg64Imm64(R11, (long)DecodeConstants);
            x.MovqXmmFromReg64(0, RDX);
            x.MovdquReg(1, 0);
            x.PsrlwImm(1, 4);
            x.PandMem(0, R11, 0);
            x.PandMem(1, R11, 0);
            x.Punpcklbw(0, 1);
            x.MovdquStore(R15, P1.DecodedRegs, 0);
            x.And32Imm(RDX, 0xF);
            x.MovMem32(R15, P1.SingleReg, RDX);
            // AllAdPattern, BatchablePackedPattern, over the first NREG descriptors: lane masks
            // of the batchable table and of A+D, against the first NREG lanes. At most one of
            // them holds (A+D is not batchable). RCX, R8, R9 are kept.
            x.Xor32RegReg(RAX, RAX);
            x.MovMem32(R15, P1.AllAdPattern, RAX);
            x.MovMem32(R15, P1.BatchablePackedPattern, RAX);
            x.Test32RegReg(R9, R9);
            int notPacked = x.JnzRel32Placeholder();
            x.Movzx32FromMem16BaseIndexScale2Disp32(RDX, R11, R10, 48);   // the first NREG lanes
            x.MovdquLoad(2, R11, 16);
            x.Pshufb(2, 0);
            x.Pmovmskb(RAX, 2);
            x.And32RegReg(RAX, RDX);
            x.Cmp32RegReg(RAX, RDX);
            int notBatchable = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.BatchablePackedPattern, 1);
            int batchable = x.JmpRel32Placeholder();
            x.PatchRel32(notBatchable, x.Position);
            x.Cmp32Imm(R10, 2);
            int noAd = x.JlRel32Placeholder();
            x.MovdquLoad(3, R11, 32);
            x.Pcmpeqb(3, 0);
            x.Pmovmskb(RAX, 3);
            x.And32RegReg(RAX, RDX);
            x.Cmp32RegReg(RAX, RDX);
            int notAllAd = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.AllAdPattern, 1);
            x.PatchRel32(notAllAd, x.Position);
            x.PatchRel32(noAd, x.Position);
            x.PatchRel32(batchable, x.Position);
            x.PatchRel32(notPacked, x.Position);
            x.PatchRel32(decoded, x.Position);

            Mark(x, "tag PRE");
            {
                // BeginGifTag and PRE PRIM (WriteGifRegister(PRIM, (lo >> 47) & 0x7FF)) go to
                // the worker in the header of the run that follows (Gs.FrontPendingTag); a
                // tag still pending from before goes as its own records first. R8 (NLOOP),
                // RCX and R9 are kept.
                x.Test64RegReg(R8, R8);
                int noPayloadQ = x.JzRel32Placeholder();
                x.MovReg32Imm32(RAX, 1);                        // BeginGifTag
                x.Test64RegReg(R9, R9);
                int noPreQ = x.JnzRel32Placeholder();
                x.MovReg64Reg64(RDX, RCX);
                x.Shr64Imm(RDX, 46);
                x.Test32Imm(RDX, 1);
                int noPreQ2 = x.JzRel32Placeholder();
                x.Shr64Imm(RDX, 1);
                x.And32Imm(RDX, 0x7FF);
                x.Shl64Imm(RDX, 8);
                x.Or64RegReg(RAX, RDX);
                x.Or32Imm(RAX, 2);                              // PRE PRIM
                x.PatchRel32(noPreQ, x.Position);
                x.PatchRel32(noPreQ2, x.Position);
                var notLive = new List<int>();
                if (liveCheck)
                {
                    // No front queue (or no GS): the GS takes the tag now.
                    x.MovReg64Imm64(R10, (long)Gs.FrontQueueLive);
                    x.CmpMem32Imm8(R10, 0, 0); notLive.Add(x.JeRel32Placeholder());
                    x.MovReg64Imm64(R10, (long)DrainDummy);
                    x.Cmp64RegReg(R14, R10); notLive.Add(x.JeRel32Placeholder());
                }
                x.MovReg64Imm64(R10, (long)Gs.FrontPendingTag);
                x.CmpMem64Imm8(R10, 0, 0);
                int nonePending = x.JeRel32Placeholder();
                x.Push(R8); x.Push(RCX); x.Push(R9); x.Push(RAX);
                pendingTagFlushCalls.Add(x.CallRel32Placeholder());
                x.Pop(RAX); x.Pop(R9); x.Pop(RCX); x.Pop(R8);
                x.MovReg64Imm64(R10, (long)Gs.FrontPendingTag);
                x.PatchRel32(nonePending, x.Position);
                x.MovMem64(R10, 0, RAX);
                if (liveCheck)
                {
                    int queued = x.JmpRel32Placeholder();
                    foreach (int j in notLive) x.PatchRel32(j, x.Position);
                    x.Push(R8); x.Push(RCX); x.Push(R9); x.Push(RAX);
                    x.SubRspImm32(32);
                    x.MovReg64Reg64(RCX, RAX);
                    x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<long, void>)&GsBeginTag);
                    x.CallReg(RAX);
                    x.AddRspImm32(32);
                    x.Pop(RAX); x.Pop(R9); x.Pop(RCX); x.Pop(R8);
                    x.PatchRel32(queued, x.Position);
                }
                x.PatchRel32(noPayloadQ, x.Position);
            }
            Mark(x, "tag end");
            // cnt = NLOOP (written above); ExpectingTag = NLOOP == 0, which the completion sets.
            x.MovMem32Imm32(R15, P1.ExpectingTag, 0);
            x.Test32RegReg(R8, R8);
            int ret = x.JnzRel32Placeholder();
            EmitCompletePath1(x, owner: true);
            x.PatchRel32(ret, x.Position);
            x.AddRspImm32(40);
            x.Ret();
        }

        // ---- the front end on the GPU worker: the run, or a register write, as a queue record ----
        // PS2Vulkan.FrontQueue's records (FrontRecordHeader: kind, bytes, A, B, C, D; then the
        // payload). Kinds as PS2Vulkan.FrontRecord.
        private const int FrontRecordPacked = 1, FrontRecordAd = 2, FrontRecordImage = 4, FrontRecordBeginTag = 6, FrontRecordRegister = 7,
            FrontRecordPackedTags = 11;
        // Calls to the pending-tag flush routine from the tag subroutine, patched when it is placed.
        [ThreadStatic] private static List<int> pendingTagFlushCalls;

        private const int CellTail = 0, CellHeadRead = 8, CellHead = 64, CellLimit = Gs.FrontCellLimit * 8,
            CellData = Gs.FrontCellData * 8, CellPending = Gs.FrontCellPendingTag * 8, CellRecent = Gs.FrontCellRecent * 8, CellWake = Gs.FrontCellWake * 8;
        // Calls to the room routine and jumps to the wake one, patched when they are placed.
        [ThreadStatic] private static List<int> frontRoomCalls, frontWakeJumps;
        private static void BeginFrontRoutines()
        {
            frontRoomCalls = new List<int>();
            frontWakeJumps = new List<int>();
        }

        // EAX = the record's bytes (16-byte multiple). Out: R9 = its header, RAX = the tail after
        // it, R10 = the queue's cells (Gs.FrontQueuePositions). Everything else is kept. A record
        // that ends by the limit has its room (Gs.FrontCellLimit); past it the room routine looks
        // at the ring's end, the rewind and the worker's head, and sets the next limit.
        private static void EmitFrontRoom(X64Emitter x)
        {
            x.MovReg64Imm64(R10, (long)Gs.FrontQueuePositions);
            x.Mov64(R9, R10, CellTail);
            x.Add64RegReg(RAX, R9);
            x.Cmp64(RAX, R10, CellLimit);
            int room = x.JbeRel32Placeholder();
            frontRoomCalls.Add(x.CallRel32Placeholder());
            x.PatchRel32(room, x.Position);
            x.And32Imm(R9, Gs.FrontQueueBytes - 1);
            x.Add64(R9, R10, CellData);
        }

        // The end of a record routine: RAX becomes the tail; a parked worker goes to the wake
        // routine. RSP is as at the routine's entry.
        private static void EmitFrontDone(X64Emitter x)
        {
            x.MovMem64(R10, CellTail, RAX);
            x.Mov64(RDX, R10, CellWake + 8);
            x.CmpMem8Imm8(RDX, 0, 0);
            frontWakeJumps.Add(x.JnzRel32Placeholder());
            x.Ret();
        }

        // R8 bytes (a multiple of 16, not 0) from RDX to R9 + disp. RDX, R8, R9 clobbered.
        private static void EmitFrontCopy(X64Emitter x, int disp)
        {
            // The ends, and an index that counts up to 0.
            x.Add64RegReg(RDX, R8);
            x.Add64RegReg(R9, R8);
            x.Neg64(R8);
            x.Test32Imm(R8, 16);
            int no16 = x.JzRel32Placeholder();
            x.MovdquLoadBaseIndexDisp(0, RDX, R8, 0);
            x.MovdquStoreBaseIndexDisp(R9, R8, disp, 0);
            x.Add64Imm(R8, 16);
            x.PatchRel32(no16, x.Position);
            bool wide = X64Emitter.UseAvx;
            void Load(int at)
            {
                if (wide) { x.Vmovdqu256LoadBaseIndexDisp(0, RDX, R8, at); return; }
                x.MovdquLoadBaseIndexDisp(0, RDX, R8, at);
                x.MovdquLoadBaseIndexDisp(1, RDX, R8, at + 16);
            }
            void Store(int at)
            {
                if (wide) { x.Vmovdqu256StoreBaseIndexDisp(R9, R8, disp + at, 0); return; }
                x.MovdquStoreBaseIndexDisp(R9, R8, disp + at, 0);
                x.MovdquStoreBaseIndexDisp(R9, R8, disp + at + 16, 1);
            }
            x.Test32Imm(R8, 32);
            int no32 = x.JzRel32Placeholder();
            Load(0); Store(0);
            x.Add64Imm(R8, 32);
            x.PatchRel32(no32, x.Position);
            x.Test64RegReg(R8, R8);
            int copied = x.JzRel32Placeholder();
            int copy = x.Position;
            Load(0); Store(0);
            Load(32); Store(32);
            x.Add64Imm(R8, 64);
            x.PatchRel32(x.JnzRel32Placeholder(), copy);
            x.PatchRel32(copied, x.Position);
            x.Vzeroupper();
        }

        // The rarely run halves of EmitFrontRoom and EmitFrontDone, placed after their users.
        private static void EmitFrontRoomRoutines(X64Emitter x)
        {
            const int cap = Gs.FrontQueueBytes;
            // room: R10 the cells, R9 the tail, RAX the tail after the record
            // Out: R9 (past the pad, when the ring starts over) and RAX. The rest is kept.
            foreach (int c in frontRoomCalls) x.PatchRel32(c, x.Position);
            x.Push(RCX); x.Push(RDX); x.Push(R8); x.Push(R11); x.Push(RBX);
            x.SubRspImm32(56);
            x.MovdquStore(X64Reg.RSP, 32, 0);
            x.MovReg64Reg64(RBX, RAX);
            x.Sub64RegReg(RBX, R9);                              // the record's bytes
            int retry = x.Position;
            x.MovReg64Imm64(R10, (long)Gs.FrontQueuePositions);
            x.Mov64(R9, R10, CellTail);
            x.MovReg32Reg32(RDX, R9);
            x.And32Imm(RDX, cap - 1);                            // at
            x.Xor32RegReg(RCX, RCX);                             // pad
            x.MovReg32Reg32(R8, RDX);
            x.Add32RegReg(R8, RBX);
            x.Cmp32Imm(R8, cap);
            int wrap = x.JaRel32Placeholder();
            // Start over early (Gs.FrontRewindBytes), as the managed FrontReserve.
            x.Cmp32Imm(RDX, Gs.FrontRewindBytes);
            int young = x.JbRel32Placeholder();
            x.MovReg32Reg32(R8, RDX);
            x.And32Imm(R8, Gs.FrontRewindStep - 1);
            x.Add32RegReg(R8, RBX);
            x.Cmp32Imm(R8, Gs.FrontRewindStep);
            int sameStep = x.JbeRel32Placeholder();
            x.Mov64(R11, R10, CellHead);                         // the worker's head
            x.MovMem64(R10, CellHeadRead, R11);
            x.MovReg64Reg64(R8, R9);
            x.Sub64RegReg(R8, R11);
            x.Add64RegReg(R8, R8);
            x.Add64RegReg(R8, RBX);                              // what waits, twice, and this record
            x.Cmp64RegReg(R8, RDX);
            int stay = x.JaRel32Placeholder();
            x.PatchRel32(wrap, x.Position);
            x.MovReg32Imm32(RCX, cap);
            x.Sub32RegReg(RCX, RDX);
            x.PatchRel32(young, x.Position);
            x.PatchRel32(sameStep, x.Position);
            x.PatchRel32(stay, x.Position);
            x.MovReg64Reg64(RAX, R9);
            x.Add64RegReg(RAX, RCX);
            x.Add64RegReg(RAX, RBX);                             // the end
            x.MovReg64Reg64(R8, RAX);
            x.Sub64(R8, R10, CellHeadRead);
            x.Cmp64Imm(R8, cap);
            int room = x.JbeRel32Placeholder();
            x.Mov64(R11, R10, CellHead);
            x.MovMem64(R10, CellHeadRead, R11);
            x.MovReg64Reg64(R8, RAX);
            x.Sub64RegReg(R8, R11);
            x.Cmp64Imm(R8, cap);
            int roomNow = x.JbeRel32Placeholder();
            EmitFrontWake(x);
            x.Code.Add(0xF3); x.Code.Add(0x90);                  // pause
            x.PatchRel32(x.JmpRel32Placeholder(), retry);
            x.PatchRel32(room, x.Position);
            x.PatchRel32(roomNow, x.Position);
            x.Test32RegReg(RCX, RCX);
            int noPad = x.JzRel32Placeholder();
            x.MovReg64Reg64(R8, RDX);
            x.Add64(R8, R10, CellData);
            x.MovMem32Imm32(R8, 0, 0);                           // Pad
            x.MovMem32(R8, 4, RCX);
            x.Add64RegReg(R9, RCX);
            x.Xor32RegReg(RDX, RDX);                             // the record at data[0]
            x.PatchRel32(noPad, x.Position);
            x.MovMem64(R10, CellRecent, R9);
            // The next limit: a step at a time, and never past the room behind the head last read.
            x.MovReg64Reg64(R8, R9);
            x.Sub64RegReg(R8, RDX);                              // where the ring's first byte is
            x.MovReg32Reg32(R11, RDX);
            x.Add32RegReg(R11, RBX);
            x.Add32Imm(R11, Gs.FrontRewindStep - 1);
            x.And32Imm(R11, -Gs.FrontRewindStep);
            x.Add64RegReg(R11, R8);
            x.Mov64(R8, R10, CellHeadRead);
            x.Add64Imm(R8, cap);
            x.Cmp64RegReg(R11, R8);
            int within = x.JbeRel32Placeholder();
            x.MovReg64Reg64(R11, R8);
            x.PatchRel32(within, x.Position);
            x.MovMem64(R10, CellLimit, R11);
            x.MovdquLoad(0, X64Reg.RSP, 32);
            x.AddRspImm32(56);
            x.Pop(RBX); x.Pop(R11); x.Pop(R8); x.Pop(RDX); x.Pop(RCX);
            x.Ret();

            // wake: the worker is parked, RAX the tail
            // It is woken once Gs.FrontWakeBatchBytes have come in since it parked (cell [4] =
            // its tail then), as the managed FrontCommit.
            foreach (int j in frontWakeJumps) x.PatchRel32(j, x.Position);
            x.Sub64(RAX, R10, CellWake + 32);
            x.Cmp64Imm(RAX, Gs.FrontWakeBatchBytes);
            int below = x.JlRel32Placeholder();
            x.SubRspImm32(40);
            EmitFrontWake(x);
            x.AddRspImm32(40);
            x.PatchRel32(below, x.Position);
            x.Ret();
            frontRoomCalls.Clear();
            frontWakeJumps.Clear();
        }

        // SetEvent on the worker's wake event while it is parked, once per park: the posted
        // cell ([3]) is the one the managed wake claims too. Volatile registers clobbered.
        private static void EmitFrontWake(X64Emitter x)
        {
            x.MovReg64Imm64(RAX, (long)Gs.FrontWakeCells);
            x.Mov64(RCX, RAX, 8);
            x.Test64RegReg(RCX, RCX);
            int none = x.JzRel32Placeholder();
            x.CmpMem8Imm8(RCX, 0, 0);
            int awake = x.JeRel32Placeholder();
            x.MovReg32Imm32(RDX, 1);
            x.Code.Add(0x87); x.Code.Add(0x50); x.Code.Add(0x18);   // xchg [rax+24], edx
            x.Test32Imm(RDX, 1);
            int posted = x.JnzRel32Placeholder();
            x.Mov64(RCX, RAX, 0);
            x.Mov64(RAX, RAX, 16);
            x.CallReg(RAX);
            x.PatchRel32(none, x.Position);
            x.PatchRel32(awake, x.Position);
            x.PatchRel32(posted, x.Position);
        }

        // RunFront's contract (ECX mode, RDX words, R8D qwords, R9 register list, R10D its
        // count, R11D first register), queued: a PACKED record (WritePackedRegisterQwords on
        // the worker), an A+D one (WriteGifAdQwords; mode 1) or a REGLIST one (mode 2), the
        // payload copied. Volatile registers only, as every record routine.
        private static void EmitFrontAppendRun(X64Emitter x)
        {
            x.Test32RegReg(RCX, RCX);
            int packed = x.JzRel32Placeholder();
            x.Add32Imm(RCX, FrontRecordPacked);                  // mode 1 A+D, 2 REGLIST
            EmitFrontAppendWords(x);

            x.PatchRel32(packed, x.Position);
            x.MovdquLoad(0, R9, 0);                              // the register list
            x.MovReg64Reg64(RCX, R10);
            x.Shl64Imm(RCX, 32);
            x.MovReg32Reg32(R8, R8);
            x.Or64RegReg(RCX, R8);                               // A qwords, B register count
            x.MovReg32Reg32(R11, R11);
            x.Shl32Imm(R8, 4);
            x.Lea32(RAX, R8, 48);
            EmitFrontRoom(x);
            x.MovMem64(R9, 8, RCX);
            x.MovMem64(R9, 16, R11);                             // C first register
            x.Lea32(RCX, R8, 48);
            x.MovMem32Imm32(R9, 0, FrontRecordPacked);
            x.MovMem32(R9, 4, RCX);
            x.MovdquStore(R9, 32, 0);
            EmitFrontCarryTag(x);
            EmitFrontCopy(x, 48);
            EmitFrontDone(x);
        }

        // D: the tag the record carries (Gs.FrontPendingTag), taken.
        private static void EmitFrontCarryTag(X64Emitter x)
        {
            x.Mov64(RCX, R10, CellPending);
            x.MovMem64(R9, 24, RCX);
            x.MovMem64Imm32(R10, CellPending, 0);
        }

        // ECX kind, RDX words, R8D qwords: a record of whole qwords carrying the pending tag.
        private static void EmitFrontAppendWords(X64Emitter x)
        {
            x.MovReg32Reg32(R11, R8);
            x.Shl32Imm(R8, 4);
            x.Lea32(RAX, R8, 32);
            EmitFrontRoom(x);
            x.MovMem32(R9, 0, RCX);
            x.Lea32(RCX, R8, 32);
            x.MovMem32(R9, 4, RCX);
            x.MovMem64(R9, 8, R11);                              // A qwords, B 0
            x.MovMem64Imm32(R9, 16, 0);
            EmitFrontCarryTag(x);
            EmitFrontCopy(x, 32);
            EmitFrontDone(x);
        }

        // RDX words, R8D qwords: an Image record (WriteGifImageQwords), after the tag pending
        // from before as its own records -- the Image record carries none. Emitted before the
        // pending-tag flush routine, whose calls that patches.
        private static void EmitFrontAppendImage(X64Emitter x)
        {
            x.MovReg64Imm64(R10, (long)Gs.FrontPendingTag);
            x.CmpMem64Imm8(R10, 0, 0);
            int nonePending = x.JeRel32Placeholder();
            x.SubRspImm32(56);
            x.MovMem64(X64Reg.RSP, 32, RDX);
            x.MovMem64(X64Reg.RSP, 40, R8);
            pendingTagFlushCalls.Add(x.CallRel32Placeholder());
            x.Mov64(RDX, X64Reg.RSP, 32);
            x.Mov64(R8, X64Reg.RSP, 40);
            x.AddRspImm32(56);
            x.PatchRel32(nonePending, x.Position);
            x.MovReg32Imm32(RCX, FrontRecordImage);
            EmitFrontAppendWords(x);
        }

        // RDX words, R8D qwords: a PackedTags record (whole native PACKED packets, tags inline),
        // carrying the tag pending from before.
        private static void EmitFrontAppendRaw(X64Emitter x)
        {
            x.MovReg32Imm32(RCX, FrontRecordPackedTags);
            EmitFrontAppendWords(x);
        }

        // ECX kind, EDX A, R8 C, R11 D: a record with no payload.
        private static void EmitFrontAppendBare(X64Emitter x)
        {
            x.MovReg32Imm32(RAX, 32);
            EmitFrontRoom(x);
            x.MovMem32(R9, 0, RCX);
            x.MovMem32Imm32(R9, 4, 32);
            x.MovReg32Reg32(RDX, RDX);
            x.MovMem64(R9, 8, RDX);
            x.MovMem64(R9, 16, R8);
            x.MovMem64(R9, 24, R11);
            EmitFrontDone(x);
        }

        // The same with D 0.
        private static void EmitFrontAppendSimple(X64Emitter x)
        {
            x.Xor32RegReg(R11, R11);
            EmitFrontAppendBare(x);
        }

        // Gs.FrontPendingTag's tag as its own records (BeginGifTag, then PRE PRIM), the cell
        // cleared; for a tag that has no run of its own before the next. Volatile registers
        // clobbered.
        private static void EmitFrontFlushPendingTag(X64Emitter x, int simpleEntry)
        {
            x.SubRspImm32(40);
            x.MovReg64Imm64(R10, (long)Gs.FrontPendingTag);
            x.Mov64(RAX, R10, 0);
            x.MovMem64Imm32(R10, 0, 0);
            x.MovMem64(X64Reg.RSP, 32, RAX);
            x.Test32Imm(RAX, 1);
            int noBegin = x.JzRel32Placeholder();
            x.MovReg32Imm32(RCX, FrontRecordBeginTag);
            x.Xor32RegReg(RDX, RDX);
            x.Xor32RegReg(R8, R8);
            x.PatchRel32(x.CallRel32Placeholder(), simpleEntry);
            x.PatchRel32(noBegin, x.Position);
            x.Mov64(R8, X64Reg.RSP, 32);
            x.Test32Imm(R8, 2);
            int noPrim = x.JzRel32Placeholder();
            x.Shr64Imm(R8, 8);
            x.And32Imm(R8, 0x7FF);
            x.MovReg32Imm32(RCX, FrontRecordRegister);
            x.Xor32RegReg(RDX, RDX);                            // PRIM
            x.PatchRel32(x.CallRel32Placeholder(), simpleEntry);
            x.PatchRel32(noPrim, x.Position);
            x.AddRspImm32(40);
            x.Ret();
        }

        // The run routine (RunFront's contract), the simple-record routine and the pending
        // tag's flush routine the tag subroutine calls, placed after the body.
        private static void EmitFrontAppendRoutines(X64Emitter x)
        {
            EmitFrontAppendRun(x);
            int simpleEntry = x.Position;
            EmitFrontAppendSimple(x);
            int flushEntry = x.Position;
            EmitFrontFlushPendingTag(x, simpleEntry);
            foreach (int c in pendingTagFlushCalls) x.PatchRel32(c, flushEntry);
            pendingTagFlushCalls.Clear();
        }
    }
}
