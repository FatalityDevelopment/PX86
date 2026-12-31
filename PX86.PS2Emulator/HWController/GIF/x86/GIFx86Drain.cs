using PX86;
using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using PX86.PS2Emulator.EE;
using static PX86.PS2Emulator.EE.JITx86;
using static PX86.PS2Emulator.EE.JITx86.X64Reg;
using Gs = PX86.PS2Emulator.GS.PS2Vulkan;

namespace PX86.PS2Emulator.HWController
{
    // ============================================================================
    //  The GIF's path drain, emitted: arbitration between PATH1/2/3, the run walk over
    //  each path's ring, the per-qword parser (tags, PACKED, REGLIST, IMAGE, A+D with
    //  SIGNAL/FINISH/LABEL), ownership to EOP, IMT slicing, qword and cycle budgets, the
    //  present point, the STAT batch and its commit, and the PATH3 status retire (a
    //  native event kind). The GIF's state is GifRuntimeState and its rings' native
    //  storage; nothing of it is managed.
    //
    //  What leaves the GIF goes to the GS: while the GS front end runs on its worker
    //  (FrontQueueLive) every run and register write is appended to the front queue here,
    //  as the GS's own queued forms append it; the writes the EE can observe (SIGNAL,
    //  FINISH, LABEL, a TRXDIR that starts a local->host transfer), presentation, FINISH
    //  retirement, and everything while no front queue runs, are calls into the GS.
    //
    //  Entries:
    //    int Drain(int qwordBudget, int cycleBudget, int flags)   flags bit 0: may present
    //        the whole AdvanceQueuedPathsCore; returns the qwords retired
    //    int Step(int path, ulong* words, int qwords, int mode)
    //        mode 0: the run walk over qwords (consumed returned); mode 1: one qword as the
    //        GIF FIFO takes it (WriteQword128)
    //    Path3StatusEventKind's handler: the PATH3 status retire.
    // ============================================================================
    internal static unsafe partial class GIFx86
    {
        internal const int Path3StatusEventKind = 1;

        // ESI in the drain and the step: what the call has done and how it runs.
        private const int DProcessed = 1, DProcessedPath3 = 2, DLive = 0x1000, DMayPresent = 0x2000, DTimed = 0x4000;

        // Core frame locals (X64Reg.RSP-relative).
        private const int LRemaining = 32, LCycle = 36, LRetired = 40, LUncapped = 44, LRetiredBefore = 48,
            LCpq = 52, LFlags = 56, LBuf = 64;
        private const int CoreFrame = 0x58;

        // Stands in for an absent GS front or VU1 state: all zero (nothing pending, nothing
        // in flight, rendering on).
        private static readonly byte* DrainDummy = (byte*)NativeMemory.AlignedAlloc(4096, 64);

        internal static delegate* unmanaged<int, int, int, int> DrainEntry;
        internal static delegate* unmanaged<int, ulong*, int, int, int> StepEntry;
        // StepEntry for code emitted before the drain (the publishes): read at run time.
        internal static readonly long* StepCell = (long*)NativeMemory.AllocZeroed(8);
        private static long path3StatusHandler;
        private static bool _drainBuilt;

        private static class Dr
        {
            private static int G(string f) => (int)Marshal.OffsetOf<GifRuntimeState>(f);
            internal static readonly int HwRegs = G(nameof(GifRuntimeState.HwRegs));
            internal static readonly int Path3StatusGeneration = G(nameof(GifRuntimeState.Path3StatusGeneration));
            private static readonly int[] head = { 0, G(nameof(GifRuntimeState.Path1Head)), G(nameof(GifRuntimeState.Path2Head)), G(nameof(GifRuntimeState.Path3Head)) };
            private static readonly int[] mask = { 0, G(nameof(GifRuntimeState.Path1Mask)), G(nameof(GifRuntimeState.Path2Mask)), G(nameof(GifRuntimeState.Path3Mask)) };
            private static readonly int[] capacity = { 0, G(nameof(GifRuntimeState.Path1Capacity)), G(nameof(GifRuntimeState.Path2Capacity)), G(nameof(GifRuntimeState.Path3Capacity)) };
            private static readonly int[] payload = { 0, G(nameof(GifRuntimeState.Path1Payload)), G(nameof(GifRuntimeState.Path2Payload)), G(nameof(GifRuntimeState.Path3Payload)) };
            internal static readonly int Path2Head = head[2];
            internal static readonly int Path2Flags = G(nameof(GifRuntimeState.Path2Flags));
            internal static int Head(int p) => head[p];
            internal static int Mask(int p) => mask[p];
            internal static int Capacity(int p) => capacity[p];
            internal static int Payload(int p) => payload[p];
        }

        // ---- calls into the GS (the GS is not part of the GIF) ----
        [UnmanagedCallersOnly] private static void GsPresent() => Gs.instance?.PresentPendingVulkanVblankFrame();
        [UnmanagedCallersOnly] private static void GsFinishIrq() => Gs.instance?.FinishIrq();
        [UnmanagedCallersOnly] private static int GsSignal(ulong data) => Gs.instance?.GifSignalReturnStall(data) ?? 0;
        [UnmanagedCallersOnly] private static int GsSignalQueued() => Gs.instance != null && Gs.instance.SignalQueued ? 1 : 0;
        [UnmanagedCallersOnly] private static void GsFinish() => Gs.instance?.QueueGifFinish();
        [UnmanagedCallersOnly] private static void GsLabel(ulong data, ulong mask) => Gs.instance?.GifLabel(data, mask);
        [UnmanagedCallersOnly] private static void GsRegister(uint reg, ulong value) => Gs.instance?.WriteGifRegister(reg, value);
        [UnmanagedCallersOnly] private static void GsRegister128(uint reg, ulong lo, ulong hi) => Gs.instance?.WritePackedRegister128(reg, lo, hi);
        [UnmanagedCallersOnly] private static void GsAd(ulong* words, int qwords) => Gs.instance?.WriteGifAdQwords(words, 0, qwords);
        [UnmanagedCallersOnly] private static void GsPacked(ulong* words, int qwords, byte* regs, int regCount, int start) =>
            Gs.instance?.WritePackedRegisterQwords(words, 0, qwords, regs, regCount, start);
        [UnmanagedCallersOnly] private static void GsImage(ulong* words, int qwords) => Gs.instance?.WriteGifImageQwords(words, 0, qwords);
        [UnmanagedCallersOnly] private static void GsImageQword(ulong lo, ulong hi) => Gs.instance?.WriteGifImageQword(lo, hi);
        [UnmanagedCallersOnly] private static void GsReglist(ulong* pairs, int count) => Gs.instance?.WriteGifReglistPairs(pairs, count);
        [UnmanagedCallersOnly] private static void GsFlushImageRows() => Gs.instance?.FlushVulkanImageTransferRowsForGifInterleave();
        // A tag's GS side while no front queue runs: bit 0 BeginGifTag, bit 1 PRE PRIM (bits 8-18).
        [UnmanagedCallersOnly] private static void GsBeginTag(long bits)
        {
            Gs gs = Gs.instance;
            if (gs == null)
                return;
            if ((bits & 1) != 0)
                gs.BeginGifTag();
            if ((bits & 2) != 0)
                gs.WriteGifRegister(0, (ulong)((bits >> 8) & 0x7FF));
        }

        private static long A(delegate* unmanaged<void> f) => (long)f;
        private static void EmitCall(X64Emitter x, long target)
        {
            x.MovReg64Imm64(RAX, target);
            x.CallReg(RAX);
        }

        private static void Here(X64Emitter x, List<int> jumps)
        {
            foreach (int j in jumps) x.PatchRel32(j, x.Position);
            jumps.Clear();
        }

        private static void Here(X64Emitter x, params int[] jumps)
        {
            foreach (int j in jumps) x.PatchRel32(j, x.Position);
        }

        // Subroutine call sites, patched when each is placed.
        private sealed class Sub
        {
            public readonly List<int> Sites = new();
            public int Entry = -1;
            public void Call(X64Emitter x) => Sites.Add(x.CallRel32Placeholder());
            public void Jump(X64Emitter x) => Sites.Add(x.JmpRel32Placeholder());
            public void Place(X64Emitter x) => Entry = x.Position;
            public void Patch(X64Emitter x) { foreach (int s in Sites) x.PatchRel32(s, Entry); }
        }

        internal static void BuildDrain()
        {
            if (_drainBuilt)
                return;
            NativeMemory.Clear(DrainDummy, 4096);
            int saved = P1.BuildPath;
            try { BuildDrainCore(); }
            finally { P1.BuildPath = saved; }
            _drainBuilt = true;
        }

        private static void BuildDrainCore()
        {
            var x = new X64Emitter();
            marks.Clear();
            pendingTagFlushCalls = new List<int>();
            BeginFrontRoutines();

            var core = new Sub();
            var walk = new[] { null, new Sub(), new Sub(), new Sub() };
            var step = new[] { null, new Sub(), new Sub(), new Sub() };
            var tag = new[] { null, new Sub(), new Sub(), new Sub() };
            var tryFinish = new Sub();
            var adOne = new Sub();
            var dispatchPacked = new Sub();
            var sinkPacked = new Sub();
            var sinkAd = new Sub();
            var sinkImage = new Sub();
            var sinkReglist = new Sub();
            var sinkReg128 = new Sub();
            var sinkRegister = new Sub();
            var sinkImageQword = new Sub();
            var sinkFlushRows = new Sub();
            var simpleD = new Sub();
            var runFront = new Sub();
            var imageAppend = new Sub();

            // ================= Drain =================
            core.Place(x);
            Mark(x, "drain");
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.SubRspImm32(CoreFrame);
            var retZero = new List<int>();
            EmitDrainSetup(x, retZero);
            x.MovMem32(X64Reg.RSP, LFlags, R8);
            x.Test32Imm(R8, 1);
            int noPresentFlag = x.JzRel32Placeholder();
            x.Or32Imm(RSI, DMayPresent);
            Here(x, noPresentFlag);
            x.MovMem32(X64Reg.RSP, LUncapped, RCX);
            x.MovMem32(X64Reg.RSP, LCycle, RDX);
            x.MovMem32Imm32(X64Reg.RSP, LRetired, 0);
            x.MovMem32(X64Reg.RSP, LRemaining, RCX);
            x.Cmp32Imm(RCX, 0); retZero.Add(x.JleRel32Placeholder());

            // The present point: at it (or stopped short of it) the frame is shown now;
            // before it, the budget stops at it.
            {
                x.CmpMem64Imm8(R15, P1.PresentMark, 0);
                int noMark = x.JlRel32Placeholder();
                x.Mov64(RAX, R15, P1.PresentMark);
                x.Sub64(RAX, R15, P1.RetiredTotal);
                x.Cmp64Imm(RAX, 0);
                int atPoint = x.JleRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Stopped, 0);
                int atPoint2 = x.JnzRel32Placeholder();
                x.Movsxd64FromMem32(RCX, X64Reg.RSP, LRemaining);
                x.Cmp64RegReg(RCX, RAX);
                int fits = x.JleRel32Placeholder();
                x.MovMem32(X64Reg.RSP, LRemaining, RAX);
                Here(x, fits);
                int markDone = x.JmpRel32Placeholder();
                Here(x, atPoint, atPoint2);
                x.Test32Imm(RSI, DMayPresent);
                int noPresent = x.JzRel32Placeholder();
                x.MovMem64Imm32(R15, P1.PresentMark, -1);
                EmitCall(x, A(&GsPresent));
                Here(x, noPresent, markDone, noMark);
            }
            x.CmpMem32Imm32(X64Reg.RSP, LCycle, int.MaxValue);
            int untimed = x.JeRel32Placeholder();
            x.Or32Imm(RSI, DTimed);
            Here(x, untimed);

