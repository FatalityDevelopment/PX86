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
    //  walkers -> the GS front end, instruction for instruction, for the shapes a
    //  VU1 packet is made of: GIFtags (PRE PRIM included), PACKED runs the kernels
    //  take (all-A+D, single-register and batchable register lists) and REGLIST runs.
    //  The GS front-end kernels are entered here directly, with the run set up the
    //  way RunFront sets it up, and their exits are serviced by the same managed code
    //  RunFront uses (PS2Vulkan.NativeFrontExit).
    //
    //  Anything else goes back to managed code, unchanged:
    //    - before anything is done (the conditions under which XgkickPath1Staged would
    //      queue the batch, a VU1 worker thread, a disabled path): the whole call is
    //      NativeXgkickPublish's;
    //    - at a run boundary (an IMAGE run, an A+D run holding SIGNAL/FINISH/LABEL, a
    //      per-register PACKED run, a GS call off the direct Vulkan path, an IMAGE
    //      transfer in flight, leftovers, other paths queued): the rest is
    //      Gif.ContinueStagedPath1's, from that qword, with the state exactly as the
    //      managed walk would have left it there;
    //    - after the tail, a FINISH/PATH3 interrupt, the VIF1 wake-up or the end of
    //      the transfer retiring PATH1: Gif.FinishStagedPath1/EndPath1XgkickTransfer.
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
            internal static readonly int CommittedStat = G(nameof(GifRuntimeState.CommittedStat));
            internal static readonly int CommittedCtrl = G(nameof(GifRuntimeState.CommittedCtrl));
            internal static readonly int CommittedMode = G(nameof(GifRuntimeState.CommittedMode));
            internal static readonly int CommittedCnt = G(nameof(GifRuntimeState.CommittedCnt));
            internal static readonly int CommittedTag = G(nameof(GifRuntimeState.CommittedTag));
            internal static readonly int CommittedP3cnt = G(nameof(GifRuntimeState.CommittedP3cnt));
            internal static readonly int CommittedP3tag = G(nameof(GifRuntimeState.CommittedP3tag));
            internal static readonly int Vu1State = G(nameof(GifRuntimeState.Vu1State));
            internal static readonly int GsFront = G(nameof(GifRuntimeState.GsFront));
            internal static readonly int HwRegs = G(nameof(GifRuntimeState.HwRegs));
            internal static readonly int ReglistPairs = G(nameof(GifRuntimeState.ReglistPairs));
            internal static readonly int Vif1GifWait = G(nameof(GifRuntimeState.Vif1GifWait));

            // PATH1's parser state, and PATH3's register count (Path3ActivePacketInProgress).
            internal static readonly int ExpectingTag = P(1, nameof(GifPathNative.ExpectingTag));
            internal static readonly int Nloop = P(1, nameof(GifPathNative.Nloop));
            internal static readonly int Regs = P(1, nameof(GifPathNative.Regs));
            internal static readonly int Format = P(1, nameof(GifPathNative.Format));
            internal static readonly int Eop = P(1, nameof(GifPathNative.Eop));
            internal static readonly int RegIndex = P(1, nameof(GifPathNative.RegIndex));
            internal static readonly int RegsConsumedInLoop = P(1, nameof(GifPathNative.RegsConsumedInLoop));
            internal static readonly int SingleReg = P(1, nameof(GifPathNative.SingleReg));
            internal static readonly int RegList = P(1, nameof(GifPathNative.RegList));
            internal static readonly int DecodeKeyRegList = P(1, nameof(GifPathNative.DecodeKeyRegList));
            internal static readonly int DecodeKeyRegsFormat = P(1, nameof(GifPathNative.DecodeKeyRegsFormat));
            internal static readonly int DecodeKeyValid = P(1, nameof(GifPathNative.DecodeKeyValid));
            internal static readonly int BatchablePackedPattern = P(1, nameof(GifPathNative.BatchablePackedPattern));
            internal static readonly int AllAdPattern = P(1, nameof(GifPathNative.AllAdPattern));
            internal static readonly int DecodedRegs = P(1, nameof(GifPathNative.DecodedRegs));
            internal static readonly int Path3Regs = P(3, nameof(GifPathNative.Regs));

            // PS2Vulkan.GsFrontState.
            private static int F(string f) => (int)Marshal.OffsetOf<Gs.GsFrontState>(f);
            internal static readonly int FRun = F(nameof(Gs.GsFrontState.Run));
            internal static readonly int FPendItems = F(nameof(Gs.GsFrontState.PendItems));
            internal static readonly int FPendCount = F(nameof(Gs.GsFrontState.PendCount));
            internal static readonly int FPendCapacity = F(nameof(Gs.GsFrontState.PendCapacity));
            internal static readonly int FLastBase = F(nameof(Gs.GsFrontState.LastPopulatedFrameBase));
            internal static readonly int FFrameDirty = F(nameof(Gs.GsFrontState.FrameDirty));
            internal static readonly int FNoRender = F(nameof(Gs.GsFrontState.NoRender));
            internal static readonly int FVkEnabled = F(nameof(Gs.GsFrontState.VkEnabled));
            internal static readonly int FHasRenderer = F(nameof(Gs.GsFrontState.HasRenderer));
            internal static readonly int FVkDisposed = F(nameof(Gs.GsFrontState.VkDisposed));
            internal static readonly int FHasPendingRestore = F(nameof(Gs.GsFrontState.HasPendingRestore));
            internal static readonly int FVkFrameActive = F(nameof(Gs.GsFrontState.VkFrameActive));
            internal static readonly int FRasterize = F(nameof(Gs.GsFrontState.RasterizeCurrentFrame));
            internal static readonly int FDebugLight = F(nameof(Gs.GsFrontState.DebugGraphicsLightMode));
            internal static readonly int FDebugSkip = F(nameof(Gs.GsFrontState.DebugSkipPrimitiveRasterization));
            internal static readonly int FDebugRender = F(nameof(Gs.GsFrontState.DebugRenderCurrentFrame));
            internal static readonly int FGsFinishPending = F(nameof(Gs.GsFrontState.GsFinishPending));
            internal static readonly int FImageActive = F(nameof(Gs.GsFrontState.ImageActive));
            internal static readonly int FFlags = F(nameof(Gs.GsFrontState.Flags));
            internal static readonly int FEpoch = F(nameof(Gs.GsFrontState.Epoch));
            internal static readonly int FClutElide = F(nameof(Gs.GsFrontState.ClutElide));
            internal static readonly int FCtx = F(nameof(Gs.GsFrontState.Ctx));
            internal static readonly int FVr = F(nameof(Gs.GsFrontState.Vr));
            internal static readonly int FPs = F(nameof(Gs.GsFrontState.Ps));
            internal static readonly int FPackedKernel = F(nameof(Gs.GsFrontState.PackedKernel));
            internal static readonly int FAdKernel = F(nameof(Gs.GsFrontState.AdKernel));

            // GsPackedRun, the vertex registers and the frame context (the kernel's own table).
            internal static readonly int RMode = (int)Marshal.OffsetOf<Gs.GsPackedRun>(nameof(Gs.GsPackedRun.Mode));
            internal static readonly int CtxFbp = Gs.Pk.CtxField["FBP"];
            internal static readonly int CtxFbw = Gs.Pk.CtxField["FBW"];
            internal static readonly int CtxScax0 = Gs.Pk.CtxField["SCAX0"];
            internal static readonly int CtxScax1 = Gs.Pk.CtxField["SCAX1"];
            internal static readonly int CtxScay0 = Gs.Pk.CtxField["SCAY0"];
            internal static readonly int CtxScay1 = Gs.Pk.CtxField["SCAY1"];

            // VU1.RuntimeState.
            private static int V(string f) => (int)Marshal.OffsetOf<PX86.PS2Emulator.VU.VU1.VU1.RuntimeState>(f);
            internal static readonly int VEndPacket = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickEndPacket));
            internal static readonly int VQwordsRemaining = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickQwordsRemaining));
            internal static readonly int VTransferable = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickTransferable));
            internal static readonly int VEnabled = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickEnabled));
            internal static readonly int VCountPending = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickCountPending));
            internal static readonly int VAdmissionOpen = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickAdmissionOpen));
            internal static readonly int VAdmissionAllowed = V(nameof(PX86.PS2Emulator.VU.VU1.VU1.RuntimeState.XgkickAdmissionAllowed));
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
        internal static readonly ulong* CurrentState = (ulong*)NativeMemory.AllocZeroed(8);
        private static void* _publish;

        // Section starts, for the profiler's region labels.
        private static readonly List<(string Name, int Offset)> marks = new(); // DIAG
        private static void Mark(X64Emitter x, string name) => marks.Add((name, x.Position)); // DIAG

        internal static void* BuildPath1Publish()
        {
            var x = new X64Emitter();
            var toManaged = new List<int>();
            var toHandover = new List<int>();
            Mark(x, "precheck"); // DIAG

            long managedPublish = (long)(delegate* unmanaged[Cdecl]<int, ulong*, void>)&PX86.PS2Emulator.VU.VU1.VU1_JITx86.NativeXgkickPublish;
            long resume = (long)(delegate* unmanaged[Cdecl]<int, ulong*, int, int, void>)&PX86.PS2Emulator.VU.VU1.VU1_JITx86.NativeXgkickPublishResume;
            long finish = (long)(delegate* unmanaged[Cdecl]<int, void>)&PX86.PS2Emulator.VU.VU1.VU1_JITx86.NativeXgkickPublishFinish;

            // ---- before anything is touched: what XgkickPath1Staged would queue, and
            // what only managed code can do, is NativeXgkickPublish's whole call. RCX and
            // RDX are still the arguments, so it is a tail jump. ----
            x.MovReg64Imm64(R11, (long)CurrentState);
            x.Mov64(R11, R11, 0);
            x.Test64RegReg(R11, R11); toManaged.Add(x.JzRel32Placeholder());
            x.CmpMem64Imm8(R11, P1.GsFront, 0); toManaged.Add(x.JeRel32Placeholder());
            x.CmpMem64Imm8(R11, P1.Vu1State, 0); toManaged.Add(x.JeRel32Placeholder());
            x.CmpMem64Imm8(R11, P1.ReglistPairs, 0); toManaged.Add(x.JeRel32Placeholder());
            x.Cmp32Imm(RCX, 0); toManaged.Add(x.JleRel32Placeholder());
            x.Cmp32Imm(RCX, 2048); toManaged.Add(x.JgRel32Placeholder());
            x.CmpMem32Imm8(R11, P1.Path1Concurrent, 0); toManaged.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R11, P1.NoRenderSink, 0); toManaged.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R11, P1.DisabledPathMask);
            x.Test32Imm(RAX, 2); toManaged.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R11, P1.InlineDrainInProgress, 0); toManaged.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R11, P1.Stopped, 0); toManaged.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R11, P1.SignalSchedulerYieldPending, 0); toManaged.Add(x.JnzRel32Placeholder());
            x.CmpMem64Imm8(R11, P1.PresentMark, 0); toManaged.Add(x.JgeRel32Placeholder());
            x.CmpMem32Imm8(R11, P1.Path1Count, 0); toManaged.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R11, P1.ActivePath);
            x.Cmp32Imm(RAX, 1); toManaged.Add(x.JaRel32Placeholder());
            x.CmpMem32Imm8(R11, P1.StatCommitBatchDepth, 0); toManaged.Add(x.JnzRel32Placeholder());

            // ---- frame ----
            Mark(x, "frame"); // DIAG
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

            // ---- NativeXgkickPublish: the final publication tells the GIF the XGKICK has ended ----
            x.CmpMem32Imm8(RDI, P1.VEndPacket, 0);
            int notEnd = x.JzRel32Placeholder();
            x.Mov32(RAX, RDI, P1.VQwordsRemaining);
            x.Cmp32(RAX, RDI, P1.VTransferable);
            int notEnd2 = x.JnzRel32Placeholder();
            x.Or32Imm(RSI, 2);
            x.MovMem32Imm32(RDI, P1.VEnabled, 0);
            x.PatchRel32(notEnd, x.Position);
            x.PatchRel32(notEnd2, x.Position);

            // ---- XgkickPath1Staged's prologue ----
            x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 1);
            x.MovMem32Imm32(R15, P1.Path1Queued, 1);
            x.MovMem32Imm32(R15, P1.StatCommitBatchDepth, 1);

            // Subroutine entry points, emitted after the body.
            var callRunFront = new List<int>();
            var callTag = new List<int>();

            // ---- the idle tag step ----
            Mark(x, "idle tag"); // DIAG
            var toHandoverTag = new List<int>();
            x.CmpMem32Imm8(R15, P1.ActivePath, 0);
            int notIdle = x.JnzRel32Placeholder();
            EmitTagGate(x, toHandoverTag);
            x.MovReg32Reg32(RAX, R12);
            x.Sub32Imm(RAX, 1);
            x.MovMem32(R15, P1.Path1StagedPending, RAX);
            callTag.Add(x.CallRel32Placeholder());
            x.MovReg32Imm32(RBX, 1);
            x.Or32Imm(RSI, 1);
            x.PatchRel32(notIdle, x.Position);

            // ---- the run walk (ContinueStagedPath1 -> DrainOneRun) ----
            var toAfterLoop = new List<int>();
            x.Cmp32RegReg(RBX, R12); toAfterLoop.Add(x.JgeRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.ActivePath, 1); toAfterLoop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Stopped, 0); toAfterLoop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); toAfterLoop.Add(x.JnzRel32Placeholder());
            x.MovReg32Reg32(RAX, R12);
            x.Sub32RegReg(RAX, RBX);
            x.MovMem32(R15, P1.Path1StagedPending, RAX);

            int loopTop = x.Position;
            Mark(x, "walk"); // DIAG
            x.Cmp32RegReg(RBX, R12); toAfterLoop.Add(x.JgeRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.ActivePath, 1); toAfterLoop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Stopped, 0); toAfterLoop.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); toAfterLoop.Add(x.JnzRel32Placeholder());

            // A qword none of the run walkers takes -- the path wants a tag -- goes
            // through WriteFifo128ForPath.
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
            int tagQword = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Nloop, 0);
            int tagQword2 = x.JzRel32Placeholder();
            x.Mov32(RAX, R15, P1.Format);
            x.Cmp32Imm(RAX, 2); toHandover.Add(x.JaeRel32Placeholder());     // IMAGE: TryDrainImageRun
            x.Cmp32Imm(RAX, 1);
            int reglist = x.JeRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Regs, 1);
            int common = x.JnzRel32Placeholder();

            Mark(x, "single"); // DIAG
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
            x.Cmp32Imm(RAX, RegNop); toHandover.Add(x.JeRel32Placeholder());  // per-qword NOPs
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
            x.PatchRel32(singleTail, x.Position);
            x.Mov32(RAX, R15, P1.Nloop);
            x.Sub32RegReg(RAX, RBP);
            x.MovMem32(R15, P1.Nloop, RAX);
            int toRunTail = x.JmpRel32Placeholder();

            // ---- TryDrainCommonPackedRun ----
            x.PatchRel32(common, x.Position);
            Mark(x, "common"); // DIAG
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
            x.CmpMem32Imm8(R15, P1.BatchablePackedPattern, 0); toHandover.Add(x.JzRel32Placeholder());  // per-qword
            EmitGate(x, toHandover);
            EmitRunWords(x);
            x.Xor32RegReg(RCX, RCX);
            x.MovReg32Reg32(R8, RBP);
            x.Lea64(R9, R15, P1.DecodedRegs);
            x.Mov32(R10, R15, P1.Regs);
            x.Mov32(R11, R15, P1.RegIndex);
            callRunFront.Add(x.CallRel32Placeholder());
            x.PatchRel32(commonSlots, x.Position);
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

            // ---- TryDrainReglistRun ----
            x.PatchRel32(reglist, x.Position);
            Mark(x, "reglist"); // DIAG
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
            Mark(x, "run tail"); // DIAG
            x.Mov32(RAX, R15, P1.Nloop);
            x.MovMem32(R15, P1.Cnt, RAX);
            x.Test64RegReg(RAX, RAX);
            int payloadContinues = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
            EmitCompletePath1(x);
            x.PatchRel32(payloadContinues, x.Position);
            x.Add32RegReg(RBX, RBP);
            x.Or32Imm(RSI, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            // ---- a tag qword inside the walk ----
            x.PatchRel32(tagQword, x.Position);
            x.PatchRel32(tagQword2, x.Position);
            Mark(x, "tag in walk"); // DIAG
            EmitTagGate(x, toHandover);
            callTag.Add(x.CallRel32Placeholder());
            x.Add32Imm(RBX, 1);
            x.Or32Imm(RSI, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), loopTop);

            Mark(x, "tail"); // DIAG
            // ---- after the walk ----
            foreach (int j in toAfterLoop) x.PatchRel32(j, x.Position);
            // Leftovers (a packet ended inside the batch) go to the ring: managed.
            x.Cmp32RegReg(RBX, R12); toHandover.Add(x.JlRel32Placeholder());
            x.MovMem32Imm32(R15, P1.Path1StagedPending, 0);
            x.CmpMem32Imm8(R15, P1.Path1Count, 0); toHandover.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path2Count, 0); toHandover.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path3Count, 0); toHandover.Add(x.JnzRel32Placeholder());

            // ---- the tail, nothing else queued ----
            // activePath == 1 && !XgkickActive: TryFinishEndedPath1Xgkick.
            var skipFinish = new List<int>();
            x.CmpMem32Imm8(R15, P1.ActivePath, 1); skipFinish.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RDI, P1.VEnabled, 0); skipFinish.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.SignalStalled, 0); skipFinish.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1StagedPending, 0); skipFinish.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1Count, 0); skipFinish.Add(x.JnzRel32Placeholder());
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

            // UpdateQueuedFlagsAndFifo.
            EmitQueuedFlag(x, P1.Path1Count, P1.Path1Queued);
            EmitQueuedFlag(x, P1.Path2Count, P1.Path2Queued);
            EmitQueuedFlag(x, P1.Path3Count, P1.Path3Queued);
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

            Mark(x, "commit"); // DIAG
            // EndStatCommitBatch: the deferred commit.
            x.MovMem32Imm32(R15, P1.StatCommitBatchDepth, 0);
            x.MovMem32Imm32(R15, P1.StatCommitPending, 0);
            EmitCommitStat(x);
            x.MovMem32Imm32(R15, P1.InlineDrainInProgress, 0);

            x.MovReg64Imm64(RAX, (long)Diagnostics.NativeXgkick); // DIAG
            x.AddMem64Imm8(RAX, 0, 1); // DIAG
            x.Mov64(RCX, RAX, 8); // DIAG
            x.Add64RegReg(RCX, R12); // DIAG
            x.MovMem64(RAX, 8, RCX); // DIAG

            Mark(x, "finish"); // DIAG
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
            x.MovReg32Reg32(RCX, RSI);
            x.MovReg64Imm64(RAX, finish);
            x.CallReg(RAX);
            int toEpilogue = x.JmpRel32Placeholder();
            foreach (int j in noFinish) x.PatchRel32(j, x.Position);
            x.MovMem32Imm32(RDI, P1.VCountPending, 0);
            var toEpilogues = new List<int> { toEpilogue };
            toEpilogues.Add(x.JmpRel32Placeholder());

            Mark(x, "handover"); // DIAG
            // ---- hand the rest to ContinueStagedPath1 ----
            foreach (int j in toHandoverTag) x.PatchRel32(j, x.Position);
            x.Or32Imm(RSI, 4);
            foreach (int j in toHandover) x.PatchRel32(j, x.Position);
            x.MovReg32Reg32(RCX, R12);
            x.MovReg64Reg64(RDX, R13);
            x.MovReg32Reg32(R8, RBX);
            x.MovReg32Reg32(R9, RSI);
            x.MovReg64Imm64(RAX, resume);
            x.CallReg(RAX);

            foreach (int j in toEpilogues) x.PatchRel32(j, x.Position);
            // The GIF's PATH1 admission as it now stands, for VU1's drain (which cleared its
            // remembered one before calling): open exactly when CanAcceptPath1X86 would return
            // the whole 16-qword window -- no consumer (or PATH1 masked), or nothing pending,
            // owned, or queued. Read after everything this call did, so it is what the drain's
            // own admission call would read next.
            {
                var open = new List<int>();
                var closed = new List<int>();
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

            Mark(x, "managed"); // DIAG
            // ---- the whole call is managed ----
            foreach (int j in toManaged) x.PatchRel32(j, x.Position);
            x.MovReg64Imm64(RAX, managedPublish);
            x.JmpReg(RAX);

            // ---- subroutines ----
            int tagEntry = x.Position;
            Mark(x, "tag sub"); // DIAG
            EmitTagSubroutine(x, callRunFront);
            int runFrontEntry = x.Position;
            Mark(x, "run setup"); // DIAG
            EmitRunFrontSubroutine(x);
            foreach (int c in callTag) x.PatchRel32(c, tagEntry);
            foreach (int c in callRunFront) x.PatchRel32(c, runFrontEntry);

            IntPtr entry = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(entry, "GIF PATH1 publish", marks.ConvertAll(m => m.Name).ToArray(), marks.ConvertAll(m => m.Offset).ToArray()); // DIAG
            return (void*)entry;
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
            x.Mov32(RAX, RDX, 8);
            x.And32Imm(RAX, 0x7F);
            x.Sub32Imm(RAX, 0x60);
            x.Cmp32Imm(RAX, 2);
            toHandover.Add(x.JbeRel32Placeholder());
            x.Add64Imm(RDX, 16);
            x.Sub32Imm(RCX, 1);
            x.PatchRel32(x.JnzRel32Placeholder(), scan);
        }

        // The GIF entry points' direct-Vulkan test (noRender, vkEnabled, vkRenderer,
        // SkipPrimitiveRasterization), the emitted kernels, and no IMAGE transfer in
        // flight (so the run's ImagePending is 0 without asking the queue).
        private static void EmitGate(X64Emitter x, List<int> fail)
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
            x.CmpMem64Imm8(R14, P1.FPackedKernel, 0); fail.Add(x.JeRel32Placeholder());
            x.CmpMem64Imm8(R14, P1.FAdKernel, 0); fail.Add(x.JeRel32Placeholder());
            x.Mov64(RAX, R14, P1.FImageActive);
            x.Test64RegReg(RAX, RAX); fail.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(RAX, 0, 0); fail.Add(x.JnzRel32Placeholder());
            // CurrentScissorRejectsAllPixels.
            EmitCurrentContext(x, RAX);
            x.Mov32(RCX, RAX, P1.CtxScax1);
            x.Cmp32(RCX, RAX, P1.CtxScax0); fail.Add(x.JlRel32Placeholder());
            x.Mov32(RCX, RAX, P1.CtxScay1);
            x.Cmp32(RCX, RAX, P1.CtxScay0); fail.Add(x.JlRel32Placeholder());
        }

        // dst = &Context[CurrentContext]: bit 9 of the attribute source PRMODECONT.AC picks.
        // Clobbers RCX, RDX.
        private static void EmitCurrentContext(X64Emitter x, X64Reg dst)
        {
            x.Mov64(RDX, R14, P1.FVr);
            x.Mov64(RCX, RDX, Gs.Pk.PRMODECONT);
            x.Test32Imm(RCX, 1);
            x.Mov64(RCX, RDX, Gs.Pk.PRIM);
            int usePrim = x.JnzRel32Placeholder();
            x.Mov64(RCX, RDX, Gs.Pk.PRMODE);
            x.PatchRel32(usePrim, x.Position);
            x.Shr64Imm(RCX, 9);
            x.Mov64(dst, R14, P1.FCtx);
            x.Test32Imm(RCX, 1);
            int ctx0 = x.JzRel32Placeholder();
            x.Add64Imm(dst, Gs.Pk.CtxSize);
            x.PatchRel32(ctx0, x.Position);
        }

        // The tag at qword EBX writes PRIM through the A+D kernel when it carries PRE on a
        // PACKED payload: that needs the direct-Vulkan path, tested before the tag is taken.
        private static void EmitTagGate(X64Emitter x, List<int> fail)
        {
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
        }

        // CompletePathPayload(1) at NLOOP 0.
        private static void EmitCompletePath1(X64Emitter x)
        {
            x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
            x.MovMem32Imm32(R15, P1.Cnt, 0);
            x.CmpMem32Imm8(R15, P1.Eop, 0);
            int eop = x.JnzRel32Placeholder();
            // No EOP: PATH1 keeps the GIF; P1Q while PATH1 input remains.
            x.MovMem32Imm32(R15, P1.ActivePath, 1);
            x.Xor32RegReg(RAX, RAX);
            x.CmpMem32Imm8(R15, P1.Path1Count, 0);
            int queued = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path1StagedPending, 0);
            int notQueued = x.JzRel32Placeholder();
            x.PatchRel32(queued, x.Position);
            x.MovReg32Imm32(RAX, 1);
            x.PatchRel32(notQueued, x.Position);
            x.MovMem32(R15, P1.Path1Queued, RAX);
            int done = x.JmpRel32Placeholder();
            x.PatchRel32(eop, x.Position);
            EmitClearActivePath1(x);
            x.PatchRel32(done, x.Position);
        }

        // ClearActivePathIfComplete(1), NLOOP known 0.
        private static void EmitClearActivePath1(X64Emitter x)
        {
            x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
            x.MovMem32Imm32(R15, P1.Cnt, 0);
            x.CmpMem32Imm8(R15, P1.ActivePath, 1);
            int notOwner = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.ActivePath, 0);
            x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
            x.PatchRel32(notOwner, x.Position);
            x.MovMem32Imm32(R15, P1.Path1Queued, 0);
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

            x.Mov64(R8, R15, P1.HwRegs);
            EmitCommitRegister(x, RAX, P1.CommittedStat, (int)Gif.STAT, loadFrom: -1);
            EmitCommitRegister(x, RAX, P1.CommittedCtrl, (int)Gif.CTRL, P1.Ctrl);
            EmitCommitRegister(x, RAX, P1.CommittedMode, (int)Gif.MODE, P1.Mode);
            for (int i = 0; i < 4; i++)
                EmitCommitRegister(x, RAX, P1.CommittedTag + i * 4, (int)Gif.TAG0 + (i << 4), P1.Tag + i * 4);
            EmitCommitRegister(x, RAX, P1.CommittedCnt, (int)Gif.CNT, P1.Cnt);
            EmitCommitRegister(x, RAX, P1.CommittedP3cnt, (int)Gif.P3CNT, P1.P3cnt);
            EmitCommitRegister(x, RAX, P1.CommittedP3tag, (int)Gif.P3TAG, P1.P3tag);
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

        // if (value != committed) { HW_REGS[offset >> 2] = value; committed = value; }
        // R8 holds RAM.HW_REGS; the value is loaded from loadFrom (or is in r already).
        private static void EmitCommitRegister(X64Emitter x, X64Reg r, int committed, int hwOffset, int loadFrom)
        {
            // Stored whether or not it changed: the register file then holds the same value
            // the compare-and-store left, without a branch on values (TAG, CNT) that change
            // every packet and do not predict.
            if (loadFrom >= 0)
                x.Mov32(r, R15, loadFrom);
            x.MovMem32(R8, hwOffset, r);
            x.MovMem32(R15, committed, r);
        }

        // WriteFifo128ForPath(tag qword at EBX, PATH1): WriteQword128 -> CaptureTagWords,
        // DecodeGifTag (register list decode, BeginGifTag, PRE PRIM), the FIFO count, and
        // the payload completed at once for NLOOP 0. Volatile registers only.
        private static void EmitTagSubroutine(X64Emitter x, List<int> callRunFront)
        {
            x.SubRspImm32(40);
            x.MovReg64Reg64(RAX, RBX);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RAX, R13);
            x.Mov64(RCX, RAX, 0);                    // lo: w0 | w1 << 32
            x.Mov64(RDX, RAX, 8);                    // hi: the register list

            x.MovMem32Imm32(R15, P1.ActivePath, 1);
            x.Mov32(R8, R15, P1.FifoQwc);
            x.Cmp32Imm(R8, 16);
            int full = x.JgeRel32Placeholder();
            x.Add32Imm(R8, 1);
            x.MovMem32(R15, P1.FifoQwc, R8);
            x.PatchRel32(full, x.Position);

            // CaptureTagWords.
            x.MovMem32(R15, P1.Tag, RCX);
            x.MovReg64Reg64(R8, RCX);
            x.Shr64Imm(R8, 32);
            x.MovMem32(R15, P1.Tag + 4, R8);
            x.MovMem32(R15, P1.Tag + 8, RDX);
            x.MovReg64Reg64(R8, RDX);
            x.Shr64Imm(R8, 32);
            x.MovMem32(R15, P1.Tag + 12, R8);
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
            x.Test64RegReg(R10, R10);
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
            Mark(x, "tag decode"); // DIAG
            // DecodeGifRegisterList.
            x.MovMem32Imm32(R15, P1.DecodeKeyValid, 1);
            x.MovMem64(R15, P1.DecodeKeyRegList, RDX);
            x.MovMem32(R15, P1.DecodeKeyRegsFormat, R11);
            x.MovReg64Reg64(RAX, RDX);
            for (int i = 0; i < 16; i++)
            {
                x.MovReg32Reg32(R11, RAX);
                x.And32Imm(R11, 0xF);
                x.MovMem8FromReg8(R15, P1.DecodedRegs + i, R11);
                x.Shr64Imm(RAX, 4);
            }
            x.MovReg32Reg32(R11, RDX);
            x.And32Imm(R11, 0xF);
            x.MovMem32(R15, P1.SingleReg, R11);
            // R8D AllAdPattern, R11D BatchablePackedPattern, over the first NREG descriptors.
            x.Xor32RegReg(R8, R8);
            x.Xor32RegReg(R11, R11);
            x.Test64RegReg(R9, R9);
            int flagsDone = x.JnzRel32Placeholder();
            x.MovReg32Imm32(R11, 1);
            x.Cmp32Imm(R10, 2);
            int noAd = x.JlRel32Placeholder();
            x.MovReg32Imm32(R8, 1);
            x.PatchRel32(noAd, x.Position);
            x.Xor32RegReg(RDX, RDX);
            int descTop = x.Position;
            x.Cmp32RegReg(RDX, R10);
            int descDone = x.JgeRel32Placeholder();
            x.Movzx32FromMem8BaseIndexDisp(RAX, R15, RDX, P1.DecodedRegs);
            x.Cmp32Imm(RAX, RegAd);
            int isAd = x.JeRel32Placeholder();
            x.Xor32RegReg(R8, R8);
            x.PatchRel32(isAd, x.Position);
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg32Imm32(RAX, BatchableRegMask);
            x.Shr32Cl(RAX);
            x.And32Imm(RAX, 1);
            x.And32RegReg(R11, RAX);
            x.Add32Imm(RDX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), descTop);
            x.PatchRel32(descDone, x.Position);
            x.PatchRel32(flagsDone, x.Position);
            x.MovMem32(R15, P1.AllAdPattern, R8);
            x.MovMem32(R15, P1.BatchablePackedPattern, R11);
            x.MovReg64Reg64(RAX, RBX);
            x.Shl64Imm(RAX, 4);
            x.Add64RegReg(RAX, R13);
            x.Mov64(RCX, RAX, 0);
            x.Mov32(R8, R15, P1.Nloop);
            x.Mov32(R9, R15, P1.Format);
            x.PatchRel32(decoded, x.Position);

            Mark(x, "tag PRE"); // DIAG
            // BeginGifTag and PRE PRIM, for a tag with a payload.
            x.Test64RegReg(R8, R8);
            int noPayload = x.JzRel32Placeholder();
            x.Mov64(RAX, R14, P1.FVr);
            x.MovMem32Imm32(RAX, Gs.Pk.PackedQBits, 0x3F800000);
            x.Test64RegReg(R9, R9);
            int noPre = x.JnzRel32Placeholder();
            x.MovReg64Reg64(RAX, RCX);
            x.Shr64Imm(RAX, 46);
            x.Test32Imm(RAX, 1);
            int noPre2 = x.JzRel32Placeholder();
            // WriteGifRegister(PRIM, (w1 >> 15) & 0x7FF), as the A+D kernel applies it
            // (ApplyPrimFront): PRIM stored (whole under PRMODECONT.AC, else its type), the
            // draw-cache dirty bits for an attribute/class or context change, the vertex FIFO
            // reset to the new type. R8D (NLOOP) is kept.
            x.MovReg64Reg64(RAX, RCX);
            x.Shr64Imm(RAX, 47);
            x.And32Imm(RAX, 0x7FF);
            x.Mov64(RDX, R14, P1.FVr);
            x.Mov64(R10, RDX, Gs.Pk.PRMODECONT);
            x.And32Imm(R10, 1);                                   // AC
            x.Mov64(R11, RDX, Gs.Pk.PRIM);                        // PRIM before
            // RCX = EffectivePrim before.
            x.MovReg64Reg64(RCX, R11);
            x.Test32Imm(R10, 1);
            int beforeAttr = x.JnzRel32Placeholder();
            x.Mov64(RCX, RDX, Gs.Pk.PRMODE);
            x.PatchRel32(beforeAttr, x.Position);
            x.And32Imm(RCX, 0x7F8);
            x.MovReg32Reg32(R9, R11);
            x.And32Imm(R9, 7);
            x.Or32RegReg(RCX, R9);
            // PRIM = value (AC) or (PRIM & ~7) | type.
            x.Test32Imm(R10, 1);
            int storeWhole = x.JnzRel32Placeholder();
            x.MovReg64Reg64(R9, R11);
            x.And64Imm(R9, -8);
            x.MovReg32Reg32(R11, RAX);
            x.And32Imm(R11, 7);
            x.Or64RegReg(R9, R11);
            x.MovMem64(RDX, Gs.Pk.PRIM, R9);
            int stored = x.JmpRel32Placeholder();
            x.PatchRel32(storeWhole, x.Position);
            x.MovMem64(RDX, Gs.Pk.PRIM, RAX);
            x.PatchRel32(stored, x.Position);
            // R11 = EffectivePrim after, R10D = the new type.
            x.Mov64(R9, RDX, Gs.Pk.PRIM);
            x.MovReg64Reg64(R11, R9);
            x.Test32Imm(R10, 1);
            int afterAttr = x.JnzRel32Placeholder();
            x.Mov64(R11, RDX, Gs.Pk.PRMODE);
            x.PatchRel32(afterAttr, x.Position);
            x.And32Imm(R11, 0x7F8);
            x.MovReg32Reg32(R10, R9);
            x.And32Imm(R10, 7);
            x.Or32RegReg(R11, R10);
            // [RSP+32] = before ^ after.
            x.MovReg32Reg32(RAX, RCX);
            x.Xor32RegReg(RAX, R11);
            x.MovMem32(X64Reg.RSP, 32, RAX);
            x.Test32Imm(RAX, 0x7F8);
            int configDirty = x.JnzRel32Placeholder();
            // Primitive class 0 none, 1 point/line, 2 triangle, 3 sprite: two bits per type.
            x.MovReg32Reg32(R9, RCX);
            x.And32Imm(R9, 7);
            x.MovReg32Reg32(RCX, R9);
            x.Shl32Imm(RCX, 1);
            x.MovReg32Imm32(R9, 0x3A94);
            x.Shr32Cl(R9);
            x.And32Imm(R9, 3);
            x.MovReg32Reg32(RCX, R10);
            x.Shl32Imm(RCX, 1);
            x.MovReg32Imm32(RAX, 0x3A94);
            x.Shr32Cl(RAX);
            x.And32Imm(RAX, 3);
            x.Cmp32RegReg(R9, RAX);
            int sameClass = x.JeRel32Placeholder();
            x.PatchRel32(configDirty, x.Position);
            x.Mov64(RAX, R14, P1.FFlags);
            x.MovMem8Imm8(RAX, Gs.Pk.FlagTextured, 1);
            x.MovMem8Imm8(RAX, Gs.Pk.FlagUntextured, 1);
            x.PatchRel32(sameClass, x.Position);
            x.Mov32(RAX, X64Reg.RSP, 32);
            x.Test32Imm(RAX, 0x200);
            int sameContext = x.JzRel32Placeholder();
            x.Mov64(RAX, R14, P1.FFlags);
            x.MovMem8Imm8(RAX, Gs.Pk.FlagTarget, 1);
            x.PatchRel32(sameContext, x.Position);
            // primitiveStream.Reset(type).
            x.Mov64(RDX, R14, P1.FPs);
            x.MovMem32(RDX, Gs.Pk.PsType, R10);
            x.MovMem32Imm32(RDX, Gs.Pk.PsCount, 0);
            x.MovMem32Imm32(RDX, Gs.Pk.PsStripParity, 0);
            x.MovMem32Imm32(RDX, Gs.Pk.PsFanCount, 0);
            x.MovMem8Imm8(RDX, Gs.Pk.PsRestart, 0);
            x.PatchRel32(noPre, x.Position);
            x.PatchRel32(noPre2, x.Position);
            x.PatchRel32(noPayload, x.Position);

            Mark(x, "tag end"); // DIAG
            // cnt = NLOOP; ExpectingTag = NLOOP == 0; the FIFO slot retired.
            x.MovMem32(R15, P1.Cnt, R8);
            x.Xor32RegReg(RAX, RAX);
            x.Test64RegReg(R8, R8);
            int hasPayload = x.JnzRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            x.PatchRel32(hasPayload, x.Position);
            x.MovMem32(R15, P1.ExpectingTag, RAX);
            x.Mov32(RAX, R15, P1.FifoQwc);
            x.Cmp32Imm(RAX, 0);
            int empty = x.JleRel32Placeholder();
            x.Sub32Imm(RAX, 1);
            x.MovMem32(R15, P1.FifoQwc, RAX);
            x.PatchRel32(empty, x.Position);
            x.Test64RegReg(R8, R8);
            int ret = x.JnzRel32Placeholder();
            EmitCompletePath1(x);
            x.PatchRel32(ret, x.Position);
            x.AddRspImm32(40);
            x.Ret();
        }

        // RunFront(ECX mode, RDX words, R8D qwords, R9 register list, R10D its count,
        // R11D first register): the run set up as RunFront and LoadPackedRunContext/
        // LoadPackedRunBatch set it up, the kernel entered until it is done, each exit
        // serviced by NativeFrontExit, and the frame marked as RunFront marks it.
        private static void EmitRunFrontSubroutine(X64Emitter x)
        {
            long frontExit = (long)(delegate* unmanaged[Cdecl]<int, int, void>)&Gs.NativeFrontExit;
            long markFrame = (long)(delegate* unmanaged[Cdecl]<void>)&Gs.NativeMarkFrameDirty;

            x.SubRspImm32(40);
            x.Mov64(RAX, R14, P1.FRun);
            x.MovMem32(RAX, P1.RMode, RCX);
            x.MovMem64(RAX, Gs.Pk.Words, RDX);
            x.MovMem64(RAX, Gs.Pk.Regs, R9);
            x.MovMem32(RAX, Gs.Pk.End, R8);
            x.MovMem32(RAX, Gs.Pk.RegIndex, R11);
            x.MovMem32(RAX, Gs.Pk.RegCount, R10);
            x.Mov64(RDX, R14, P1.FVr); x.MovMem64(RAX, Gs.Pk.Vr, RDX);
            x.Mov64(RDX, R14, P1.FPs); x.MovMem64(RAX, Gs.Pk.Ps, RDX);
            x.Mov64(RDX, R14, P1.FFlags); x.MovMem64(RAX, Gs.Pk.Flags, RDX);
            x.Mov64(RDX, R14, P1.FEpoch); x.MovMem64(RAX, Gs.Pk.Epoch, RDX);
            x.Mov64(RDX, R14, P1.FClutElide); x.MovMem64(RAX, Gs.Pk.ClutElide, RDX);
            x.Mov64(RDX, R14, P1.FCtx); x.MovMem64(RAX, Gs.Pk.Ctx, RDX);
            x.MovMem32Imm32(RAX, Gs.Pk.Q, 0);
            x.MovMem32Imm32(RAX, Gs.Pk.Prepared, 0);
            x.MovMem32Imm32(RAX, Gs.Pk.PrepareFailedQ, -1);
            x.MovMem32Imm32(RAX, Gs.Pk.Drew, 0);

            // LoadPackedRunContext.
            x.Mov64(RDX, R14, P1.FVr);
            x.Mov64(RCX, RDX, Gs.Pk.PRIM);
            x.MovReg64Reg64(R9, RCX);                            // the attribute source
            x.Mov64(R8, RDX, Gs.Pk.PRMODECONT);
            x.Test32Imm(R8, 1);
            int usePrim = x.JnzRel32Placeholder();
            x.Mov64(R9, RDX, Gs.Pk.PRMODE);
            x.PatchRel32(usePrim, x.Position);
            x.MovReg32Reg32(R10, RCX);
            x.And32Imm(R10, 7);
            x.MovMem32(RAX, Gs.Pk.PrimType, R10);
            x.MovReg64Reg64(R10, R9);
            x.Shr64Imm(R10, 8);
            x.And32Imm(R10, 1);
            x.MovMem32(RAX, Gs.Pk.UseUV, R10);
            x.Shr64Imm(R9, 9);
            x.Mov64(R10, R14, P1.FCtx);
            x.Test32Imm(R9, 1);
            int ctx0 = x.JzRel32Placeholder();
            x.Add64Imm(R10, Gs.Pk.CtxSize);
            x.PatchRel32(ctx0, x.Position);
            x.MovMem64(RAX, Gs.Pk.CtxCur, R10);
            x.Mov32(R11, R14, P1.FLastBase);
            x.MovMem32(RAX, Gs.Pk.LastBase, R11);
            x.Mov32(R11, R10, Gs.Pk.CtxOfx);
            x.MovMem32(RAX, Gs.Pk.Ofx, R11);
            x.Mov32(R11, R10, Gs.Pk.CtxOfy);
            x.Mov64(R8, RDX, Gs.Pk.SMODE2);
            x.And32Imm(R8, 3);
            x.Cmp32Imm(R8, 3);
            int notField = x.JnzRel32Placeholder();
            x.And32Imm(R11, ~0xF);
            x.PatchRel32(notField, x.Position);
            x.MovMem32(RAX, Gs.Pk.Ofy, R11);
            var notReady = new List<int>();
            x.Xor32RegReg(R11, R11);
            x.CmpMem32Imm8(R14, P1.FVkEnabled, 0); notReady.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FVkDisposed, 0); notReady.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FHasRenderer, 0); notReady.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FHasPendingRestore, 0); notReady.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R14, P1.FVkFrameActive, 0); notReady.Add(x.JzRel32Placeholder());
            x.MovReg32Imm32(R11, 1);
            foreach (int j in notReady) x.PatchRel32(j, x.Position);
            x.MovMem32(RAX, Gs.Pk.FrameReady, R11);
            x.MovMem32Imm32(RAX, Gs.Pk.ImagePending, 0);
            // LoadPackedRunBatch.
            x.Mov64(RDX, R14, P1.FPendItems); x.MovMem64(RAX, Gs.Pk.Items, RDX);
            x.Mov32(RDX, R14, P1.FPendCount); x.MovMem32(RAX, Gs.Pk.PendCount, RDX);
            x.Mov32(RDX, R14, P1.FPendCapacity); x.MovMem32(RAX, Gs.Pk.PendCapacity, RDX);

            // The kernel, re-entered after every exit at the same qword.
            int kernelLoop = x.Position;
            Mark(x, "kernel"); // DIAG
            x.Mov64(RCX, R14, P1.FRun);
            x.Mov64(RAX, R14, P1.FPackedKernel);
            x.CmpMem32Imm8(RCX, P1.RMode, 0);
            int packed = x.JzRel32Placeholder();
            x.Mov64(RAX, R14, P1.FAdKernel);
            x.PatchRel32(packed, x.Position);
            x.CallReg(RAX);
            x.Mov64(RCX, R14, P1.FRun);
            x.Mov32(RDX, RCX, Gs.Pk.PendCount);
            x.MovMem32(R14, P1.FPendCount, RDX);       // vkPendCount = run->PendCount
            x.Cmp32Imm(RAX, 0);
            int done = x.JzRel32Placeholder();
            x.MovReg32Reg32(RDX, RAX);
            x.Mov32(RCX, RCX, P1.RMode);
            x.MovReg64Imm64(RAX, frontExit);
            x.CallReg(RAX);
            x.PatchRel32(x.JmpRel32Placeholder(), kernelLoop);

            Mark(x, "mark frame"); // DIAG
            // A drawn run marks its frame: PACKED as MarkFrameDirty does (managed only when
            // the frame base moved), A+D only the dirty bit.
            x.PatchRel32(done, x.Position);
            var ret = new List<int>();
            x.CmpMem32Imm8(RCX, Gs.Pk.Drew, 0); ret.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(RCX, P1.RMode, 0);
            int adDrew = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R14, P1.FNoRender, 0); ret.Add(x.JnzRel32Placeholder());
            x.MovMem32Imm32(R14, P1.FFrameDirty, 1);
            EmitCurrentContext(x, RAX);
            x.CmpMem32Imm8(RAX, P1.CtxFbw, 0); ret.Add(x.JzRel32Placeholder());
            x.Mov32(RCX, RAX, P1.CtxFbp);
            x.Shl32Imm(RCX, 13);
            x.And32Imm(RCX, 0x003FFFFF);
            x.Cmp32(RCX, R14, P1.FLastBase); ret.Add(x.JeRel32Placeholder());
            x.MovReg64Imm64(RAX, markFrame);
            x.CallReg(RAX);
            ret.Add(x.JmpRel32Placeholder());
            x.PatchRel32(adDrew, x.Position);
            x.MovMem32Imm32(R14, P1.FFrameDirty, 1);
            foreach (int j in ret) x.PatchRel32(j, x.Position);
            x.AddRspImm32(40);
            x.Ret();
        }
    }
}