            // SIGNAL/PSE: nothing retires while stopped.
            x.CmpMem32Imm8(R15, P1.Stopped, 0);
            int running = x.JzRel32Placeholder();
            EmitQueuedFlag(x, P1.Path1Count, P1.Path1Queued);
            EmitQueuedFlag(x, P1.Path2Count, P1.Path2Queued);
            EmitQueuedFlag(x, P1.Path3Count, P1.Path3Queued);
            EmitCommitStatMaybeBatched(x);
            retZero.Add(x.JmpRel32Placeholder());
            Here(x, running);
            x.AddMem32Imm32(R15, P1.StatCommitBatchDepth, 1);

            var toAfter = new List<int>();
            var toArb = new List<int>();
            int loop = x.Position;
            Mark(x, "drain loop");
            {
                var locked = new int[4];
                x.Mov32(RAX, R15, P1.ActivePath);
                x.Cmp32Imm(RAX, 1); locked[1] = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 2); locked[2] = x.JeRel32Placeholder();
                x.Cmp32Imm(RAX, 3); locked[3] = x.JeRel32Placeholder();
                toArb.Add(x.JmpRel32Placeholder());
                for (int p = 1; p <= 3; p++)
                {
                    P1.BuildPath = p;
                    Here(x, locked[p]);
                    Mark(x, "locked path " + p);
                    // Runnable: not stopped, no SIGNAL yield, input queued, PATH3 not blocked
                    // and not at an IMT IMAGE slice.
                    var notRunnable = new List<int>();
                    x.CmpMem32Imm8(R15, P1.Stopped, 0); notRunnable.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); notRunnable.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.PathCount, 0); notRunnable.Add(x.JeRel32Placeholder());
                    if (p == 3)
                    {
                        EmitPath3Blocked(x, notRunnable);
                        var notReady = new List<int>();
                        EmitPath3SliceReady(x, notReady);
                        notRunnable.Add(x.JmpRel32Placeholder());
                        Here(x, notReady);
                    }
                    toArb.AddRange(notRunnable);
                    x.Mov32(RAX, X64Reg.RSP, LRetired);
                    x.MovMem32(X64Reg.RSP, LRetiredBefore, RAX);

                    var runsDone = new List<int>();
                    int runLoop = x.Position;
                    x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)p); runsDone.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.PathCount, 0); runsDone.Add(x.JeRel32Placeholder());
                    x.CmpMem32Imm8(X64Reg.RSP, LRemaining, 0); runsDone.Add(x.JleRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.Stopped, 0); runsDone.Add(x.JnzRel32Placeholder());
                    x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); runsDone.Add(x.JnzRel32Placeholder());
                    if (p == 3)
                    {
                        EmitPath3Blocked(x, runsDone);
                        var notReady = new List<int>();
                        EmitPath3SliceReady(x, notReady);
                        runsDone.Add(x.JmpRel32Placeholder());
                        Here(x, notReady);
                    }
                    // The ring's contiguous run, within the budget.
                    x.Mov32(RAX, R15, Dr.Capacity(p));
                    x.Sub32(RAX, R15, Dr.Head(p));
                    x.Mov32(RCX, R15, P1.PathCount);
                    x.Cmp32RegReg(RCX, RAX);
                    int k1 = x.JgeRel32Placeholder();
                    x.MovReg32Reg32(RAX, RCX);
                    Here(x, k1);
                    x.Cmp32(RAX, X64Reg.RSP, LRemaining);
                    int k2 = x.JleRel32Placeholder();
                    x.Mov32(RAX, X64Reg.RSP, LRemaining);
                    Here(x, k2);
                    if (p == 3)
                        EmitPath3Head(x, R13);
                    else
                    {
                        x.Mov64(R13, R15, Dr.Payload(p));
                        x.Mov32(RCX, R15, Dr.Head(p));
                        x.Shl64Imm(RCX, 4);
                        x.Add64RegReg(R13, RCX);
                    }
                    x.MovReg32Reg32(R12, RAX);
                    if (p == 3)
                    {
                        // An IMAGE tag a waiting PATH1/2 may interrupt: only the tag is taken.
                        var noCut = new List<int>();
                        x.CmpMem32Imm8(R15, P1.ExpectingTag, 0); noCut.Add(x.JzRel32Placeholder());
                        x.Mov32(RAX, R15, P1.Mode);
                        x.Test32Imm(RAX, 4); noCut.Add(x.JzRel32Placeholder());
                        x.CmpMem32Imm8(R15, P1.Path1Count, 0);
                        int have = x.JnzRel32Placeholder();
                        EmitCanDrainPath2Head(x, noCut);
                        Here(x, have);
                        x.Mov64(RAX, R13, 0);
                        x.Shr64Imm(RAX, 58);
                        x.And32Imm(RAX, 3);
                        x.Cmp32Imm(RAX, 2); noCut.Add(x.JbRel32Placeholder());
                        x.MovReg32Imm32(R12, 1);
                        Here(x, noCut);
                    }
                    EmitCyclesPerQword(x);
                    x.MovMem32(X64Reg.RSP, LCpq, RAX);
                    x.Test32Imm(RSI, DTimed);
                    int untimedRun = x.JzRel32Placeholder();
                    {
                        // The tag's own work, not crossing its format.
                        x.MovReg32Imm32(RCX, 1);
                        x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
                        int haveTq = x.JnzRel32Placeholder();
                        x.Mov32(RCX, R15, P1.Nloop);
                        x.Mov32(RDX, R15, P1.Regs);
                        x.Imul32RegReg(RDX, RCX);
                        x.Sub32(RDX, R15, P1.RegsConsumedInLoop);
                        x.Mov32(R8, R15, P1.Format);
                        x.Cmp32Imm(R8, 0);
                        int notPacked = x.JnzRel32Placeholder();
                        x.MovReg32Reg32(RCX, RDX);
                        int haveTq2 = x.JmpRel32Placeholder();
                        Here(x, notPacked);
                        x.Cmp32Imm(R8, 1);
                        int haveTq3 = x.JnzRel32Placeholder();
                        x.MovReg32Reg32(RCX, RDX);
                        x.Add32Imm(RCX, 1);
                        x.Shr32Imm(RCX, 1);
                        Here(x, haveTq, haveTq2, haveTq3);
                        x.Cmp32RegReg(R12, RCX);
                        int k3 = x.JleRel32Placeholder();
                        x.MovReg32Reg32(R12, RCX);
                        Here(x, k3);
                        x.Mov32(RDX, X64Reg.RSP, LCycle);
                        x.Mov32(RCX, X64Reg.RSP, LCpq);
                        x.Bsr32RegReg(RCX, RCX);
                        x.Shr32Cl(RDX);
                        x.Cmp32RegReg(R12, RDX);
                        int k4 = x.JleRel32Placeholder();
                        x.MovReg32Reg32(R12, RDX);
                        Here(x, k4);
                        x.Cmp32Imm(R12, 0);
                        int some = x.JgRel32Placeholder();
                        x.MovMem32Imm32(X64Reg.RSP, LRemaining, 0);
                        Here(x, some);
                    }
                    Here(x, untimedRun);
                    x.Cmp32Imm(R12, 0); runsDone.Add(x.JleRel32Placeholder());
                    x.Xor32RegReg(RBX, RBX);
                    walk[p].Call(x);
                    // Consume what the walk took.
                    x.Mov32(RAX, R15, Dr.Head(p));
                    x.Add32RegReg(RAX, RBX);
                    x.And32(RAX, R15, Dr.Mask(p));
                    x.MovMem32(R15, Dr.Head(p), RAX);
                    EmitCountSub(x, p, RBX);
                    x.Test32RegReg(RBX, RBX);
                    int none = x.JzRel32Placeholder();
                    x.Or32Imm(RSI, p == 3 ? DProcessed | DProcessedPath3 : DProcessed);
                    Here(x, none);
                    x.Mov32(RAX, X64Reg.RSP, LRetired);
                    x.Add32RegReg(RAX, RBX);
                    x.MovMem32(X64Reg.RSP, LRetired, RAX);
                    x.Mov32(RAX, X64Reg.RSP, LRemaining);
                    x.Sub32RegReg(RAX, RBX);
                    x.MovMem32(X64Reg.RSP, LRemaining, RAX);
                    x.Test32Imm(RSI, DTimed);
                    int nt = x.JzRel32Placeholder();
                    x.MovReg32Reg32(RAX, RBX);
                    x.Mov32(RCX, X64Reg.RSP, LCpq);
                    x.Imul32RegReg(RAX, RCX);
                    x.Mov32(RCX, X64Reg.RSP, LCycle);
                    x.Sub32RegReg(RCX, RAX);
                    x.MovMem32(X64Reg.RSP, LCycle, RCX);
                    Here(x, nt);
                    x.Cmp32RegReg(RBX, R12); runsDone.Add(x.JnzRel32Placeholder());
                    x.PatchRel32(x.JmpRel32Placeholder(), runLoop);

                    Here(x, runsDone);
                    x.CmpMem32Imm8(X64Reg.RSP, LRemaining, 0); toAfter.Add(x.JleRel32Placeholder());
                    if (p == 3)
                    {
                        // At an IMT IMAGE slice the GIF goes to arbitration.
                        var notReady = new List<int>();
                        EmitPath3SliceReady(x, notReady);
                        toArb.Add(x.JmpRel32Placeholder());
                        Here(x, notReady);
                    }
                    x.Mov32(RAX, X64Reg.RSP, LRetired);
                    x.Cmp32(RAX, X64Reg.RSP, LRetiredBefore);
                    x.PatchRel32(x.JnzRel32Placeholder(), loop);
                    x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)p); toAfter.Add(x.JeRel32Placeholder());
                    x.PatchRel32(x.JmpRel32Placeholder(), loop);
                    toArb.Add(x.JmpRel32Placeholder());
                }
            }

            // ---- arbitration ----
            Here(x, toArb);
            Mark(x, "arbitration");
            x.CmpMem32Imm8(X64Reg.RSP, LRemaining, 0); toAfter.Add(x.JleRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); toAfter.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Stopped, 0); toAfter.Add(x.JnzRel32Placeholder());
            var toPick = new List<int>();
            {
                // A stale ownership is released: the owner's ring empty at a packet's end, a
                // PATH1 transfer whose producer ended, a PATH3 transfer ended between tags.
                x.Mov32(RAX, R15, P1.ActivePath);
                x.Cmp32Imm(RAX, 1);
                int ap2 = x.JnzRel32Placeholder();
                P1.BuildPath = 1;
                x.CmpMem32Imm8(R15, P1.Path1Count, 0);
                int ap1Else = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(RDI, P1.VEnabled, 0);
                int ap1Else2 = x.JnzRel32Placeholder();
                tryFinish.Call(x);
                x.Test32RegReg(RAX, RAX);
                x.PatchRel32(x.JnzRel32Placeholder(), loop);
                toPick.Add(x.JmpRel32Placeholder());
                Here(x, ap1Else, ap1Else2);
                x.CmpMem32Imm8(R15, P1.Path1Count, 0); toPick.Add(x.JnzRel32Placeholder());
                EmitEnded(x, toPick);
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
                toPick.Add(x.JmpRel32Placeholder());

                Here(x, ap2);
                x.Cmp32Imm(RAX, 2);
                int ap3 = x.JnzRel32Placeholder();
                P1.BuildPath = 2;
                x.CmpMem32Imm8(R15, P1.Path2Count, 0); toPick.Add(x.JnzRel32Placeholder());
                EmitEnded(x, toPick);
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
                toPick.Add(x.JmpRel32Placeholder());

                Here(x, ap3);
                x.Cmp32Imm(RAX, 3); toPick.Add(x.JnzRel32Placeholder());
                P1.BuildPath = 3;
                var notEnded = new List<int>();
                x.CmpMem32Imm8(R15, P1.Path3Count, 0); notEnded.Add(x.JnzRel32Placeholder());
                EmitEnded(x, notEnded);
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
                toPick.Add(x.JmpRel32Placeholder());
                Here(x, notEnded);
                // Path3TransferEndedBetweenTags.
                x.CmpMem32Imm8(R15, P1.Path3Count, 0); toPick.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.ExpectingTag, 0); toPick.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Nloop, 0); toPick.Add(x.JnzRel32Placeholder());
                x.Mov64(RAX, R15, Dr.HwRegs);
                x.Mov32(RAX, RAX, 0xA000);
                x.Test32Imm(RAX, 0x100); toPick.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
            }
            Here(x, toPick);
            {
                // R10D: bit 0 PATH1 has input, bit 1 PATH2's head may run, bit 2 PATH3 runnable.
                x.Xor32RegReg(R10, R10);
                x.CmpMem32Imm8(R15, P1.Path1Count, 0);
                int n1 = x.JzRel32Placeholder();
                x.Or32Imm(R10, 1);
                Here(x, n1);
                var no2 = new List<int>();
                EmitCanDrainPath2Head(x, no2);
                x.Or32Imm(R10, 2);
                Here(x, no2);
                var no3 = new List<int>();
                x.CmpMem32Imm8(R15, P1.Path3Count, 0); no3.Add(x.JzRel32Placeholder());
                EmitPath3Blocked(x, no3);
                x.Or32Imm(R10, 4);
                Here(x, no3);
                // R11D: slicing a PATH3 IMAGE.
                x.Xor32RegReg(R11, R11);
                var sel = new List<int>();
                x.Mov32(RAX, R15, P1.ActivePath);
                x.Cmp32Imm(RAX, 1);
                int a2 = x.JnzRel32Placeholder();
                x.And32Imm(R10, 1);
                sel.Add(x.JmpRel32Placeholder());
                Here(x, a2);
                x.Cmp32Imm(RAX, 2);
                int a3 = x.JnzRel32Placeholder();
                x.And32Imm(R10, 2);
                sel.Add(x.JmpRel32Placeholder());
                Here(x, a3);
                x.Cmp32Imm(RAX, 3); sel.Add(x.JnzRel32Placeholder());
                P1.BuildPath = 3;
                var noSlice = new List<int>();
                x.Mov32(RCX, R15, P1.Mode);
                x.Test32Imm(RCX, 4); noSlice.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Format, 2); noSlice.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Nloop, 0); noSlice.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.ExpectingTag, 0); noSlice.Add(x.JnzRel32Placeholder());
                x.Test32Imm(R10, 3); sel.Add(x.JzRel32Placeholder());
                x.MovReg32Imm32(R11, 1);
                sel.Add(x.JmpRel32Placeholder());
                Here(x, noSlice);
                x.And32Imm(R10, 4);
                Here(x, sel);

                var picked = new List<int>();
                x.MovReg32Imm32(RBP, 1);
                x.Test32Imm(R10, 1); picked.Add(x.JnzRel32Placeholder());
                x.MovReg32Imm32(RBP, 2);
                x.Test32Imm(R10, 2); picked.Add(x.JnzRel32Placeholder());
                x.MovReg32Imm32(RBP, 3);
                x.Test32Imm(R10, 4); picked.Add(x.JnzRel32Placeholder());
                toAfter.Add(x.JmpRel32Placeholder());
                Here(x, picked);
                x.Test32RegReg(R11, R11);
                int noFlush = x.JzRel32Placeholder();
                x.Cmp32Imm(RBP, 3);
                int noFlush2 = x.JeRel32Placeholder();
                sinkFlushRows.Call(x);
                Here(x, noFlush, noFlush2);

                var stepDone = new List<int>();
                var sp = new int[4];
                x.Cmp32Imm(RBP, 1); sp[1] = x.JeRel32Placeholder();
                x.Cmp32Imm(RBP, 2); sp[2] = x.JeRel32Placeholder();
                sp[3] = x.JmpRel32Placeholder();
                for (int p = 1; p <= 3; p++)
                {
                    P1.BuildPath = p;
                    Here(x, sp[p]);
                    EmitCyclesPerQword(x);
                    x.Test32Imm(RSI, DTimed);
                    int go = x.JzRel32Placeholder();
                    x.Cmp32(RAX, X64Reg.RSP, LCycle); toAfter.Add(x.JgRel32Placeholder());
                    Here(x, go);
                    x.MovMem32(X64Reg.RSP, LCpq, RAX);
                    // Dequeue the head qword (copied out first: PATH1's producer may reuse the slot).
                    if (p == 3)
                        EmitPath3Head(x, RCX);
                    else
                    {
                        x.Mov64(RCX, R15, Dr.Payload(p));
                        x.Mov32(RDX, R15, Dr.Head(p));
                        x.Shl64Imm(RDX, 4);
                        x.Add64RegReg(RCX, RDX);
                    }
                    x.Mov64(RAX, RCX, 0);
                    x.MovMem64(X64Reg.RSP, LBuf, RAX);
                    x.Mov64(RAX, RCX, 8);
                    x.MovMem64(X64Reg.RSP, LBuf + 8, RAX);
                    x.Mov32(RAX, R15, Dr.Head(p));
                    x.Add32Imm(RAX, 1);
                    x.And32(RAX, R15, Dr.Mask(p));
                    x.MovMem32(R15, Dr.Head(p), RAX);
                    x.MovReg32Imm32(RAX, 1);
                    EmitCountSub(x, p, RAX);
                    x.Lea64(R13, X64Reg.RSP, LBuf);
                    x.Xor32RegReg(RBX, RBX);
                    step[p].Call(x);
                    x.Or32Imm(RSI, p == 3 ? DProcessed | DProcessedPath3 : DProcessed);
                    stepDone.Add(x.JmpRel32Placeholder());
                }
                Here(x, stepDone);
                x.Mov32(RAX, X64Reg.RSP, LRetired);
                x.Add32Imm(RAX, 1);
                x.MovMem32(X64Reg.RSP, LRetired, RAX);
                x.Mov32(RAX, X64Reg.RSP, LRemaining);
                x.Sub32Imm(RAX, 1);
                x.MovMem32(X64Reg.RSP, LRemaining, RAX);
                x.Test32Imm(RSI, DTimed);
                int nt2 = x.JzRel32Placeholder();
                x.Mov32(RAX, X64Reg.RSP, LCycle);
                x.Sub32(RAX, X64Reg.RSP, LCpq);
                x.MovMem32(X64Reg.RSP, LCycle, RAX);
                Here(x, nt2);
                x.PatchRel32(x.JmpRel32Placeholder(), loop);
            }

            // ---- the tail ----
            Here(x, toAfter);
            Mark(x, "drain tail");
            EmitQueuedFlag(x, P1.Path1Count, P1.Path1Queued);
            EmitQueuedFlag(x, P1.Path2Count, P1.Path2Queued);
            EmitQueuedFlag(x, P1.Path3Count, P1.Path3Queued);
            EmitSettleEndedPath2(x);
            EmitReleaseFinishedPacket(x);
            {
                // PATH3's status shows through APATH for one tick after it ran.
                x.Test32Imm(RSI, DProcessedPath3);
                int noP3 = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Path3StatusPending, 0);
                int already = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R15, P1.Path3StatusPending, 1);
                x.Mov64(R8, R15, Dr.Path3StatusGeneration);
                x.Add64Imm(R8, 1);
                x.MovMem64(R15, Dr.Path3StatusGeneration, R8);
                x.MovReg32Imm32(RCX, 1);
                x.MovReg32Imm32(RDX, Path3StatusEventKind);
                EmitCall(x, EventQueueNative.PushEntry);
                Here(x, noP3, already);
            }
            // CommitStat inside the batch, then EndStatCommitBatch.
            x.MovMem32Imm32(R15, P1.StatCommitPending, 1);
            EmitEndStatBatch(x);
            {
                // FINISH retirement: a PATH3 transfer that asked for it, once drained; else a
                // FINISH the GS holds after anything ran.
                x.CmpMem32Imm8(R15, P1.Path3FinishAfterDrain, 0);
                int e1 = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Path3Count, 0);
                int e1b = x.JnzRel32Placeholder();
                x.MovMem32Imm32(R15, P1.Path3FinishAfterDrain, 0);
                EmitCall(x, A(&GsFinishIrq));
                int e2 = x.JmpRel32Placeholder();
                Here(x, e1, e1b);
                x.Test32Imm(RSI, DProcessed);
                int e3 = x.JzRel32Placeholder();
                x.CmpMem32Imm8(R14, P1.FGsFinishPending, 0);
                int e4 = x.JzRel32Placeholder();
                EmitCall(x, A(&GsFinishIrq));
                Here(x, e2, e3, e4);
            }
            {
                // Admission credit returned: VIF1 may be parked on the GIF window.
                x.CmpMem32Imm8(X64Reg.RSP, LRetired, 0);
                int r1 = x.JzRel32Placeholder();
                x.Mov32(RAX, R15, P1.Path1Count);
                x.Add32(RAX, R15, P1.Path2Count);
                x.Cmp32Imm(RAX, 16);
                int r2 = x.JgeRel32Placeholder();
                x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
                Here(x, r1, r2);
                x.Movsxd64FromMem32(RAX, X64Reg.RSP, LRetired);
                x.Add64(RAX, R15, P1.RetiredTotal);
                x.MovMem64(R15, P1.RetiredTotal, RAX);
            }
            {
                // The present point reached, or the input before it exhausted: present, then
                // carry on with the budget the point held back.
                var done = new List<int>();
                x.CmpMem64Imm8(R15, P1.PresentMark, 0); done.Add(x.JlRel32Placeholder());
                x.Test32Imm(RSI, DMayPresent); done.Add(x.JzRel32Placeholder());
                x.Mov64(RAX, R15, P1.RetiredTotal);
                x.Cmp64(RAX, R15, P1.PresentMark);
                int reached = x.JgeRel32Placeholder();
                x.CmpMem32Imm8(X64Reg.RSP, LRemaining, 0); done.Add(x.JleRel32Placeholder());
                Here(x, reached);
                x.MovMem64Imm32(R15, P1.PresentMark, -1);
                EmitCall(x, A(&GsPresent));
                x.CmpMem32Imm8(X64Reg.RSP, LRemaining, 0); done.Add(x.JnzRel32Placeholder());
                x.Mov32(RCX, X64Reg.RSP, LUncapped);
                x.Sub32(RCX, X64Reg.RSP, LRetired); done.Add(x.JleRel32Placeholder());
                x.Mov32(RDX, X64Reg.RSP, LCycle);
                x.Mov32(R8, X64Reg.RSP, LFlags);
                core.Call(x);
                x.Add32(RAX, X64Reg.RSP, LRetired);
                x.MovMem32(X64Reg.RSP, LRetired, RAX);
                Here(x, done);
            }
            x.Mov32(RAX, X64Reg.RSP, LRetired);
            int toEpilogue = x.JmpRel32Placeholder();
            Here(x, retZero);
            x.Xor32RegReg(RAX, RAX);
            Here(x, toEpilogue);
            x.AddRspImm32(CoreFrame);
            x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
            x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
            x.Ret();

            // ================= Step =================
            int eStep = x.Position;
            Mark(x, "step");
            x.Vzeroupper();
            x.Push(RBX); x.Push(RBP); x.Push(RSI); x.Push(RDI);
            x.Push(R12); x.Push(R13); x.Push(R14); x.Push(R15);
            x.SubRspImm32(CoreFrame);
            {
                var stepZero = new List<int>();
                x.MovReg32Reg32(RAX, RCX);                 // path, kept through the setup
                x.MovMem32(X64Reg.RSP, LFlags, RAX);
                EmitDrainSetup(x, stepZero);
                x.MovReg64Reg64(R13, RDX);
                x.MovReg32Reg32(R12, R8);
                x.Xor32RegReg(RBX, RBX);
                x.Mov32(RAX, X64Reg.RSP, LFlags);
                var stepOut = new List<int>();
                for (int p = 1; p <= 3; p++)
                {
                    x.Cmp32Imm(RAX, p);
                    int notP = x.JnzRel32Placeholder();
                    x.Cmp32Imm(R9, 0);
                    int single = x.JnzRel32Placeholder();
                    walk[p].Call(x);
                    x.MovReg32Reg32(RAX, RBX);
                    stepOut.Add(x.JmpRel32Placeholder());
                    Here(x, single);
                    step[p].Call(x);
                    x.MovReg32Imm32(RAX, 1);
                    stepOut.Add(x.JmpRel32Placeholder());
                    Here(x, notP);
                }
                Here(x, stepZero);
                x.Xor32RegReg(RAX, RAX);
                Here(x, stepOut);
                x.AddRspImm32(CoreFrame);
                x.Pop(R15); x.Pop(R14); x.Pop(R13); x.Pop(R12);
                x.Pop(RDI); x.Pop(RSI); x.Pop(RBP); x.Pop(RBX);
                x.Ret();
            }

            // ================= the PATH3 status retire (event kind) =================
            int eStatus = x.Position;
            Mark(x, "path3 status event");
            {
                var ret = new List<int>();
                x.MovReg64Imm64(R11, (long)CurrentState);
                x.Mov64(R11, R11, 0);
                x.Test64RegReg(R11, R11); ret.Add(x.JzRel32Placeholder());
                x.CmpMem32Imm8(R11, P1.Path3StatusPending, 0); ret.Add(x.JzRel32Placeholder());
                x.Cmp64(RCX, R11, Dr.Path3StatusGeneration); ret.Add(x.JnzRel32Placeholder());
                x.MovMem32Imm32(R11, P1.Path3StatusPending, 0);
                x.Push(R15);
                x.MovReg64Reg64(R15, R11);
                EmitCommitStatMaybeBatched(x);
                x.Pop(R15);
                Here(x, ret);
                x.Ret();
            }

            // ================= per path: the run walk, the qword step, the tag =================
            for (int p = 1; p <= 3; p++)
            {
                P1.BuildPath = p;
                walk[p].Place(x);
                Mark(x, "walk " + p);
                EmitWalk(x, p, tag[p], adOne, sinkPacked, sinkAd, sinkImage, sinkReglist, sinkReg128);
                step[p].Place(x);
                Mark(x, "qword " + p);
                EmitQwordStep(x, p, tag[p], dispatchPacked, sinkRegister, sinkImageQword);
                tag[p].Place(x);
                Mark(x, "tag " + p);
                EmitTagSubroutine(x, new List<int>(), liveCheck: true);
            }

            // ================= TryFinishEndedPath1Xgkick =================
            P1.BuildPath = 1;
            tryFinish.Place(x);
            Mark(x, "path1 end");
            EmitTryFinishEndedPath1(x);

            // ================= A+D and PACKED register dispatch =================
            adOne.Place(x);
            Mark(x, "a+d");
            EmitAdOne(x, sinkRegister);
            dispatchPacked.Place(x);
            {
                // ECX the descriptor, RDX the qword.
                x.Cmp32Imm(RCX, RegAd);
                int notAd = x.JnzRel32Placeholder();
                adOne.Jump(x);
                Here(x, notAd);
                x.Cmp32Imm(RCX, RegNop);
                int notNop = x.JnzRel32Placeholder();
                x.Ret();
                Here(x, notNop);
                x.Mov64(R8, RDX, 8);
                x.Mov64(RDX, RDX, 0);
                sinkReg128.Jump(x);
            }

            // ================= the GS sinks =================
            Mark(x, "sinks");
            EmitSinks(x, sinkPacked, sinkAd, sinkImage, sinkReglist, sinkReg128, sinkRegister, sinkImageQword, sinkFlushRows,
                simpleD, runFront, imageAppend);

            imageAppend.Place(x);
            Mark(x, "image record");
            EmitFrontAppendImage(x);
            runFront.Place(x);
            Mark(x, "front records");
            EmitFrontAppendRoutines(x);
            EmitFrontRoomRoutines(x);

            foreach (Sub s in new[] { core, tryFinish, adOne, dispatchPacked, sinkPacked, sinkAd, sinkImage, sinkReglist,
                sinkReg128, sinkRegister, sinkImageQword, sinkFlushRows, simpleD, runFront, imageAppend })
                s.Patch(x);
            for (int p = 1; p <= 3; p++)
            {
                walk[p].Patch(x);
                step[p].Patch(x);
                tag[p].Patch(x);
            }

            IntPtr code = JITx86ExecutableMemory.AllocateRaw(x.Code.ToArray());
            JITx86ExecutableMemory.NameRegionLabels(code, "GIF drain", marks.ConvertAll(m => m.Name).ToArray(), marks.ConvertAll(m => m.Offset).ToArray());
            long b = (long)code;
            DrainEntry = (delegate* unmanaged<int, int, int, int>)(b + core.Entry);
            StepEntry = (delegate* unmanaged<int, ulong*, int, int, int>)(b + eStep);
            StepCell[0] = b + eStep;
            path3StatusHandler = b + eStatus;
            EventQueueNative.RegisterKind(Path3StatusEventKind, path3StatusHandler);
        }

        // R15 GifRuntimeState (0: to `none`), R14 the GS front (or the stand-in), RDI VU1's
        // state (or the stand-in), ESI the live flag. RCX, RDX, R8, R9 are kept.
        private static void EmitDrainSetup(X64Emitter x, List<int> none)
        {
            x.MovReg64Imm64(R15, (long)CurrentState);
            x.Mov64(R15, R15, 0);
            x.Test64RegReg(R15, R15); none.Add(x.JzRel32Placeholder());
            x.Mov64(R14, R15, P1.GsFront);
            x.Test64RegReg(R14, R14);
            int haveFront = x.JnzRel32Placeholder();
            x.MovReg64Imm64(R14, (long)DrainDummy);
            Here(x, haveFront);
            x.Mov64(RDI, R15, P1.Vu1State);
            x.Test64RegReg(RDI, RDI);
            int haveVu1 = x.JnzRel32Placeholder();
            x.MovReg64Imm64(RDI, (long)DrainDummy);
            Here(x, haveVu1);
            x.Xor32RegReg(RSI, RSI);
            x.MovReg64Imm64(RAX, (long)Gs.FrontQueueLive);
            x.CmpMem32Imm8(RAX, 0, 0);
            int notLive = x.JzRel32Placeholder();
            x.MovReg64Imm64(RAX, (long)DrainDummy);
            x.Cmp64RegReg(R14, RAX);
            int notLive2 = x.JeRel32Placeholder();
            x.Or32Imm(RSI, DLive);
            Here(x, notLive, notLive2);
        }

        // Ring occupancy down by `count` (PATH1's is shared with VU1's thread: atomic).
        private static void EmitCountSub(X64Emitter x, int p, X64Reg count)
        {
            if (p == 1)
            {
                x.MovReg32Reg32(RCX, count);
                x.Neg32(RCX);
                x.LockAdd32Mem(R15, P1.Path1Count, RCX);
                return;
            }
            int slot = p == 2 ? P1.Path2Count : P1.Path3Count;
            x.Mov32(RCX, R15, slot);
            x.Sub32RegReg(RCX, count);
            x.MovMem32(R15, slot, RCX);
        }

        // EAX = a qword's EE cycles on the current path. The link to the GS takes 64 bits per
        // bus clock (2 EE cycles): a tag or a PACKED qword (one register) 2, a REGLIST or
        // IMAGE qword (128 bits of data) 4.
        private static void EmitCyclesPerQword(X64Emitter x)
        {
            x.MovReg32Imm32(RAX, 2);
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
            int done = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Format, 0);
            int done2 = x.JzRel32Placeholder();
            x.MovReg32Imm32(RAX, 4);
            Here(x, done, done2);
        }

        // Falls through when the current path's packet has ended (EOP, NLOOP 0, at a tag).
        private static void EmitEnded(X64Emitter x, List<int> notEnded)
        {
            x.CmpMem32Imm8(R15, P1.Eop, 0); notEnded.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Nloop, 0); notEnded.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0); notEnded.Add(x.JzRel32Placeholder());
        }

        // Falls through when PATH2's head may run (CanDrainPath2Head). RAX, RCX.
        private static void EmitCanDrainPath2Head(X64Emitter x, List<int> no)
        {
            x.CmpMem32Imm8(R15, P1.Path2Count, 0); no.Add(x.JzRel32Placeholder());
            x.Mov64(RAX, R15, Dr.Path2Flags);
            x.Mov32(RCX, R15, Dr.Path2Head);
            x.Movzx32FromMem8BaseIndex(RAX, RAX, RCX);
            x.Test32RegReg(RAX, RAX);
            int yes = x.JzRel32Placeholder();
            x.Mov32(RAX, R15, P1.ActivePath);
            x.Test32RegReg(RAX, RAX);
            int yes2 = x.JzRel32Placeholder();
            x.Cmp32Imm(RAX, 2); no.Add(x.JnzRel32Placeholder());
            Here(x, yes, yes2);
        }

        // Path3BlockedNow: jumps to `blocked`, falls through otherwise. RAX.
        private static void EmitPath3Blocked(X64Emitter x, List<int> blocked)
        {
            x.CmpMem32Imm8(R15, P1.Stopped, 0); blocked.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path3Regs, 0);
            int inactive = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3ExpectingTag, 0);
            int active = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path3Eop, 0);
            int active2 = x.JzRel32Placeholder();
            Here(x, inactive);
            x.Mov32(RAX, R15, P1.Mode);
            x.Test32Imm(RAX, 1); blocked.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path3MaskedByVif, 0); blocked.Add(x.JnzRel32Placeholder());
            Here(x, active, active2);
        }

        // Path3ImageSliceReady: falls through when ready, jumps to `notReady`. RAX, RCX.
        private static void EmitPath3SliceReady(X64Emitter x, List<int> notReady)
        {
            int saved = P1.BuildPath;
            P1.BuildPath = 3;
            x.CmpMem32Imm8(R15, P1.ActivePath, 3); notReady.Add(x.JnzRel32Placeholder());
            x.Mov32(RAX, R15, P1.Mode);
            x.Test32Imm(RAX, 4); notReady.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1Count, 0);
            int have = x.JnzRel32Placeholder();
            EmitCanDrainPath2Head(x, notReady);
            Here(x, have);
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0); notReady.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Format, 2); notReady.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Nloop, 0); notReady.Add(x.JzRel32Placeholder());
            P1.BuildPath = saved;
        }

        // SettleEndedPath2Transfer.
        private static void EmitSettleEndedPath2(X64Emitter x)
        {
            x.CmpMem32Imm8(R15, P1.Path2TransferEndPending, 0);
            int no = x.JzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Path2Count, 0);
            int no2 = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.Path2TransferEndPending, 0);
            x.MovMem32Imm32(R15, P1.Path2Queued, 0);
            x.CmpMem32Imm8(R15, P1.ActivePath, 2);
            int no3 = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.ActivePath, 0);
            x.MovMem32Imm32(R15, P1.Vif1ResumePending, 1);
            Here(x, no, no2, no3);
        }

        // A finished packet (NLOOP 0, EOP) releases the GIF.
        private static void EmitReleaseFinishedPacket(X64Emitter x)
        {
            int saved = P1.BuildPath;
            var done = new List<int>();
            for (int p = 1; p <= 3; p++)
            {
                P1.BuildPath = p;
                x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)p);
                int notP = x.JnzRel32Placeholder();
                x.CmpMem32Imm8(R15, P1.Nloop, 0); done.Add(x.JnzRel32Placeholder());
                x.CmpMem32Imm8(R15, P1.Eop, 0); done.Add(x.JzRel32Placeholder());
                x.MovMem32Imm32(R15, P1.ActivePath, 0);
                done.Add(x.JmpRel32Placeholder());
                Here(x, notP);
            }
            Here(x, done);
            P1.BuildPath = saved;
        }

        // CommitStat: deferred inside a batch, else the commit. RAX, RCX, RDX.
        private static void EmitCommitStatMaybeBatched(X64Emitter x)
        {
            x.CmpMem32Imm8(R15, P1.StatCommitBatchDepth, 0);
            int full = x.JzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.StatCommitPending, 1);
            int done = x.JmpRel32Placeholder();
            Here(x, full);
            EmitCommitStat(x);
            Here(x, done);
        }

        // EndStatCommitBatch.
        private static void EmitEndStatBatch(X64Emitter x)
        {
            x.Mov32(RAX, R15, P1.StatCommitBatchDepth);
            x.Test32RegReg(RAX, RAX);
            int done = x.JzRel32Placeholder();
            x.Sub32Imm(RAX, 1);
            x.MovMem32(R15, P1.StatCommitBatchDepth, RAX);
            int done2 = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.StatCommitPending, 0);
            int done3 = x.JzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.StatCommitPending, 0);
            EmitCommitStat(x);
            Here(x, done, done2, done3);
        }

        // TryFinishEndedPath1Xgkick: EAX 1 when it released PATH1. Volatile registers.
        private static void EmitTryFinishEndedPath1(X64Emitter x)
        {
            var no = new List<int>();
            x.CmpMem32Imm8(R15, P1.ActivePath, 1); no.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.SignalStalled, 0); no.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1StagedPending, 0); no.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Path1Count, 0); no.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.PendingPath1Publications, 0); no.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(RDI, P1.VEnabled, 0); no.Add(x.JnzRel32Placeholder());
            // A naturally completed packet still marked active: the ordinary release.
            var truncated = new List<int>();
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0); truncated.Add(x.JzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Nloop, 0); truncated.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Eop, 0); truncated.Add(x.JzRel32Placeholder());
            EmitClearActivePath1(x);
            x.Xor32RegReg(RAX, RAX);
            x.CmpMem32Imm8(R15, P1.ActivePath, 1);
            int still = x.JeRel32Placeholder();
            x.MovReg32Imm32(RAX, 1);
            Here(x, still);
            x.Ret();
            // The producer ended with no input left: the parser's unfinished tail is dropped.
            Here(x, truncated);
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
            x.MovReg32Imm32(RAX, 1);
            x.Ret();
            Here(x, no);
            x.Xor32RegReg(RAX, RAX);
            x.Ret();
        }

        // DispatchAd: RDX the A+D qword. SIGNAL/FINISH/LABEL as the GIF and GS take them; any
        // other register to the GS. Volatile registers.
        private static void EmitAdOne(X64Emitter x, Sub sinkRegister)
        {
            x.SubRspImm32(40);
            x.Mov64(RAX, RDX, 8);
            x.And32Imm(RAX, 0x7F);
            x.Mov64(R8, RDX, 0);                                  // the data
            x.Cmp32Imm(RAX, 0x60);
            int signal = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x61);
            int finish = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, 0x62);
            int label = x.JeRel32Placeholder();
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg64Reg64(RDX, R8);
            x.AddRspImm32(40);
            sinkRegister.Jump(x);

            // SIGNAL: a fresh one ends this GIF slice; a collision stalls the GIF until the EE
            // acknowledges the pending one (unless that already happened).
            Here(x, signal);
            x.MovReg64Reg64(RCX, R8);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<ulong, int>)&GsSignal);
            x.CallReg(RAX);
            x.Test32RegReg(RAX, RAX);
            int stall = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.SignalSchedulerYieldPending, 1);
            int out1 = x.JmpRel32Placeholder();
            Here(x, stall);
            x.MovMem32Imm32(R15, P1.SignalStalled, 1);
            x.MovMem32Imm32(R15, P1.Stopped, 1);
            EmitCommitStatMaybeBatched(x);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<int>)&GsSignalQueued);
            x.CallReg(RAX);
            x.Test32RegReg(RAX, RAX);
            int queued = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.SignalStalled, 0);
            x.Mov32(RAX, R15, P1.Ctrl);
            x.Shr32Imm(RAX, 3);
            x.And32Imm(RAX, 1);
            x.MovMem32(R15, P1.Stopped, RAX);
            EmitCommitStatMaybeBatched(x);
            Here(x, queued);
            int out2 = x.JmpRel32Placeholder();

            Here(x, finish);
            EmitCall(x, A(&GsFinish));
            int out3 = x.JmpRel32Placeholder();

            Here(x, label);
            x.MovReg64Reg64(RCX, R8);
            x.MovReg64Reg64(RDX, R8);
            x.Shr64Imm(RDX, 32);
            x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<ulong, ulong, void>)&GsLabel);
            x.CallReg(RAX);
            Here(x, out1, out2, out3);
            x.AddRspImm32(40);
            x.Ret();
        }

        // RDX = the qword at EBX of the run.
        private static void EmitQwordAt(X64Emitter x, X64Reg dst)
        {
            x.MovReg64Reg64(dst, RBX);
            x.Shl64Imm(dst, 4);
            x.Add64RegReg(dst, R13);
        }

        // The run walk (DrainOneRun) for path p: R13 the run, R12D its qwords, EBX where it
        // starts and, on return, where it stopped. Uses the volatile registers and RBP.
        private static void EmitWalk(X64Emitter x, int p, Sub tag, Sub adOne, Sub sinkPacked, Sub sinkAd,
            Sub sinkImage, Sub sinkReglist, Sub sinkReg128)
        {
            x.SubRspImm32(40);
            var done = new List<int>();
            var runTail = new List<int>();
            var slotTail = new List<int>();
            int top = x.Position;
            x.Cmp32RegReg(RBX, R12); done.Add(x.JgeRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.ActivePath, (sbyte)p); done.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.Stopped, 0); done.Add(x.JnzRel32Placeholder());
            x.CmpMem32Imm8(R15, P1.SignalSchedulerYieldPending, 0); done.Add(x.JnzRel32Placeholder());
            if (p == 3)
                EmitPath3Blocked(x, done);
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
            int tagQ = x.JnzRel32Placeholder();
            x.Mov32(RAX, R15, P1.Nloop);
            x.Test32RegReg(RAX, RAX);
            int tagQ2 = x.JzRel32Placeholder();
            x.Mov32(RCX, R15, P1.Format);
            x.Cmp32Imm(RCX, 2);
            int image = x.JaeRel32Placeholder();
            x.Cmp32Imm(RCX, 1);
            int reglist = x.JeRel32Placeholder();

            // ---- PACKED ----
            x.Mov32(RCX, R15, P1.Regs);
            x.Cmp32Imm(RCX, 1);
            int multi = x.JnzRel32Placeholder();
            // One register: available = min(left, NLOOP).
            x.MovReg32Reg32(RBP, R12);
            x.Sub32RegReg(RBP, RBX);
            x.Cmp32RegReg(RBP, RAX);
            int k1 = x.JbeRel32Placeholder();
            x.MovReg32Reg32(RBP, RAX);
            Here(x, k1);
            x.Mov32(RAX, R15, P1.SingleReg);
            x.Cmp32Imm(RAX, RegAd);
            int singleAd = x.JeRel32Placeholder();
            x.Cmp32Imm(RAX, RegNop);
            int singleNop = x.JeRel32Placeholder();
            EmitQwordAt(x, RDX);
            x.MovReg32Reg32(R8, RBP);
            x.Lea64(R9, R15, P1.DecodedRegs);
            x.MovReg32Imm32(R10, 1);
            x.Xor32RegReg(R11, R11);
            sinkPacked.Call(x);
            Here(x, singleNop);
            int singleNloop = x.Position;
            x.Mov32(RAX, R15, P1.Nloop);
            x.Sub32RegReg(RAX, RBP);
            x.MovMem32(R15, P1.Nloop, RAX);
            runTail.Add(x.JmpRel32Placeholder());
            // A+D: the run up to the first SIGNAL/FINISH/LABEL as one A+D run; that one alone.
            Here(x, singleAd);
            EmitBarrierPrefix(x);                              // ECX = the prefix
            x.Test32RegReg(RCX, RCX);
            int singleBarrier = x.JzRel32Placeholder();
            x.MovReg32Reg32(RBP, RCX);
            EmitQwordAt(x, RDX);
            x.MovReg32Reg32(R8, RBP);
            sinkAd.Call(x);
            x.PatchRel32(x.JmpRel32Placeholder(), singleNloop);
            Here(x, singleBarrier);
            EmitQwordAt(x, RDX);
            adOne.Call(x);
            x.MovReg32Imm32(RBP, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), singleNloop);

            // Several registers: available = min(left, NLOOP * NREG - RegIndex).
            Here(x, multi);
            x.Imul32RegReg(RAX, RCX);
            x.Sub32(RAX, R15, P1.RegIndex);
            x.MovReg32Reg32(RBP, R12);
            x.Sub32RegReg(RBP, RBX);
            x.Cmp32RegReg(RBP, RAX);
            int k2 = x.JbeRel32Placeholder();
            x.MovReg32Reg32(RBP, RAX);
            Here(x, k2);
            x.CmpMem32Imm8(R15, P1.AllAdPattern, 0);
            int notAllAd = x.JzRel32Placeholder();
            EmitBarrierPrefix(x);
            x.Test32RegReg(RCX, RCX);
            int multiBarrier = x.JzRel32Placeholder();
            x.MovReg32Reg32(RBP, RCX);
            EmitQwordAt(x, RDX);
            x.MovReg32Reg32(R8, RBP);
            sinkAd.Call(x);
            slotTail.Add(x.JmpRel32Placeholder());
            Here(x, multiBarrier);
            EmitQwordAt(x, RDX);
            adOne.Call(x);
            x.MovReg32Imm32(RBP, 1);
            slotTail.Add(x.JmpRel32Placeholder());
            Here(x, notAllAd);
            x.CmpMem32Imm8(R15, P1.BatchablePackedPattern, 0);
            int mixed = x.JzRel32Placeholder();
            EmitQwordAt(x, RDX);
            x.MovReg32Reg32(R8, RBP);
            x.Lea64(R9, R15, P1.DecodedRegs);
            x.Mov32(R10, R15, P1.Regs);
            x.Mov32(R11, R15, P1.RegIndex);
            sinkPacked.Call(x);
            slotTail.Add(x.JmpRel32Placeholder());

            // A mixed list: the next segment -- the descriptors the PACKED kernel batches, a
            // run of A+D (to a barrier), or one other register.
            Here(x, mixed);
            {
                x.Mov32(R8, R15, P1.RegIndex);                   // lane
                x.Mov32(R9, R15, P1.Regs);
                EmitQwordAt(x, RDX);
                x.Movzx32FromMem8BaseIndexDisp(RAX, R15, R8, P1.DecodedRegs);
                x.Cmp32Imm(RAX, RegAd);
                int mixAd = x.JeRel32Placeholder();
                EmitBatchableTest(x);
                int mixReg = x.JzRel32Placeholder();
                // The batchable segment.
                x.Xor32RegReg(R10, R10);
                int pLoop = x.Position;
                x.Add32Imm(R10, 1);
                x.Cmp32RegReg(R10, RBP);
                int pEnd = x.JgeRel32Placeholder();
                EmitNextLane(x);
                x.Movzx32FromMem8BaseIndexDisp(RAX, R15, R8, P1.DecodedRegs);
                x.Cmp32Imm(RAX, RegAd);
                int pEnd2 = x.JeRel32Placeholder();
                EmitBatchableTest(x);
                int pEnd3 = x.JzRel32Placeholder();
                x.PatchRel32(x.JmpRel32Placeholder(), pLoop);
                Here(x, pEnd, pEnd2, pEnd3);
                x.MovReg32Reg32(RBP, R10);
                EmitQwordAt(x, RDX);
                x.MovReg32Reg32(R8, RBP);
                x.Lea64(R9, R15, P1.DecodedRegs);
                x.Mov32(R10, R15, P1.Regs);
                x.Mov32(R11, R15, P1.RegIndex);
                sinkPacked.Call(x);
                slotTail.Add(x.JmpRel32Placeholder());
                // An A+D segment.
                Here(x, mixAd);
                x.Mov32(RAX, RDX, 8);
                x.And32Imm(RAX, 0x7F);
                x.Sub32Imm(RAX, 0x60);
                x.Cmp32Imm(RAX, 2);
                int mixBarrier = x.JbeRel32Placeholder();
                x.Xor32RegReg(R10, R10);
                x.MovReg64Reg64(R11, RDX);
                int aLoop = x.Position;
                x.Add32Imm(R10, 1);
                x.Add64Imm(R11, 16);
                x.Cmp32RegReg(R10, RBP);
                int aEnd = x.JgeRel32Placeholder();
                EmitNextLane(x);
                x.Movzx32FromMem8BaseIndexDisp(RAX, R15, R8, P1.DecodedRegs);
                x.Cmp32Imm(RAX, RegAd);
                int aEnd2 = x.JnzRel32Placeholder();
                x.Mov32(RAX, R11, 8);
                x.And32Imm(RAX, 0x7F);
                x.Sub32Imm(RAX, 0x60);
                x.Cmp32Imm(RAX, 2);
                int aEnd3 = x.JbeRel32Placeholder();
                x.PatchRel32(x.JmpRel32Placeholder(), aLoop);
                Here(x, aEnd, aEnd2, aEnd3);
                x.MovReg32Reg32(RBP, R10);
                EmitQwordAt(x, RDX);
                x.MovReg32Reg32(R8, RBP);
                sinkAd.Call(x);
                slotTail.Add(x.JmpRel32Placeholder());
                Here(x, mixBarrier);
                adOne.Call(x);
                x.MovReg32Imm32(RBP, 1);
                slotTail.Add(x.JmpRel32Placeholder());
                // One other register.
                Here(x, mixReg);
                x.MovReg32Reg32(RCX, RAX);
                x.Mov64(R8, RDX, 8);
                x.Mov64(RDX, RDX, 0);
                sinkReg128.Call(x);
                x.MovReg32Imm32(RBP, 1);
                slotTail.Add(x.JmpRel32Placeholder());
            }

            // slots = RegIndex + taken: NLOOP -= slots / NREG, RegIndex = slots % NREG.
            Here(x, slotTail);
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
            runTail.Add(x.JmpRel32Placeholder());

            // ---- IMAGE: min(left, NLOOP) qwords as one run ----
            Here(x, image);
            x.MovReg32Reg32(RBP, R12);
            x.Sub32RegReg(RBP, RBX);
            x.Cmp32RegReg(RBP, RAX);
            int k3 = x.JbeRel32Placeholder();
            x.MovReg32Reg32(RBP, RAX);
            Here(x, k3);
            EmitQwordAt(x, RDX);
            x.MovReg32Reg32(R8, RBP);
            sinkImage.Call(x);
            x.Mov32(RAX, R15, P1.Nloop);
            x.Sub32RegReg(RAX, RBP);
            x.MovMem32(R15, P1.Nloop, RAX);
            runTail.Add(x.JmpRel32Placeholder());

            // ---- REGLIST: (value, register) pairs, NOPs dropped ----
            Here(x, reglist);
            {
                x.MovReg32Reg32(RBP, R12);
                x.Sub32RegReg(RBP, RBX);
                x.Cmp32Imm(RBP, 128);
                int rlKeep = x.JleRel32Placeholder();
                x.MovReg32Imm32(RBP, 128);
                Here(x, rlKeep);
                EmitQwordAt(x, RAX);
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
                    Here(x, noPair);
                    x.Add32Imm(RCX, 1);
                    x.Cmp32RegReg(RCX, R9);
                    int noWrap = x.JbRel32Placeholder();
                    x.Xor32RegReg(RCX, RCX);
                    x.AddMem32Imm32(R15, P1.Nloop, -1);
                    Here(x, noWrap, halfSkip);
                }
                x.Add64Imm(RAX, 16);
                x.Add32Imm(R10, 1);
                x.PatchRel32(x.JmpRel32Placeholder(), rlLoop);
                Here(x, rlBuilt, rlBuilt2);
                x.MovMem32(R15, P1.RegIndex, RCX);
                x.MovMem32(R15, P1.RegsConsumedInLoop, RCX);
                x.MovReg32Reg32(RBP, R10);
                x.MovReg64Reg64(R8, RDX);
                x.Sub64(R8, R15, P1.ReglistPairs);
                x.Shr64Imm(R8, 4);
                x.Test64RegReg(R8, R8);
                int noPairs = x.JzRel32Placeholder();
                x.Mov64(RDX, R15, P1.ReglistPairs);
                sinkReglist.Call(x);
                Here(x, noPairs);
            }

            // ---- a run's end: cnt = NLOOP; the payload complete at NLOOP 0 ----
            Here(x, runTail);
            x.Mov32(RAX, R15, P1.Nloop);
            x.MovMem32(R15, P1.Cnt, RAX);
            if (p == 3)
                x.MovMem32(R15, P1.P3cnt, RAX);
            x.Test32RegReg(RAX, RAX);
            int continues = x.JnzRel32Placeholder();
            EmitCompletePath1(x);
            x.MovMem32Imm32(R15, P1.StatCommitPending, 1);
            Here(x, continues);
            x.Add32RegReg(RBX, RBP);
            x.PatchRel32(x.JmpRel32Placeholder(), top);

            // ---- a tag ----
            Here(x, tagQ, tagQ2);
            tag.Call(x);
            x.MovMem32Imm32(R15, P1.StatCommitPending, 1);
            x.Add32Imm(RBX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), top);

            Here(x, done);
            x.AddRspImm32(40);
            x.Ret();
        }

        // ECX = how many of the RBP qwords at EBX come before the first SIGNAL/FINISH/LABEL.
        private static void EmitBarrierPrefix(X64Emitter x)
        {
            EmitQwordAt(x, RDX);
            x.Xor32RegReg(RCX, RCX);
            int scan = x.Position;
            x.Cmp32RegReg(RCX, RBP);
            int end = x.JgeRel32Placeholder();
            x.Mov32(RAX, RDX, 8);
            x.And32Imm(RAX, 0x7F);
            x.Sub32Imm(RAX, 0x60);
            x.Cmp32Imm(RAX, 2);
            int end2 = x.JbeRel32Placeholder();
            x.Add64Imm(RDX, 16);
            x.Add32Imm(RCX, 1);
            x.PatchRel32(x.JmpRel32Placeholder(), scan);
            Here(x, end, end2);
        }

        // ZF clear when descriptor EAX is one the PACKED kernel batches. Clobbers ECX, R11.
        private static void EmitBatchableTest(X64Emitter x)
        {
            x.MovReg32Reg32(RCX, RAX);
            x.MovReg32Imm32(R11, BatchableRegMask);
            x.Shr32Cl(R11);
            x.Test32Imm(R11, 1);
        }

        // R8D = the next lane of R9D.
        private static void EmitNextLane(X64Emitter x)
        {
            x.Add32Imm(R8, 1);
            x.Cmp32RegReg(R8, R9);
            int noWrap = x.JbRel32Placeholder();
            x.Xor32RegReg(R8, R8);
            Here(x, noWrap);
        }

        // WriteQword128 for path p: the qword at R13 + EBX*16, as the GIF FIFO takes it.
        private static void EmitQwordStep(X64Emitter x, int p, Sub tag, Sub dispatchPacked, Sub sinkRegister, Sub sinkImageQword)
        {
            x.SubRspImm32(40);
            var ret = new List<int>();
            // Stopped: the qword sits in the FIFO.
            x.CmpMem32Imm8(R15, P1.Stopped, 0);
            int running = x.JzRel32Placeholder();
            EmitFifoUp(x);
            x.MovMem32Imm32(R15, P1.PathQueued, 1);
            x.MovMem32Imm32(R15, P1.StatCommitPending, 1);
            ret.Add(x.JmpRel32Placeholder());
            Here(x, running);
            x.CmpMem32Imm8(R15, P1.ExpectingTag, 0);
            int isTag = x.JnzRel32Placeholder();
            x.CmpMem32Imm8(R15, P1.Nloop, 0);
            int isTag2 = x.JzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.ActivePath, p);
            EmitFifoUp(x);
            var payTail = new List<int>();
            x.Mov32(RAX, R15, P1.Format);
            x.Cmp32Imm(RAX, 2);
            int image = x.JaeRel32Placeholder();
            x.Cmp32Imm(RAX, 1);
            int reglist = x.JeRel32Placeholder();
            // PACKED.
            x.CmpMem32Imm8(R15, P1.Regs, 1);
            int multi = x.JnzRel32Placeholder();
            x.Mov32(RCX, R15, P1.SingleReg);
            EmitQwordAt(x, RDX);
            dispatchPacked.Call(x);
            x.AddMem32Imm32(R15, P1.Nloop, -1);
            payTail.Add(x.JmpRel32Placeholder());
            Here(x, multi);
            x.Mov32(RCX, R15, P1.RegIndex);
            x.Movzx32FromMem8BaseIndexDisp(RCX, R15, RCX, P1.DecodedRegs);
            EmitQwordAt(x, RDX);
            dispatchPacked.Call(x);
            x.Mov32(RAX, R15, P1.RegIndex);
            x.Add32Imm(RAX, 1);
            x.Cmp32(RAX, R15, P1.Regs);
            int noWrap = x.JbRel32Placeholder();
            x.Xor32RegReg(RAX, RAX);
            x.AddMem32Imm32(R15, P1.Nloop, -1);
            Here(x, noWrap);
            x.MovMem32(R15, P1.RegIndex, RAX);
            x.MovMem32(R15, P1.RegsConsumedInLoop, RAX);
            payTail.Add(x.JmpRel32Placeholder());
            // REGLIST: two registers, the second only while NLOOP lasts.
            Here(x, reglist);
            for (int half = 0; half < 2; half++)
            {
                if (half == 1)
                {
                    x.CmpMem32Imm8(R15, P1.Nloop, 0);
                    payTail.Add(x.JzRel32Placeholder());
                }
                x.Mov32(RCX, R15, P1.RegIndex);
                x.Movzx32FromMem8BaseIndexDisp(RCX, R15, RCX, P1.DecodedRegs);
                x.Cmp32Imm(RCX, RegNop);
                int skip = x.JeRel32Placeholder();
                EmitQwordAt(x, RDX);
                x.Mov64(RDX, RDX, half * 8);
                sinkRegister.Call(x);
                Here(x, skip);
                // AdvanceGifRegisterSlot.
                x.CmpMem32Imm8(R15, P1.Nloop, 0);
                int noAdvance = x.JzRel32Placeholder();
                x.Mov32(RAX, R15, P1.RegsConsumedInLoop);
                x.Add32Imm(RAX, 1);
                x.Mov32(RCX, R15, P1.RegIndex);
                x.Add32Imm(RCX, 1);
                x.Cmp32(RAX, R15, P1.Regs);
                int inLoop = x.JbRel32Placeholder();
                x.Xor32RegReg(RAX, RAX);
                x.Xor32RegReg(RCX, RCX);
                x.AddMem32Imm32(R15, P1.Nloop, -1);
                Here(x, inLoop);
                x.MovMem32(R15, P1.RegsConsumedInLoop, RAX);
                x.MovMem32(R15, P1.RegIndex, RCX);
                Here(x, noAdvance);
            }
            payTail.Add(x.JmpRel32Placeholder());
            // IMAGE.
            Here(x, image);
            EmitQwordAt(x, RAX);
            x.Mov64(RDX, RAX, 0);
            x.Mov64(R8, RAX, 8);
            sinkImageQword.Call(x);
            x.CmpMem32Imm8(R15, P1.Nloop, 0);
            int zero = x.JzRel32Placeholder();
            x.AddMem32Imm32(R15, P1.Nloop, -1);
            Here(x, zero);

            Here(x, payTail);
            x.Mov32(RAX, R15, P1.Nloop);
            x.MovMem32(R15, P1.Cnt, RAX);
            if (p == 3)
                x.MovMem32(R15, P1.P3cnt, RAX);
            x.Test32RegReg(RAX, RAX);
            int notDone = x.JnzRel32Placeholder();
            x.MovMem32Imm32(R15, P1.ExpectingTag, 1);
            Here(x, notDone);
            EmitFifoDown(x);
            x.CmpMem32Imm8(R15, P1.Nloop, 0);
            int notDone2 = x.JnzRel32Placeholder();
            EmitCompletePath1(x);
            Here(x, notDone2);
            x.MovMem32Imm32(R15, P1.StatCommitPending, 1);
            ret.Add(x.JmpRel32Placeholder());

            Here(x, isTag, isTag2);
            tag.Call(x);
            x.MovMem32Imm32(R15, P1.StatCommitPending, 1);
            Here(x, ret);
            x.AddRspImm32(40);
            x.Ret();
        }

        private static void EmitFifoUp(X64Emitter x)
        {
            x.Mov32(RAX, R15, P1.FifoQwc);
            x.Cmp32Imm(RAX, 16);
            int full = x.JgeRel32Placeholder();
            x.Add32Imm(RAX, 1);
            x.MovMem32(R15, P1.FifoQwc, RAX);
            Here(x, full);
        }

        private static void EmitFifoDown(X64Emitter x)
        {
            x.Mov32(RAX, R15, P1.FifoQwc);
            x.Cmp32Imm(RAX, 0);
            int empty = x.JleRel32Placeholder();
            x.Sub32Imm(RAX, 1);
            x.MovMem32(R15, P1.FifoQwc, RAX);
            Here(x, empty);
        }

        // The GS side of each run and register write: queued while the front queue runs, as
        // the GS's queued forms queue it; otherwise (and for what the EE can observe) a call
        // into the GS. Each a subroutine of volatile registers.
        private static void EmitSinks(X64Emitter x, Sub sinkPacked, Sub sinkAd, Sub sinkImage, Sub sinkReglist,
            Sub sinkReg128, Sub sinkRegister, Sub sinkImageQword, Sub sinkFlushRows, Sub simpleD, Sub runFront, Sub imageAppend)
        {
            // ---- PACKED run: RDX words, R8D qwords, R9 descriptors, R10D count, R11D first ----
            sinkPacked.Place(x);
            {
                x.CmpMem32Imm8(R14, P1.FNoRender, 0);
                int drop = x.JnzRel32Placeholder();
                x.Test32Imm(RSI, DLive);
                int call = x.JzRel32Placeholder();
                x.Xor32RegReg(RCX, RCX);
                runFront.Jump(x);
                Here(x, call);
                x.SubRspImm32(40);
                x.MovMem32(X64Reg.RSP, 32, R11);
                x.MovReg64Reg64(RCX, RDX);
                x.MovReg32Reg32(RDX, R8);
                x.MovReg64Reg64(R8, R9);
                x.MovReg32Reg32(R9, R10);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<ulong*, int, byte*, int, int, void>)&GsPacked);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                Here(x, drop);
                x.Ret();
            }
            // ---- A+D run: RDX words, R8D qwords (no SIGNAL/FINISH/LABEL) ----
            sinkAd.Place(x);
            {
                x.CmpMem32Imm8(R14, P1.FNoRender, 0);
                int drop = x.JnzRel32Placeholder();
                var call = new List<int>();
                x.Test32Imm(RSI, DLive); call.Add(x.JzRel32Placeholder());
                // A TRXDIR starting a local->host transfer runs in the GS straight away.
                x.MovReg64Reg64(R9, RDX);
                x.MovReg32Reg32(R10, R8);
                int scan = x.Position;
                x.Mov32(RAX, R9, 8);
                x.And32Imm(RAX, 0x7F);
                x.Cmp32Imm(RAX, 0x53);
                int notTrx = x.JnzRel32Placeholder();
                x.Mov32(RAX, R9, 0);
                x.Test32Imm(RAX, 1); call.Add(x.JnzRel32Placeholder());
                Here(x, notTrx);
                x.Add64Imm(R9, 16);
                x.Sub32Imm(R10, 1);
                x.PatchRel32(x.JnzRel32Placeholder(), scan);
                x.MovReg32Imm32(RCX, 1);
                runFront.Jump(x);
                Here(x, call);
                x.SubRspImm32(40);
                x.MovReg64Reg64(RCX, RDX);
                x.MovReg32Reg32(RDX, R8);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<ulong*, int, void>)&GsAd);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                Here(x, drop);
                x.Ret();
            }
            // ---- IMAGE run: RDX words, R8D qwords ----
            sinkImage.Place(x);
            {
                x.CmpMem32Imm8(R14, P1.FNoRender, 0);
                int drop = x.JnzRel32Placeholder();
                x.Test32Imm(RSI, DLive);
                int call = x.JzRel32Placeholder();
                imageAppend.Jump(x);
                Here(x, call);
                x.SubRspImm32(40);
                x.MovReg64Reg64(RCX, RDX);
                x.MovReg32Reg32(RDX, R8);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<ulong*, int, void>)&GsImage);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                Here(x, drop);
                x.Ret();
            }
            // ---- REGLIST pairs: RDX pairs, R8D count ----
            sinkReglist.Place(x);
            {
                x.CmpMem32Imm8(R14, P1.FNoRender, 0);
                int drop = x.JnzRel32Placeholder();
                x.Test32Imm(RSI, DLive);
                int call = x.JzRel32Placeholder();
                // A Reglist record carries no tag: one pending goes as its own records first.
                x.SubRspImm32(56);
                x.MovReg64Imm64(R10, (long)Gs.FrontPendingTag);
                x.CmpMem64Imm8(R10, 0, 0);
                int nonePending = x.JeRel32Placeholder();
                x.MovMem64(X64Reg.RSP, 40, RDX);
                x.MovMem32(X64Reg.RSP, 48, R8);
                pendingTagFlushCalls.Add(x.CallRel32Placeholder());
                x.Mov64(RDX, X64Reg.RSP, 40);
                x.Mov32(R8, X64Reg.RSP, 48);
                Here(x, nonePending);
                x.AddRspImm32(56);
                x.MovReg32Imm32(RCX, 2);
                runFront.Jump(x);
                Here(x, call);
                x.SubRspImm32(40);
                x.MovReg64Reg64(RCX, RDX);
                x.MovReg32Reg32(RDX, R8);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<ulong*, int, void>)&GsReglist);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                Here(x, drop);
                x.Ret();
            }
            // ---- one PACKED register: ECX descriptor, RDX lo, R8 hi ----
            sinkReg128.Place(x);
            {
                x.Test32Imm(RSI, DLive);
                int call = x.JzRel32Placeholder();
                x.MovReg64Reg64(R9, R8);
                x.MovReg64Reg64(R8, RDX);
                x.MovReg32Reg32(RDX, RCX);
                x.MovReg32Imm32(RCX, FrontRecordRegister128);
                simpleD.Jump(x);
                Here(x, call);
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<uint, ulong, ulong, void>)&GsRegister128);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                x.Ret();
            }
            // ---- one GS register: ECX register, RDX value ----
            sinkRegister.Place(x);
            {
                x.Test32Imm(RSI, DLive);
                int call = x.JzRel32Placeholder();
                // TRXDIR starting a local->host transfer: the GS runs it now.
                x.Cmp32Imm(RCX, 0x53);
                int queue = x.JnzRel32Placeholder();
                x.Test32Imm(RDX, 1);
                int call2 = x.JnzRel32Placeholder();
                Here(x, queue);
                x.MovReg64Reg64(R8, RDX);
                x.MovReg32Reg32(RDX, RCX);
                x.Xor32RegReg(R9, R9);
                x.MovReg32Imm32(RCX, FrontRecordRegister);
                simpleD.Jump(x);
                Here(x, call, call2);
                x.SubRspImm32(40);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<uint, ulong, void>)&GsRegister);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                x.Ret();
            }
            // ---- one IMAGE qword: RDX lo, R8 hi ----
            sinkImageQword.Place(x);
            {
                x.Test32Imm(RSI, DLive);
                int call = x.JzRel32Placeholder();
                x.MovReg64Reg64(R9, R8);
                x.MovReg64Reg64(R8, RDX);
                x.Xor32RegReg(RDX, RDX);
                x.MovReg32Imm32(RCX, FrontRecordImageQword);
                simpleD.Jump(x);
                Here(x, call);
                x.SubRspImm32(40);
                x.MovReg64Reg64(RCX, RDX);
                x.MovReg64Reg64(RDX, R8);
                x.MovReg64Imm64(RAX, (long)(delegate* unmanaged<ulong, ulong, void>)&GsImageQword);
                x.CallReg(RAX);
                x.AddRspImm32(40);
                x.Ret();
            }
            // ---- the IMAGE rows flushed before an interleaved path ----
            sinkFlushRows.Place(x);
            {
                x.Test32Imm(RSI, DLive);
                int call = x.JzRel32Placeholder();
                x.Xor32RegReg(RDX, RDX);
                x.Xor32RegReg(R8, R8);
                x.Xor32RegReg(R9, R9);
                x.MovReg32Imm32(RCX, FrontRecordFlushImageRows);
                simpleD.Jump(x);
                Here(x, call);
                x.SubRspImm32(40);
                EmitCall(x, A(&GsFlushImageRows));
                x.AddRspImm32(40);
                x.Ret();
            }
            // ---- a record with no payload: ECX kind, EDX A, R8 C, R9 D; a pending tag first ----
            simpleD.Place(x);
            {
                x.MovReg64Imm64(R10, (long)Gs.FrontPendingTag);
                x.CmpMem64Imm8(R10, 0, 0);
                int nonePending = x.JeRel32Placeholder();
                x.SubRspImm32(72);
                x.MovMem64(X64Reg.RSP, 32, RCX);
                x.MovMem64(X64Reg.RSP, 40, RDX);
                x.MovMem64(X64Reg.RSP, 48, R8);
                x.MovMem64(X64Reg.RSP, 56, R9);
                pendingTagFlushCalls.Add(x.CallRel32Placeholder());
                x.Mov64(RCX, X64Reg.RSP, 32);
                x.Mov64(RDX, X64Reg.RSP, 40);
                x.Mov64(R8, X64Reg.RSP, 48);
                x.Mov64(R9, X64Reg.RSP, 56);
                x.AddRspImm32(72);
                Here(x, nonePending);
                x.MovReg64Reg64(R11, R9);
                EmitFrontAppendBare(x);
            }
        }

        private const int FrontRecordRegister128 = 8, FrontRecordImageQword = 5, FrontRecordFlushImageRows = 9;
    }
}
